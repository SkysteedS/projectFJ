using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 子弹管理器（场景级服务）：**一种弹一个管理器**（管理器 ↔ 池 1:1，只有池持有子弹预制体）。
/// 只做六件事：借出并领养（挂到自己节点下）→ 注入特效管理器 → 把本发请求交给子弹 → 每帧按相位调度
/// → 终态复位并归还 → 为瞄准等只读消费方转发怪物线段命中查询
/// （归还时由池把子弹挂回池容器）。
///
/// 不做（BulletDesign.md §3 / §4）：
/// - 不推进、不自行实现命中检测（在 <see cref="BulletWork.Tick"/> 内，按相位分派到 `TickLive` / `TickWork`；
///   只把已配置的怪物解析查询服务暴露为只读线段查询）
/// - 不判断命中语义：不认识"命中 / 超时 / 超射程"的差别，**只看相位是不是终态**（`Death`）
/// - 不认识子弹种类、不持有子弹预制体、不做开火节奏裁决、不计算散布
///
/// 相位调度规则（§5.1）：管理器每帧只判断"是不是终态"，其余交给子弹的 `Tick` —— 它在进入时读一次
/// 相位、选定本帧分支。因此**每帧每弹至多一次相位迁移**，迁移结果下一帧才被观察到 ——
/// "命中当帧进 `Work`、下一帧才跑 `TickWork`、判死后下一帧复位归还"是这条规则的自然结果。
///
/// 循环安全（§5.2）：在飞列表用**倒序遍历 + swap-remove**维护，不做增量枚举（子弹可能在推进中归池或
/// 被外部销毁）。倒序让 swap-remove 天然安全：下标更大的元素本帧都已处理过，被搬进当前下标的末尾元素
/// 跳过即正确，不需要补偿动作；遍历中新增的子弹追加在末尾，本次遍历不会走到，留到下一帧。
/// </summary>
[DefaultExecutionOrder(1200)]
public class BulletManager : MonoBehaviour, IBulletLauncher
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Header("池（一种弹一个管理器）")]
    [Tooltip("本管理器专用的子弹池：池上配了子弹预制体与池参数，管理器只持池引用，不持预制体")]
    [SerializeField] private BulletPool pool;

    [Header("怪物解析命中（可选）")]
    [SerializeField] private EnemyManager enemyManager;
    [SerializeField] private SpatialHashManager spatialHash;

    [Header("视觉特效（可选）")]
    [Tooltip("场景级子弹特效管理器；留空时 Awake 在场景内查找一次。" +
             "它只在运行时注入子弹，不让子弹 Prefab 持有场景实例")]
    [SerializeField] private BulletEffectManager bulletEffectManager;

    private readonly List<BulletWork> flying = new List<BulletWork>();   // 在飞列表（注册顺序 = 调度顺序）
    private EnemyHitQueryService enemyHitQuery;

    private bool warnedMissingPool;
    private bool warnedRentFailed;
    private bool warnedStrayIdle;

    private void Awake()
    {
        enemyHitQuery = new EnemyHitQueryService();
        enemyHitQuery.Configure(enemyManager, spatialHash);
        if (enemyManager == null || spatialHash == null)
        {
            if (enableLogs) Debug.LogWarning($"[{nameof(BulletManager)}] 未完整指派 EnemyManager / SpatialHashManager：" +
                             "本管理器不会查询和命中怪物。", this);
        }

        if (bulletEffectManager == null)
            bulletEffectManager = FindAnyObjectByType<BulletEffectManager>();
    }

    private void OnDestroy()
    {
        enemyHitQuery?.Dispose();
        enemyHitQuery = null;
    }

    /// <summary>当前在飞子弹数（调试观测；性能读数见对应池的 <see cref="PoolStats"/>）。</summary>
    public int FlyingCount => flying.Count;

    /// <summary>
    /// 只读线段命中查询：空间哈希粗筛 → EnemyManager 骨骼精测，返回沿线最近的怪物命中。
    /// 不施加伤害 / 冲量，不改代理状态；结果仅用于瞄准点、准星等查询方。
    /// </summary>
    public bool TryQueryNearestEnemyHit(Vector3 start, Vector3 end, float radius,
                                        out EnemyBoneHit hit,
                                        out Vector3 targetVelocity,
                                        out float targetRadius)
    {
        hit = default;
        targetVelocity = Vector3.zero;
        targetRadius = 0f;
        if (enemyHitQuery == null || !enemyHitQuery.Query(start, end, radius) ||
            enemyHitQuery.HitCount <= 0)
            return false;

        hit = enemyHitQuery.GetHit(0);   // Query 已按沿线距离排序
        if (enemyHitQuery.TryGetProxy(hit, out EnemyProxy proxy))
            targetVelocity = proxy.CurrentVelocity;
        targetRadius = hit.HitRadius;
        return true;
    }

    #region 发射口（IBulletLauncher：由武器侧 Shoot 调用）
    /// <summary>
    /// 接收一次发射请求：借池 → 领养（挂到本管理器节点下）→ 交给子弹初始化
    /// （<see cref="BulletWork.Init"/>，内部进 Live 并触发 EnterLive）→ 注册进在飞列表。
    /// 池未指派或取用失败时只告警一次并丢弃本发 —— 不抛异常、不阻断射击节奏
    /// （节奏已由 Shoot 侧扣掉 CD 与剩余次数，子弹生成不是节奏的一部分）。
    /// </summary>
    public void Launch(in ShotRequest request)
    {
        if (pool == null)
        {
            WarnMissingPool();
            return;
        }

        BulletWork bullet = pool.Rent();
        if (bullet == null)
        {
            WarnRentFailed();
            return;
        }

        // 领养：在飞期间子弹就是本管理器的子节点（Hierarchy 上一眼能看出"这几发是谁的"）。
        // SetParent(..., false) 保 local TRS，所以这次挂载会改掉世界位姿 —— 但紧接着的 Init 会写世界位姿，
        // 因此最终位置仍由子弹自己决定，与父级在哪无关。
        // 归还时由池把它挂回池容器（PoolBase.OnReleaseInstance），所以两边各管一段、不会累积。
        bullet.CachedTransform.SetParent(transform, false);

        enemyHitQuery.Configure(enemyManager, spatialHash);
        bullet.SetEnemyHitQuery(enemyHitQuery);

        // 枪弹使用枪口 / 命中特效；手雷只使用爆炸特效。未指派管理器时两类子弹都照常工作。
        if (bullet is LineBulletWork || bullet is GrenadeBulletWork)
            bullet.SetBulletEffectManager(bulletEffectManager);

        bullet.Init(in request);   // 数据初始化 + 进入 Live 由子弹自己做（管理器只借出与调度）
        flying.Add(bullet);
    }
    #endregion

    #region 每帧调度（只认终态 + 统一 Tick）
    // 摘除一律用 swap-remove：把末尾元素搬到被摘位置，再删末位 —— `List.RemoveAt(末位)` 不做任何位移，
    // 因此回收是 O(1)（若直接 `RemoveAt(i)` 删中间下标，List 会把后面所有元素前移，是 O(n)）。
    //
    // 倒序遍历让 swap-remove 天然安全：走到下标 i 时，下标大于 i 的元素本帧**都已经处理过**，而被搬进
    // i 的正是那个末尾元素 —— 它已经处理过，跳过它就是对的，不需要任何补偿动作。
    // （正序遍历则要靠 `i--` 抵消循环的 `i++`，漏写就是"漏处理末尾元素"的经典 BUG。）
    // 另一个副作用（与 §5.2 一致）：遍历中新增的子弹追加在末尾，而这里只会往更小的下标走，
    // 因此本次遍历不会去推进它们，留到下一帧。
    private void Update()
    {
        float deltaTime = Time.deltaTime;

        for (int i = flying.Count - 1; i >= 0; i--)
        {
            BulletWork bullet = flying[i];

            // 外部销毁：账目已由池的报丧修正，这里只把它从在飞列表摘掉
            if (bullet == null)
            {
                RemoveAt(i);
                continue;
            }

            // 管理器只认"终态"这一件事：到了就复位 + 归还。Live / Work 的差别不属于它。
            if (bullet.Phase == BulletPhase.Death)
            {
                RecycleAt(i);   // 复位（业务侧）+ 归还池 + 摘出列表
                continue;
            }

            // Idle 出现在在飞列表 = 状态流出错：子弹自己无法离开 Idle（只有 EnterLive 能把它带出去），
            // 所以必须归还 —— 只摘列表会让它永久悬空：既不在池里可复用、又不在列表里被处理。
            // 走同一条回收路径（复位 + 归还），并开发期告警一次。
            if (bullet.Phase == BulletPhase.Idle)
            {
                WarnStrayIdle();
                RecycleAt(i);
                continue;
            }

            bullet.Tick(deltaTime);   // 统一入口：内部按相位分派（Live → TickLive / Work → TickWork）
        }
    }

    /// <summary>
    /// 终态回收：先由业务侧复位元素（清单发数据 / 命中结果 / 清轨迹等复用表现），再归还池，最后摘出列表。
    /// **复位是业务的事，池不参与**（PoolDesign.md §4.5：池只借出与归还）。
    /// </summary>
    private void RecycleAt(int index)
    {
        BulletWork bullet = flying[index];
        bullet.ResetForPool();
        pool.Release(bullet);
        RemoveAt(index);
    }

    /// <summary>swap-remove：把末尾元素搬到被摘位置再缩短列表，O(1) 且不产生托管分配。</summary>
    private void RemoveAt(int index)
    {
        int last = flying.Count - 1;
        flying[index] = flying[last];
        flying.RemoveAt(last);
    }
    #endregion

    #region 开发期告警（同类问题只报第一次）
    private void WarnMissingPool()
    {
        if (warnedMissingPool) return;
        warnedMissingPool = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(BulletManager)}] 未指派子弹池，发射请求被丢弃。" +
                         "本管理器与一种弹 1:1：池上配子弹预制体与池参数，管理器只持池引用。", this);
    }

    private void WarnRentFailed()
    {
        if (warnedRentFailed) return;
        warnedRentFailed = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(BulletManager)}] 池取用失败（未配预制体 / 池已清空），发射请求被丢弃。", this);
    }

    /// <summary>
    /// 在飞列表里出现了 Idle 子弹：状态流被写坏了（子弹自己无法离开 Idle）。已归还并告警，
    /// 剩下的线索在这里 —— 检查是否有代码绕过 EnterLive / EnterWork / EnterDeath 直接改相位，
    /// 或调用了 ResetForPool 却没从在飞列表摘出。
    /// </summary>
    private void WarnStrayIdle()
    {
        if (warnedStrayIdle) return;
        warnedStrayIdle = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(BulletManager)}] 在飞列表里出现 Idle 子弹（状态流被写坏）：已复位并归还，" +
                         "请检查是否有代码绕过 EnterLive / EnterWork / EnterDeath 改相位，" +
                         "或 ResetForPool 之后没有从在飞列表摘出。", this);
    }
    #endregion
}
