using UnityEngine;

/// <summary>
/// 步枪射击组件（身份叶）：只声明晃动形态。
/// 抵肩武器 —— 后坐力被肩膀抑制，表现只剩**沿枪管轴（枪根局部 Z）的前后位移**，不做上扬旋转
/// （ShootDesign.md §7.3）。节奏 / 散布 / 后坐 / 幅度等数值见 ShootData 资产。
/// </summary>
public class RifleShoot : GunShoot
{
    /// <summary>本武器占用背包里的步枪弹药（`PlayerData`）。</summary>
    protected override PlayerHanding WeaponSlot => PlayerHanding.Rifle;

    protected override void GetShakeForm(ShootData data, out Vector3 offset, out Vector3 euler)
    {
        offset = data.shakeLocalOffsetPerShot;   // 位移通道（步枪）
        euler = Vector3.zero;                    // 步枪不做枪口上扬
    }
}
