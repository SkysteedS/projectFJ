using UnityEngine;

/// <summary>
/// 源格停驻信号的默认外部接收方：收到导航层信号后走现有死亡入口。
/// <para>
/// 本组件与导航后处理分离，后续波次 / 关卡系统可以替换它来增加名额、冷却或分组策略。
/// 真正尸体仍由 <see cref="EnemyManager.ProcessPendingKills"/> 下一帧统一交割。
/// </para>
/// </summary>
[DisallowMultipleComponent]
public sealed class EnemySourceStallKillSink : MonoBehaviour,
    IEnemySourceStallSink
{
    [SerializeField, Tooltip("执行死亡标记的怪物管理器；留空时从场景自动查找。")]
    private EnemyManager enemyManager;

    [SerializeField, Tooltip("关闭时仍接收信号，但不打死亡标记；便于调试。")]
    private bool enableSelfSacrifice = true;

    /// <summary>累计实际打出的自牺牲死亡标记数。</summary>
    public int SelfSacrificeCount { get; private set; }

    private void Awake()
    {
        if (enemyManager == null)
            enemyManager = FindObjectOfType<EnemyManager>();
    }

    /// <summary>把导航信号转换为现有 Kill 标记；不在这里处理尸体数据。</summary>
    public void OnEnemySourceStall(
        EnemyProxy proxy,
        int sourceCellId,
        string edgeBandId)
    {
        if (!enableSelfSacrifice ||
            enemyManager == null ||
            proxy == null ||
            !proxy.Alive ||
            proxy.KillPending)
            return;

        enemyManager.Kill(proxy);
        SelfSacrificeCount++;
    }
}
