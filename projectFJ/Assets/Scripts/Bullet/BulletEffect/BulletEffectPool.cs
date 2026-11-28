using UnityEngine;

/// <summary>
/// 枪口 / 命中特效池：池元素是 <see cref="BulletEffectWork"/>。
/// - 取用时先停播清空，确保从确定的空状态开始；
/// - 归还前统一 StopAndClear，无论调用方是否记得停播；
/// - 其余容量、预热、清池与报丧逻辑全部继承 <see cref="PoolBase{T}"/>。
/// </summary>
public sealed class BulletEffectPool : PoolBase<BulletEffectWork>
{
    protected override void OnGetInstance(BulletEffectWork instance)
    {
        if (instance != null) instance.StopAndClear();
        base.OnGetInstance(instance);
    }

    protected override void OnReleaseInstance(BulletEffectWork instance)
    {
        if (instance != null) instance.StopAndClear();
        base.OnReleaseInstance(instance);
    }
}
