# 角色控制器架构设计文档（PlayerControllerScript）

> **结项状态（2026-10-31）：当前交付范围已完成。** 其余未实现项按
> [设计文档结项审计](../设计文档结项审计-2026-10-31.md)标为不做。
>
> 面向 `Assets/Scripts/playercontroller/` 的正式设计。本文档只描述**当前生效**的架构与结构；
> 历史原型与中间方案不保留（git 历史可查）。正文中的旧状态标记只用于解释历史设计；
> 当前最终状态以本文开头的结项状态与 [设计文档结项审计](../设计文档结项审计-2026-10-31.md)为准。

---

## 1. 目标与职责边界

- 输入层与运动/姿态解耦：输入层是纯数据帧快照，业务规则在状态类与机器。
- 姿态组合按“状态模式 + 组合状态”管理：`PlayerStateMachine` 是切换裁决与执行的唯一入口。
- 各组合行为按继承链分层实现（Player → BodyPosture → HandPosture → Handing），
  Handing（手持）差异只落在叶子，见 §6.7。
- 行为合法性由“状态/边是否存在”编码：非法组合天然不可达，无运行期规则表。
- 工程约束：帧级零托管分配、数值管理走 ScriptableObject 资产（见 code-conventions.md）。

## 2. 决策记录（当前生效）

| 决策点 | 结论 |
|---|---|
| 正交轴与组合状态 | 身体姿态 / 手持类别 / 手部操作是正交“状态描述”，内部用 `PlayerStateKey` 绑定为组合状态；状态机为扁平单机，不做嵌套状态机 |
| 行为合法性 | 由“状态/边是否存在”编码；无运行期规则表、无能力许可表 |
| 转换表 | 一张转换边列表：信号边（注册顺序 = 裁决优先级）、持久边（每帧评估）、请求边（状态提议）；信号消费与裁决分离 |
| 攀爬触发 | 无独立攀爬输入：Jump 是统一“移动动作”，可攀爬检测优先、跳跃兜底；滞空期由持久边补充空中抓墙 |
| 走廊状态 | 登顶已按走廊族落地（`ClimbTopOutStateBase → NormalClimbTopOutStateBase → Handing 叶子`）；`IsTransient` 瞬时标记不做 |
| 状态类实现结构 | C# 单继承不支持类 DAG，采用**线性化四层继承**：Player / BodyPosture / HandPosture / Handing；所有使用中的组合状态类一律在 Handing 层（§6.7） |
| IK target 写入权威 | 脚本唯一权威。地面态不做“Enter 记录 / Exit 还原”（场景默认位无主，还原等于写回调试位）；瞄准态内部“枪根父级 + 腕-枪相对位姿”记录-恢复仍然有效（§6.8） |

## 3. 总体架构

```text
┌────────────────────────────────────────────────────────────┐
│ 主体层 PlayerControllerScript（组合器 + 唯一裁决者）          │
│  组件持有 · 输入桥接 · 状态/边注册 · 动画参数同步 · IK 权重回写 │
├────────────────────────────────────────────────────────────┤
│ 状态机 PlayerStateMachine（扁平单机）                        │
│  PlayerStateKey 组合键 + 状态字典 + 转换边表（裁决唯一执行点）  │
├────────────────────────────────────────────────────────────┤
│ 状态类实现（Player → BodyPosture → HandPosture → Handing     │
│  线性化继承链，仅内部实现复用，见 §6.7）                      │
├────────────────────────────────────────────────────────────┤
│ 数值层 PlayerMotionValuesSO（档位/重力/纯计算，资产级单例）   │
├────────────────────────────────────────────────────────────┤
│ 输入层 PlayerInputState（纯数据帧快照）+ InputActionBridge   │
└────────────────────────────────────────────────────────────┘
```

三个正交轴（身体姿态 / 手持类别 / 手部操作）保留为状态描述，组合键 `PlayerStateKey` 在状态机内部
绑定三者。轴间交叉约束（如持械不能攀爬、瞄准中不能切枪）由“状态/边是否存在”天然编码，
非法组合无节点/无边即不可达（见 §6.4）。

## 4. 输入层（[已实现]）

- 文件：`Assets/Scripts/playercontroller/PlayerInputState.cs`
- 边界：只记录“玩家按了什么”，不含业务规则、不引用 `UnityEngine.InputSystem`；
  InputSystem 适配集中在同文件 `InputActionBridge`。

### 4.1 两类输入模型

| 类型 | 语义 | 示例 |
|---|---|---|
| 连续输入 | 帧快照滚动值，逻辑读当前值 | Move / Run / Aim / FireHeld（`Look` 不走本控制器，见 §4.2） |
| 边沿信号 | Started 置位、跨帧保留、消费即清 | Jump / FirePressed / Reload / Interact / SlotRifle / SlotPistol / SlotGrenade / QuitClimb / AimPressed |

> Jump 语义：统一“移动动作”请求，攀爬检测优先（命中 → 进攀爬），未命中 → 跳跃；
> 滞空期另有持久边做空中抓墙（上升/下降段均可），无需再次按键。

### 4.2 帧快照语义

```text
输入系统回调 ──实时写入层──▶ Capture()（每帧帧首一次）──▶ 帧快照层（逻辑只读）
```

- 实时层随时写入；`Capture()` 把实时层滚动为帧快照并清空实时信号。
- 信号在 Capture 后才被清空：一次完整点击必然进入下一帧快照，不丢输入。
- `Consume` 读并清；`ClearSignals` 供状态切换丢弃残留。
- `Look`：**不在本控制器透传**。相机系统独立消费 Look 输入；`PlayerInputState.frameLook` 保持空值，
  `PlayerInputState.OnLook` 不接线，交付版不再补回该路径。

### 4.3 与 PlayDefaultInputAction.inputactions 的映射

