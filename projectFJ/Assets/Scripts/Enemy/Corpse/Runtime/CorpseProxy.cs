using UnityEngine;

namespace EnemyCorpse
{
    /// <summary>
    /// 尸体代理（纯 C#，不挂 GameObject）：
    /// 持有位移参考 Anchor、尸体中心/视觉根 Hips、姿态选择、Dying/Pool 状态和 A 档起点矩阵。
    /// DyingSlot 由管理器分配，CorpseRenderer 只把它映射到 GPU 槽位；管理器只改这里的逻辑状态。
    /// </summary>
    public sealed class CorpseProxy
    {
        #region 身份与根变换

        public int Id;
        public int UnitId;
        public int BodyType;
        public int PoseId;

        /// <summary>位移/路径位置的唯一逻辑参考；不承担尸体视觉中心的旋转。</summary>
        public Vector3 AnchorPosition;

        /// <summary>交割时的模型朝向快照，仅供路径或诊断；滚转不由 Anchor 驱动。</summary>
        public float AnchorYaw;

        /// <summary>尸体中心位置；只随位移变化，不参与 Anchor 的路径语义。</summary>
        public Vector3 HipsPosition;

        /// <summary>交割时的 Hips 世界位置；Dying 期间向 Anchor 收敛。</summary>
        public Vector3 InitialHipsPosition;

        /// <summary>Hips 当前完整世界旋转；Dying/Pool 共用，滚转只改这里。</summary>
        public Quaternion HipsRotation;

        /// <summary>交割时的 Hips 世界旋转；Dying 旋转插值的起点。</summary>
        public Quaternion InitialHipsRotation;

        /// <summary>本具尸体随机选定的最终 Hips 落地旋转。</summary>
        public Quaternion LandingHipsRotation;

        /// <summary>最终朝向是否为 +Z 垂直向下。</summary>
        public bool LandingFaceDown;

        /// <summary>最终朝向使用的配置化水平相位编号（当前资产配置为 16）。</summary>
        public int LandingPhase;

        /// <summary>由独立 Hips 位置与旋转派生的视觉根矩阵。</summary>
        public Matrix4x4 HipsWorld =>
            Matrix4x4.TRS(HipsPosition, HipsRotation, Vector3.one);

        #endregion

        #region 起点载荷与 Dying/Pool 状态

        public EnemySubmitRecord Record;
        public CorpsePoseSourceKind StartSource;
        public Matrix4x4[] StartMatrices;
        public int BoneCount;
        public bool Prepared;

        public bool Dying;
        public bool Pool;
        public int DyingSlot = -1;

        public float BlendAge;
        public float BlendD;
        public bool BlendClockStarted;
        public bool Retained;
        public bool Released;
        public CorpseRollPlan RollPlan;
        public bool RampLandingNotified;

        #endregion

        #region 重置

        public void Reset(
            int id,
            in EnemyCorpseHandover handover,
            int poseId,
            Matrix4x4[] reusableStartMatrices)
        {
            Id = id;
            UnitId = handover.UnitId;
            BodyType = handover.BodyType;
            PoseId = poseId;

            AnchorPosition = handover.Position;
            Vector3 forward = handover.Rotation * Vector3.forward;
            AnchorYaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            HipsPosition = new Vector3(
                handover.HipsWorld.m03,
                handover.HipsWorld.m13,
                handover.HipsWorld.m23);
            InitialHipsPosition = HipsPosition;
            HipsRotation = handover.HipsWorld.rotation;
            InitialHipsRotation = HipsRotation;

            Record = handover.Record;
            StartSource = handover.PoseSource;
            BoneCount = handover.BoneCount;
            Prepared = false;
            StartMatrices = null;

            Dying = false;
            Pool = false;
            DyingSlot = -1;
            BlendAge = 0f;
            BlendD = 0f;
            BlendClockStarted = false;
            Retained = false;
            Released = false;
            RollPlan = null;
            RampLandingNotified = false;

            if (handover.PoseSource == CorpsePoseSourceKind.BoneMatrices &&
                handover.BoneMatrices != null && handover.BoneCount > 0)
            {
                StartMatrices =
                    reusableStartMatrices != null &&
                    reusableStartMatrices.Length >= handover.BoneCount
                        ? reusableStartMatrices
                        : new Matrix4x4[handover.BoneCount];
                System.Array.Copy(handover.BoneMatrices, StartMatrices, handover.BoneCount);
            }
            else if (handover.PoseSource == CorpsePoseSourceKind.BoneMatrices)
            {
                // A 快照缺失时只能降级成 record 起点，避免渲染空矩阵。
                StartSource = CorpsePoseSourceKind.GpuTable;
            }
        }

        /// <summary>清理代理的可变引用，供非留存尸体回收后复用。</summary>
        public void ClearForReuse()
        {
            Record = default;
            StartSource = CorpsePoseSourceKind.GpuTable;
            StartMatrices = null;
            BoneCount = 0;
            Prepared = false;
            Dying = false;
            Pool = false;
            DyingSlot = -1;
            BlendAge = 0f;
            BlendD = 0f;
            BlendClockStarted = false;
            Retained = false;
            Released = false;
            RollPlan = null;
            RampLandingNotified = false;
        }

        #endregion
    }
}
