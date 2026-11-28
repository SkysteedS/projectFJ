using UnityEngine;

/// <summary>
/// 手雷爆炸的数据资产：弹片采样、距离衰减与脚本击飞。运行期由 <see cref="GrenadeBulletWork"/> 只读。
/// </summary>
[CreateAssetMenu(fileName = "GrenadeExplosionSettings",
                 menuName = "Weapon/Grenade Explosion Settings")]
public sealed class GrenadeExplosionSettings : ScriptableObject
{
    [Header("爆炸范围")]
    [Tooltip("仅用于 Scene 调试显示的 Fibonacci 球面射线数量；实际命中使用完整爆炸球，" +
             "不依赖这些射线是否穿过单位。")]
    [Range(1, 256)] public int shrapnelRayCount = 64;

    [Tooltip("爆炸球最大距离（米）：骨骼表面距离中心不超过它即命中，同时也是空间哈希范围粗筛半径。")]
    [Min(0.01f)] public float shrapnelRange = 8f;

    [Tooltip("爆炸球对骨骼命中形状的额外膨胀半径（米），与骨骼自身半径相加。")]
    [Min(0f)] public float shrapnelRadius = 0.04f;

    [Header("伤害与骨骼冲量（按命中距离线性衰减）")]
    [Tooltip("爆炸中心处的伤害")]
    [Min(0f)] public float damageAtCenter = 80f;
    [Tooltip("弹片最大距离处的伤害；中间值按距离线性插值")]
    [Min(0f)] public float damageAtEdge = 20f;
    [Tooltip("爆炸中心处的骨骼冲量（N·s）")]
    [Min(0f)] public float impulseAtCenter = 12f;
    [Tooltip("弹片最大距离处的骨骼冲量（N·s）；中间值按距离线性插值")]
    [Min(0f)] public float impulseAtEdge = 4f;

    [Header("脚本击飞（只作用于代理位移，不写导航速度）")]
    [Tooltip("爆炸中心处追加的水平位移距离（米）")]
    [Min(0f)] public float knockbackDistanceAtCenter = 4f;

    [Tooltip("爆炸边缘处追加的水平位移距离（米）")]
    [Min(0f)] public float knockbackDistanceAtEdge = 0.75f;

    [Tooltip("爆炸中心处抛物线抬升高度（米）")]
    [Min(0f)] public float knockbackLiftAtCenter = 1.5f;

    [Tooltip("爆炸边缘处抛物线抬升高度（米）")]
    [Min(0f)] public float knockbackLiftAtEdge = 0.2f;

    [Tooltip("一次击飞位移的持续时间（秒）")]
    [Min(0.01f)] public float knockbackDuration = 0.45f;

    [Header("调试")]
    [Tooltip("起爆时在 Scene 视图画出全部弹片射线 2 秒；只用于观察方向分布")]
    public bool drawShrapnelDebug = true;

    public bool IsValid =>
        shrapnelRayCount > 0 && shrapnelRange > 0f &&
        shrapnelRadius >= 0f && knockbackDuration > 0f;
}