| Input Action | 类型 | → 写入 |
|---|---|---|
| Move | Value Vector2 | SetMove |
| Look | Value Vector2 | 相机系统直接消费，不进入 `PlayerInputState`（见 §4.2） |
| Run | Button | SetRun |
| Aiming | Button | SetAim + Press(AimPressed) |
| Fire | Button | SetFireHeld + Press(FirePressed) |
| Jump | Button | Press(Jump) |
| Rifle / Pistol / HandGrenade | Button | Press(SlotRifle/Pistol/Grenade) |
| Reload | Button | Press(Reload) |
| Interacct | Button | Press(Interact)（action 名拼写为 Interacct） |

> **Interact 的消费方（现状）**：`NormalGroundStateBase.Tick`（非瞄准 × 正常手部的地面状态族）在帧首读
> **本帧信号副本** `HadSignalThisFrame(Interact)`，把请求交给 `ctx.Interactables`
> （`InteractableAggregator`：**目标取自聚合视图的第一个**，= HUD 列表最上面那一个），
> 再由持有该目标的管理器校验（是否仍在 `Waiting`）并转发给元素，然后打一条 DEBUG。
> **目标必须与 UI 同源**：否则会出现"看着面前的东西、却交互到别的上去"。
> 读副本而不是 `GetSignal`：状态机的信号裁决在状态 Tick 之前会统一消费 `frameSignals`（与开火输入同一口径）。
> **当前没有"正在交互"状态**——按键只发一次请求，不产生玩家动作、不占状态；瞄准态 / 滞空态暂不处理。
> 将来接交互走廊时，这里改成"提议进入交互状态"。
| QuitClimb | Button | Press(QuitClimb) |

> 无独立 Climb 输入；inputactions 无需新增 action。

### 4.4 手持当前值归属

手持（handing）是“游戏状态”而非输入：输入层只提供切槽位信号；当前手持值由机器按当前组合
持有，并作为 Handing 轴数据查询的输入（数值层档位查询、IK 锚点归属等，见 §6.6/§6.7）。

## 5. 数值层与共享交接（[已实现]）

1. **共享运动描述 `PlayerMotion`**：跨状态交接槽（挂在 `PlayerContext.Motion`）。
   当前状态类每次计算完毕写入（速度向量），新状态 `Enter` 读取初值。纯数据，不含计算。
2. **运动数值服务 `PlayerMotionValuesSO`**（资产级单例，组件只持引用）：
   物理常量（重力/档位/加速度/旋转速度/跳跃高度/攀爬/登顶/死区）、速度平滑（MoveTowards）、
   重力累积、跳跃初速度反推、按 Handing 的档位查询（两类数据索引，非姿态判定：
   地面档位查询 `GroundTierSpeed` / `GroundTargetSpeed` + 逼近 `MoveGroundSpeedTo`；
   瞄准 `AimTargetSpeed` / `MoveAimSpeed`）等纯计算。
   瞄准档位为步枪/手枪/手雷**各自独立**（`rifleAimSpeed` / `pistolAimSpeed` / `grenadeAimSpeed`，
   各自锁定该武器的行走档、不接受奔跑；空手只出现在"投出最后一颗手雷"的走廊里，取手雷档）。
3. **Animator 参数缓存写入器 `PlayerAnimatorParams`**：同值跳过 `Set*`
   （vertical/horizontal/falling speed、body/hand/handing 由脚本权威驱动；IK 权重参数由动画曲线
   控制，脚本只读不回写参数）。

- 运动交接约定：**写入 = 当前状态类**（Tick/OnAnimatorMove 末尾），**读取 = 新状态**（Enter）。
- 姿态检测/切换决策不在数值层；计算结果写回 `PlayerContext.Motion`。

## 6. 状态机与状态类

### 6.1 扁平单机结构

与无分层动画状态机同构：一个 `Current`（当前状态实例）+ 状态字典（组合键 → 状态实例）
+ 一张转换边表。`PlayerStateKey` 仅内部使用；外层调用一律给三枚举参数。

```text
PlayerBodyPosture(Ground/Jumping/Climbing/ClimbTopOut)
PlayerHandPosture(Normal/Aiming/ThrowingGrenade/RegettingGrenade)
PlayerHanding(Unarmed/Rifle/Pistol/Grenade)

PlayerStateKey（内部键，外层不可见）：当前合法组合（16 个，由状态/边注册推导）：
  Unarmed×Normal×Ground/Jumping/Climbing/ClimbTopOut
  Unarmed×ThrowingGrenade×Ground（投掷走廊·投出最后一颗）
  Rifle×Normal×Ground/Jumping / Rifle×Aiming×Ground
  Pistol×Normal×Ground/Jumping / Pistol×Aiming×Ground
  Grenade×Normal×Ground/Jumping / Grenade×Aiming×Ground
  Grenade×ThrowingGrenade×Ground（投掷走廊·还有库存）
  Grenade×RegettingGrenade×Ground（回收走廊·把下一颗挂回手上）
  └─ 非法组合（持枪攀爬、瞄准滞空/攀爬…）无状态类/无转换边 → 天然不可达

PlayerStateFactory：Create(三枚举) → 状态实例（创建清单唯一集中处）
PlayerStateMachine：
  Current / states / edges —— 机器为裁决与执行的唯一执行点
```

### 6.2 状态契约与上下文

```csharp
abstract class PlayerStateBase
{
    public virtual  void Enter(PlayerContext ctx);       // 进入副作用
    public virtual  void Exit(PlayerContext ctx);        // 退出清理
    public abstract void Tick(PlayerContext ctx);        // 每帧运动/操作
    public virtual  void OnAnimatorMove(PlayerContext ctx); // 位移接管（默认空）
}

class PlayerContext   // 共享引用集合（状态类操作通道）
{
    Animator / CharacterController / Transform / Camera / IK 约束引用;
    PlayerAnimatorParams AnimParams;   // 值缓存写入器
    PlayerInputState Input;            // 帧快照（只消费）
    PlayerMotion Motion;               // 共享运动交接槽
    PlayerBodyPosture Body / Hand / Handing;  // 当前状态描述（只读）
    bool IsGrounded;                   // GroundProbe 去抖结果（主体类每帧写入）
    void RequestTransition(三枚举);     // 提议切换（裁决在执行）
}
```

