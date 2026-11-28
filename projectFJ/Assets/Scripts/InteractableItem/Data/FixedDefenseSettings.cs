using UnityEngine;

/// <summary>
/// 固定防御设施共享数值资产：耐久上限、停用恢复速率与每次开火的耐久损耗。
/// 当前生命值是运行时状态，存在 <see cref="FixedDefenseWork"/> 内，不写回本资产。
/// </summary>
[CreateAssetMenu(fileName = "FixedDefenseSettings", menuName = "FixedDefense/Fixed Defense Settings")]
public sealed class FixedDefenseSettings : ScriptableObject
{
    [Header("耐久")]
    [Tooltip("最大生命值；固定防御设施放到场景时以它初始化当前生命值")]
    [Min(0.01f)] public float maxHealth = 1000f;

    [Tooltip("停用恢复速率（生命值 / 秒）；只在 Unready 生效，满血后仍需通过可选中继器能源门槛")]
    [Min(0f)] public float healthRecoveryPerSecond = 100f;

    [Tooltip("每次成功发射消耗的耐久；耐久归零时进入 Unready 休眠")]
    [Min(0f)] public float durabilityCostPerShot = 1f;

    [Header("受损烟雾")]
    [Tooltip("生命值降到 0 时的最大烟雾发射率（粒子 / 秒）；满血时停止发射")]
    [Min(0f)] public float maxSmokeEmissionRate = 60f;

    [Tooltip("灰黑烟雾占总发射量的比例；其余为红色。默认 0.3 = 30% 灰黑、70% 红色")]
    [Range(0f, 1f)] public float graySmokeFraction = 0.3f;

    private void OnValidate()
    {
        maxHealth = Mathf.Max(0.01f, maxHealth);
        healthRecoveryPerSecond = Mathf.Max(0f, healthRecoveryPerSecond);
        durabilityCostPerShot = Mathf.Max(0f, durabilityCostPerShot);
        maxSmokeEmissionRate = Mathf.Max(0f, maxSmokeEmissionRate);
        graySmokeFraction = Mathf.Clamp01(graySmokeFraction);
    }
}
