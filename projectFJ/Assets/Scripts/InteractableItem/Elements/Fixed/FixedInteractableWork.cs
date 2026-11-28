/// <summary>
/// 固定交互物共同基类：统一场景常驻对象的生命周期、通用可交互检测与每帧调度。
///
/// 适用对象由 `InteractableManager.fixedInteractables` 或 `RegisterFixed` 纳入存活集合：
/// 炮塔、中继器等对象不借池、不领养、不归还，只复用本类提供的固定物交互基础能力
/// （见 [InteractableDesign.md](../../Docs/InteractableDesign.md) §5.3 / §7 / §13.1）。
///
/// 分工：
/// - 本类负责宿主缓存、初始相位、通用检测和统一的 Tick 模板；
/// - 具体固定物负责自己的业务状态机、`RequestInteract` 和业务 Tick；
/// - 业务状态与本类维护的 <see cref="InteractablePhase"/> 是两条独立状态链，不能互相替代。
///
/// 固定物就地不动，`MotionPhase` 保持在 `Rested`；本类不推进位姿。
/// 自己的碰撞体半径会参与射线终点计算（基类取 `Collider.bounds`），
/// 因此业务表现用的辅助碰撞体应避免扩大根交互物包围盒。
/// </summary>
public abstract class FixedInteractableWork : InteractableWork
{
    /// <summary>
    /// 缓存宿主引用并把两条基类状态链复位到初始值。
    ///
    /// 初始保持 `Unready`；具体固定物完成自身初始化后调用基类的 `MarkReady()` 开放检测。
    /// 子类若声明 Awake，必须先调用 `base.Awake()`。
    /// </summary>
    protected virtual void Awake()
    {
        CacheHostReferences();
        EnterParkedState();
    }

    /// <summary>
    /// 固定交互物统一 Tick 模板：先执行通用可交互检测，再交给具体业务推进。
    ///
    /// 检测只在 `Ready` / `Waiting` 中实际工作；业务侧改变基类相位后，
    /// 新相位从下一次 Tick 开始参与检测，保持“迁移结果下一帧可见”的统一口径。
    /// </summary>
    /// <param name="deltaTime">本帧时长（基类检测当前不用它，留给迟滞计时）。</param>
    /// <param name="interactor">交互主体（检测基准点来源）。</param>
    public sealed override void Tick(float deltaTime, IInteractor interactor)
    {
        TickDetection(deltaTime, interactor);
        TickFixed(deltaTime, interactor);
    }

    /// <summary>
    /// 具体固定物的每帧业务逻辑。通用检测已由本类在调用本方法前完成。
    /// </summary>
    protected abstract void TickFixed(float deltaTime, IInteractor interactor);

    /// <summary>
    /// 具体固定物处理玩家按键。由管理器完成 Waiting 与归属校验后转发。
    /// 实现方应校验自己的业务状态，并在接受时推进相应业务状态与基类交互相位。
    /// </summary>
    public abstract override bool RequestInteract(IInteractor interactor);
}