有意只读：Input（帧快照）、当前状态描述、IsGrounded（物理事实）。

### 6.3 转换表：三种边与信号约定

- **信号边**（`triggerSignal` 非空）：信号置位时按注册顺序评估（注册顺序 = 优先级）。
- **持久边**（`evaluateEveryFrame = true`）：每帧评估真值条件（瞄准按住/松开、空中抓墙）。
- **请求边**（两者皆空）：状态类 Tick 内 `RequestTransition` 提议（落地、脱墙、到顶等物理条件）。

**信号消费与裁决分离**：边条件只用 `GetSignal` 探测、不消费；信号被评估后由机器统一
`Consume` 一次（命中切换 / 未命中丢弃）。状态类只提议；机器 `SwitchTo` 固定执行
“旧.Exit → 新.Enter”，切换前后处理 `Motion.HandingChanged / PreviousHanding` 交接。

**条件阻塞（非结构性）**：有些"时机不对"没法靠"边是否存在"排除，只能给边加真值条件 ——
例如三条瞄准入口边都带 `!ctx.IsWeaponSwitchAnimPlaying()`：拔/收枪、拿手雷动画期间 arms 层还在播切枪动作、
枪根也还没挂回手上（`GrabRifle` / `GrabGrenade` 事件未触发），此时进瞄准会抓错握位、随后被挂点事件抢走
枪根父级、退出时还把错位姿势留在手里。被这类条件挡下的"切换瞄准"按键会缓存进
`PlayerContext.AimRequestQueued`，动画结束当帧由同一条入口持久边消费；缓存的维护点
`PlayerControllerScript.UpdateAimRequestQueue` 必须在 `machine.Tick` **之前**（此刻信号尚未被 `Consume`，
与上一条约定同源）—— 详见 §6.9 约定 4。

状态/边注册集中在 `PlayerControllerScript.InitStateMachine`（新增状态/边的数据驱动变更点）。

### 6.4 行为合法性：状态/边存在性

合法组合见 §6.1；轴间约束由“无节点/无边”表达：

| 想表达 | 编码位置 |
|---|---|
| 持枪不能攀爬 | 无 Rifle/Pistol/Grenade×Climbing 组合；工厂无映射；无对应边 |
| 可瞄准武器 | Rifle/Pistol/Grenade 各有 `Normal×Ground → Aiming×Ground` 入边 |
| 各武器可跑，瞄准锁定行走档 | 档位集中在 `PlayerMotionValuesSO`；瞄准状态不响应 Run |
| 瞄准中不能切武器 | Rifle/Pistol/Grenade 的 Aiming 组合均无槽位信号出边 |
| 瞄准中可跳跃（自动取消瞄准） | Aiming→Normal×Jumping 信号边（⑥/⑯/㉖） |
| 抛手雷动作不可被打断 | 投掷/回收两段走廊（×ThrowingGrenade×Ground、×RegettingGrenade×Ground）只有"本段结束"的请求边（㉚/㉛/㉜），无开火 / 切枪 / 退出瞄准边 |
| 抛手雷必须先决定库存归宿 | 进入走廊时按 `Shoot.RemainingCount` 选定 Handing（Grenade 走廊 / Unarmed 走廊，㉘/㉙） |
| 没手雷不能掏手雷 | 空手 → 手雷的信号边（⑱）带 `HasGrenadeAmmo`（读 `PlayerData` 的手雷储备）。**只有这一条边带**：手雷的武器与弹药在视觉上是同一个东西；枪支的进入边不带（枪永远在手，没子弹只是打不响），走廊边也不能带（它们在"这一发已扣掉之后"评估，加了会让最后一颗播不出投掷动画） |

| 想做的事情 | 为什么不可达 |
|---|---|
| 持枪攀爬 | 无 Rifle/Pistol/Grenade×Climbing 状态类与入边 |
| 瞄准中切武器 | Rifle/Pistol/Grenade 的 Aiming 组合均无槽位出边 |
| 跳跃/攀爬中切武器 | 对应状态无切枪出边 |
| 瞄准中滞空 | Aiming 无 Jumping 组合；瞄准中跳跃走取消瞄准边 |
| 抛手雷途中切枪 / 再投一颗 | 投掷走廊无槽位信号边、无开火路径（`TakesOverAimRig = false` → 不跑 `TickShoot`） |

### 6.5 武器行为差异与数据归属

同一 Body×Hand 组合下，武器差异收敛在两类位置：

1. **数值层**：档位查询/逼近按 `PlayerHanding` 查询（`GroundTierSpeed` / `GroundTargetSpeed` / `MoveGroundSpeedTo`）；
2. **Handing 层叶子**：IK 写入差异（写哪些手、锚点数据、全 0 未标定守卫）、Aiming 解析缝
   （根/轴点/offset/localRotation/front 语义）、Grenade 弧线接线。

### 6.6 走廊状态（一次性动作：必须走完才能离开）

**走廊语义**：动作有"必须做够步骤才能切出"的要求，所以走廊状态只注册"动作结束"的请求边 ——
期间没有开火 / 切枪 / 退出瞄准边，非法时机由"边不存在"天然排除（§6.4）；
收尾时机与**动画**对齐（同步手段见 §6.9）。已落地三个走廊：

| 走廊 | 层级结构（BodyPosture → HandPosture → Handing） | 进入 | 出口 |
|---|---|---|---|
| 登顶 | `ClimbTopOutStateBase` → `NormalClimbTopOutStateBase` → `Unarmed_Normal_ClimbTopOut_State` | `ClimbingStateBase` 到顶请求 | 登顶动画结束 → 地面（③d） |
| 投掷手雷 | `GroundStateBase` → `ThrowingGrenadeGroundStateBase` → `Grenade_ThrowingGrenade_Ground_State`（投掷段）/ `Unarmed_ThrowingGrenade_Ground_State`（最后一颗） | 手雷瞄准态命中一发（`OnShotFired`，㉘/㉙） | 投掷段序列离开动画状态 → **回收走廊**（㉚）/ 回空手（㉛） |
| 回收手雷 | 同上（`ThrowingGrenadeGroundStateBase`）→ `Grenade_RegetGrenade_Ground_State` | 投掷段结束（㉚） | 回收段序列离开动画状态 → 回瞄准（㉜，重新接管枪根） |

