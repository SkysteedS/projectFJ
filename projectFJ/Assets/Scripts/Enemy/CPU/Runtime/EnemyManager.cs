using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// 尸体交割包：单位死亡时**一次性交给尸体侧**的全部数据（见 [IEnemyCorpseSink]）。
/// A/B 共用 Anchor/Hips/Record 核心字段；A 额外带 99 骨矩阵，B 的矩阵载荷为空。
/// 不装代理/实体引用；尸体侧必须在 TakeCorpse 内同步拷走矩阵。
/// </summary>
public enum CorpsePoseSourceKind
{
    BoneMatrices,
    GpuTable,
}

public struct EnemyCorpseHandover
{
    /// <summary>原单位的稳定标识（追溯 / 调试）。活体格位会立刻复用，所以别拿它当引用。</summary>
    public int UnitId;

    /// <summary>体型下标（尺寸 / 将来的死亡姿态烘焙可能按体型分）。</summary>
    public int BodyType;

    /// <summary>交割瞬间的世界位置（米）。</summary>
    public Vector3 Position;

    /// <summary>交割瞬间的世界朝向：给**完整四元数**而不是偏航角 —— 尸体可能要翻滚。</summary>
    public Quaternion Rotation;

    /// <summary>交割瞬间的速度（米 / 秒）：翻滚 / 滑行的初速。</summary>
    public Vector3 Velocity;

    /// <summary>冻结的移动动画相位 [0,1)：将来档 C 的相位池可能用它挑姿态。</summary>
    public float FreezePhase;

    /// <summary>交割时刻（<c>Time.time</c>）：尸体侧算龄用。</summary>
    public float DeadTime;

    /// <summary>来源档位；仅用于诊断/选择起点语义，A/B 的核心字段集合相同。</summary>
    public EnemyTier SourceTier;

    /// <summary>A = 真实骨骼矩阵；B = GPU 表重算。</summary>
    public CorpsePoseSourceKind PoseSource;

    /// <summary>A/B 共用的状态记录。B 只用它；A 同时带骨骼矩阵。</summary>
    public EnemySubmitRecord Record;

    /// <summary>A 的骨骼数量；B 为 0。</summary>
    public int BoneCount;

    /// <summary>A 的 99 骨 Hips-local 矩阵；B 为 null。只在 TakeCorpse 调用期间有效。</summary>
    public Matrix4x4[] BoneMatrices;

    /// <summary>
    /// 模型根 Hips 的世界矩阵：A 直接取真实骨架；B 由移动表在 CPU 采一次。
    /// Dying 的 B 起点由 GPU PrepareStart 重算，Pool 根使用这里的采样值。
    /// </summary>
    public Matrix4x4 HipsWorld;

    /// <summary>死亡时若单位位于 EdgeIngress Source 格，记录该 Source 格 id；否则为 -1。</summary>
    public int SourceCellId;

    /// <summary>
    /// 死亡时若单位位于 EdgeIngress Source 格，记录其 EdgeBandId；否则为 null。
    /// 尸体坡道规划优先使用该身份，避免同格属于多条边缘带时猜错。
    /// </summary>
    public string SourceEdgeBandId;
}

/// <summary>
/// 尸体接收方（**预留接口，尸体侧自己实现**）：怪物侧在单位死亡时把尸体一次性交割出去。
/// - 尸体侧**独立管理**：本项目里尸体有独立的表现工作（翻滚、后续换动画 / 换布娃娃），
///   **不是可以 FIFO 淘汰的内容**，所以它自己变长管理、有自己的代理与回收时机，不能塞回活体池
/// - 怪物侧只负责"交割这一下"：下一帧统一交割后活体格位回收，尸体不再占活体容量、也不进 Indirect 提交
/// - 未接线时代理直接消失（只告警一次），其余功能照常
/// </summary>
public interface IEnemyCorpseSink
{
    /// <summary>接收一具尸体（交割发生在统一交接点；实现方必须当场拷走矩阵等临时数据）。</summary>
    /// <param name="handover">交割包（按值传，避免实现方留着引用）。</param>
    void TakeCorpse(in EnemyCorpseHandover handover);
}

/// <summary>
/// 单位死亡观察者：在尸体已准备好交接数据后收到一次通知。
/// 与 <see cref="IEnemyCorpseSink"/> 分离，掉落、统计等旁路系统不需要占用唯一的尸体接收槽。
/// 回调期间可安全读取 <see cref="EnemyCorpseHandover.HipsWorld"/>；A 档矩阵临时缓冲不可跨帧保存。
/// </summary>
public interface IEnemyDeathObserver
{
    void OnEnemyDeath(in EnemyCorpseHandover handover);
}

/// <summary>
/// 提交记录：GPU 状态数组的一条（每帧紧凑重写）。**字段顺序 = GPU 记录顺序**，
/// 真正的 16 字节对齐打包由 GPU 提交侧负责（见 [GPU 实现架构](../GPU/GPU绘制-实现架构.md) §4）。
/// </summary>
public struct EnemySubmitRecord
{
    /// <summary>世界位置（米）。</summary>
    public Vector3 Position;

    /// <summary>模型根世界旋转（只绕 Y 轴）。</summary>
    public Quaternion Rotation;

    /// <summary>速度值（米 / 秒）：GPU 用它自己映射到连续档位坐标。</summary>
    public float Velocity;

    /// <summary>移动动画归一化时间 [0,1)。</summary>
    public float Phase;

    /// <summary>受击骨（离散量，触发时锁定）。</summary>
    public int HitBone;

    /// <summary>受击方位角（模型本地系，度）：**仰角不传**，它已固化在表里。</summary>
    public float HitAzimuthDeg;

    /// <summary>触发瞬间锁定的归一化相位 [0,1)。</summary>
    public float HitPhase;

    /// <summary>窗口内时间（秒）。</summary>
    public float HitTau;

    /// <summary>窗口权重（CPU 计算并下发）。</summary>
    public float HitW;
}

/// <summary>怪物侧运行统计（只读值类型，零分配；调试与观测用）。</summary>
public readonly struct EnemyStats
{
    /// <summary>构造统计快照。</summary>
    /// <param name="activeCount">存活单位数。</param>
    /// <param name="tierACount">当前档 A（实体化）单位数。</param>
    /// <param name="submitCount">本帧提交记录条数（= 档 B 单位数）。</param>
    /// <param name="tierADeniedTotal">累计"想进档 A 但没拿到槽位"的次数。</param>
    /// <param name="tierSwitchTotal">累计换档次数。</param>
    /// <param name="hitWindowCount">本帧处于受击窗口内的单位数。</param>
    /// <param name="corpsesHandedOver">累计交割出去的尸体数（尸体归尸体侧，本层只记交割）。</param>
    /// <param name="capacity">单位本体容量。</param>
    public EnemyStats(int activeCount, int tierACount, int submitCount, int tierADeniedTotal,
                      int tierSwitchTotal, int hitWindowCount, int corpsesHandedOver, int capacity)
    {
        ActiveCount = activeCount;
        TierACount = tierACount;
        SubmitCount = submitCount;
        TierADeniedTotal = tierADeniedTotal;
        TierSwitchTotal = tierSwitchTotal;
        HitWindowCount = hitWindowCount;
        CorpsesHandedOver = corpsesHandedOver;
        Capacity = capacity;
    }

    /// <summary>存活单位数。</summary>
    public int ActiveCount { get; }

    /// <summary>当前档 A（实体化）单位数；数量由两条距离阈值卡住，池按水位线自我增长。</summary>
    public int TierACount { get; }

    /// <summary>本帧提交记录条数（= 档 B 单位数）。</summary>
    public int SubmitCount { get; }

    /// <summary>累计档 A 欠配次数：想进档 A 但这一帧没拿到槽位（池的 EDF 预算下属正常结果）。</summary>
    public int TierADeniedTotal { get; }

    /// <summary>累计换档次数（B→A 与 A→B 各计一次）。</summary>
    public int TierSwitchTotal { get; }

    /// <summary>本帧处于受击窗口内的单位数。</summary>
    public int HitWindowCount { get; }

    /// <summary>累计交割出去的尸体数（尸体的一切归尸体侧，见实现架构 §5.1）。</summary>
    public int CorpsesHandedOver { get; }

    /// <summary>单位本体容量（代理数组长度）。</summary>
    public int Capacity { get; }
}

/// <summary>
/// 按 UnitId 查询的单位测试快照（只用于测试 / 诊断，不参与运行逻辑）。
/// </summary>
public readonly struct EnemyUnitTestInfo
{
    public EnemyUnitTestInfo(EnemyProxy proxy)
    {
        UnitId = proxy.UnitId;
        SlotIndex = proxy.SlotIndex;
        Position = proxy.Position;
        Yaw = proxy.Yaw;
        TurnSpeedDegreesPerSecond = proxy.TurnSpeedDegreesPerSecond;
        BodyType = proxy.BodyType;
        BodyHeight = proxy.BodyHeight;
        BodyRadius = proxy.BodyRadius;
        Velocity = proxy.Velocity;
        Hp = proxy.Hp;
        MaxHp = proxy.MaxHp;
        Tier = proxy.Tier;
        State = proxy.State;
        MovementState = proxy.MovementState;
        Alive = proxy.Alive;
        KillPending = proxy.KillPending;
        NearestTierATargetDistance = proxy.NearestTierATargetDistance;
    }

    public int UnitId { get; }
    public int SlotIndex { get; }
    public Vector3 Position { get; }
    public float Yaw { get; }
    public float TurnSpeedDegreesPerSecond { get; }
    public int BodyType { get; }
    public float BodyHeight { get; }
    public float BodyRadius { get; }
    public Vector3 Velocity { get; }
    public float Hp { get; }
    public float MaxHp { get; }
    public EnemyTier Tier { get; }
    public EnemyState State { get; }
    public EnemyMovementState MovementState { get; }
    public bool Alive { get; }
    public bool KillPending { get; }
    public float NearestTierATargetDistance { get; }
}

/// <summary>怪物侧返回给子弹的一次单位命中。</summary>
public struct EnemyBoneHit
{
    public int UnitId;
    public int ProxySlotIndex;
    public HumanBodyBones Bone;
    public Vector3 Point;
    public Vector3 Normal;
    /// <summary>本次命中的骨骼形状半径（米）；用于瞄准辅助的骨缘余量。</summary>
    public float HitRadius;
    /// <summary>沿查询线段的参数 [0,1]；越小越靠近起点。</summary>
    public float T;
    /// <summary>命中点投影到该骨命中胶囊轴上的比例 [0,1]：0 = 起点，1 = 末端。</summary>
    public float AlongBone;
    public float Distance;
}

struct HitWorldShape
{
    public float3 A;
    public float3 B;
    public float Radius;
    public int Kind;       // 0 = Capsule, 1 = Sphere
    public int Bone;       // HumanBodyBones
}

struct HitCandidate
{
    public int UnitId;
    public int ProxySlotIndex;
    public int FirstShape;
    public int ShapeCount;
}

struct HitQueryResult
{
    public int UnitId;
    public int ProxySlotIndex;
    public int Bone;
    public float T;
    public float AlongBone;
    public float3 Point;
    public float3 Normal;
    public float HitRadius;
    public int Valid;
}

