using UnityEngine;

/// <summary>
/// 池元素的借用状态（由池写入、元素只存，见 [PoolDesign.md](PoolDesign.md) §4.7.1）。
/// </summary>
public enum PooledState
{
    /// <summary>闲置：在池内等待借出（含刚创建、尚未被取出的实例）。</summary>
    Idle,

    /// <summary>在外：已借出、尚未归还。</summary>
    Active,
}

/// <summary>
/// 被池化元素契约（见 [PoolDesign.md](PoolDesign.md) §4.1 / §4.7）：
/// - 宿主引用缓存：实例创建后由池调用一次，之后池的钩子与元素自身都经缓存取用，不再走
///   Component.transform / Component.gameObject 的原生查询与托管包装器解析
/// - 两项"池写元素存"的生命周期信息：OwnPool（发牌的池）与 State（借用状态），元素不解释它们
/// - 报丧：元素在自己的 OnDestroy 里转发一次 DestroyClaim，校验与限制都在默认实现里
///
/// 元素类的固定写法（每个元素类各写一遍，接口无法代劳）：
/// <code>
/// public IPool OwnPool { get; set; }          // 池写入，业务不得修改
/// public PooledState State { get; set; }      // 池写入，业务不得修改
///
/// private void OnDestroy() => ((IPooledElement)this).DestroyClaim();
/// //                        ^ 必须转成接口类型调用：默认接口成员不是实现类的成员，
/// //                          直接写 DestroyClaim() 编译不过（CS0103）
/// </code>
/// 实现示例见 [BulletWork.cs](../Bullet/BulletWork/BulletWork.cs)。
/// </summary>
public interface IPooledElement
{
    #region 宿主引用缓存

    /// <summary>由池在实例创建后调用一次：缓存宿主引用（重复调用无副作用）。</summary>
    void CacheHostReferences();

    /// <summary>自缓存的宿主 Transform；在 CacheHostReferences 之后有效。</summary>
    Transform CachedTransform { get; }

    /// <summary>自缓存的宿主 GameObject；在 CacheHostReferences 之后有效。</summary>
    GameObject CachedGameObject { get; }

    #endregion

    #region 池写元素存的生命周期信息

    /// <summary>
    /// 所属池——记的是"发牌的池"，不是当前的借用方（武器 / 特效调用方）：
    /// 借用方在实例被销毁时帮不上忙，而池需要在那一刻修账目。创建时由池写入一次，池的唯一销毁
    /// 出口会置回 null 表示脱钩。业务不得修改；null 即"已脱离池管理"。
    /// 类型用 IPool 而非具体池类：元素不需要知道自己属于哪个泛型池，能调用报丧方法就够。
    /// </summary>
    IPool OwnPool { get; set; }

    /// <summary>
    /// 当前借用状态：借出时由池置 Active、归还后置 Idle。池靠它决定报丧时减哪个计数、
    /// 以及识别重复归还等误用；
    /// 业务不得修改。
    /// </summary>
    PooledState State { get; set; }

    #endregion

    #region 报丧（默认实现）

    /// <summary>
    /// 报丧：实例被销毁时向池修正账目。<b>必须在 OnDestroy 内调用</b>。
    ///
    /// **默认实现**（C# 8 默认接口成员）：校验与限制全部写死在这里，实现类不用也不能自己再实现
    /// 一套。三条限制（见 [PoolDesign.md](PoolDesign.md) §4.7.1）：
    /// - 已被池脱钩（OwnPool == null）→ 不上报，否则会把池自己发起的销毁误判成违规
    /// - 不是借出中（State != Active，闲置尸体）→ 不上报，账目由取用 / 收缩路径剔除
    /// - 先脱钩再上报 → 重复调用不会再减一次账目
    ///
    /// 只能通过接口类型调用，所以元素里固定写成 <c>((IPooledElement)this).DestroyClaim()</c>。
    /// </summary>
    void DestroyClaim()
    {
        if (OwnPool == null || State != PooledState.Active) return;

        IPool pool = OwnPool;
        OwnPool = null;                          // 先脱钩再上报：重复调用不会重复减账目
        pool.InstanceDestroyedOnActive(this);    // 只调池的托管方法，不碰任何原生成员
    }

    #endregion
}