**投掷手雷走廊细节（两段：投掷段 + 回收段）**：

- **移动与瞄准同源**：走廊族继承 `AimingGroundStateBase`（相机相对移动、走档速度、朝向相机、动画速度参数全部复用），
  只把 `TakesOverAimRig` 覆写为 false —— 不开火、不切枪根、不写双手 TwoBoneIK / 头胸 target、不写轴点旋转。
  手臂交给投掷动画，唯一例外是**右臂 ChainIK target**：走廊每帧把它写到"瞄准位"（见下条）。
  状态间速度连续由 Enter 继承保证（档位 + 两轴分量，见 §6.7 `AimingGroundStateBase`）。两段走廊都是这样，移动无差别。
- **库存决定走廊的 Handing，且必须在投掷当帧决定**：动画 `Throw Grenade` 有**两条出边、出口时间不同** ——
  `player handing != 0`（手上还有雷要掏）→ `Reget Grenade`（`m_ExitTime: 0.75`）；
  `player handing == 0`（手上已无雷）→ `DoNothing`（`m_ExitTime: 0.5`）。
  晚于它写 `player handing` 就会先播一段掏雷动画 ——
  进入由 `Grenade_Aiming_Ground_State.OnShotFired` 按 `Shoot.RemainingCount` 提议（㉘ 有库存 / ㉙ 最后一颗）。
- **每段的收尾时刻与动画同步**（不是按武器数据计时）：每段走廊每帧扫 Animator 各层，比对自己那一段的 Tag
  （投掷段 `grenadeThrowAnimTag` = `ThrowGrenade` 打在 `Throw Grenade` 上；回收段 `grenadeRegetAnimTag` = `RegetGrenade`
  打在 `Reget Grenade` 上）——**本段状态切向不带本段 Tag 的状态那一帧**就收尾；
  **切出判定优先于"仍在序列"** —— 过渡期间 current 仍是序列状态，若不优先判切出，收尾会被拖到 0.25s 混合结束之后。
  收尾时点落在**过渡开始那一帧**（与 idle↔aim 的"脚本先行、动画随后"同一约定，见 §6.3）：脚本当帧 Exit→Enter
  （㉚/㉛/㉜ 都是无条件请求边），`BeginAimRig` 的 0.4s 道具过渡与 `aimHandCaptureTime`（0.51s）重捕获都从那一帧起算。
  判据为什么用 **Tag** 而不是状态名：Tag 是逐状态的，别的层（body layer）即使播同一个 clip / 同名状态，
  只要没打这个 Tag 就不会参与判据（曾用"所有层 + 状态名"匹配，导致 body layer 的 `Body Throw Grenade`
  在 0.75s 提前结束投掷段，瞄准接管赶在 `Reget Grenade` 之前接管枪根）。
- **武器父级在动作期间的写序**（三段，互不重叠）：投掷期间枪根挂在手腕（上次退出瞄准时恢复）→
  **回收段进入时由走廊显式 `GrabWeaponToHand()`（= `WeaponSwitch.SwitchToInUse()`：父级 = 手腕 + 挂点基准 local）** →
  回瞄准时由 `BeginAimRig` 挂到轴点下。clip 内 `GrabGrenade` 动画事件做的是同一件事（幂等），
  走廊显式调用保证"事件被删/改名也正确"。这样挂点事件不会再落进瞄准期抢父级。
- **右臂 ChainIK target 由走廊每帧写到"瞄准位"**（`ThrowingGrenadeGroundStateBase.UpdateAimWristTarget`）：
  枪根瞄准位 = 轴点位姿 ×（`AimAxisOffset`、`AimLocalRotation`）；手腕目标 = 枪根瞄准位 × 腕-枪偏移
  （走廊期间枪根是**手腕的子物体**，现捕获到的偏移与瞄准态 `CaptureHandOffsets` 在 Enter 捕获的是同一个常量）。
  回收段的 ik 层覆盖 clip（`reget grenade ik`）在 t∈[0, 0.317s] 把 `right arm chain ik weight` 从 0 拉到 1 ——
  若 target 还是上一次瞄准留下的旧世界值（走廊期间没人写它），IK 一上来就把手拉向旧位置（reget→aim 手跳）。
  写成瞄准位后：回收段末段的 IK 落点 = 瞄准态接管后的落点（两边同值），且枪根随手腕到位后其世界位姿已等于瞄准位
  ⇒ 回瞄准时 `BeginAimRig` 的"保世界位姿切父级 + 0.4s 过渡"几乎无位移，手与枪都不跳。
- **为什么要分成两段（而不是一段走廊 + 一个 body 层状态）**：身体层（body layer）的投掷状态 `Body Throw Grenade`
  （无 Tag）以 `hand posture == ThrowingGrenade(2)` 为门 —— 投掷段一结束（`hand posture` 写 3）门就关，
  身体按自己的 Exit Time 退出并混合回正，不会被重新进入（一段走廊时门开到 1.13s，身体状态 0.75s 退出后
  会在 1.0s 被重入 → 躯干重播投掷）。
- **兜底**：Tag 未命中（未配置 / 改名 / 换控制器）→ 按 `ShootInterval` 收尾并告警一次；单段序列持续超过武器时长 3 倍 → 强制收尾，走廊不会卡死。
- **收纳**：投出最后一颗时由走廊显式 `WeaponSwitch.SwitchToStored()`（切未使用挂点 + `SetActive(false)`）——
  这条路径不播 `Put Greande` 状态（动画直接走 `DoNothing`），其 clip 里的 `PutGrenade` 事件不会触发；平时收枪仍由该事件驱动。
