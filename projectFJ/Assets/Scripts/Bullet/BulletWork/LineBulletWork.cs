using UnityEngine;

/// <summary>
/// 直线飞行弹（抽象基类）：在 <see cref="BulletWork"/> 的"工具 + 空壳"上拼出**无重力直线弹的默认行为**，
/// 由各枪械弹种继承（BulletDesign.md §5.5）。差异留给子类 —— 当前只有"命中处置"一处（<see cref="OnHit"/>）。
/// - 调度：<see cref="Tick"/> 进入时只读一次相位，`Live` → <see cref="TickLive"/>、`Work` → <see cref="TickWork"/>
///   （基类不写分派，这里补上；每帧至多一次相位迁移，见 BulletDesign.md §5.1）
/// - 飞行：每帧抄上一帧位置 → 按 <see cref="BulletWork.Data"/> 的重力位移 → 对"上一帧 → 本帧"这段位移做球扫掠
/// - 命中：记录命中结果 → 退回命中点（命中即停、不穿透）→ <see cref="OnHit"/> → 转 `Work`
/// - 结束：命中后下一帧 <see cref="TickWork"/> 判死；寿命 / 射程用尽在 `Live` 直接判死（不经 `Work`）
/// 数值口径：初速 / 重力 / 寿命 / 射程 / 扫掠半径 / 命中层全部读 `BulletData`，本类不含任何可调数值。
/// </summary>
public abstract class LineBulletWork : BulletWork
{
    #region 拖尾表现（直接挂在子弹预制体上，不经过独立特效池）
    [Header("拖尾")]
    [Tooltip("子弹自身预制体上的 TrailRenderer；留空则本弹不显示拖尾")]
    [SerializeField] TrailRenderer trailRenderer;

    [Tooltip("拖尾宽度倍率：TrailRenderer.widthMultiplier = BulletData.sweepRadius × 该值")]
    [Min(0f)] [SerializeField] float trailWidthPerRadius = 2f;

    [Tooltip("发射后延迟多久开始显示拖尾（s）；用于避免弹道起点与枪口连成一条")]
    [Min(0f)] [SerializeField] float trailStartDelay = 0.1f;

    [Tooltip("子弹自身预制体上的棱形粒子拖尾；为空则只有中心 Ribbon")]
    [SerializeField] ParticleSystem prismTrail;

    [Tooltip("棱形拖尾截面半径倍率：棱形宽度 = BulletData.sweepRadius × 该值")]
    [Min(0f)] [SerializeField] float prismTrailWidthPerRadius = 0.5f;

    [Tooltip("棱形拖尾每米发射数量：越大越连续，但粒子数更多")]
    [Min(0.01f)] [SerializeField] float prismTrailParticlesPerMeter = 16f;

    [Tooltip("参考速度下的拖尾时长（s）；实际时长随子弹当前速度按比例缩放")]
    [Min(0.01f)] [SerializeField] float trailSecondsAtReferenceSpeed = 0.06f;

    [Tooltip("拖尾时长的参考速度（m/s）；当前速度等于它时使用参考时长")]
    [Min(0.01f)] [SerializeField] float trailReferenceSpeed = 30f;

    [Tooltip("拖尾时长下限（s）")]
    [Min(0.01f)] [SerializeField] float trailMinSeconds = 0.025f;

    [Tooltip("拖尾时长上限（s）")]
    [Min(0.01f)] [SerializeField] float trailMaxSeconds = 0.16f;

    bool trailStarted;
    #endregion

    #region 调试开关
    [Header("调试")]
    [Tooltip("命中时打一条 Debug.Log：观察命中时开着，正式玩法 / 压测时关掉 —— 字符串插值每发都会分配，" +
             "而这个开关在预制体上，两个弹种可以各配各的")]
    [SerializeField] bool logHit = true;

    /// <summary>命中日志开关（Inspector，按预制体各自配置）：叶子在打日志前先看它。</summary>
    protected bool LogHit => logHit;
    #endregion

    #region 调度（Tick 分派 / Live / Work）
    /// <summary>进入 Live：清掉池复用时的旧轨迹；拖尾按配置延迟启动。</summary>
    protected override void EnterLive()
    {
        base.EnterLive();
        Vector3 forward = Velocity.sqrMagnitude > 1e-8f
            ? Velocity.normalized
            : CachedTransform.forward;
        RequestMuzzleEffect(Position, forward);
        trailStarted = false;
        ClearTrail();
        if (trailStartDelay <= 0f) BeginTrail();
    }

    /// <summary>进入 Work（已命中）：停止继续增长拖尾，已有轨迹自然淡出。</summary>
    protected override void EnterWork()
    {
        base.EnterWork();
        StopTrail();
    }

    /// <summary>进入 Death（超时 / 超射程等）：停止继续增长拖尾。</summary>
    protected override void EnterDeath()
    {
        base.EnterDeath();
        StopTrail();
    }

