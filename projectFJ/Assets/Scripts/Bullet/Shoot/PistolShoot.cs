using UnityEngine;

/// <summary>
/// 手枪射击组件（身份叶）：只声明晃动形态。
/// 不抵肩武器 —— 没有肩膀吸收，后坐表现为**枪口上扬**，即绕枪根局部横轴（X）的旋转，
/// 不做沿枪管轴的位移（ShootDesign.md §7.3）。节奏 / 散布 / 后坐 / 幅度等数值见 ShootData 资产。
/// </summary>
public class PistolShoot : GunShoot
{
    /// <summary>本武器占用背包里的手枪弹药（`PlayerData`）。</summary>
    protected override PlayerHanding WeaponSlot => PlayerHanding.Pistol;

    protected override void GetShakeForm(ShootData data, out Vector3 offset, out Vector3 euler)
    {
        offset = Vector3.zero;                   // 手枪不做沿枪管轴的位移
        euler = data.shakeLocalEulerPerShot;     // 旋转通道（上扬）
    }
}