- **动画侧要求**：两段走廊盯的状态都用 **Has Exit Time**（投掷段 `Throw Grenade` 两条出边：
  `player handing != 0` → `Reget Grenade`（`m_ExitTime: 0.75`）、`== 0` → `DoNothing`（`m_ExitTime: 0.5`）；
  回收段 `Reget Grenade` exit 0.75 → `Grenade Aiming`）——状态的出口必须由**动画自己的进度**触发，
  不能反过来依赖走廊写的参数（如 `hand posture`），否则"走廊等状态离开、状态等走廊写参数"互等，
  只能靠 3× 超时兜底才出来。

翻越类后续走廊同流程扩展：新增走廊族基类 → HandPosture 层 → Handing 层叶子 + 工厂/边表各行，
其余状态零改动。

### 6.7 状态类继承链（当前结构 · Player → BodyPosture → HandPosture → Handing）

**层级定义**：

| 层 | 目录 / 类 | 职责 |
|---|---|---|
| Player | `States/Player/PlayerStateBase.cs` | 状态契约 + 仅跨 ≥2 个 Body 族的纯工具（`WriteNonAimSpeedParams`） |
| BodyPosture | `States/BodyPosture/GroundStateBase.cs` / `JumpingStateBase.cs` / `ClimbingStateBase.cs` / `ClimbTopOutStateBase.cs` | 该身体姿态族的公共字段与流程（单例族 = 行为宿主） |
| HandPosture | `States/HandPosture/NormalGroundStateBase.cs` / `AimingGroundStateBase.cs` / `NormalJumpingStateBase.cs` / `NormalClimbingStateBase.cs` / `NormalClimbTopOutStateBase.cs` / `ThrowingGrenadeGroundStateBase.cs` | 该族 × 手部操作的差异流程/字段（`ThrowingGrenadeGroundStateBase` 同时承载投掷段与回收段） |
| Handing | `States/Handing/*_State.cs`（16 个具体组合状态类） | 身份 + 手持差异声明（IK/特例/进入语义） |

**继承规则**：

1. 所有使用中的具体组合状态类一律落在 Handing 层：`PlayerStateBase → BodyPosture 族基类 →
   HandPosture 变体基类 → 具体状态类`；单例族（Climbing/TopOut）同样遵守，不直接继承
   `PlayerStateBase`。
2. 归属原则：只被一个族使用的内容放到该族/其下；只被一个 HandPosture 变体使用的内容放到该变体；
   只有真正跨 ≥2 个 Body 族的方法留在 Player 层。
3. HandPosture/Handing 层允许暂时为空锚点（身份叶）：它们是手部变体与武器差异的扩展点，
   也是“所有状态同层”语义的占位，不得以“空类无用”删除。
4. 走廊/动作变体已有三个实例：登顶（`ClimbTopOut`，BodyPosture 层）、投掷手雷（`ThrowingGrenade`，HandPosture 层，
   值 2 已被它占用）与回收手雷（`RegettingGrenade`，HandPosture 层，值 3；与投掷段共用 `ThrowingGrenadeGroundStateBase`
   承载流程，动画层按 `hand posture` 的 2/3 分相，见 §6.6）。推/拉（后续）同流程：在 `GroundStateBase` 下新增变体
   （HandPosture 值另取，4 起）及其 Handing 叶子即可，既有结构零改动。

**完整继承树**：

```text
PlayerStateBase（契约 + 跨族纯工具）
├── GroundStateBase                    // BodyPosture · 地面族
│   ├── NormalGroundStateBase          // HandPosture · Normal
│   │   ├── Unarmed/Rifle/Pistol/Grenade_Normal_Ground_State
│   ├── AimingGroundStateBase          // HandPosture · Aiming
│   │   └── Rifle/Pistol/Grenade_Aiming_Ground_State
│   └── ThrowingGrenadeGroundStateBase // HandPosture · ThrowingGrenade / RegettingGrenade（投掷 + 回收两段走廊；复用 Aiming 的移动，但不接管枪根）
│       ├── Grenade_ThrowingGrenade_Ground_State      // 投掷段（还有库存）：结束 → 回收走廊
│       ├── Grenade_RegetGrenade_Ground_State         // 回收段：挂回手上，结束 → 回瞄准
│       └── Unarmed_ThrowingGrenade_Ground_State      // 投出最后一颗：收纳 + 结束回空手
├── JumpingStateBase                   // BodyPosture · 滞空族
│   └── NormalJumpingStateBase
│       └── Unarmed/Rifle/Pistol/Grenade_Normal_Jumping_State
├── ClimbingStateBase                  // BodyPosture · 攀爬族（单例族 = 行为宿主）
│   └── NormalClimbingStateBase
│       └── Unarmed_Normal_Climbing_State
└── ClimbTopOutStateBase               // BodyPosture · 登顶走廊族（单例族 = 行为宿主）
    └── NormalClimbTopOutStateBase
        └── Unarmed_Normal_ClimbTopOut_State
```

**各层职责要点**：

- `PlayerStateBase`：契约（Enter/Exit/Tick/OnAnimatorMove）+ `WriteNonAimSpeedParams`；
  相机轴/移动方向换算归地面族。
- `GroundStateBase`：CameraForward/Right、CameraSpaceMoveDir、MoveDirection（自上层回收，
  供地面族 Normal 与 Aiming 及未来 Pull/Push 复用）、`NextGroundVertical`、
  `TryRequestAirborneExit`（离地越界守卫 + 提议，与机器请求边条件同源）、地面 `OnAnimatorMove`
  （根运动水平 + 手写垂直）；不写 Enter/Tick 模板（两分支阶段顺序不同）。
- `NormalGroundStateBase`：落地过渡与切枪速度插值字段、Enter 公共三段、Tick 骨架、
  `RotateTowardMoveDirection`、地面参数写入、右手标定/左手贴握 IK 写入辅助；
  虚缝 `WriteHands`（Unarmed 空实现）。
