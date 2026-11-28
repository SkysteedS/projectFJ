using UnityEngine;

/// <summary>
/// 最简生成物发射器（**验证用**）：每隔 <see cref="intervalSeconds"/> 从编号列表里随机取一个编号，
/// 沿"本组件朝向抬起 <see cref="launchAngleDegrees"/> 度"的斜上方，以 <see cref="speed"/> 射出一具
/// （见 [InteractableDesign.md](../Docs/InteractableDesign.md) §13.1 的生成路径）。
///
/// 它只做一件事：拼一个 <see cref="InteractableSpawnRequest"/> 交给
/// [InteractableManager](InteractableManager.cs)。编号 → 池的换算、借池、领养、调度都在管理器那边，
/// 所以这里既不需要持池、也不需要持预制体。
///
/// 抬起角作为参数是必需的（"斜向上"总得有个角度）；重力与速度按需求做成参数。
/// 补给数量（`amount`）也在这里给：**交互物自己不配数量**，同一编号在掉落 / 奖励两种场合可以给不同的量。
/// **重力只作用于脚本飞行段**：交接给刚体之后走的是 `Physics.gravity`，
/// 所以把这里配成与 `Physics.gravity` 不一致时，交接那一帧速度会有一次跳变（交互物那边会告警一次）。
/// </summary>
public class InteractableSpawner : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 可调参数（Inspector）

    [Header("目标")]
    [Tooltip("场景里的交互物管理器：编号 → 池 的换算在它那边")]
    [SerializeField] private InteractableManager manager;

    [Header("编号")]
    [Tooltip("每次发射从这里面随机取一个编号（编号在 InteractableRegistry 资产里配）")]
    [SerializeField] private string[] ids;

    [Header("节奏")]
    [Tooltip("发射间隔（s）：每隔这么久射出一具；<= 0 视为关闭")]
    [SerializeField] private float intervalSeconds = 1f;

    [Header("补给")]
    [Tooltip("每次生成带上的补充数量：血量按点、弹药按发（浮点，投递方按发四舍五入）")]
    [SerializeField] private float amount = 1f;

    [Header("发射参数")]
    [Tooltip("出射速度（m/s）")]
    [SerializeField] private float speed = 6f;

    [Tooltip("抬起角（度）：沿本组件 forward 向上抬这么多度（90 = 正上方）")]
    [Range(0f, 90f)]
    [SerializeField] private float launchAngleDegrees = 45f;

    [Tooltip("飞行段重力（m/s²）：应与 Physics.gravity 保持一致，否则交接到刚体那一帧速度会跳变")]
    [SerializeField] private Vector3 gravity = new Vector3(0f, -9.81f, 0f);

    [Header("调试")]
    [Tooltip("开：每次发射打印编号与出射速度")]
    [SerializeField] private bool logDebug = true;

    #endregion

    #region 本组件状态

    float timer;              // 距下一次发射的累计时长（s）
    bool warnedNoManager;
    bool warnedNoIds;

    #endregion

    #region 每帧节奏

    void Update()
    {
        if (intervalSeconds <= 0f) return;

        timer += Time.deltaTime;
        if (timer < intervalSeconds) return;

        timer -= intervalSeconds;   // 扣掉一个周期而不是清零：低帧率下节奏不会被拖长
        SpawnOne();
    }

    #endregion

    #region 发射

    /// <summary>
    /// 射出一具：随机取编号 → 拼请求 → 交给管理器。
    /// 朝向取"本组件 forward 抬起 launchAngleDegrees"，出射速度 = 该方向 × speed。
    /// </summary>
    void SpawnOne()
    {
        if (manager == null)
        {
            if (!warnedNoManager)
            {
                warnedNoManager = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(InteractableSpawner)}] 未指派 InteractableManager：本发射器不工作。", this);
            }
            return;
        }

        if (ids == null || ids.Length == 0)
        {
            if (!warnedNoIds)
            {
                warnedNoIds = true;
                if (enableLogs) Debug.LogWarning($"[{nameof(InteractableSpawner)}] 编号列表为空：本发射器不工作。", this);
            }
            return;
        }

        string id = ids[Random.Range(0, ids.Length)];

        // 绕本地 X 轴负向转 = 抬头（Unity 里正向绕 X 是低头）：朝向与出射速度取同一个旋转，
        // 于是生成物的"正面"朝的就是它飞出去的方向。
        Quaternion aim = transform.rotation * Quaternion.AngleAxis(-launchAngleDegrees, Vector3.right);
        Vector3 initialVelocity = aim * Vector3.forward * speed;

        InteractableSpawnRequest request = new InteractableSpawnRequest(
            id, amount, transform.position, aim, initialVelocity, gravity);

        manager.Launch(in request);

        if (logDebug)
        {
            if (enableLogs) Debug.Log($"[{nameof(InteractableSpawner)}] 发射「{id}」：速度 {initialVelocity.magnitude:F1} m/s、" +
                      $"方向 {initialVelocity.normalized}、重力 {gravity}、补给数量 {amount}", this);
        }
    }

    #endregion
}
