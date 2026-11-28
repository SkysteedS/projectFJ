using UnityEngine;

/// <summary>尸体最终落地朝向的随机规则。</summary>
[CreateAssetMenu(fileName = "CorpseLandingSettings", menuName = "Enemy/尸体落地设置", order = 20)]
public class CorpseLandingSettings : ScriptableObject
{
    [Tooltip("水平落地时身体纵轴绕世界 Y 轴的等分相位数")]
    [Min(1)] public int horizontalPhaseCount = 16;

    [Tooltip("启用后可在 +Z 垂直向下与 +Z 水平侧躺之间各 50% 随机；关闭后只生成侧躺")]
    public bool allowFaceDown = true;
}