- `AimingGroundStateBase`：两轴速度/yaw 平滑、程序化 IK 接管链（切父/过渡/还原、腕位捕获与
  一次性重锁、双手 ChainIK、确定性轴点旋转）、`AimFrontTarget`、`RotateTowardCameraForward`；
  **Enter 速度交接**：档位速度 + 两轴分量全部从 `Motion.Velocity` 继承（分量 = 速度投影到相机前/右轴，
  即 Tick 写回公式的逆运算）—— 清零会让 2D 混合树瞬间回到 (0,0) = 站立 idle（"切状态时突然直起身子"）；
  差异缝：`AimWeaponRoot / AimPivot / AimAxisOffset / AimLocalRotation / AlwaysAimToFront /
  OnPostAimTargetsUpdated / TakesOverAimRig（false = 只借移动、不接管枪根与双手）/ OnShotFired（本发之后的武器特例）`。
- `ThrowingGrenadeGroundStateBase`：投掷 + 回收两段走廊族 —— 移动/转向沿用瞄准族（继承 `AimingGroundStateBase`），
  但 `TakesOverAimRig = false`：不开火、不切枪根、不写双手 TwoBoneIK / 头胸 target、不写轴点旋转（交给投掷动画）；
  唯一例外是右臂 ChainIK target：走廊每帧写到"瞄准位"（`UpdateAimWristTarget`，见 §6.6 / §6.8）；
  收尾时机由**本段动画序列 Tag 开始切出**决定（见 §6.6 / §6.9），`Shoot.ShotInterval` 只作 Tag 未命中时的兜底；
  另提供 `StoreWeapon()`（经 `WeaponSwitch` 收纳）与 `GrabWeaponToHand()`（挂回使用中挂点）；
  去向由 Handing 叶子 `RequestAfterThrow` 决定。
- `JumpingStateBase`：惯性捕获、JumpSpeed 注入、落地提议、重力、Motion 写回、全量位移。
- `ClimbingStateBase` / `ClimbTopOutStateBase`：以当前唯一实现为基线承载族字段与流程
  （方案 A：族基类 = 行为宿主）。攀爬侧四处与探测强相关的现状：
  ① 墙面拟合 = **按面聚类 + 取簇**（`WallProbe.ValidateSurface`：取最大簇，命中数并列时取与探测方向
     最一致者；最大簇占比 < `clusterMinShare` 才判失败）——消除"射线压在棱线上时均值被相邻侧面拽偏"
     造成的朝向震荡，以及由此连带的误判脱墙；
  ② 法线消费 = 原始拟合值经 `climbNormalSmoothTime` 低通（带 `climbNormalMaxLag` 滞后上限，
     必须显著小于 `maxFacingAngle`）；朝向、墙面坐标系、手/脚 IK 与贴墙距离统一使用该值；
  ③ 到顶探测 = 竖直**胶囊**扫掠（`topOutProbeRadius` / `topOutProbeHeight`，遍历全部命中、只认墙面侧面），
     替代原细射线——细射线会正好穿过方块接缝/折缝楔形缝而漏检，被误判成"已越过墙顶"；
  ④ 诊断开关 `climbProbeDebugLog`（资产里默认关）：开时按帧打印探测失败/恢复（含失败原因、命中覆盖比、
     各命中偏离、方向簇分组）与 `[ClimbJitter]`（法线跳变 ≥ 1.5° 或每 30 帧）——用于定位"朝向震荡/误判脱墙"
     这类只有现场日志才能判定的问题；不开时零日志开销。

Handing 叶子差异缝：

| 叶子 | 覆写内容 |
|---|---|
| Unarmed_Normal_Ground | 不覆写（空身份叶） |
| Rifle/Pistol_Normal_Ground | `WriteHands`：左贴握 + 右手标定（各自锚点） |
| Grenade_Normal_Ground | `WriteHands`：仅右手标定 + 全 0 未标定守卫 |
| Rifle/Pistol_Aiming_Ground | Aim 解析缝（根/轴点/offset） |
| Grenade_Aiming_Ground | Aim 解析缝 + `AimLocalRotation` + `AlwaysAimToFront` + `OnPostAimTargetsUpdated`（弧线） |
| Grenade_ThrowingGrenade_Ground | Aim 解析缝（只用于按武器根读库存/时长）+ `RequestAfterThrow`（有库存 → 回收走廊） |
| Grenade_RegetGrenade_Ground | Aim 解析缝（同上）+ `RequestAfterThrow`（回收结束 → 回瞄准）+ Enter 里 `GrabWeaponToHand()` |
| Unarmed_ThrowingGrenade_Ground | Aim 解析缝（同上）+ `RequestAfterThrow`（投出最后一颗 → 回空手待机） |
| 4× Normal_Jumping / Climbing / TopOut 叶子 | 纯身份声明（结构一致性占位） |

### 6.8 程序化 IK 的写入权威与 target 生命周期

动画 clip 不再绑定任何 IK target 曲线，脚本是 IK target 的唯一权威写入者。

| 阶段 | 左手 TwoBoneIK target | 右手 TwoBoneIK target | 双手 ChainIK target |
|---|---|---|---|
| Unarmed Ground 常态 | 不写 | 不写 | 不写（权重 0） |
| Rifle / Pistol Ground 常态 | 每帧写“武器根 × 锚点”世界位姿 | 每帧写各自 SO 标定值（Chest 子级 local） | 不写 |
| Grenade Ground 常态 | 不写（左臂动画驱动） | 每帧写 grenade 标定值（未标定全 0 时跳过并告警） | 不写 |
| Rifle grab/put 动画帧 | 状态写入后由主体类覆盖为“标定位 → 中段 → 标定位”轨迹 | 同左 | 不写 |
| Pistol / Grenade grab/put 动画帧 | pistol 写标定值；grenade 不写左 | 每帧写标定值（不采用中段轨迹） | 不写 |
| Aiming（Rifle/Pistol/Grenade） | 不写 | 交叉淡化期由主体类对齐 TwoBoneIK 与 ChainIK target | 每帧由瞄准态写“腕-枪相对位姿 × 当前枪根位姿” |
| 投掷/回收走廊（Grenade_ThrowingGrenade_Ground / Grenade_RegetGrenade_Ground） | 不写 | 不写 | 右臂 ChainIK target：每帧写瞄准位（`UpdateAimWristTarget`）；其余不写（手臂/手雷交给投掷动画，进入时瞄准态 Exit 已把枪根还原到手腕） |

