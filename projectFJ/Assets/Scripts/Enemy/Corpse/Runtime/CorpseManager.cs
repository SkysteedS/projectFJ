using System.Collections.Generic;
using UnityEngine;

namespace EnemyCorpse
{
    /// <summary>
    /// 尸体侧唯一驱动者：接收怪物交接，操作 <see cref="CorpseProxy"/>，
    /// 把 Dying/Pool 两个逻辑数组交给 <see cref="CorpseRenderer"/> 提交。
    /// 这里的代理不持有 GameObject，也不直接碰 GPU buffer。
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(1110)]      // 晚于 EnemyManager(1000)，晚于渲染资源准备
    public class CorpseManager : MonoBehaviour, IEnemyCorpseSink
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 字段与生命周期

        [SerializeField] private CorpseRenderer corpseRenderer;
        [SerializeField] private float blendSeconds = 0.3f;
        [Tooltip("Hips 相对 Anchor 的垂直偏移（m）；可正可负。正值抬高，负值降低")]
        [SerializeField] private float hipsAnchorUpOffset = 0.2f;
        [Tooltip("最终落地朝向的相位数量与 +Z 垂直向下开关")]
        [SerializeField] private CorpseLandingSettings landingSettings;
        [Tooltip("场景侧尸体滚落规划器；留空时从本对象或场景自动查找")]
        [SerializeField] private CorpseRollPlanner rollPlanner;

        private readonly List<CorpseProxy> dying = new List<CorpseProxy>(64);
        private readonly List<CorpseProxy> pool = new List<CorpseProxy>(256);
        private readonly Stack<CorpseProxy> reusableProxies =
            new Stack<CorpseProxy>(64);
        private readonly List<Matrix4x4[]> startMatrixPool =
            new List<Matrix4x4[]>(64);
        private bool[] dyingSlotUsed;
        private int nextProxyId;

        public int DyingCount => dying.Count;
        public int PoolCount => pool.Count;
        public int CorpseCount => dying.Count + pool.Count;
        public bool Ready =>
            corpseRenderer != null &&
            corpseRenderer.Ready &&
            dyingSlotUsed != null;

        private void Awake()
        {
            if (corpseRenderer == null)
                Debug.LogError($"[{nameof(CorpseManager)}] 没有接 CorpseRenderer。", this);
            if (landingSettings == null)
            {
                landingSettings = ScriptableObject.CreateInstance<CorpseLandingSettings>();
                if (enableLogs) Debug.LogWarning($"[{nameof(CorpseManager)}] 未指定尸体落地设置，使用运行时默认值。", this);
            }
            if (rollPlanner == null)
                rollPlanner = GetComponent<CorpseRollPlanner>();
            if (rollPlanner == null)
                rollPlanner = FindObjectOfType<CorpseRollPlanner>();

            // CorpseRenderer 的执行顺序是 1100，本组件是 1110；到这里尸体静态资源
            // 与 GPU 绘制资源已经建好，可把槽位和代理池一次分配完。
            EnsureSlots();
        }

        #endregion

        #region 每帧推进与提交

        private void LateUpdate()
        {
            if (!Ready) return;
            EnsureSlots();
            AdvanceBlending(Time.deltaTime);
            AdvanceDyingAnchorPosition();
            AdvanceDyingHipsPosition();
            AdvanceHipsLandingRotation();
            SubmitFrame();
            FinalizeCompletedCorpses();
        }

        private void AdvanceBlending(float dt)
        {
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                // 交割帧先画 d=0；从下一帧开始推进，和 EnemyManager 的固定交割时机对齐。
                if (!p.BlendClockStarted)
                {
                    p.BlendClockStarted = true;
                    if (blendSeconds <= 0f) p.BlendD = 1f;
                    continue;
                }

                p.BlendAge += dt;
                p.BlendD = blendSeconds <= 0f
                    ? 1f
                    : Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(p.BlendAge / blendSeconds));
            }
        }

        private void AdvanceDyingHipsPosition()
        {
            // AnchorPosition 已由 AdvanceDyingAnchorPosition 推进到本帧目标。
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                Vector3 hipsTarget = p.AnchorPosition + Vector3.up * hipsAnchorUpOffset;
                p.HipsPosition = Vector3.Lerp(
                    p.InitialHipsPosition,
                    hipsTarget,
                    p.BlendD);
            }
        }

        private void AdvanceDyingAnchorPosition()
        {
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                if (p.RollPlan != null)
                    p.AnchorPosition = p.RollPlan.Sample(p.BlendD);
            }
        }

        private void AdvanceHipsLandingRotation()
        {
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy p = dying[i];
                p.HipsRotation = Quaternion.Slerp(
                    p.InitialHipsRotation,
                    p.LandingHipsRotation,
                    p.BlendD);
            }
        }

        private void SelectLandingRotation(CorpseProxy proxy)
        {
            int phaseCount = Mathf.Max(1, landingSettings.horizontalPhaseCount);
            int phase = Random.Range(0, phaseCount);
            float phaseDegrees = phase * (360f / phaseCount);
            Vector3 bodyAxis = Quaternion.AngleAxis(phaseDegrees, Vector3.up) * Vector3.forward;
            bool faceDown = landingSettings.allowFaceDown && Random.Range(0, 2) == 0;

            proxy.LandingPhase = phase;
            proxy.LandingFaceDown = faceDown;
            if (faceDown)
            {
                // +Z 垂直向下；+Y（身体纵轴）保持水平。
                proxy.LandingHipsRotation = Quaternion.LookRotation(Vector3.down, bodyAxis);
            }
            else
            {
                // +Y 与 +Z 都保持水平；+Z 朝身体侧面。
                Vector3 sideForward = Vector3.Cross(Vector3.up, bodyAxis).normalized;
                proxy.LandingHipsRotation = Quaternion.LookRotation(sideForward, bodyAxis);
            }
        }

        private void SubmitFrame()
        {
            corpseRenderer.PrepareCullFrustum();
            corpseRenderer.PrepareDyingStarts(dying);
            ReleasePreparedStartMatrices();
            corpseRenderer.DrawDying(dying);
            corpseRenderer.DrawPool(pool);
        }

        private void FinalizeCompletedCorpses()
        {
            // Dying 的这一帧已经提交；迁移只影响下一帧。
            for (int i = dying.Count - 1; i >= 0; i--)
            {
                CorpseProxy p = dying[i];
                if (p.BlendD < 1f) continue;
                dyingSlotUsed[p.DyingSlot] = false;
                p.Dying = false;
                p.DyingSlot = -1;
                if (p.RollPlan == null)
                {
                    p.Released = true;
                    dying.RemoveAt(i);
                    RecycleProxy(p);
                }
                else
                {
                    NotifyRampLanded(p);
                    ReleaseRollPlan(p);
                    p.Pool = true;
                    p.Retained = true;
                    pool.Add(p);
                    dying.RemoveAt(i);
                }
            }
        }

        #endregion

        #region 死亡交接

        public void TakeCorpse(in EnemyCorpseHandover handover)
        {
            if (!Ready)
            {
                if (enableLogs) Debug.LogWarning($"[{nameof(CorpseManager)}] 未就绪，丢弃尸体 {handover.UnitId}。", this);
                return;
            }

            EnsureSlots();
            CorpseProxy p = RentProxy();
            Matrix4x4[] startMatrices =
                handover.PoseSource == CorpsePoseSourceKind.BoneMatrices &&
                handover.BoneMatrices != null &&
                handover.BoneCount > 0
                    ? RentStartMatrices(handover.BoneCount)
                    : null;
            p.Reset(
                ++nextProxyId, in handover, SelectPoseId(),
                startMatrices);
            SelectLandingRotation(p);
            if (rollPlanner != null)
            {
                rollPlanner.TryPlanAndContribute(
                    p.UnitId, p.BodyType, p.AnchorPosition,
                    handover.SourceEdgeBandId,
                    out CorpseRollPlan rollPlan, out _);
                p.RollPlan = rollPlan;
            }

            int slot = FindFreeDyingSlot();
            if (slot >= 0)
            {
                p.Dying = true;
                p.DyingSlot = slot;
                dyingSlotUsed[slot] = true;
                dying.Add(p);
            }
            else if (p.RollPlan != null)
            {
                p.AnchorPosition = p.RollPlan.Sample(1f);
                p.HipsPosition =
                    p.AnchorPosition + Vector3.up * hipsAnchorUpOffset;
                NotifyRampLanded(p);
                ReleaseStartMatrixBuffer(p);
                ReleaseRollPlan(p);
                p.Pool = true;
                p.Retained = true;
                pool.Add(p);
            }
            else
            {
                // 非贡献尸体没有后续表现槽位时直接释放。
                p.Released = true;
                RecycleProxy(p);
            }
        }

        private void NotifyRampLanded(CorpseProxy proxy)
        {
            if (proxy == null || proxy.RollPlan == null ||
                proxy.RampLandingNotified)
                return;
            proxy.RampLandingNotified = true;
            if (rollPlanner != null)
                rollPlanner.NotifyCorpseLanded(proxy.RollPlan);
        }

        private int SelectPoseId()
        {
            return Random.Range(0, corpseRenderer.PoseCount);
        }

        #endregion

        #region 槽位辅助

        private void EnsureSlots()
        {
            if (dyingSlotUsed == null && corpseRenderer != null && corpseRenderer.Ready)
            {
                dyingSlotUsed = new bool[corpseRenderer.MaxDying];
                for (int i = 0; i < corpseRenderer.MaxDying; i++)
                {
                    reusableProxies.Push(new CorpseProxy());
                    startMatrixPool.Add(new Matrix4x4[corpseRenderer.BoneCount]);
                }
            }
        }

        private int FindFreeDyingSlot()
        {
            if (dyingSlotUsed == null) return -1;
            for (int i = 0; i < dyingSlotUsed.Length; i++)
                if (!dyingSlotUsed[i]) return i;
            return -1;
        }

        /// <summary>仅给基准 / 场景重置用：清空逻辑尸体列表，不碰 GPU 资源。</summary>
        public void ClearAllForBenchmark()
        {
            for (int i = 0; i < dying.Count; i++)
                RecycleProxy(dying[i]);
            for (int i = 0; i < pool.Count; i++)
                RecycleProxy(pool[i]);
            dying.Clear();
            pool.Clear();
            if (dyingSlotUsed != null)
                System.Array.Clear(dyingSlotUsed, 0, dyingSlotUsed.Length);
        }

        private CorpseProxy RentProxy()
        {
            return reusableProxies.Count > 0
                ? reusableProxies.Pop()
                : new CorpseProxy();
        }

        private void RecycleProxy(CorpseProxy proxy)
        {
            if (proxy == null) return;
            ReleaseStartMatrixBuffer(proxy);
            ReleaseRollPlan(proxy);
            proxy.ClearForReuse();
            reusableProxies.Push(proxy);
        }

        private Matrix4x4[] RentStartMatrices(int count)
        {
            if (count <= 0) return null;
            for (int i = startMatrixPool.Count - 1; i >= 0; i--)
            {
                Matrix4x4[] candidate = startMatrixPool[i];
                if (candidate == null || candidate.Length < count)
                    continue;
                int last = startMatrixPool.Count - 1;
                startMatrixPool[i] = startMatrixPool[last];
                startMatrixPool.RemoveAt(last);
                return candidate;
            }
            return new Matrix4x4[count];
        }

        private void ReleaseStartMatrixBuffer(CorpseProxy proxy)
        {
            Matrix4x4[] matrices = proxy.StartMatrices;
            proxy.StartMatrices = null;
            if (matrices == null) return;
            for (int i = 0; i < startMatrixPool.Count; i++)
            {
                if (!ReferenceEquals(startMatrixPool[i], matrices))
                    continue;
                return;
            }
            startMatrixPool.Add(matrices);
        }

        private void ReleasePreparedStartMatrices()
        {
            for (int i = 0; i < dying.Count; i++)
            {
                CorpseProxy proxy = dying[i];
                if (proxy.Prepared && proxy.StartMatrices != null)
                    ReleaseStartMatrixBuffer(proxy);
            }
        }

        private void ReleaseRollPlan(CorpseProxy proxy)
        {
            if (proxy.RollPlan == null) return;
            if (rollPlanner != null)
                rollPlanner.ReleasePlan(proxy.RollPlan);
            proxy.RollPlan = null;
        }

        #endregion
    }
}
