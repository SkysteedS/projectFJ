using UnityEngine;

/// <summary>
/// 玩家真实能源参数：持有能源的自动流失速率。
///
/// 本次获得的能源总量由 <see cref="PlayerData.TotalEnergy"/> 在接收时记录；
/// 当前剩余能源由 <see cref="PlayerData.Energy"/> 保存。
/// </summary>
[CreateAssetMenu(
    fileName = "PlayerEnergySettings",
    menuName = "Player/Energy Settings")]
public sealed class PlayerEnergySettings : ScriptableObject
{
    [Header("测试初值")]
    [Tooltip("Play 开始时玩家携带的真实能源；接收新能源后会被接收值覆盖")]
    [Min(0f)] public float initialEnergy = 1f;

    [Tooltip("Play 开始时本次能源条总量；接收新能源后会被接收值覆盖")]
    [Min(0f)] public float initialTotalEnergy = 10f;

    [Header("运行时")]
    [Tooltip("玩家持有能源时每秒流失的数量")]
    [Min(0f)] public float energyDecayPerSecond = 1f;

    private void OnValidate()
    {
        initialEnergy = Mathf.Max(0f, initialEnergy);
        initialTotalEnergy = Mathf.Max(0f, initialTotalEnergy);
        energyDecayPerSecond = Mathf.Max(0f, energyDecayPerSecond);
    }
}