- 地面态不做 Enter 记录 / Exit 还原：场景默认位无主，还原会把 target 写回调试位。
- 瞄准态内部保留“记录-恢复”：进入记录枪根原父级与 local TRS、捕获腕-枪相对位姿常量，
  退出 `RestoreAimRig` 原样恢复。
- 收枪识别：机器 `SwitchTo` 在手持变化时写 `Motion.PreviousHanding`（不随 HandingChanged 清除），
  主体类据此区分步枪收枪（中段轨迹接管）与 pistol/grenade 收枪。
- 锚点标定现状：手枪（左/右手）与手雷（右手）锚点均已在 `MotionValueDefault.asset` 标定完成；
  代码里"位置与欧拉全 0 视为未标定 → 跳过写入并告警一次"的守卫仍保留（手雷侧明确实现），
  作为资产被清空时的回归保护。
- 遗留观察项：左手 TwoBoneIK target 只写不还，跨武器会话残留值取决于 put/grab 动画左手 IK weight。

### 6.9 脚本与动画状态机的时机同步

动作表现由**动画层**驱动（arms layer 等带 mask 的分层职责细分），而"何时切姿态参数"由**脚本**决定。
两者不同步就会出现"动画已经落到不覆盖手臂的 `DoNothing`、body 还停在瞄准 locomotion"这类错位/穿模。
因此凡是有"动作必须做够步骤才能切出"的地方，**收尾时机一律以动画为准**（脚本跟随动画，而不是用时长估算）：

| 场景 | 动画侧信号 | 脚本侧消费 |
|---|---|---|
| 拔/收枪的档位过渡 | `Switching Weapon` tag 的 normalizedTime | `PlayerContext.TryGetWeaponSwitchAnimProgress`（按 tag 扫全部层）→ 旧手持档位→新手持档位**插值**（走/跑两条分别插）；速度逼近一律走 `moveAcceleration`，切换期不做速度限流 |
| 投掷/回收走廊收尾 | 本段序列 **Tag**（`ThrowGrenade` / `RegetGrenade`）所在动画状态**开始切向不带本段 Tag 的状态** | `ThrowingGrenadeGroundStateBase` 每帧按 Tag 扫全部层，切出当帧收尾（§6.6） |
| 切枪动画期间按下的瞄准 | `Switching Weapon` tag 播放中 | 三条瞄准入口边带 `!IsWeaponSwitchAnimPlaying()`；切换模式按键缓存到 `PlayerContext.AimRequestQueued`，动画结束当帧由入口持久边消费（约定 4） |

约定：

1. **判定优先"切出"**：过渡期间 `GetCurrentAnimatorStateInfo` 仍是旧状态；等到过渡结束才收尾，
   中间那段就是姿态错位窗口 —— `IsInTransition` 且下一状态不在序列即视为结束。
2. **必须有兜底**：状态名 / tag 改动、控制器替换都会让匹配失效 → 用武器 / 角色数据里的时长兜底并告警一次，
   再加"久不结束强制收尾"，保证状态不卡死（走廊卡死 = 玩家无法操作）。
3. **动画侧要求**：动作序列内部切换用 Has Exit Time（播到既定进度再切）；用条件立即切会把动作切掉。
4. **切枪动画期间不做瞄准裁决**（`PlayerControllerScript.UpdateAimRequestQueue`）：拔/收枪与拿手雷期间
   arms 层还在播切枪动作、枪根也还没挂回手上（`GrabRifle` / `GrabGrenade` 事件未触发），此时进瞄准会让
   `BeginAimRig` 捕获"手 vs 还在背上的枪"的错误握位、随后又被挂点事件抢走枪根父级（`WeaponSwitch` 与瞄准接管
   同时驱动同一父级），退出瞄准时更会把枪按错位的 local TRS 还原到手腕下 —— 连 idle 的左手 IK（以武器根为参照）
   一起错，且只有收枪再拔才会自愈。规则：
   - 三条瞄准入口边（步枪/手枪/手雷）一律加 `!IsWeaponSwitchAnimPlaying()`；
   - **按住模式**：入口是每帧评估的持久边，动画结束当帧只要还按着就自动进瞄准，无需额外状态；
   - **切换模式**：按键是边沿会被裁决丢弃 → 按键当帧缓存进 `PlayerContext.AimRequestQueued`，
     动画结束后由同一条入口持久边消费；再按一次取消缓存（与"切换瞄准"的开关语义一致）；
   - 缓存只在"正常手部 × 着地"族内有效，进瞄准/起跳/攀爬/投掷走廊都会清空（避免陈旧请求很久之后突然生效）。

## 7. 文件组织（当前结构）