    /// <summary>
    /// 每帧入口（由 <see cref="BulletManager"/> 在每个非终态调用一次）：按相位分派到
    /// <see cref="TickLive"/> / <see cref="TickWork"/>。进入时只读一次相位、选定本帧分支 ——
    /// 迁移结果下一帧才被观察到，因此命中当帧不会再跑 `TickWork`（BulletDesign.md §5.1）。
    /// </summary>
    public override void Tick(float deltaTime)
    {
        switch (Phase)
        {
            case BulletPhase.Live: TickLive(deltaTime); break;
            case BulletPhase.Work: TickWork(deltaTime); break;
        }
    }

    /// <summary>
    /// `Live` 相位的每帧逻辑：推进本帧位移，再对这段位移做球扫掠。
    /// - 位移：先抄上一帧位置（基类不维护它，不抄就没有扫掠线段），再按重力位移；
    /// - 检测：扫掠起点 = 上一帧位置、方向 / 距离 = 本帧位移 —— 点查询在 800 m/s 下必然穿模，
    ///   必须按"上一帧 → 本帧"的线段扫掠（BulletDesign.md §6.3）；
    /// - 命中：记录结果 + 退回命中点 + <see cref="OnHit"/> + 转 `Work`，**当帧不再继续分派**；
    /// - 未命中：累计飞行距离，寿命 / 射程到点直接转终态（`Death` 不是唯一出口，无需经过 `Work`）。
    /// </summary>
    protected override void TickLive(float deltaTime)
    {
        if (Data == null)
        {
            MarkDeath();   // 没有数值资产就没法推进（装配校验在武器侧 Shoot，这里只保证不空引用）
            return;
        }

        AddAge(deltaTime);

        SetPreviousPosition(Position);          // 基类不维护上一帧位置：不抄就没有扫掠线段
        MoveByGravity(Data.gravity, deltaTime); // 枪弹 gravity = 0，等价沿当前速度位移

        float stepDistance = StepDistance();
        Vector3 stepDirection = StepDirection();
        if (TryResolveHit(stepDirection, stepDistance, out ProjectileHitCandidate selected))
        {
            ApplySelectedHit(selected, stepDirection);
            return;
        }

        if (Age >= trailStartDelay) BeginTrail();
        AddDistance(StepDistance());

        if (Age >= Data.bulletLifetime || TraveledDistance >= Data.maxRange)
            MarkDeath();   // 超时 / 超射程：直接终态，不必经过 Work
    }

    /// <summary>
    /// `Work` 相位的每帧逻辑：命中即停的弹种没有后续工作，直接判死、等管理器回收。
    /// （引信 / 停驻 / 范围结算等由将来重写本方法或 <see cref="BulletWork.EnterWork"/> 的子类实现。）
    /// </summary>
    protected override void TickWork(float deltaTime) => MarkDeath();
    #endregion

    #region 扩展缝与归还复位
    /// <summary>
    /// 环境物理扫掠与怪物解析查询都只产生候选；本方法只做比较并返回已选候选。
    /// 原物理路径保持不变：相同起点 / 方向 / 距离 / 半径 / 层掩码调用同一个 Sweep。
    /// </summary>
    protected virtual bool TryResolveHit(Vector3 stepDirection, float stepDistance,
                                         out ProjectileHitCandidate selected)
    {
        selected = default;

        bool hasEnvironmentHit = Sweep(
            PreviousPosition, stepDirection, stepDistance,
            Data.sweepRadius, Data.hitLayerMask.value, ExcludeLayers.value,
            out RaycastHit environmentHit);

        bool hasEnemyCandidates = QueryEnemyHits(
            PreviousPosition, Position, Data.sweepRadius);
        EnemyBoneHit enemyHit = default;
        bool hasEnemyHit = hasEnemyCandidates && TrySelectEnemyHit(out enemyHit);

        const float tieEpsilon = 1e-5f;
        if (hasEnemyHit &&
            (!hasEnvironmentHit || enemyHit.Distance < environmentHit.distance - tieEpsilon))
        {
            selected.Source = ProjectileHitSource.Enemy;
            selected.EnemyHit = enemyHit;
            return true;
        }

        if (hasEnvironmentHit)
        {
            selected.Source = ProjectileHitSource.Environment;
            selected.EnvironmentHit = environmentHit;
            return true;
        }

        return false;
    }

    /// <summary>把已选候选转换成子弹停位、受击施加与 Work 相位；不再做第二次查询。</summary>
    protected virtual void ApplySelectedHit(in ProjectileHitCandidate selected,
                                            Vector3 fallbackDirection)
    {
        Vector3 impactDirection = Velocity.sqrMagnitude > 1e-8f
            ? Velocity.normalized
            : fallbackDirection;

        if (selected.Source == ProjectileHitSource.Enemy)
        {
            EnemyBoneHit enemyHit = selected.EnemyHit;
            SetEnemyHit(enemyHit);
            SetPosition(enemyHit.Point);
            AddDistance(StepDistance());

            RequestHitEffect(enemyHit.Point, -impactDirection);
            ApplyEnemyHit(enemyHit, impactDirection, ImpactImpulseMagnitude, CurrentDamage);
            OnEnemyHit(enemyHit);
            MarkWork();
            return;
        }

        if (selected.Source != ProjectileHitSource.Environment) return;
        RaycastHit hit = selected.EnvironmentHit;
        SetHit(hit);
        SetPosition(hit.point);
        AddDistance(StepDistance());
        RequestHitEffect(hit.point, -impactDirection);
        NotifyBulletHitReceiver(in hit);
        OnHit(hit);
        MarkWork();
    }

