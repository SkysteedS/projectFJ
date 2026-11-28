using UnityEngine;
using Cinemachine;

/// <summary>
/// 相机后坐执行端（CinemachineExtension + ICameraRecoil）：挂在 StateDrivenCamera 所在对象
/// （"player camera"，与 StandbyOrientationSync 同对象）。
///
/// **上抬 = 逐帧写进瞄准 POV 的垂直轴**（不是给相机朝向叠外部偏移）。该轴的值就是相机俯仰角
/// （`CinemachinePOV` 用 `Quaternion.Euler(垂直轴, 水平轴, 0)` 定朝向，正 = 俯视，故上抬取负）：
/// - 上下限仍是 POV 轴自身的范围 —— **不随后坐漂移**（外部偏移方案会把"能看多高 / 多低"整段抬高）；
/// - 抬上去的角度 = 玩家当前的瞄准朝向，玩家把鼠标往下压就把它压回来 —— 压枪成立；
/// - 撞到轴的上下限就停（轴自身钳制），不会攒着"欠抬的量"事后再补。
///
/// **上抬速度由调用方参数算出，本组件没有可调项**：武器路径传入
/// `ShootData.recoilUpPerShot / shootInterval`；玩家受击路径由 `PlayerEnemyTarget`
/// 传入受击上抬量与反馈时长。速度 = 上抬角度 ÷ 时长。
///
/// **连发延续的是"上抬状态"、不是"待抬的量"**：每命中一发只把剩余上抬时长重置为一个射击间隔
/// （不累加角度）。所以连发时保持同一速度持续抬升；停火后最多再抬一个间隔即停 —— 想压枪随时压得住。
///
/// **roll（表现）**：开火瞬间取本发幅度，在一个射击间隔内线性回落到 0（逐发脉冲、不累积）；
/// 绕 forward 自转、forward 不变。施加点在父机（StateDrivenCamera）Finalize 阶段对朝向做相机局部后乘，
/// 并强制排到扩展列表末尾 —— 否则 StandbyOrientationSync 混合期的 DeRoll 会把 roll 剥掉（ShootDesign.md §7.4）。
///
/// 传导：瞄准状态每帧从主相机 forward 推导瞄点 / 轴点旋转 / 双手目标（ShootDesign.md §7.5），
/// 所以写进 POV 轴的角度会照常传导到弹道 —— 这是后坐唯一的真实传导路径。
/// 玩家受击反馈复用同一接口，只提交受击侧的上抬角度、反馈时长与 roll，不读取武器数据。
/// </summary>
public class CameraRecoil : CinemachineExtension, ICameraRecoil
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 结构常量
    /// <summary>角度 / 时间视为 0 的阈值（° / s）：防除零与"看似没动"的浮点尾巴。</summary>
    const float EffectEpsilon = 1e-4f;
    #endregion

    #region 组件字段（只有调试开关；后坐数值全部由调用方传入）
    [Header("调试")]
    [Tooltip("输出每次后坐与停火时的读数（上抬速度 = 上抬角度 ÷ 调用方传入时长）")]
    public bool logRecoil = false;
    #endregion

    #region 运行期引用（Awake 一次性解析；运行期回调不做物体/路径查询）
    CinemachineStateDrivenCamera stateDriven;
    CinemachineBrain brain;
    CinemachineVirtualCamera aimVcam;
    CinemachinePOV aimPov;
    #endregion

    #region 运行期后坐状态（上抬 Idle / Rising；roll 逐发脉冲）
    float riseSpeed;        // 上抬角速度（°/s）= 每发角度 ÷ 射击间隔（每命中一发写入）
    float riseRemaining;    // 本发上抬剩余时长（s）：每命中一发重置为一个射击间隔
    bool rising;            // true = 上抬推进中（停火后最多再持续一个射击间隔）

    float rollStart;        // 本发 roll 起始幅度（°，带符号）
    float rollOffset;       // 当前 roll（°）
    float rollRemaining;    // roll 回落剩余时长（s）
    float rollDuration;     // 本次 roll 回落总时长（s）= 射击间隔
    #endregion

    #region 生命周期（Awake / Start：解析引用、收集瞄准相机、固定扩展顺序）
    protected override void Awake()
    {
        // 必须调用基类：CinemachineExtension.Awake 执行 ConnectToVcam(true)（把本扩展注册进 vcam 的
        // 扩展列表）。若遮蔽基类实现，PostPipelineStageCallback 永远不会被调用。
        base.Awake();

        stateDriven = GetComponent<CinemachineStateDrivenCamera>();
        brain = Camera.main != null ? Camera.main.GetComponent<CinemachineBrain>() : null;
        if (stateDriven == null || brain == null)
        {
            if (enableLogs) Debug.LogWarning($"[CameraRecoil] 引用解析不完整（stateDriven={stateDriven}、brain={brain}）：" +
                             "相机后坐已禁用（需挂在 StateDrivenCamera 所在对象上）。", this);
            return;
        }

        FindAimPov();
        EnforceExtensionOrder();
    }

    void Start()
    {
        // Awake 阶段各扩展的注册顺序取决于组件顺序，而 Start 在所有 Awake 之后：
        // 这里再排一次，确保 Finalize 的先后稳定（只排一次，运行期不再动扩展列表）。
        if (stateDriven != null) EnforceExtensionOrder();
    }

    /// <summary>一次性解析瞄准相机形态：上抬要写的就是它的 POV 垂直轴（与 StandbyOrientationSync 同一口径）。</summary>
    void FindAimPov()
    {
        foreach (var vcam in stateDriven.GetComponentsInChildren<CinemachineVirtualCameraBase>(true))
        {
            if (vcam is CinemachineVirtualCamera vc)
            {
                var pov = vc.GetCinemachineComponent<CinemachinePOV>();
                if (pov != null)
                {
                    aimVcam = vc;
                    aimPov = pov;
                    break;
                }
            }
        }

        if (aimPov == null)
            if (enableLogs) Debug.LogWarning("[CameraRecoil] 未在 StateDrivenCamera 下找到带 CinemachinePOV 的瞄准相机：" +
                             "上抬不会生效（roll 仍可用）。", this);
    }

    /// <summary>
    /// 把本扩展排到扩展列表末尾：CinemachineVirtualCameraBase.AddExtension 会先移除再加，所以
    /// AddExtension 等价于"移到末尾"。先后次序 = Finalize 回调次序（见 mExtensions 的遍历）：
    /// 必须让 StandbyOrientationSync 先跑（它的混合期 DeRoll 只保留 yaw/pitch），否则本组件的 roll 会被剥掉。
    /// </summary>
    void EnforceExtensionOrder()
    {
        var sync = stateDriven.GetComponent<StandbyOrientationSync>();
        if (sync != null)
        {
            stateDriven.RemoveExtension(sync);
            stateDriven.AddExtension(sync);   // 先把它排到末尾（StandbyOrientationSync 内部不做顺序假设）
        }
        stateDriven.RemoveExtension(this);
        stateDriven.AddExtension(this);       // 再把自己排到它之后
    }
    #endregion

    #region 后坐推进（ICameraRecoil 实现 + 每帧推进：每发只改"状态"，施加在 Update）
    /// <summary>
    /// 命中一发：按"每发角度 ÷ 射击间隔"进入 / 延续上抬推进，并重启 roll 脉冲。
    /// 连续开火只重置剩余时长（延续上抬状态），**不累加角度** —— 否则停火后还会把攒下的量补完，压枪就失去意义。
    /// </summary>
    public void AddRecoil(float upDeg, float intervalSeconds, float rollDeg)
    {
        if (intervalSeconds <= EffectEpsilon)
        {
            if (upDeg > 0f || rollDeg != 0f)
                if (enableLogs) Debug.LogWarning($"[CameraRecoil] 射击间隔为 {intervalSeconds}（ShootData.shootInterval 未配？）：" +
                                 "本发后坐跳过 —— 上抬速度与 roll 回落时长都由它推算。", this);
            return;
        }

        if (upDeg > 0f)
        {
            riseSpeed = upDeg / intervalSeconds;
            riseRemaining = intervalSeconds;
            rising = true;
        }

        if (rollDeg != 0f)
        {
            rollStart = rollDeg;
            rollOffset = rollDeg;
            rollDuration = intervalSeconds;
            rollRemaining = intervalSeconds;
        }

        if (logRecoil)
            if (enableLogs) Debug.Log($"[CameraRecoil] 命中一发：上抬 {upDeg:F2}° / {intervalSeconds:F3}s" +
                      $"（速度 {riseSpeed:F1}°/s，剩余 {riseRemaining:F3}s）" +
                      $" roll {rollDeg:F2}° / {intervalSeconds:F3}s", this);
    }

    /// <summary>停止后坐推进（退出瞄准 / 切枪）：结束上抬状态、清掉 roll；已抬上去的角度留在瞄准轴上（玩家压枪）。</summary>
    public void StopRecoil()
    {
        if (logRecoil && (rising || rollOffset != 0f))
            if (enableLogs) Debug.Log($"[CameraRecoil] 停止推进：结束上抬（剩余 {riseRemaining:F3}s）、roll 归零", this);

        rising = false;
        riseRemaining = 0f;
        rollStart = 0f;
        rollOffset = 0f;
        rollRemaining = 0f;
    }

    /// <summary>
    /// 每帧推进：上抬 = 把"速度 × 帧时长"逐帧写进瞄准 POV 垂直轴（越界由轴自身钳制到其上下限）；
    /// roll = 一个射击间隔内线性回落到 0。
    /// 上抬只在瞄准相机 live 时推进：standby 时该轴由 StandbyOrientationSync 从 live 相机回写，抢写会互相覆盖。
    /// </summary>
    void Update()
    {
        float dt = Time.deltaTime;

        if (rising)
        {
            if (aimPov != null && aimVcam != null && brain != null && brain.IsLive(aimVcam))
            {
                float step = riseSpeed * Mathf.Min(dt, riseRemaining);   // 不越过本发上抬时长（低帧率下不多抬）
                aimPov.m_VerticalAxis.Value -= step;                     // 轴值 = 相机俯仰（正 = 俯视）：上抬取负
                riseRemaining = Mathf.Max(0f, riseRemaining - dt);
                if (riseRemaining <= 0f) rising = false;
            }
            else
            {
                // 不在瞄准（退出 / 切枪）：立即结束推进 —— 已写进轴的角度保留（那就是玩家现在的瞄准朝向）
                rising = false;
                riseRemaining = 0f;
            }
        }

        if (rollRemaining > 0f)
        {
            rollRemaining = Mathf.Max(0f, rollRemaining - dt);
            rollOffset = rollDuration > EffectEpsilon ? rollStart * (rollRemaining / rollDuration) : 0f;
        }
    }
    #endregion

    #region 相机施加（Cinemachine 管线 Finalize：roll 后乘；上抬走 POV 轴，不经这里）
    /// <summary>
    /// roll 的施加点：父机（StateDrivenCamera）自身 Finalize 之后的最终朝向，做相机局部后乘
    /// （绕 forward 自转、forward 不变）。上抬不走这里 —— 它写 POV 轴（见类注释）。
    /// 过滤 vcam != stateDriven：InvokePostPipelineStageCallback 会向层级上方传播（子相机 / FreeLook 的 rigs
    /// 的管线回调都会进来），只有父机自身的状态是本组件要改的那一份。
    /// </summary>
    protected override void PostPipelineStageCallback(
        CinemachineVirtualCameraBase vcam,
        CinemachineCore.Stage stage,
        ref CameraState state,
        float deltaTime)
    {
        if (stage != CinemachineCore.Stage.Finalize) return;
        if (stateDriven == null || brain == null || vcam != stateDriven) return;
        if (!brain.IsLive(stateDriven)) return;
        if (Mathf.Abs(rollOffset) < EffectEpsilon) return;

        state.RawOrientation *= Quaternion.Euler(0f, 0f, rollOffset);
    }
    #endregion
}