```text
Assets/Scripts/playercontroller/
├── PlayerControllerScript.cs   主体层（输入桥接·状态/边注册·参数同步·Gizmos 调试区）   [已实现]
├── PlayerInputState.cs         输入层 + InputActionBridge                              [已实现]
├── PlayerAnimatorParams.cs     Animator 参数值缓存写入器（同值跳过 Set*）               [已实现]
├── PlayerStateMachine.cs       扁平单机状态机（组合键 + 状态字典 + 转换边表）            [已实现]
├── PlayerContext.cs            状态上下文（共享引用集合）                               [已实现]
├── PlayerMotion.cs             共享运动描述（跨状态交接槽，纯数据）                     [已实现]
├── PlayerMotionValuesSO.cs     运动数值资产（物理常量 + 纯计算；资产级单例）            [已实现]
├── WallProbe.cs                墙面探测工具（参数化射线阵列 + 按面聚类取簇拟合）         [已实现]
├── GroundProbe.cs              着地去抖探测工具                                         [已实现]
├── GrenadeArcPreview.cs        手雷弧线预览工具（沿线扫掠落点/单条贝塞尔/末端圆环/淡入；独立于状态类） [已实现]
├── Editor/PlayerMotionValuesSOEditor.cs   SO 分组折叠 Inspector                        [已实现]
├── code-conventions.md         角色控制器代码规范（写法风格与工程约定）                 [已实现]
└── player-controller-design.md 本文档

States/
├── PlayerStateFactory.cs        状态工厂（组合键 → Handing 层叶子实例）                 [已实现]
├── Player/PlayerStateBase.cs                                                          [已实现]
├── BodyPosture/
│   ├── GroundStateBase.cs / JumpingStateBase.cs
│   ├── ClimbingStateBase.cs / ClimbTopOutStateBase.cs                                 [已实现]
├── HandPosture/
│   ├── NormalGroundStateBase.cs / AimingGroundStateBase.cs
│   ├── NormalJumpingStateBase.cs / NormalClimbingStateBase.cs
│   ├── NormalClimbTopOutStateBase.cs
│   └── ThrowingGrenadeGroundStateBase.cs（投掷走廊族：与动画序列同步收尾）              [已实现]
└── Handing/（16 个具体组合状态类，见 §6.1 合法组合）                                   [已实现]
    └── （投掷/回收走廊三叶）Grenade_ThrowingGrenade_Ground_State / Grenade_RegetGrenade_Ground_State /
        Unarmed_ThrowingGrenade_Ground_State
```

## 8. 实施状态（当前）

| 模块 | 状态 |
|---|---|
| 输入层（PlayerInputState + 桥接） | [已实现] |
| 数值层（PlayerMotionValuesSO + PlayerMotion + PlayerAnimatorParams） | [已实现] |
| 状态机（组合注册/三种边/信号裁决/交接槽） | [已实现]：16 个合法组合状态类与边表全部注册 |
| 状态类继承链（Player/BodyPosture/HandPosture/Handing）与 States 分层目录 | [已实现]（2026-09-07 一次性迁移完成） |
| 程序化 IK（轴点旋转/双手 ChainIK/拔收枪轨迹）与手雷弧线预览 | [已实现]（弧线为独立工具类：沿线扫掠落点 + 单条贝塞尔形状 + 末端圆环；投掷方向口径见 BulletDesign §10.1.1） |
| 走廊状态：登顶 | [已实现] |
| 走廊状态：投掷手雷（两段走廊：投掷段 + 回收段；库存分支 / 与动画序列 Tag 同步收尾 / 最后一颗收纳） | [已实现]：2026-09-14（§6.6 / §6.9） |
| 玩家独立目标入口与受击反馈 | [已实现]：`PlayerEnemyTarget` 实现 `ITarget`，引用 `PlayerData` 结算伤害；`Start` 从 `PlayerController.Context` 一次性缓存 `CameraRecoil`，受击时只提交本模块的上抬角度、反馈时长与 roll，不读取任何武器状态，上抬上限受 CinemachinePOV 约束；屏幕中心四分之一细圆弧使用独立内外半径参数指示伤害来源平面方向 |
| 场景装配与标定（武器挂点/IK target/轴点/锚点） | [已完成]：发布包实机验收通过 |
| 回归验证 | [已完成]：完整游玩与性能验收通过 |

> **缩减版范围（2026-10-23）**：玩家受击入口与基础视觉反馈 [已实现]（怪物 A 档近战可结算伤害、镜头上抬、中心方向弧）；玩家死亡后的流程由 `GameFlowController` 统一结束游戏；
> 玩家翻滚 / 闪避和推/拉已移出本轮交付范围，不再计入完成度或待办。

### 8.1 玩家敌方目标与受击反馈

- **职责归属**：`PlayerEnemyTarget` 是玩家侧 `ITarget` 的实现者，也是后续怪物寻路读取玩家目标信息的统一入口；`PlayerData` 只保留血量与弹药运行时数据，不实现 `ITarget`。
- **伤害入口**：`ReceiveDamage(GameObject source, float damage)` 先把伤害交给 `PlayerData.ApplyDamage`，仅在实际扣血后触发反馈；伤害源同时作为方向弧的目标 Transform。
- **引用缓存**：`PlayerEnemyTarget` 在 `Start` 中通过只读的 `PlayerController.Context` 缓存 `PlayerContext.CameraRecoil`。受击路径不查找场景对象、不查找组件，也不读取武器 `Shoot` 或 `ShotData`。
- **相机后坐**：受击反馈只向 `ICameraRecoil.AddRecoil` 提交本模块的上抬角度、反馈时长与 roll。上抬继续写入 CinemachinePOV 垂直轴，最大角度由该轴的 `Min/Max Value` 钳制。
- **方向弧**：屏幕中心绘制固定 `90°` 的四分之一细圆环；内外半径分别由 `arcInnerRadius` / `arcOuterRadius` 控制。圆环以角色 `forward` 为基准，根据角色到伤害源的平面有符号角在左右 ±90° 内旋转，持续一段时间后淡出。
- **后续扩展**：导航与 AI 需要的玩家目标位置、可攻击状态和阵营信息应继续由 `PlayerEnemyTarget` 暴露，而不是重新耦合 `PlayerControllerScript` 或 `PlayerData`。

## 9. 结项后不做项

- 推/拉：本轮不做；若以后恢复，再在 `GroundStateBase` 下新增变体（HandPosture，值另取 —— 2 已被 `ThrowingGrenade`、3 已被 `RegettingGrenade` 占用）与叶子。

## 10. 已裁决不做清单

1. 手持类别建模：保留当前状态组合建模，不再改装备数据方案。
2. 切回空手的按键：**不做**。
3. `Look` 输入：由相机系统直接消费，不进入本控制器。
4. 推/拉走廊：**不做**。
5. `IsTransient` 瞬时标记：**不做**。