    /// <summary>
    /// 命中处置（子类扩展缝，默认不做任何事）。调用时机 = 已 <see cref="BulletWork.SetHit"/> 记录、
    /// 已停位到命中点、尚未转 `Work`（此时 <see cref="BulletWork.HitInfo"/> 即本发命中结果）。
    /// 这里是各弹种后续分叉的地方（穿透 / 命中特效 / 伤害结算，BulletDesign.md §7）。
    /// 当前两个叶子只是在这里按 <see cref="LogHit"/> 打一条调试日志。
    /// **不要在这里做相位迁移**：本发的相位由 <see cref="TickLive"/> 统一推进。
    /// </summary>
    protected virtual void OnHit(in RaycastHit hit) { }

    /// <summary>解析怪物命中处置；停位与转 Work 已由 TickLive 完成。</summary>
    protected virtual void OnEnemyHit(in EnemyBoneHit hit) { }

    /// <summary>
    /// 怪物命中裁决策略：当前选择查询结果中的第一个单位 / 第一根骨。
    /// 后续穿透或多单位裁决只替换本方法，不改查询与施加受击两段。
    /// </summary>
    protected virtual bool TrySelectEnemyHit(out EnemyBoneHit selected)
    {
        return TryGetQueriedEnemyHit(0, out selected);
    }

    /// <summary>
    /// 归还前的复位（由 <see cref="BulletManager"/> 在归还池之前调用）：把基类本发状态
    /// （请求 / 弹药 / 位置 / 速度 / 计时 / 命中结果）整体清掉、相位回 `Idle`。
    /// 同时停止并清空子弹自身的拖尾，避免下一发从池位置连出一条旧轨迹。
    /// </summary>
    public override void ResetForPool()
    {
        trailStarted = false;
        ClearTrail();
        ClearShotState();
    }

    void BeginTrail()
    {
        if (trailStarted) return;

        trailStarted = true;
        StartTrail();
    }

    /// <summary>按本发半径 / 速度初始化拖尾，然后开始发射。</summary>
    void StartTrail()
    {
        if (trailRenderer == null || Data == null) return;

        float speed = Mathf.Max(0.01f, Velocity.magnitude);
        float speedScale = speed / Mathf.Max(0.01f, trailReferenceSpeed);
        trailRenderer.time = Mathf.Clamp(
            trailSecondsAtReferenceSpeed * speedScale,
            trailMinSeconds,
            Mathf.Max(trailMinSeconds, trailMaxSeconds));
        trailRenderer.widthMultiplier = Mathf.Max(
            0.001f, Data.sweepRadius * Mathf.Max(0f, trailWidthPerRadius));

        trailRenderer.Clear();
        trailRenderer.emitting = true;
        StartPrismTrail(speed, trailRenderer.time);
    }

    void StopTrail()
    {
        if (trailRenderer != null) trailRenderer.emitting = false;
        if (prismTrail != null) prismTrail.Stop(true, ParticleSystemStopBehavior.StopEmitting);
    }

    void ClearTrail()
    {
        if (trailRenderer != null)
        {
            trailRenderer.emitting = false;
            trailRenderer.Clear();
        }

        if (prismTrail != null)
        {
            prismTrail.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            prismTrail.Clear();
        }
    }

    /// <summary>配置并启动八面体粒子拖尾：世界空间留痕、长轴沿子弹朝向、寿命与中心拖尾一致。</summary>
    void StartPrismTrail(float speed, float lifetime)
    {
        if (prismTrail == null || Data == null) return;

        ParticleSystem.MainModule main = prismTrail.main;
        main.startLifetime = lifetime;
        main.startSize3D = true;
        main.startSizeX = Mathf.Max(
            0.001f, Data.sweepRadius * Mathf.Max(0f, prismTrailWidthPerRadius));
        main.startSizeY = main.startSizeX;
        main.startSizeZ = Mathf.Clamp(speed * 0.005f, 0.06f, 0.24f);
        main.maxParticles = Mathf.Max(
            16, Mathf.CeilToInt(prismTrailParticlesPerMeter * speed * lifetime) + 8);

        ParticleSystem.EmissionModule emission = prismTrail.emission;
        emission.rateOverTime = 0f;
        emission.rateOverDistance = Mathf.Max(0.01f, prismTrailParticlesPerMeter);

        prismTrail.Clear();
        prismTrail.Play();
    }
    #endregion
}