[BurstCompile]
struct EnemyHitQueryJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<HitCandidate> candidates;
    [ReadOnly] public NativeArray<HitWorldShape> shapes;
    public float3 Start;
    public float3 End;
    public float BulletRadius;
    public NativeArray<HitQueryResult> Results;

    public void Execute(int index)
    {
        HitCandidate candidate = candidates[index];
        HitQueryResult result = new HitQueryResult
        {
            UnitId = candidate.UnitId,
            ProxySlotIndex = candidate.ProxySlotIndex,
            T = float.MaxValue,
            Valid = 0,
        };

        int end = candidate.FirstShape + candidate.ShapeCount;
        for (int i = candidate.FirstShape; i < end; i++)
        {
            HitWorldShape shape = shapes[i];
            if (!TryHitShape(shape, Start, End, BulletRadius,
                             out float t, out float alongBone,
                             out float3 point, out float3 normal))
                continue;
            if (t > result.T || (math.abs(t - result.T) <= 1e-6f &&
                                 shape.Bone >= result.Bone)) continue;

            result.T = t;
            result.Bone = shape.Bone;
            result.AlongBone = alongBone;
            result.Point = point;
            result.Normal = normal;
            result.HitRadius = shape.Radius;
            result.Valid = 1;
        }

        Results[index] = result;
    }

    public static bool TryHitShape(HitWorldShape shape, float3 start, float3 end,
                                   float bulletRadius, out float t, out float alongBone,
                                   out float3 point, out float3 normal)
    {
        float3 bulletDir = end - start;
        float combinedRadius = bulletRadius + shape.Radius;
        alongBone = 1f;

        if (shape.Kind == 1)
            return TryIntersectSegmentSphere(start, end, shape.A, combinedRadius,
                                             out t, out point, out normal);

        float3 axisFull = shape.B - shape.A;
        float axisLenSq = math.lengthsq(axisFull);
        if (axisLenSq <= 1e-10f)
            return TryIntersectSegmentSphere(start, end, shape.A, combinedRadius,
                                             out t, out point, out normal);

        float invAxisLen = math.rsqrt(axisLenSq);
        float3 axis = axisFull * invAxisLen;
        float axisLen = axisLenSq * invAxisLen;
        float3 fromStart = start - shape.A;
        float startAlong = math.dot(fromStart, axis);
        float dirAlong = math.dot(bulletDir, axis);
        float3 startPerp = fromStart - axis * startAlong;
        float3 dirPerp = bulletDir - axis * dirAlong;

        bool found = false;
        t = float.MaxValue;
        point = default;
        normal = default;

        // 起点已在胶囊内：子弹从命中体积内部出发，首次接触就是 0。
        if (math.lengthsq(startPerp) <= combinedRadius * combinedRadius &&
            startAlong >= 0f && startAlong <= axisLen)
        {
            t = 0f;
            alongBone = math.saturate(startAlong / axisLen);
            point = start;
            normal = NormalAtCapsulePoint(point, shape.A, axis, axisLen, bulletDir);
            return true;
        }

        // 圆柱段：投影到垂直于骨轴的平面上求一元二次方程，再验证轴向落在骨段内。
        float qa = math.dot(dirPerp, dirPerp);
        float qb = 2f * math.dot(startPerp, dirPerp);
        float qc = math.dot(startPerp, startPerp) - combinedRadius * combinedRadius;
        if (TryFirstQuadraticRoot(qa, qb, qc, out float cylinderT))
        {
            float along = startAlong + dirAlong * cylinderT;
            if (along >= 0f && along <= axisLen)
            {
                t = cylinderT;
                alongBone = math.saturate(along / axisLen);
                point = start + bulletDir * t;
                normal = NormalAtCapsulePoint(point, shape.A, axis, axisLen, bulletDir);
                found = true;
            }
        }

        // 两端球帽；与圆柱段的相交接缝重复也没关系，取最早的 t。
        if (TryIntersectSegmentSphere(start, end, shape.A, combinedRadius,
                                      out float capT, out float3 capPoint, out float3 capNormal) &&
            (!found || capT < t))
        {
            t = capT;
            alongBone = 0f;
            point = capPoint;
            normal = capNormal;
            found = true;
        }
        if (TryIntersectSegmentSphere(start, end, shape.B, combinedRadius,
                                      out capT, out capPoint, out capNormal) &&
            (!found || capT < t))
        {
            t = capT;
            alongBone = 1f;
            point = capPoint;
            normal = capNormal;
            found = true;
        }

        return found;
    }

    static bool TryIntersectSegmentSphere(float3 start, float3 end, float3 center,
                                          float radius, out float t, out float3 point,
                                          out float3 normal)
    {
        float3 dir = end - start;
        float3 offset = start - center;
        float r2 = radius * radius;
        const float eps = 1e-10f;

        if (math.dot(offset, offset) <= r2)
        {
            t = 0f;
            point = start;
            normal = offset;
        }
        else
        {
            float a = math.dot(dir, dir);
            if (a <= eps)
            {
                t = 0f;
                point = default;
                normal = default;
                return false;
            }

            float b = 2f * math.dot(offset, dir);
            float c = math.dot(offset, offset) - r2;
            if (!TryFirstQuadraticRoot(a, b, c, out t))
            {
                point = default;
                normal = default;
                return false;
            }

            point = start + dir * t;
            normal = point - center;
        }

        float lenSq = math.lengthsq(normal);
        normal = lenSq > 1e-10f ? normal * math.rsqrt(lenSq) : SafeFallbackNormal(-dir);
        return true;
    }

    static bool TryFirstQuadraticRoot(float a, float b, float c, out float t)
    {
        const float eps = 1e-10f;
        if (a <= eps)
        {
            t = 0f;
            return false;
        }

        float discriminant = b * b - 4f * a * c;
        if (discriminant < 0f)
        {
            t = 0f;
            return false;
        }

        float root = math.sqrt(math.max(0f, discriminant));
        float invDenom = 0.5f / a;
        float t0 = (-b - root) * invDenom;
        float t1 = (-b + root) * invDenom;
        t = t0 >= 0f ? t0 : t1;
        return t >= 0f && t <= 1f;
    }

    static float3 NormalAtCapsulePoint(float3 point, float3 a, float3 axis,
                                       float axisLen, float3 bulletDir)
    {
        float along = math.clamp(math.dot(point - a, axis), 0f, axisLen);
        float3 onAxis = a + axis * along;
        float3 radial = point - onAxis;
        float lenSq = math.lengthsq(radial);
        if (lenSq <= 1e-10f)
            return SafeFallbackNormal(-bulletDir);

        return radial * math.rsqrt(lenSq);
    }

    static float3 SafeFallbackNormal(float3 direction)
    {
        float lenSq = math.lengthsq(direction);
        return lenSq > 1e-10f ? direction * math.rsqrt(lenSq) : math.up();
    }
}

[BurstCompile]
struct EnemyExplosionHitQueryJob : IJobParallelFor
{
    [ReadOnly] public NativeArray<HitCandidate> candidates;
    [ReadOnly] public NativeArray<HitWorldShape> shapes;
    public float3 Center;
    public float Range;
    public float ShrapnelRadius;
    public NativeArray<HitQueryResult> Results;

    public void Execute(int index)
    {
        HitCandidate candidate = candidates[index];
        HitQueryResult result = new HitQueryResult
        {
            UnitId = candidate.UnitId,
            ProxySlotIndex = candidate.ProxySlotIndex,
            T = float.MaxValue,
            Valid = 0,
        };

        float bestDistance = float.MaxValue;
        int bestBone = int.MaxValue;
        int end = candidate.FirstShape + candidate.ShapeCount;

        for (int i = candidate.FirstShape; i < end; i++)
        {
            HitWorldShape shape = shapes[i];
            if (!TryHitShapeWithSphere(shape, Center, Range, ShrapnelRadius,
                                       out float distance, out float alongBone,
                                       out float3 point, out float3 normal))
                continue;

            bool closer = distance < bestDistance - 1e-5f;
            bool tie = math.abs(distance - bestDistance) <= 1e-5f;
            if (!closer && !(tie && shape.Bone < bestBone)) continue;

            bestDistance = distance;
            bestBone = shape.Bone;
            result.T = Range > 1e-5f ? math.saturate(distance / Range) : 0f;
            result.Bone = shape.Bone;
            result.AlongBone = alongBone;
            result.Point = point;
            result.Normal = normal;
            result.HitRadius = shape.Radius;
            result.Valid = 1;
        }

        Results[index] = result;
    }

    static bool TryHitShapeWithSphere(HitWorldShape shape, float3 center, float range,
                                      float extraRadius, out float distance,
                                      out float alongBone, out float3 point, out float3 normal)
    {
        float3 closest;
        float3 axisFull = shape.B - shape.A;
        float axisLenSq = math.lengthsq(axisFull);
        if (shape.Kind == 1 || axisLenSq <= 1e-10f)
        {
            closest = shape.A;
            alongBone = 1f;
        }
        else
        {
            float along = math.saturate(math.dot(center - shape.A, axisFull) / axisLenSq);
            closest = shape.A + axisFull * along;
            alongBone = along;
        }

        float3 fromCenter = closest - center;
        float centerDistance = math.length(fromCenter);
        float allowedSurfaceDistance = range + math.max(0f, extraRadius);
        float surfaceDistance = math.max(0f, centerDistance - shape.Radius);
        if (surfaceDistance > allowedSurfaceDistance)
        {
            distance = 0f;
            point = default;
            normal = default;
            return false;
        }

        if (centerDistance > 1e-6f)
        {
            float3 radial = fromCenter / centerDistance;
            point = closest - radial * shape.Radius;
            normal = -radial;
        }
        else
        {
            point = closest + math.up() * shape.Radius;
            normal = math.up();
        }

        distance = surfaceDistance;
        return true;
    }
}

