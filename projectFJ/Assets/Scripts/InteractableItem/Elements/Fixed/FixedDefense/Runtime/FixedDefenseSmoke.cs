using UnityEngine;

/// <summary>
/// 驱动机枪塔受损烟柱。发射密度与剩余生命百分比反向变化：
/// 满血为 0，生命越低越接近 <see cref="FixedDefenseSettings.maxSmokeEmissionRate"/>。
/// </summary>
[DisallowMultipleComponent]
public sealed class FixedDefenseSmoke : MonoBehaviour
{
    [SerializeField] private FixedDefenseWork defenseWork;
    [SerializeField] private ParticleSystem redSmokeSystem;
    [SerializeField] private ParticleSystem graySmokeSystem;

    private void Awake()
    {
        CacheReferences();
    }

    private void Update()
    {
        CacheReferences();
        if (defenseWork == null || defenseWork.Settings == null)
            return;

        float maxHealth = defenseWork.MaxHealth;
        float healthRatio = maxHealth > 0f
            ? Mathf.Clamp01(defenseWork.CurrentHealth / maxHealth)
            : 0f;
        bool fullHealth = healthRatio >= 0.9995f;
        float totalEmissionRate = fullHealth
            ? 0f
            : defenseWork.Settings.maxSmokeEmissionRate * (1f - healthRatio);
        float grayRate = totalEmissionRate * defenseWork.Settings.graySmokeFraction;
        float redRate = totalEmissionRate - grayRate;

        SetEmissionRate(redSmokeSystem, redRate);
        SetEmissionRate(graySmokeSystem, grayRate);
    }

    private static void SetEmissionRate(ParticleSystem smoke, float emissionRate)
    {
        if (smoke == null) return;

        ParticleSystem.EmissionModule emission = smoke.emission;
        emission.rateOverTime = emissionRate;
    }

    private void CacheReferences()
    {
        if (defenseWork == null) defenseWork = GetComponent<FixedDefenseWork>();
        if (redSmokeSystem == null || graySmokeSystem == null)
        {
            ParticleSystem[] systems = GetComponentsInChildren<ParticleSystem>(true);
            if (systems.Length > 0 && redSmokeSystem == null) redSmokeSystem = systems[0];
            if (systems.Length > 1 && graySmokeSystem == null) graySmokeSystem = systems[1];
        }
    }
}
