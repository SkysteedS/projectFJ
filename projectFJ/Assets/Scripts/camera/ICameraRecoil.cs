/// <summary>
/// 相机后坐执行口（ShootDesign.md §7.4 / §7.5）：瞄准状态把每发后坐参数交给相机侧执行端，
/// 由相机侧决定怎么施加（上抬怎么推进、roll 怎么回落）；武器侧只给数值，不碰相机。
/// 实现者：CameraRecoil（CinemachineExtension，挂在 StateDrivenCamera 所在对象）。
/// 状态类经 PlayerContext.CameraRecoil 调用；场景未装配时该槽为空，调用方空判断跳过。
/// </summary>
public interface ICameraRecoil
{
    /// <summary>
    /// 命中一发：按"每发角度 ÷ 射击间隔"进入上抬推进，并按本发幅度重启 roll 脉冲。
    /// 只记录"上抬状态"，不瞬间改相机朝向 —— 上抬由实现者每帧匀速写进瞄准 POV 轴。
    /// </summary>
    /// <param name="upDeg">本发上抬角度（°，正 = 相机上抬 → 瞄点抬高）；≤0 不进入上抬</param>
    /// <param name="intervalSeconds">本武器的射击间隔（s）：即本发上抬时长与 roll 回落时长（ShootData.shootInterval）</param>
    /// <param name="rollDeg">本发 roll 幅度（°，带符号；左右交替由武器侧逐发取反给出）</param>
    void AddRecoil(float upDeg, float intervalSeconds, float rollDeg);

    /// <summary>
    /// 停止后坐推进（退出瞄准 / 切枪时由状态类调用）：结束上抬状态、清掉 roll 表现。
    /// **不回收已经抬上去的角度** —— 那部分已经写进瞄准轴，就是玩家当前的瞄准朝向，由玩家压枪修正。
    /// </summary>
    void StopRecoil();
}