/// <summary>
/// 怪物管理器（场景级服务）：怪物层 CPU 侧的**唯一每帧驱动者**，与 InteractableManager / BulletManager
/// 同构——管理器只调度与仲裁，单位自己按状态干活。
///
/// 帧时序分两段（见 [CPU侧-实现架构.md](CPU侧-实现架构.md) §4.2）：
/// - **Update 段**（本类 order 靠后）：拉寻路输入 → **一次直线扫描**（状态机 / 计时 / 相位 / τ 与 w /
///   档位资格 / 写提交记录）→ 档位切换与交接。必须早于本帧动画求值，否则档 A 实体会按旧相位落骨。
/// - **LateUpdate 段**（排在相机之后）：从 Animator 抄回档 A 的相位与窗口（CPU 侧 API、零回读），
///   然后提交给 GPU。剔除在 GPU 侧做，所以这一段与单位数无关。
///
/// 与池的关系是**两级**：单位本体（无 GameObject）用本类的数组槽位；档 A 实体化槽位走 [EnemyPool]
/// （登记进 PoolManager，享受预热 / EDF 预算 / 水位线）。**池引用只在本类手里**，代理只申报意图。
///
/// 不做：高层 AI / 避让 / 空间哈希（由 AI 与场景查询侧处理，本层只提供代理视图和终端状态）、
/// 布娃娃力学、剔除与绘制、
/// 尸体表现（**档 C，口径见实现架构 §5.1，当前留白**）。
/// 常规单位推进保持单线程一次直线扫描；**骨骼命中几何测试**使用 Burst Job 对候选单位并行执行。
/// </summary>
[DefaultExecutionOrder(1000)]
public class EnemyManager : MonoBehaviour
{
    static readonly ProfilerMarker PendingKillsMarker =
        new ProfilerMarker("EnemyManager.ProcessPendingKills");
    static readonly ProfilerMarker AIMarker =
        new ProfilerMarker("EnemyManager.TickAI");
    static readonly ProfilerMarker NavigationMarker =
        new ProfilerMarker("EnemyManager.TickNavigation");
    static readonly ProfilerMarker ScanAndDecideMarker =
        new ProfilerMarker("EnemyManager.ScanAndDecide");
    static readonly ProfilerMarker TierTransitionsMarker =
        new ProfilerMarker("EnemyManager.ApplyTierTransitions");
    static readonly ProfilerMarker AttackDecisionsMarker =
        new ProfilerMarker("EnemyManager.TickAttackDecisions");
    static readonly ProfilerMarker DriveTierAMarker =
        new ProfilerMarker("EnemyManager.DriveTierAEntities");
    static readonly ProfilerMarker TierAWindowMarker =
        new ProfilerMarker("EnemyManager.LateUpdate.TierAWindow");
    static readonly ProfilerMarker SubmitToGpuMarker =
        new ProfilerMarker("EnemyManager.LateUpdate.SubmitToGpu");
    static readonly ProfilerMarker SpawnMarker =
        new ProfilerMarker("EnemyManager.Spawn");

    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Tooltip("档位阈值 / 容量参数：Play Mode 改完立即生效；capacity 例外（决定数组长度，需重建）")]
    [SerializeField] private EnemySettings settings;

    [Tooltip("档 A 实体化槽位池（登记进 PoolManager）：本类只持池引用，不持预制体")]
    [SerializeField] private EnemyPool pool;

    [Tooltip("移动动画烘焙资产：提供状态名（用于摆相位）与各档周期帧数（用于推进相位）")]
    [SerializeField] private LocomotionBakeAsset locomotion;

    [Tooltip("受击姿态表：提供窗口参数（时长 / 上升占比 / 峰值）与单档冲量、施力点口径")]
    [SerializeField] private HitBakeAsset hitAsset;

    [Tooltip("完整 Avatar 骨骼命中体积 Profile（BoneHitProfileAsset）：子弹命中查询使用")]
    [SerializeField] private BoneHitProfileAsset hitProfile;

    [Tooltip("受击骨映射表（命中骨 → 两档各自实际使用的骨）：留空则用内置默认规则" +
             "（档 A 归最近的布娃娃骨 / 档 B 归受击表那 4 根）。见 EnemyHitBoneMap")]
    [SerializeField] private EnemyHitBoneMap hitBoneMap;

    [Tooltip("B 档（GPU 池）的每帧提交器（可留空 = 本帧不提交、只跑 CPU 侧逻辑）")]
    [SerializeField] private MonsterGpuRenderer gpuRenderer;

    [Tooltip("档 A 距离判定的关注目标列表：玩家、已放置防御设施等。每帧读取实时 Transform 位置，" +
             "不使用流场目标提交锚点；与其中任意一个足够近都会进入档 A")]
    [SerializeField] private Transform[] tierAProximityTargets;

    // 旧版本的单玩家字段只做序列化迁移：已有场景仍会把玩家算作一个关注目标。
    // 新配置统一使用 tierAProximityTargets；玩家同时出现在两处时会自动去重。
    [FormerlySerializedAs("player")]
    [SerializeField, HideInInspector] private Transform legacyPlayerTarget;

    [FormerlySerializedAs("navSource")]
    [Tooltip("怪物 AI 组件（实现 IEnemyAIController；可留空，留空时期望速度恒为零）")]
    [SerializeField] private MonoBehaviour aiSource;

    [Tooltip("导航后处理组件（实现 IEnemyNavigationController；可留空）。" +
             "它在 AI 之后、代理积分之前消费 CurrentPath。")]
    [SerializeField] private MonoBehaviour navigationSource;

    [Tooltip("导航接线总开关。关闭时清空导航缓存并把本帧期望速度归零，单位保持原地等待导航重新开启。")]
    [SerializeField] private bool navigationPipelineEnabled = true;

    [Tooltip("尸体接收方（实现 IEnemyCorpseSink 的组件，可留空）：单位死亡时先打标记，下一帧统一交割；" +
             "交割后活体格位回收。留空时尸体直接消失（告警一次）。尸体的数据与管理归尸体侧，本层不管")]
    [SerializeField] private MonoBehaviour corpseSinkSource;

    /// <summary>
    /// 未携带查询结果时的 A 档默认施力位置（1 = 骨段末端）。
    /// 正常命中链路会传入 <see cref="EnemyBoneHit.AlongBone"/>；B 档不使用运行时沿骨值，
    /// 受击表本身固定按末端施力烘焙。
    /// </summary>
    private const float DefaultAlongBone = 1f;

    #endregion

    #region 运行时状态

    // 四个平行数组**启动期定长**（长度 = EnemySettings.capacity）：整块交给 GPU，运行期不增长
    private EnemyProxy[] proxies;              // [0, activeCount) = 存活区；之后 = 空闲区
    private EnemySubmitRecord[] records;       // 提交缓冲：每帧紧凑重写前 recordCount 条
    private EnemyProxy[] recordOwners;         // 与 records 同下标：这条记录属于谁（swap-remove 时修 RecordIndex）
    private Matrix4x4[] tierABoneScratch;      // A 档交割时复用的 99 骨矩阵 staging
    private Vector3[] tierATargetPositions = Array.Empty<Vector3>();
    private int tierATargetCount;
    private NativeList<HitWorldShape> hitWorldShapes;
    private NativeList<HitCandidate> hitCandidates;
    private NativeArray<HitQueryResult> hitQueryResults;
    private readonly List<EnemyBoneHit> hitResultScratch = new List<EnemyBoneHit>();
    static readonly Comparison<EnemyBoneHit> HitOrder =
        (a, b) =>
        {
            int order = a.T.CompareTo(b.T);
            if (order != 0) return order;
            order = a.UnitId.CompareTo(b.UnitId);
            return order != 0 ? order : a.Bone.CompareTo(b.Bone);
        };
    private int activeCount;
    private int recordCount;
    private int nextUnitId;

    private readonly List<EnemyProxy> tierAMembers = new List<EnemyProxy>();   // 当前档 A 成员（LateUpdate 抄回用）

    private IEnemyAIController ai;
    private IEnemyNavigationController navigation;
    private bool navigationPipelineWasActive;
    private IEnemyCorpseSink corpseSink;
    private readonly List<IEnemyDeathObserver> deathObservers = new List<IEnemyDeathObserver>();
    private int locomotionStateHash;
    private int locomotionBlendHash;
    private bool hasLocomotion;
    private EnemyFrame frame;      // 每帧组装一次；Update 段与 LateUpdate 段共用（同帧 Time.deltaTime 相同）
    private bool ready;

    private int tierADeniedTotal;
    private int tierSwitchTotal;
    private int hitWindowCount;
    private int corpsesHandedOver;

    private bool warnedMissingSettings;
    private bool warnedMissingPool;
    private bool warnedMissingTierATargets;
    private bool warnedMissingLocomotion;
    private bool warnedAISourceType;
    private bool warnedNavigationSourceType;
    private bool warnedAttackRange;
    private bool warnedMissingBodyTypes;
    private bool warnedBodyType;
    private bool warnedCapacity;
    private bool warnedMissingCorpseSink;
    private bool warnedTierABoneCapture;
    private bool warnedBadThresholds;
    private bool warnedMissingHitAsset;
    private bool warnedMissingHitBoneMap;
    private bool warnedBadHitBoneMap;
    private bool warnedNoTierBCell;
    private bool warnedMissingHitProfile;
    private bool warnedHitQueryCapacity;
    private bool warnedCrossBranchHitMap;

    #endregion

    #region 代理视图与调试

    /// <summary>
    /// 存活代理的当前视图（活跃区切片）。**用结构体返回，避免装箱**；元素本身可写，内容每帧重排。
    /// AI 只能在本帧 Tick 内使用，不得保存下标或切片。
    /// 管理器未就绪（没配 settings）时返回空段而不是抛异常。
    /// </summary>
    public ArraySegment<EnemyProxy> ActiveAgents => proxies != null
        ? new ArraySegment<EnemyProxy>(proxies, 0, activeCount)
        : default;

    /// <summary>存活单位数。</summary>
    public int ActiveCount => activeCount;

    /// <summary>活体代理容量（启动期定长）。空间哈希按它预分配复用数组。</summary>
    public int Capacity => proxies != null ? proxies.Length : 0;

    /// <summary>启动期容器与必选数据是否已经完成分配。</summary>
    public bool IsReady =>
        settings != null &&
        proxies != null &&
        proxies.Length > 0 &&
        records != null &&
        recordOwners != null;

    /// <summary>注册死亡观察者；重复注册直接忽略。</summary>
    public void RegisterDeathObserver(IEnemyDeathObserver observer)
    {
        if (observer == null || deathObservers.Contains(observer)) return;
        deathObservers.Add(observer);
    }

    /// <summary>注销死亡观察者；重复注销无副作用。</summary>
    public void UnregisterDeathObserver(IEnemyDeathObserver observer)
    {
        if (observer == null) return;
        deathObservers.Remove(observer);
    }

    /// <summary>本帧提交记录的条数（= 档 B 单位数）；GPU 提交侧只读 `records[0..SubmitCount)`。</summary>
    public int SubmitCount => recordCount;

    /// <summary>
    /// **开发期开关**：临时忽略 AI 输入（每帧不再调用 AI 覆写期望速度）。
    /// 给基准 / 调试用 —— 否则 AI 路径刷新与后续导航消费链会持续改写代理状态。
    /// 运行期一直是 false，不是玩法路径上的东西。
    /// </summary>
    public bool IgnoreAIInputs { get; set; }

    /// <summary>
    /// **开发期开关**：临时跳过导航后处理，供基准或调试直接写 DesiredVelocity。
    /// `IgnoreAIInputs=true` 时整条 AI→导航链都跳过，避免消费停滞的旧 Path。
    /// </summary>
    public bool IgnoreNavigationInputs { get; set; }

    /// <summary>导航接线总开关；与基准用的 Ignore 开关分开。</summary>
    public bool NavigationPipelineEnabled
    {
        get => navigationPipelineEnabled;
        set => navigationPipelineEnabled = value;
    }

    /// <summary>
    /// **开发期开关**：临时停掉本管理器的 GPU 提交（只跑 CPU 侧逻辑，一处都不画）。
    /// 原用途是给基准里"自己提交绘制"的对照档让路 —— **那个档与基准侧那套提交代码已经删除**
    /// （2026-10-14 的重做：绘制的口径只能有一条，只能是管理器）。接口**保留**给开发期诊断，
    /// 例如要让别的提交者独占同一个 <see cref="MonsterGpuRenderer"/>（两边同时提交会互相覆盖
    /// 状态数组与绘制参数）。运行期一直是 false。
    /// </summary>
    public bool SuspendGpuSubmit { get; set; }

    /// <summary>
    /// 体型表（场景导航侧同一份资产）：寻路用 BodyType 查它；代理生成时也会把身高 / 半径快照到
    /// <see cref="EnemyProxy.BodyHeight"/> / <see cref="EnemyProxy.BodyRadius"/>，供空间哈希复用。
    /// </summary>
    public HeightfieldBodyTypesSO BodyTypes => settings != null ? settings.bodyTypes : null;

    /// <summary>生产生成使用的默认最大生命值（来自 EnemySettings）。</summary>
    public float MaxHealth => settings != null ? settings.maxHealth : 100f;

    /// <summary>骨骼命中体积 Profile（测试 / 诊断用只读入口）。</summary>
    public BoneHitProfileAsset HitProfile => hitProfile;

    /// <summary>档 A 的进入半径（米）：**诊断用**（读的是 settings）。</summary>
    public float TierAEnterDistance => settings != null ? settings.tierAEnterDistance : 0f;

    /// <summary>档 A 的退出半径（米）：诊断用。</summary>
    public float TierAExitDistance => settings != null ? settings.tierAExitDistance : 0f;

    /// <summary>连续受击的保持时长（秒）：诊断用（读的是 settings）。</summary>
    public float HitHoldSeconds => settings != null ? settings.hitHoldSeconds : 0f;

    /// <summary>连续受击的回正时长（秒）：诊断用（读的是 settings）。</summary>
    public float HitReleaseSeconds => settings != null ? settings.hitReleaseSeconds : 0f;

    /// <summary>本帧是否有有效的档 A 关注目标：没有时所有单位会留在档 B。</summary>
    public bool HasTierATargets => tierATargetCount > 0;

    /// <summary>
    /// 提交缓冲本体（**GPU 提交侧的接口缝**）：只读前 <see cref="SubmitCount"/> 条，不要改内容、
    /// 不要保存引用（下标每帧重排，见实现架构 §7）。提交器（<see cref="MonsterGpuRenderer"/>）
    /// 每帧把它拷进 GraphicsBuffer。
    /// </summary>
    public EnemySubmitRecord[] SubmitRecords => records;

    /// <summary>
    /// 测试 / 诊断：按稳定 UnitId 查找活体代理。
    /// 返回的引用只在本帧有效，不要跨回收保存。
    /// </summary>
    public bool TryGetUnitById(int unitId, out EnemyProxy proxy)
    {
        if (proxies != null)
        {
            for (int i = 0; i < activeCount; i++)
            {
                EnemyProxy p = proxies[i];
                if (p != null && p.UnitId == unitId)
                {
                    proxy = p;
                    return true;
                }
            }
        }

        proxy = null;
        return false;
    }

    /// <summary>
    /// O(1) 数组反查：按当前活跃槽位取代理，并校验 UnitId，防止槽位复用误命中。
    /// 只在空间哈希快照同一帧内使用。
    /// </summary>
    public bool TryGetUnitBySlot(int slotIndex, int expectedUnitId, out EnemyProxy proxy)
    {
        if (proxies != null && (uint)slotIndex < (uint)activeCount)
        {
            EnemyProxy p = proxies[slotIndex];
            if (p != null && p.UnitId == expectedUnitId)
            {
                proxy = p;
                return true;
            }
        }

        proxy = null;
        return false;
    }

    /// <summary>
    /// 怪物侧并行命中查询。
    /// <para><paramref name="unitIds"/> 使用空间哈希候选单位转换出的稳定 UnitId；</para>
    /// <para><paramref name="start"/> / <paramref name="end"/> 是本帧子弹线段；</para>
    /// <para>每个单位只返回最早命中的一根骨，结果按沿线段 T 升序排列，交给子弹裁决。</para>
    /// </summary>
    public void QueryHits(int[] unitIds, int count,
                          Vector3 start, Vector3 end, float bulletRadius,
                          NativeList<EnemyBoneHit> results)
    {
        results.Clear();
        if (!ready || hitProfile == null || hitProfile.bones == null ||
            unitIds == null || count <= 0)
            return;
        if (!IsFinite(start) || !IsFinite(end) ||
            float.IsNaN(bulletRadius) || float.IsInfinity(bulletRadius))
            return;

        int candidateCount = BuildHitCandidates(unitIds, count);
        if (candidateCount == 0) return;

        var queryJob = new EnemyHitQueryJob
        {
            candidates = hitCandidates.AsArray(),
            shapes = hitWorldShapes.AsArray(),
            Start = new float3(start.x, start.y, start.z),
            End = new float3(end.x, end.y, end.z),
            BulletRadius = Mathf.Max(0f, bulletRadius),
            Results = hitQueryResults,
        };
        queryJob.Schedule(candidateCount, 16).Complete();

        PublishHitResults(candidateCount, Vector3.Distance(start, end), results);
    }

    /// <summary>
    /// 手雷爆炸的批量解析命中：调用方先用空间哈希做一次范围粗筛，再把候选 <paramref name="unitIds"/>
    /// 传进来。这里每个候选单位只解析一次骨骼姿态，并做一次爆炸球 ↔ 骨骼形状范围求交；
    /// 每个单位只产出距离爆炸中心最近的一条命中。
    /// </summary>
    /// <param name="unitIds">空间哈希范围查询得到的稳定 UnitId 候选。</param>
    /// <param name="count">候选数。</param>
    /// <param name="center">爆炸中心（世界系）。</param>
    /// <param name="range">爆炸球最大距离。</param>
    /// <param name="shrapnelRadius">爆炸球对骨骼形状的额外膨胀半径。</param>
    /// <param name="results">每个命中单位最多一条结果，按距离 / UnitId / 骨稳定排序。</param>
    public void QueryExplosionHits(int[] unitIds, int count, Vector3 center,
                                   float range, float shrapnelRadius,
                                   NativeList<EnemyBoneHit> results)
    {
        results.Clear();
        if (!ready || hitProfile == null || hitProfile.bones == null ||
            unitIds == null || count <= 0 || !IsFinite(center) ||
            float.IsNaN(range) || float.IsInfinity(range) || range <= 0f ||
            float.IsNaN(shrapnelRadius) || float.IsInfinity(shrapnelRadius))
            return;

        int candidateCount = BuildHitCandidates(unitIds, count);
        if (candidateCount == 0) return;

        float safeRange = Mathf.Max(1e-4f, range);
        var queryJob = new EnemyExplosionHitQueryJob
        {
            candidates = hitCandidates.AsArray(),
            shapes = hitWorldShapes.AsArray(),
            Center = new float3(center.x, center.y, center.z),
            Range = safeRange,
            ShrapnelRadius = Mathf.Max(0f, shrapnelRadius),
            Results = hitQueryResults,
        };
        queryJob.Schedule(candidateCount, 16).Complete();

        PublishHitResults(candidateCount, safeRange, results);
    }

    private int BuildHitCandidates(int[] unitIds, int count)
    {
        count = Mathf.Min(count, unitIds.Length);
        hitWorldShapes.Clear();
        hitCandidates.Clear();

        for (int i = 0; i < count; i++)
        {
            if (!TryGetUnitById(unitIds[i], out EnemyProxy proxy) ||
                proxy == null || !proxy.Alive || proxy.KillPending)
                continue;

            int firstShape = hitWorldShapes.Length;
            for (int boneIndex = 0; boneIndex < hitProfile.bones.Count; boneIndex++)
            {
                BoneHitEntry entry = hitProfile.bones[boneIndex];
                if (entry == null || entry.shapes == null || entry.shapes.Count == 0)
                    continue;
                if (!TryGetBoneWorldPose(proxy, entry.bone, out Vector3 bonePos,
                                         out Quaternion boneRot, out float boneScale))
                    continue;

                for (int s = 0; s < entry.shapes.Count; s++)
                {
                    BoneHitShape shape = entry.shapes[s];
                    if (!shape.IsValid) continue;

                    Vector3 startPoint = bonePos + boneRot * (shape.localStart * boneScale);
                    Vector3 endPoint = shape.kind == BoneHitShapeKind.Sphere
                        ? startPoint
                        : bonePos + boneRot * (shape.localEnd * boneScale);
                    hitWorldShapes.Add(new HitWorldShape
                    {
                        A = new float3(startPoint.x, startPoint.y, startPoint.z),
                        B = new float3(endPoint.x, endPoint.y, endPoint.z),
                        Radius = shape.radius * boneScale,
                        Kind = shape.kind == BoneHitShapeKind.Sphere ? 1 : 0,
                        Bone = (int)entry.bone,
                    });
                }
            }

            int shapeCount = hitWorldShapes.Length - firstShape;
            if (shapeCount <= 0) continue;
            hitCandidates.Add(new HitCandidate
            {
                UnitId = proxy.UnitId,
                ProxySlotIndex = proxy.SlotIndex,
                FirstShape = firstShape,
                ShapeCount = shapeCount,
            });
        }

        int candidateCount = hitCandidates.Length;
        if (candidateCount > hitQueryResults.Length)
        {
            WarnOnce(ref warnedHitQueryCapacity,
                "命中查询候选数超过结果缓冲容量：本次只查询前 " + hitQueryResults.Length + " 个。");
            candidateCount = hitQueryResults.Length;
        }
        return candidateCount;
    }

    private void PublishHitResults(int candidateCount, float distanceScale,
                                   NativeList<EnemyBoneHit> results)
    {
        hitResultScratch.Clear();
        for (int i = 0; i < candidateCount; i++)
        {
            HitQueryResult hit = hitQueryResults[i];
            if (hit.Valid == 0) continue;
            hitResultScratch.Add(new EnemyBoneHit
            {
                UnitId = hit.UnitId,
                ProxySlotIndex = hit.ProxySlotIndex,
                Bone = (HumanBodyBones)hit.Bone,
                Point = new Vector3(hit.Point.x, hit.Point.y, hit.Point.z),
                Normal = new Vector3(hit.Normal.x, hit.Normal.y, hit.Normal.z),
                HitRadius = hit.HitRadius,
                T = hit.T,
                AlongBone = hit.AlongBone,
                Distance = hit.T * distanceScale,
            });
        }

        hitResultScratch.Sort(HitOrder);
        for (int i = 0; i < hitResultScratch.Count; i++)
            results.Add(hitResultScratch[i]);
    }

    static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
               !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
               !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }

    /// <summary>测试 / 诊断：按 UnitId 取得只读字段快照。</summary>
    public bool TryGetUnitTestInfo(int unitId, out EnemyUnitTestInfo info)
    {
        if (TryGetUnitById(unitId, out EnemyProxy proxy))
        {
            info = new EnemyUnitTestInfo(proxy);
            return true;
        }

        info = default;
        return false;
    }

    /// <summary>测试 / 诊断：按 UnitId 格式化输出单位信息；找不到时返回 null。</summary>
    public string GetUnitTestInfoString(int unitId)
    {
        if (!TryGetUnitTestInfo(unitId, out EnemyUnitTestInfo info))
            return null;

        return $"UnitId={info.UnitId} · Slot={info.SlotIndex} · Pos={info.Position} · " +
               $"Vel={info.Velocity} · Yaw={info.Yaw:F1} · TurnSpeed={info.TurnSpeedDegreesPerSecond:F1} · " +
               $"BodyType={info.BodyType} · Height={info.BodyHeight:F3} · " +
               $"Radius={info.BodyRadius:F3} · Hp={info.Hp:F1}/{info.MaxHp:F1} · Tier={info.Tier} · " +
               $"NearestTierATarget={info.NearestTierATargetDistance:F2} · " +
               $"State={info.State} · Alive={info.Alive} · KillPending={info.KillPending}";
    }

    /// <summary>测试 / 诊断：按 UnitId 输出单位信息到 Console。</summary>
    public bool LogUnitTestInfo(int unitId)
    {
        string text = GetUnitTestInfoString(unitId);
        if (text == null)
        {
            if (enableLogs) Debug.LogWarning($"[{nameof(EnemyManager)}] 找不到 UnitId={unitId}", this);
            return false;
        }

        if (enableLogs) Debug.Log($"[{nameof(EnemyManager)}] {text}", this);
        return true;
    }

    /// <summary>
    /// 测试 / 诊断：复制当前活体的 UnitId。返回写入数量；buffer 太小时按容量截断。
    /// </summary>
    public int CopyActiveUnitIds(int[] buffer)
    {
        if (buffer == null || proxies == null) return 0;

        int count = Mathf.Min(activeCount, buffer.Length);
        for (int i = 0; i < count; i++)
            buffer[i] = proxies[i].UnitId;
        return count;
    }

    #endregion

    #region 生命周期

    /// <summary>装配与预分配：容量一次性分配（生成 / 销毁永不分配托管内存）。</summary>
    private void Awake()
    {
        ai = aiSource as IEnemyAIController;
        if (aiSource != null && ai == null)
        {
            WarnOnce(ref warnedAISourceType,
                "aiSource 没有实现 IEnemyAIController：AI 输入整体跳过（期望速度恒为零）。");
        }

        navigation = navigationSource as IEnemyNavigationController;
        navigationPipelineWasActive =
            navigation != null && navigationPipelineEnabled;
        if (navigationSource != null && navigation == null)
        {
            WarnOnce(ref warnedNavigationSourceType,
                "navigationSource 没有实现 IEnemyNavigationController：" +
                "AI 路径不会转换为 DesiredVelocity。");
        }

        if (settings == null)
        {
            WarnOnce(ref warnedMissingSettings, "未指派 EnemySettings：管理器不工作。");
            return;
        }

        int capacity = Mathf.Max(1, settings.capacity);
        proxies = new EnemyProxy[capacity];
        for (int i = 0; i < capacity; i++)
        {
            proxies[i] = new EnemyProxy { SlotIndex = i };   // 预建全部代理：生成只复用，热路径零分配
        }
        records = new EnemySubmitRecord[capacity];
        recordOwners = new EnemyProxy[capacity];
        tierABoneScratch = new Matrix4x4[256];  // 当前 rig 99 骨；留余量但启动期一次分配
        hitWorldShapes = new NativeList<HitWorldShape>(4096, Allocator.Persistent);
        hitCandidates = new NativeList<HitCandidate>(capacity, Allocator.Persistent);
        hitQueryResults = new NativeArray<HitQueryResult>(capacity, Allocator.Persistent);
        RefreshTierATargetPositions();

        corpseSink = corpseSinkSource as IEnemyCorpseSink;
        if (corpseSinkSource != null && corpseSink == null)
        {
            WarnOnce(ref warnedMissingCorpseSink, "corpseSinkSource 没有实现 IEnemyCorpseSink：死亡单位的尸体会被直接丢弃。");
        }

        if (pool == null) WarnOnce(ref warnedMissingPool, "未指派 EnemyPool：档 A 实体化整体不可用（所有单位留在档 B）。");
        if (settings.bodyTypes == null)
            WarnOnce(ref warnedMissingBodyTypes,
                "未指派体型表：代理的身高 / 半径快照为 0，空间哈希只能使用最小覆盖半径兜底。");
        if (hitProfile == null)
            WarnOnce(ref warnedMissingHitProfile,
                "未指派骨骼命中体积 Profile：子弹命中查询会返回空结果。");

        // 两条距离的具体值随观感 / 攻击 AI 需求标定。约束是**退出 ≥ 进入**（OnValidate 用 Max 夹取）；
        // 相等 = 没有迟滞带（合法但不推荐）⇒ 这里连这一并提醒
        if (settings.tierAExitDistance <= settings.tierAEnterDistance)
        {
            WarnOnce(ref warnedBadThresholds,
                $"档 A 的退出半径（{settings.tierAExitDistance:F1} m）不大于进入半径（{settings.tierAEnterDistance:F1} m）：" +
                "**没有迟滞带**，贴着阈值的单位会来回换档。最小合法值就是「退出 = 进入」；建议退出比进入大 2–3 m。");
        }

        float attackDistance = settings.attackTriggerDistance;
        if (float.IsNaN(attackDistance) ||
            float.IsInfinity(attackDistance) ||
            attackDistance < 0f)
        {
            WarnOnce(ref warnedAttackRange,
                $"近战攻击触发水平距离无效（{attackDistance}）：必须是有限非负数。");
        }
        else if (attackDistance >= settings.tierAEnterDistance)
        {
            WarnOnce(ref warnedAttackRange,
                $"近战攻击触发水平距离（{attackDistance:F2} m）必须严格小于档 A 进入距离" +
                $"（{settings.tierAEnterDistance:F2} m）：否则 B 档会先进入攻击意图却无法执行攻击。");
        }

        if (locomotion == null || !locomotion.IsValid)
        {
            WarnOnce(ref warnedMissingLocomotion, "未指派（或资产无效的）移动动画烘焙资产：相位按 1 秒一圈兜底推进。");
        }
        else
        {
            locomotionStateHash = Animator.StringToHash(locomotion.stateName);
            locomotionBlendHash = Animator.StringToHash(locomotion.blendParameter);
        }
        hasLocomotion = locomotion != null && locomotion.IsValid;

        // 受击骨映射：核对"档 B 实际会用到的骨"是不是都在受击表烘过的那 4 根里
        if (hitBoneMap == null)
            WarnOnce(ref warnedMissingHitBoneMap,
                "未指派受击骨映射表（EnemyHitBoneMap）：按内置默认规则解析受击骨" +
                "（档 A 归最近的布娃娃骨、档 B 归受击表 4 根）。要精确控制就建一张资产挂上来。");
        if (hitAsset != null) ValidateHitBoneMap();

        ready = true;
    }

    private void OnDestroy()
    {
        if (hitWorldShapes.IsCreated) hitWorldShapes.Dispose();
        if (hitCandidates.IsCreated) hitCandidates.Dispose();
        if (hitQueryResults.IsCreated) hitQueryResults.Dispose();
    }

    /// <summary>
    /// 启动期校验：映射表里**档 B 实际会用到的骨**必须都在受击表烘过的槽位里，
    /// 否则那些骨查表会落空（表现为"打上去没反应"），这里一次性告警说明白。
    /// </summary>
    private void ValidateHitBoneMap()
    {
        int[] slots = hitAsset.hitBoneSlots;
        if (slots == null || slots.Length == 0) return;

        var effective = new List<HumanBodyBones>();
        if (hitBoneMap != null)
        {
            hitBoneMap.CollectEffectiveTierB(effective);
        }
        else
        {
            for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
            {
                HumanBodyBones b = EnemyHitBoneMap.DefaultTierB((HumanBodyBones)i);
                if (!effective.Contains(b)) effective.Add(b);
            }
        }

        var bad = new List<string>();
        for (int i = 0; i < effective.Count; i++)
        {
            bool found = false;
            for (int s = 0; s < slots.Length; s++)
            {
                if (slots[s] == (int)effective[i]) { found = true; break; }
            }
            if (!found) bad.Add(effective[i].ToString());
        }

        if (bad.Count > 0)
            WarnOnce(ref warnedBadHitBoneMap,
                "受击骨映射表里有" + bad.Count + " 个档 B 的骨不在受击表里：" + string.Join("、", bad) +
                " ⇒ 命中这些骨时档 B 查表会落空（表现为没反应）。请在映射表里改到 Head / Chest / 左右上臂。");
    }

    /// <summary>
    /// **Update 段**：AI 读写代理终端状态 → 一次直线扫描（积分 + 写记录）→ 档位切换与交接。
    /// 本类 order 靠后（1000），所以读到的是本帧最新的关注目标位姿与伤害事件；CinemachineBrain 无显式 order，
    /// 因此本类的 LateUpdate 也排在相机之后（见实现架构 §4.2）。
    /// </summary>
    private void Update()
    {
        if (!ready) return;

        float deltaTime = Time.deltaTime;
        using (PendingKillsMarker.Auto()) ProcessPendingKills();
        using (AIMarker.Auto()) TickAI();
        using (NavigationMarker.Auto()) TickNavigation();
        using (ScanAndDecideMarker.Auto()) ScanAndDecide(deltaTime);
        using (TierTransitionsMarker.Auto()) ApplyTierTransitions();
        using (AttackDecisionsMarker.Auto()) TickAttackDecisions();
        // 档 A 每帧驱动（位姿 + 混合参数），必须早于本帧动画求值。
        using (DriveTierAMarker.Auto()) DriveTierAEntities();
    }

    /// <summary>**LateUpdate 段（提交段）**：抄回档 A 状态 → 提交给 GPU。与单位数无关。</summary>
    private void LateUpdate()
    {
        if (!ready) return;

        // 档 A：窗口推进（让实体按**代理给的 w** 混合）+ 相位抄回 —— 两者都必须在动画求值之后
        using (TierAWindowMarker.Auto())
        {
            for (int i = 0; i < tierAMembers.Count; i++)
            {
                EnemyProxy p = tierAMembers[i];
                // 致死命中仍要把本帧已登记的 PendingHit 跑完；下一帧 Update 才统一交割尸体。
                if (p.KillPending && !p.PendingHit) continue;
                if (p.Body != null) p.Body.TickAttack();
                p.AdvanceTierAWindow(in frame);
                p.SyncPhaseFromBody();
                if (p.HitWindowOpen) hitWindowCount++;
            }
        }

        using (SubmitToGpuMarker.Auto()) SubmitToGpu();
    }

    #endregion

    #region 生成 / 销毁（业务面）

    /// <summary>
    /// 生成一个单位：复用空闲槽的代理对象（**不 new**）、不触发任何 Instantiate、不注册任何清单。
    /// 一律从档 B 进场——实体化要经仲裁与池，不给"出生即占槽"。
    /// </summary>
    /// <param name="position">出生位置（米）。</param>
    /// <param name="yaw">出生朝向（度）。</param>
    /// <param name="hp">初始生命值；传 NaN（默认）时使用 <see cref="EnemySettings.maxHealth"/>。</param>
    /// <param name="bodyType">体型下标（默认 0；半径 / 身高由体型表给出，越界会被夹到 0 并告警一次）。</param>
    /// <returns>生成的代理。</returns>
    public EnemyProxy Spawn(Vector3 position, float yaw, float hp = float.NaN, int bodyType = 0)
    {
        using var spawnScope = SpawnMarker.Auto();
        if (!ready) return null;

        if (activeCount >= proxies.Length)
        {
            WarnOnce(ref warnedCapacity, $"活体上限已满（{proxies.Length}）：生成被拒绝。调 EnemySettings.capacity，或压低波次规模。");
            return null;
        }

        if (settings.bodyTypes != null && (uint)bodyType >= (uint)settings.bodyTypes.Count)
        {
            WarnOnce(ref warnedBodyType, $"体型下标 {bodyType} 越界（体型表只有 {settings.bodyTypes.Count} 个）：已夹到 0。");
            bodyType = 0;
        }

        HeightfieldBodyType body = settings.bodyTypes != null
            ? settings.bodyTypes.Get(bodyType)
            : default;
        hp = float.IsNaN(hp) ? settings.maxHealth : Mathf.Max(0.01f, hp);

        EnemyProxy proxy = proxies[activeCount];      // 空闲区紧邻活跃区：直接复用这个对象
        proxy.Reset(++nextUnitId, activeCount, position, yaw, bodyType, hp, body.height, body.radius);
        activeCount++;
        return proxy;
    }

    /// <summary>
    /// **显式强制回收**：只给波次重置 / 场景卸载 / 调试这类场景用（正常死亡走 [Kill]，
    /// 它在下一帧统一交割后回收格位，不需要外部再调这一下）。
    /// </summary>
    /// <param name="proxy">要回收的代理（重复调用无副作用）。</param>
    public void Despawn(EnemyProxy proxy)
    {
        TryRecycle(proxy);
    }

    /// <summary>
    /// 死亡入口（伤害结算侧调用）：**只打 <see cref="EnemyProxy.KillPending"/> 标记**。
    /// 当前帧活体仍正常绘制；下一帧 `Update` 开头由 <see cref="ProcessPendingKills"/> 统一交割。
    /// - 这样活体画标记帧，尸体画交割帧，不会受外部 Kill 的脚本顺序影响
    /// - 尸体的一切表现/容量/回收由尸体侧接管
    /// </summary>
    /// <param name="proxy">死亡单位（已死亡时无副作用）。</param>
    public void Kill(EnemyProxy proxy)
    {
        if (proxy == null || !proxy.Alive || proxy.KillPending) return;

        // 只打标记：当前帧继续参与正常绘制；下一帧 Update 开头统一交割。
        // 这样活体画标记帧、尸体画交割帧，不和外部 Kill 的脚本顺序竞争。
        proxy.MarkKillPending();
    }

    /// <summary>
    /// 下一帧 Update 开头统一处理死亡标记；这是唯一的交割时机。
    /// A 档先从实体拷 99 骨 Hips-local 矩阵，B 档只交 record（BoneMatrices 为空）。
    /// </summary>
    private void ProcessPendingKills()
    {
        for (int i = activeCount - 1; i >= 0; i--)
        {
            EnemyProxy proxy = proxies[i];
            if (proxy == null || !proxy.KillPending)
                continue;

            EnemyCorpseHandover handover = proxy.BuildCorpseHandover(Time.time);
            if (proxy.Tier == EnemyTier.A)
            {
                handover.PoseSource = CorpsePoseSourceKind.BoneMatrices;
                handover.BoneMatrices = null;
                handover.BoneCount = 0;

                if (proxy.Body != null &&
                    proxy.Body.TryCaptureHipsLocalMatrices(
                        tierABoneScratch, out int boneCount, out Matrix4x4 hipsWorld))
                {
                    handover.BoneMatrices = tierABoneScratch;
                    handover.BoneCount = boneCount;
                    handover.HipsWorld = hipsWorld;
                }
                else
                {
                    // 没有可用骨骼时不能让 A 静默退回 locomotion 猜测；先告警，交给尸体侧决定降级。
                    handover.PoseSource = CorpsePoseSourceKind.GpuTable;
                    WarnOnce(ref warnedTierABoneCapture,
                        "A 档交割时没能采集 99 骨矩阵：本次退化为 GPU 表起点，攻击/过渡姿态可能不连续。");
                }
            }
            else
            {
                // B 档明确没有骨骼载荷：record 足以让 PrepareStart 重算。
                handover.PoseSource = CorpsePoseSourceKind.GpuTable;
                handover.BoneMatrices = null;
                handover.BoneCount = 0;
                // Pool 之后需要 CPU 侧根矩阵；Hips 不受受击表影响，按移动表采一次即可。
                handover.HipsWorld = SampleLocomotionHipsWorld(proxy);
            }

            proxy.MarkDead();
            for (int observerIndex = 0; observerIndex < deathObservers.Count; observerIndex++)
            {
                try
                {
                    deathObservers[observerIndex]?.OnEnemyDeath(in handover);
                }
                catch (Exception exception)
                {
                    if (enableLogs) Debug.LogException(exception, this);
                }
            }

            if (corpseSink != null)
                corpseSink.TakeCorpse(in handover);
            else
                WarnOnce(ref warnedMissingCorpseSink, "未接尸体接收方（IEnemyCorpseSink）：这一具尸体被直接丢弃。");

            corpsesHandedOver++;
            TryRecycle(proxy);
        }
    }

    private Matrix4x4 SampleLocomotionHipsWorld(EnemyProxy proxy)
    {
        if (locomotion == null || !locomotion.IsValid)
            return Matrix4x4.TRS(
                proxy.Position, Quaternion.Euler(0f, proxy.Yaw, 0f), Vector3.one);

        int trackCount = locomotion.trackCount;
        float trackPos = TrackPositionOf(proxy.AnimSpeed);
        int t0 = Mathf.Clamp(Mathf.FloorToInt(trackPos), 0, trackCount - 1);
        int t1 = Mathf.Min(t0 + 1, trackCount - 1);
        float tw = trackPos - t0;
        int hips = gpuRenderer != null && gpuRenderer.StaticTables != null
            ? gpuRenderer.StaticTables.HipsBoneIndex
            : 0;

        locomotion.Sample(t0, proxy.Phase, hips, out Vector3 p0, out Quaternion q0);
        locomotion.Sample(t1, proxy.Phase, hips, out Vector3 p1, out Quaternion q1);
        Vector3 localPos = Vector3.Lerp(p0, p1, tw);
        Quaternion localRot = Quaternion.Slerp(q0, q1, tw);
        Quaternion rootRot = Quaternion.Euler(0f, proxy.Yaw, 0f);
        return Matrix4x4.TRS(
            proxy.Position + rootRot * localPos,
            rootRot * localRot,
            Vector3.one);
    }

    /// <summary>
    /// 取标准 Avatar 槽位在当前单位姿态下的世界骨段。
    /// A 档读 Animator；B 档从移动表采样，完全不走 GPU 回读。
    /// </summary>
    private bool TryGetBoneWorldPose(EnemyProxy proxy, HumanBodyBones slot,
                                     out Vector3 position, out Quaternion rotation, out float scale)
    {
        if (proxy.Tier == EnemyTier.A)
        {
            if (proxy.Body != null &&
                proxy.Body.TryGetBoneWorldPose(slot, out position, out rotation, out scale))
                return true;
        }
        else if (hasLocomotion && gpuRenderer != null && gpuRenderer.StaticTables != null &&
                 gpuRenderer.StaticTables.TryGetRenderBoneIndex(slot, out int renderBone) &&
                 renderBone >= 0 && renderBone < locomotion.boneCount)
        {
            int trackCount = locomotion.trackCount;
            float trackPos = TrackPositionOf(proxy.AnimSpeed);
            int t0 = Mathf.Clamp(Mathf.FloorToInt(trackPos), 0, trackCount - 1);
            int t1 = Mathf.Min(t0 + 1, trackCount - 1);
            float tw = trackPos - t0;

            locomotion.Sample(t0, proxy.Phase, renderBone, out Vector3 p0, out Quaternion q0);
            locomotion.Sample(t1, proxy.Phase, renderBone, out Vector3 p1, out Quaternion q1);
            Vector3 localPos = Vector3.Lerp(p0, p1, tw);
            Quaternion localRot = Quaternion.Slerp(q0, q1, tw);
            Quaternion rootRot = Quaternion.Euler(0f, proxy.Yaw, 0f);

            position = proxy.Position + rootRot * localPos;
            rotation = rootRot * localRot;
            scale = 1f;
            return true;
        }

        position = Vector3.zero;
        rotation = Quaternion.identity;
        scale = 0f;
        return false;
    }

    /// <summary>
    /// 回收一个活体格位（幂等）：档 A 先还槽位 → 摘提交记录 → 代理回休眠 → swap-remove 进空闲区。
    /// 正常死亡的格位由下一帧 `ProcessPendingKills` 交割后走这里；[Despawn] 是显式强制回收。
    /// </summary>
    /// <param name="proxy">要回收的代理（不在活跃区 / 已被回收时无副作用）。</param>
    private void TryRecycle(EnemyProxy proxy)
    {
        if (proxy == null || proxy.ProxyState != EnemyProxyState.Active) return;
        if ((uint)proxy.SlotIndex >= (uint)activeCount) return;
        if (!ReferenceEquals(proxies[proxy.SlotIndex], proxy)) return;   // 已被回收过

        RecycleAt(proxy.SlotIndex);
    }

    /// <summary>
    /// 业务侧施加一记受击：**管理器只把资产口径打包**（仰角 / 力度 / 施力点），其余全在代理里 ——
    /// 锁定（骨 / 方位 / 相位）、开窗、**窗口内再次受击 = 只续期**（形变保持、不重置、不重新施力），
    /// 以及档 A 交给实体的时机（LateUpdate 段，动画求值之后）。
    /// <para><b>受击骨在这里解析一次</b>：命中骨经 [EnemyHitBoneMap] 得到两档各自实际使用的骨
    /// （档 A 限布娃娃 12 根、档 B 限受击表 4 根）⇒ 下游（施力 / 提交记录）拿到的都是**已解析的骨**，
    /// 不再做第二份映射。</para>
    /// </summary>
    /// <param name="proxy">受击单位。</param>
    /// <param name="bone">受击骨（命中点 → 最近骨段，由伤害结算侧决定）。</param>
    /// <param name="worldDirection">受击方向（世界系）。</param>
    /// <param name="hitAlongBone">
    /// 命中查询返回的真实沿骨比例。命中骨本身就是 A 档布娃娃骨时直接使用；
    /// 映射到祖先 / 后代骨时按层级关系改成固定 1 / 0。B 档忽略此值。
    /// </param>
    /// <param name="impulseMagnitude">
    /// 世界冲量大小（N·s）。小于 0 时回退到受击姿态表；枪弹传“重量 × 当前速度大小”。
    /// </param>
    /// <param name="damage">子弹基础伤害；实际扣血 = damage × 源命中骨的伤害倍率。</param>
    /// <param name="directionElevationDeg">
    /// 可选世界方向仰角（度）。NaN = 沿用受击姿态表烘焙仰角；爆炸传入弹片自身仰角，
    /// 让 A 档物理冲量反映真实的上下方向。B 档受击表仍只消费方位角。
    /// </param>
    public void TriggerHit(EnemyProxy proxy, HumanBodyBones bone, Vector3 worldDirection,
                           float hitAlongBone = DefaultAlongBone,
                           float impulseMagnitude = -1f,
                           float damage = 0f,
                           float directionElevationDeg = float.NaN)
    {
        if (proxy == null || !proxy.Alive || proxy.KillPending) return;

        float damageMultiplier = hitBoneMap != null ? hitBoneMap.GetDamageMultiplier(bone) : 1f;
        ApplyDamage(proxy, damage * damageMultiplier);

        if (hitAsset == null)
        {
            WarnOnce(ref warnedMissingHitAsset,
                "未指派受击姿态表：受击表现被丢弃（窗口时长 / 权重曲线都来自它），伤害已经结算。");
            return;
        }

        TryResolveHitBones(bone, out HumanBodyBones boneA, out HumanBodyBones boneB);

        // 档 B 单位 + 命中骨没有对应的格（下半身：受击表只烘了上半身 4 根）⇒ 这一记对档 B 不成立
        if (proxy.Tier == EnemyTier.B && !EnemyHitBoneMap.HasTierB(boneB))
        {
            WarnOnce(ref warnedNoTierBCell,
                $"命中骨「{bone}」在档 B 没有对应的格（受击表只烘了上半身 4 根）⇒ 档 B 受击表现被丢弃，伤害已经结算。" +
                "要让它有表现：补一张腿部烘焙表，或在受击骨映射表里把下半身改到某一格（默认不映射）。");
            return;
        }

        float alongBoneA = proxy.Tier == EnemyTier.A
            ? ResolveTierAAlongBone(bone, boneA, hitAlongBone)
            : DefaultAlongBone;
        float impulse = impulseMagnitude >= 0f ? impulseMagnitude : hitAsset.Impulse;
        float elevation = float.IsNaN(directionElevationDeg)
            ? hitAsset.dirElevationDeg
            : directionElevationDeg;
        proxy.Hit(boneA, boneB, worldDirection, elevation,
                  impulse, alongBoneA);
    }

    /// <summary>
    /// 独立伤害结算入口：直接扣血；生命 ≤ 0 时调用 <see cref="Kill"/> 打待交割标记，
    /// 实际尸体交割仍由下一帧 Update 统一处理。
    /// </summary>
    public bool ApplyDamage(EnemyProxy proxy, float damage)
    {
        if (proxy == null || !proxy.Alive || proxy.KillPending) return false;
        if (damage <= 0f || float.IsNaN(damage) || float.IsInfinity(damage)) return false;

        proxy.Hp = Mathf.Max(0f, proxy.Hp - damage);
        if (proxy.Hp <= 0f) Kill(proxy);
        return true;
    }

    /// <summary>
    /// 把命中骨上的真实沿骨比例转换到 A 档实际施力骨：
    /// 同骨保留真实值；上级映射到下级取 0；下级映射到上级取 1。
    /// 映射表跨分支时无法从层级推断方向，回退 1 并告警一次。
    /// </summary>
    private float ResolveTierAAlongBone(HumanBodyBones source, HumanBodyBones target,
                                        float sourceAlong)
    {
        if (EnemyHitBoneMap.TryResolveMappedAlongBone(source, target, sourceAlong,
                                                      out float targetAlong))
            return targetAlong;

        WarnOnce(ref warnedCrossBranchHitMap,
            $"命中骨「{source}」映射到「{target}」，但两者不在同一祖先 / 后代链上：" +
            "无法推断施力端，A 档 alongBone 回退为 1。请修正受击骨映射表。");
        return targetAlong;
    }

    /// <summary>
    /// 解析一个命中骨 → **两档各自实际使用的骨**（受击骨映射表的唯一入口）。
    /// 没挂映射表就退到 [EnemyHitBoneMap] 的内置默认规则，所以恒有结果（只有传哨兵 / 越界值才返回 false）。
    /// <para>业务路径由 [TriggerHit] 调用；这里公开是给外部断言与诊断用。</para>
    /// </summary>
    /// <param name="bone">伤害结算给出的命中骨。</param>
    /// <param name="boneA">档 A 实际施力的骨（布娃娃 12 根之一）。</param>
    /// <param name="boneB">档 B 写进记录、用于查表的骨（受击表 4 根之一）。</param>
    /// <returns>是否解析成功。</returns>
    public bool TryResolveHitBones(HumanBodyBones bone, out HumanBodyBones boneA, out HumanBodyBones boneB)
    {
        if (hitBoneMap != null) return hitBoneMap.TryResolve(bone, out boneA, out boneB);

        int index = (int)bone;
        if (index < 0 || index >= (int)HumanBodyBones.LastBone)
        {
            boneA = HumanBodyBones.Chest;
            boneB = HumanBodyBones.Chest;
            return false;
        }

        boneA = EnemyHitBoneMap.DefaultTierA(bone);
        boneB = EnemyHitBoneMap.DefaultTierB(bone);
        return true;
    }

    /// <summary>进入攻击期：转交给代理的受控攻击入口，只有档 A 且未在受击 / 击飞中时才会成功。</summary>
    /// <param name="proxy">攻击者。</param>
    /// <param name="durationSeconds">攻击动作时长（秒）。</param>
    public bool BeginAttack(
        EnemyProxy proxy,
        float durationSeconds,
        float cooldownAfterAttackSeconds = 0f)
    {
        return proxy != null && proxy.TryBeginAttack(
            durationSeconds, cooldownAfterAttackSeconds);
    }

    #endregion

    #region 回收内核（尸体流程与强制回收共用）

    /// <summary>
    /// 回收活跃区第 <paramref name="index"/> 个代理：档 A 先归还槽位 → 摘除提交记录 → 代理回休眠 →
    /// swap-remove 进空闲区。全程不 Destroy、不摘清单、不发事件。
    /// **倒序遍历时使用是安全的**：走到下标 i 时更大的下标都已处理完，被搬进 i 的末尾元素正是其中之一。
    /// </summary>
    /// <param name="index">活跃区下标（调用方保证有效）。</param>
    private void RecycleAt(int index)
    {
        EnemyProxy proxy = proxies[index];

        // 窗口先收干净：实体即将离开本代理，不能把"开着窗口 + 保持段无驱动"的布娃娃还进池里
        // （见 [EnemyProxy.EndBodyWindow]）
        proxy.EndBodyWindow();

        if (proxy.Tier == EnemyTier.A) ExitTierA(proxy);
        RemoveRecord(proxy);

        proxy.ProxyState = EnemyProxyState.Dormant;      // 代理本身回到休眠：不承载任何怪物

        int last = activeCount - 1;
        if (index != last)
        {
            proxies[index] = proxies[last];
            proxies[index].SlotIndex = index;
        }
        proxies[last] = proxy;
        proxy.SlotIndex = last;
        activeCount--;
    }

    #endregion

    #region Update 段：一次直线扫描

    /// <summary>
    /// 第 1 步：把当前存活代理视图直接交给 AI（**必须早于积分**；未接线时空转）。
    /// AI 的候选和评分在 AI 内部，本层只提供代理的终端状态。
    /// </summary>
    private void TickAI()
    {
        if (ai == null || IgnoreAIInputs) return;
        ai.Tick(new ArraySegment<EnemyProxy>(proxies, 0, activeCount));
    }

    /// <summary>
    /// 第 2 步：消费 AI 已写好的 CurrentPath，生成 SteeringVelocity。
    /// 必须早于代理积分；避障内部使用自己的低频节拍，但流场消费与速度连续性保持每帧。
    /// </summary>
    private void TickNavigation()
    {
        if (navigation == null ||
            IgnoreAIInputs ||
            IgnoreNavigationInputs)
            return;

        var activeProxies =
            new ArraySegment<EnemyProxy>(proxies, 0, activeCount);
        if (!navigationPipelineEnabled)
        {
            if (navigationPipelineWasActive)
            {
                navigation.Reset(activeProxies);
                for (int i = 0; i < activeCount; i++)
                    proxies[i].SetDesiredVelocity(Vector3.zero);
                navigationPipelineWasActive = false;
                EnemyNavigationLog.Event(
                    "Nav.Switch", "pipeline=disabled desiredVelocity=zero");
            }
            return;
        }

        if (!navigationPipelineWasActive)
        {
            navigation.Reset(activeProxies);
            navigationPipelineWasActive = true;
            EnemyNavigationLog.Event(
                "Nav.Switch", "pipeline=enabled state=reset");
        }
        navigation.Tick(activeProxies);
    }

    /// <summary>
    /// 第 3 步：一次直线扫描（【推算】500 单位约 25–65 µs —— ⚠ **实测 ≈0.58 ms**，比推算高 4–10 倍，
    /// 见实现架构 §10）。循环体只做常数次浮点与最多 16 次 float 写；档 B 的记录在这里顺手追加
    /// （顺序无意义，见 §7）。
    /// </summary>
    /// <param name="deltaTime">本帧时长（秒）。</param>
    private void ScanAndDecide(float deltaTime)
    {
        RefreshTierATargetPositions();
        if (tierATargetCount == 0)
            WarnOnce(ref warnedMissingTierATargets,
                "档 A 关注目标列表为空（或全部为空引用）：距离判据恒为无穷，所有单位都会留在档 B。");

        // 环境参数每帧组装一次、逐代理传下去（代理不持资产，需要什么都在这里给）；
        // 存成字段：LateUpdate 段的档 A 窗口推进要用同一份
        frame = new EnemyFrame
        {
            DeltaTime = deltaTime,
            TierATargetPositions = tierATargetPositions,
            TierATargetCount = tierATargetCount,
            TierAEnterDistance = settings.tierAEnterDistance,
            TierAExitDistance = settings.tierAExitDistance,
            DefaultTurnSpeedDegreesPerSecond = settings.turnSpeedDegreesPerSecond,
            HitWindowSeconds = hitAsset != null ? hitAsset.windowSeconds : 0f,
            HitWindowRiseFraction = hitAsset != null ? hitAsset.riseFraction : 0f,
            HitWindowPeakW = hitAsset != null ? hitAsset.peakW : 0f,
            HitHoldSeconds = settings.hitHoldSeconds,
            HitReleaseSeconds = settings.hitReleaseSeconds,
            HasHitTable = hitAsset != null,
        };

        hitWindowCount = 0;

        for (int i = 0; i < activeCount; i++)
        {
            EnemyProxy p = proxies[i];

            // 防御：待交割单位在下一帧开头统一处理；正常扫描不会遇到 Dead 代理
            if (!p.Alive) continue;
            // 本帧只等交割的单位保留可绘制状态，但不再推进 AI / 受击 / 档位。
            if (p.KillPending)
            {
                if (p.Tier == EnemyTier.B) WriteRecord(p);
                else RemoveRecord(p);
                continue;
            }

            // ① 代理自己的活：计时 / 积分 / 状态机 / 相位 / 档位意图（受击窗口内部按档位分相位推进）
            //    （周期长度按上一帧的速度取：length 随速度变化很慢，一帧滞后不可见）
            p.Tick(in frame, TrackLength(p.AnimSpeed));
            if (p.Tier == EnemyTier.B && p.HitWindowOpen) hitWindowCount++;   // 档 A 的在 LateUpdate 段计

            // ② 管理器的活：按（裁决前的）档位维护提交缓冲 —— 档 B 参与 GPU 绘制，档 A 不参与
            if (p.Tier == EnemyTier.B) WriteRecord(p);
            else RemoveRecord(p);
        }
    }

    /// <summary>
    /// 每帧把档 A 关注目标的 TRS 位置收进复用数组。代理只接收位置快照，
    /// 不持有 Transform 数组，也不在每只怪物上重复读取场景对象。
    /// </summary>
    private void RefreshTierATargetPositions()
    {
        int configuredCount = tierAProximityTargets != null ? tierAProximityTargets.Length : 0;
        int neededCapacity = configuredCount + (legacyPlayerTarget != null ? 1 : 0);
        if (tierATargetPositions.Length < neededCapacity)
            tierATargetPositions = new Vector3[neededCapacity];

        int count = 0;
        if (legacyPlayerTarget != null)
            tierATargetPositions[count++] = legacyPlayerTarget.position;

        for (int i = 0; i < configuredCount; i++)
        {
            Transform target = tierAProximityTargets[i];
            if (target == null || target == legacyPlayerTarget) continue;
            tierATargetPositions[count++] = target.position;
        }

        tierATargetCount = count;
    }

    /// <summary>
    /// 当前速度档的一个完整周期长度（秒）：按**速度 → 档位坐标**插值各档帧数（各档周期不同，
    /// 见动画侧烘焙文档 §3）。资产未接时按 1 秒兜底。
    /// </summary>
    /// <param name="speed">水平速度（米 / 秒）。</param>
    /// <returns>周期长度（秒）。</returns>
    private float TrackLength(float speed)
    {
        if (locomotion == null || !locomotion.IsValid) return 1f;

        int n = locomotion.trackCount;
        float f = TrackPositionOf(speed);
        int t0 = Mathf.Clamp(Mathf.FloorToInt(f), 0, n - 1);
        int t1 = Mathf.Min(t0 + 1, n - 1);
        float w = f - t0;

        float length0 = locomotion.trackFrameCount[t0] / locomotion.fps;
        float length1 = locomotion.trackFrameCount[t1] / locomotion.fps;
        return Mathf.Max(1e-4f, Mathf.Lerp(length0, length1, w));
    }

    /// <summary>速度值 → 连续档位坐标；与 GPU 的 TrackPosOf 同式。</summary>
    private float TrackPositionOf(float speed)
    {
        if (locomotion == null || !locomotion.IsValid) return 0f;
        int n = locomotion.trackCount;
        float vMin = locomotion.velocities[0];
        float vMax = locomotion.velocities[n - 1];
        return vMax > vMin
            ? Mathf.Clamp01((speed - vMin) / (vMax - vMin)) * (n - 1)
            : 0f;
    }

    #endregion

    #region Update 段：档位切换与交接

    /// <summary>
    /// 第 3 步：按意图执行档位切换。**不设数量上限** —— 数量由两条距离自己卡住（退出 ≥ 进入，
    /// 具体值随观感与攻击 AI 需求标定），
    /// 槽位池按水位线自我增长；这一帧还没长出来就计入欠配、下一帧再试（多一点不影响整体效率）。
    /// 受击窗口内 / 攻击期的单位意图恒为 Hold，因此天然留在原地不换档。
    /// </summary>
    private void ApplyTierTransitions()
    {
        for (int i = 0; i < activeCount; i++)
        {
            EnemyProxy p = proxies[i];
            if (!p.Alive || p.KillPending) continue;      // 只对活体裁决；待交割单位留给下一帧 ProcessPendingKills

            if (p.Intent == EnemyTierIntent.WantA && p.Tier == EnemyTier.B)
                TryEnterTierA(p);
            else if (p.Intent == EnemyTierIntent.WantB &&
                     p.Tier == EnemyTier.A &&
                     !IsAttackAnimationActive(p))
                ExitTierA(p);
        }
    }

    /// <summary>
    /// 只遍历档 A，消费 AI 已选中的 CurrentPath 目标。距离在 ScanAndDecide 积分后、
    /// DriveTierAEntities 动画求值前判定，因此进入攻击的当帧即可停移并触发攻击动画。
    /// </summary>
    private void TickAttackDecisions()
    {
        if (settings == null || ai == null || tierAMembers.Count == 0)
            return;

        float triggerSqr =
            settings.attackTriggerDistance *
            settings.attackTriggerDistance;
        for (int i = 0; i < tierAMembers.Count; i++)
        {
            EnemyProxy proxy = tierAMembers[i];
            if (proxy == null || !proxy.CanStartAttack)
                continue;

            // 追踪已经验证了高度差、Direct 格链通行性与物理视线；
            // 攻击只消费这个已验证状态，不再另做一套弱判定。
            if (!proxy.NavigationState.IsTracking)
                continue;

            EnemyAIPath path = proxy.CurrentPath;
            if (!path.HasValue ||
                !ai.TryGetTargetPosition(
                    path.TargetIndex, out Vector3 targetPosition))
                continue;

            Vector3 delta = targetPosition - proxy.WorldPosition;
            delta.y = 0f;
            if (delta.sqrMagnitude > triggerSqr)
                continue;

            BeginAttack(
                proxy,
                settings.attackDurationSeconds,
                settings.attackCooldownSeconds);
        }
    }

    private static bool IsAttackAnimationActive(EnemyProxy proxy)
    {
        return proxy.IsAttacking ||
               (proxy.Body != null &&
                proxy.Body.IsAttackAnimationActive());
    }

    /// <summary>
    /// **档 A 的每帧驱动**（Update 段，**早于本帧动画求值**）：逐档 A 成员让代理把位姿与
    /// 移动动画的混合参数写到实体上。放在仲裁之后 ⇒ 本帧刚进档 A 的单位也立刻被驱动。
    /// </summary>
    private void DriveTierAEntities()
    {
        for (int i = 0; i < tierAMembers.Count; i++)
        {
            if (tierAMembers[i].KillPending) continue;
            tierAMembers[i].ApplyTierAFrame(locomotionBlendHash, hasLocomotion);
        }
    }

    /// <summary>
    /// B→A 交接：借槽位 → 绑归属 → 写位姿 → 摆相位（**必须在本帧动画求值之前**）→ 摘除提交记录。
    /// 池的每帧创建预算（EDF）下"这一帧拿不到"是正常结果：留在档 B、计入欠配、下帧再试。
    /// </summary>
    /// <param name="p">要实体化的代理。</param>
    private void TryEnterTierA(EnemyProxy p)
    {
        if (pool == null) { tierADeniedTotal++; return; }

        EnemyBody body = pool.Rent();
        if (body == null)
        {
            tierADeniedTotal++;
            return;
        }

        body.CachedTransform.SetParent(transform, false);   // 领养：近处实体挂在管理器下，Hierarchy 一眼可查
        body.Bind(p.UnitId);                               // 归属校验（防上一具残留）

        p.MarkTierA(body);                                 // 代理侧的状态变化：绑上实体、进档 A
        p.ApplyToBody(locomotion != null && locomotion.IsValid, locomotionStateHash,
                      settings.evaluateAnimatorOnHandoff); // 位姿 + 相位（必须早于本帧动画求值）

        tierAMembers.Add(p);
        tierSwitchTotal++;

        RemoveRecord(p);        // 档 A 不参与 GPU 绘制
    }

    /// <summary>
    /// A→B 交接：改档 → 归还槽位 → 写提交记录（顺序无意义，直接进入本帧的绘制集合）。
    /// 相位与受击参数不需要额外同步：档 A 期间每帧的 LateUpdate 已把它们抄回 CPU（零回读）。
    /// </summary>
    /// <param name="p">要退回档 B 的代理。</param>
    private void ExitTierA(EnemyProxy p)
    {
        EnemyBody body = p.MarkTierB();     // 代理侧的状态变化：回档 B、交回实体引用

        RemoveFromTierAMembers(p);
        tierSwitchTotal++;

        WriteRecord(p);

        if (body != null)
        {
            body.Unbind();
            if (pool != null) pool.Release(body);
        }
    }

    /// <summary>从档 A 成员清单里摘除（线性扫 + swap-remove；清单长度 = 当前档 A 单位数）。</summary>
    /// <param name="p">要摘除的代理。</param>
    private void RemoveFromTierAMembers(EnemyProxy p)
    {
        for (int i = 0; i < tierAMembers.Count; i++)
        {
            if (!ReferenceEquals(tierAMembers[i], p)) continue;

            int last = tierAMembers.Count - 1;
            tierAMembers[i] = tierAMembers[last];
            tierAMembers.RemoveAt(last);
            return;
        }
    }

    #endregion

    #region LateUpdate 段：抄回 + 提交

    /// <summary>
    /// 提交段（**已落地**，2026-10-14）：把本帧的提交缓冲交给提交器 —— 它负责写全局参数
    /// （本帧相机 / 视锥 / `Count`）、上传 `records[0..SubmitCount)`、两趟 compute（剔除 + 姿态 / 蒙皮）
    /// 与一次 `RenderMeshIndirect`。剔除在 GPU 侧做（[GPU 实现架构](../GPU/GPU绘制-实现架构.md) §5 趟 1），
    /// 所以这一段的工作量**与单位数无关**。
    /// 未接提交器 / 本帧没有档 B 单位 / <see cref="SuspendGpuSubmit"/> 打开时直接返回。
    /// </summary>
    private void SubmitToGpu()
    {
        if (gpuRenderer == null || recordCount <= 0 || SuspendGpuSubmit) return;
        gpuRenderer.Submit(records, recordCount);
    }

    #endregion

    #region 提交缓冲维护（顺序无意义 ⇒ swap-remove 合法）

    /// <summary>
    /// 写一条提交记录：**没在缓冲里就追加，已在缓冲里就按本帧状态刷新**（代理重复调用无副作用）。
    ///
    /// <para>⚠ 这里必须**每帧刷新**：记录是"本帧快照"（位置 / 相位 / τ / w / 受击骨都随帧变），
    /// 不是一次性注册。曾写成"已有记录就 return"，结果是**进档 B 那一刻的数据被冻住**，
    /// GPU 侧永远画的是旧姿态。</para>
    /// </summary>
    /// <param name="p">要写入的代理。</param>
    private void WriteRecord(EnemyProxy p)
    {
        if (p.RecordIndex >= 0)
        {
            records[p.RecordIndex] = BuildRecord(p);        // 已在缓冲里：刷新本帧快照
            return;
        }
        if (recordCount >= records.Length) return;      // 容量兜底（长度 = capacity）

        int index = recordCount++;
        p.RecordIndex = index;
        recordOwners[index] = p;
        records[index] = BuildRecord(p);
    }

    /// <summary>摘除一条提交记录：末位搬过来补齐（顺序无意义，见实现架构 §7）。</summary>
    /// <param name="p">要摘除的代理。</param>
    private void RemoveRecord(EnemyProxy p)
    {
        int index = p.RecordIndex;
        if (index < 0) return;

        int last = --recordCount;
        if (index != last)
        {
            records[index] = records[last];
            EnemyProxy moved = recordOwners[last];
            recordOwners[index] = moved;
            if (moved != null) moved.RecordIndex = index;
        }
        recordOwners[last] = null;
        p.RecordIndex = -1;
    }

    /// <summary>把代理字段打包成一条提交记录（字段顺序 = GPU 记录顺序）。</summary>
    /// <param name="p">来源代理。</param>
    /// <returns>本帧的记录。</returns>
    private static EnemySubmitRecord BuildRecord(EnemyProxy p)
    {
        return p.BuildSubmitRecord();
    }

    #endregion

    #region 调试与观测

    /// <summary>取本帧统计快照（只读值类型，零分配）。</summary>
    /// <returns>统计快照。</returns>
    public EnemyStats GetStats()
    {
        return new EnemyStats(
            activeCount,
            tierAMembers.Count,
            recordCount,
            tierADeniedTotal,
            tierSwitchTotal,
            hitWindowCount,
            corpsesHandedOver,
            proxies != null ? proxies.Length : 0);
    }

    /// <summary>在 Inspector 里右键本组件 →「输出怪物统计」。</summary>
    [ContextMenu("输出怪物统计")]
    private void LogStats()
    {
        EnemyStats s = GetStats();
        if (enableLogs) Debug.Log($"[{nameof(EnemyManager)}·统计] 存活 {s.ActiveCount}/{s.Capacity} · 档A {s.TierACount} · " +
                  $"本帧提交 {s.SubmitCount} · 档A欠配累计 {s.TierADeniedTotal} · 换档累计 {s.TierSwitchTotal} · " +
                  $"受击窗口 {s.HitWindowCount} · 已交割尸体 {s.CorpsesHandedOver}", this);
    }

    /// <summary>同类问题只报一次（与池模块、交互物管理器同一写法）。</summary>
    /// <param name="warned">该类问题的已报标志。</param>
    /// <param name="message">告警内容。</param>
    private void WarnOnce(ref bool warned, string message)
    {
        if (warned) return;
        warned = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(EnemyManager)}] {message}", this);
    }

    #endregion
}
