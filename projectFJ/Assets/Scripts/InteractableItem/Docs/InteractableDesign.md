# 交互物系统设计文档（InteractableManager、InteractableWork）

> **结项状态（2026-10-31）：当前交付范围已完成。** 高数量同类回收、玩家获得提示与完整实机验收已收口；
> 未实现的扩展按 [设计文档结项审计](../../设计文档结项审计-2026-10-31.md)标为不做。
>
> 面向 `Assets/Scripts/InteractableItem/` 的正式设计，是交互物模块的**权威来源**；代码注释只保留简要契约并指向本文档。
> 正文中的旧状态标记只用于解释历史设计；当前最终状态以本文开头的结项状态与
> [设计文档结项审计](../../设计文档结项审计-2026-10-31.md)为准。
> **缩减版范围（2026-10-23）**：只保留现有掉落、拾取、池化、Waiting 聚合与列表 HUD；交互高亮、
> 正式“正在交互”玩家状态和检测预算优化均移出本轮交付。
> 2026-10-31 补充：同类池化交互物超过注册表阈值时一次性结算并回收；玩家左侧增加获得提示 HUD。
> **2026-11-22 笔试扩展**：固定中继器按键交互、材质表现、玩家线弹受击与怪物导航 Target
> 已由脚本接入；场景目标注册与 AI 接线按关卡内容装配，见 §13.4。
> 关联文件：[../../Bullet/BulletDesign.md](../../Bullet/BulletDesign.md)（子弹模块；本模块复用其元素工具与调度范式）、
> [../../Bullet/BulletWork/BulletWork.cs](../../Bullet/BulletWork/BulletWork.cs)（`MoveByGravity` / `Sweep` / 相位写法）、
> [../../Bullet/BulletWork/GrenadeBulletWork.cs](../../Bullet/BulletWork/GrenadeBulletWork.cs)（脚本段 → 物理段的交接与复位范式）、
> [../../Bullet/BulletManager/BulletManager.cs](../../Bullet/BulletManager/BulletManager.cs)（管理器调度范式）、
> [../../Pool/PoolDesign.md](../../Pool/PoolDesign.md)（对象池契约、预热标定、EDF 预算分配）、
> [../../playercontroller/player-controller-design.md](../../playercontroller/player-controller-design.md)（角色状态机与交互走廊）、
> [../../playercontroller/code-conventions.md](../../playercontroller/code-conventions.md)（代码规范）。
> 需求来源：根 `game-design.md` §3.5 交互实体系统、根 `project-schedule.md`（推拉交互）。

当前目录按职责分层：

```text
InteractableItem/
├─ Core/       管理器、基类、契约、聚合器与玩家交互主体
├─ Elements/   交互物元素
│  ├─ Flying/  飞行型交互物
│  └─ Fixed/   固定交互物
│     ├─ FixedDefense/Runtime/
│     └─ EnergyRepeater/Runtime/
├─ Pool/       对象池实现
├─ Data/       ScriptableObject 类型与配置资产
└─ Docs/       模块设计文档
```

---

## 1. 目标与职责边界

- **交互物 = 场景中可被角色交互的实体**，本模块覆盖掉落补给 / 强化（重叠即触发）与固定交互物
  （防御建筑、中继器等，重叠后按键触发）。
- **管理器 + 元素，与子弹同构**：`InteractableManager` 是唯一的每帧驱动者，`InteractableWork` 是池化元素。
  复用子弹模块已验证的范式——管理器只调度、元素自己按状态干活、终态归池、复位归业务。
- **两种触发模式由状态路径表达，不用模式枚举**：交互路径里没有"等待"这一跳 ⇒ 重叠即结算；有 ⇒ 等按键（§5.3）。
- **检测不使用角色身上的触发碰撞体**：由元素自己在 `Tick` 内做"距离 + 射线遮挡"（§7）。角色侧不新增任何碰撞体。
- **数值数据驱动**：交互半径、遮挡层、射线预算、落定阈值等进 ScriptableObject / Inspector 可调参数（见根 `AGENTS.md`）。
- **单机优先，联机后置**：本轮不写任何网络代码，只保留三条缝（§14.2）。

**不做**：不做带 Rigidbody 的高保真投射物判定（子弹模块的结论不重复）；不把"等待交互"做成玩家状态机的状态（§10）；
不做交互物的物理同步、不做权威端校验。

## 2. 现状（代码事实）

| 文件 / 位置 | 现状 |
|---|---|
| `Assets/Scripts/InteractableItem/`（本模块） | `[已实现]`：`InteractableManager`（三步时序 / 编号预解析 / 固定注册）、`InteractableWork`（三条状态链 + 通用检测）、`FlyingInteractableWork`（飞行→交物理→停稳→就绪→立即结算）、`FixedInteractableWork`（固定交互物抽象基类：场景常驻生命周期 + 通用检测 + Tick 模板）、`FixedDefenseWork`（基于固定物基类的防御业务叶子）、`InteractablePool`、`InteractableRegistry`（编号 → 预制体 + 资源类型）、`Interacter`（检测基准点 + 补给投递）、`InteractableAggregator`（Waiting 聚合视图）、`InteractableSpawner`（验证用发射器）、`IInteractable` / `IInteractor` 契约 |
| 固定中继器（笔试扩展） | `[主流程、材质、玩家能源、射击受击与怪物 Target 脚本已实现]`：`EnergyRepeaterWork` 负责能源轴、计时与强制 EnergyWaiting，`EnergyRepeaterMaterialController` 维护独立材质副本，`EnergyRepeaterBulletReceiver` 处理玩家线弹临时充能，`EnergyRepeaterTarget` 只在 TemporaryWaiting 暴露怪物导航 / 伤害目标，`PlayerData` / `Interacter` 负责玩家能源。详见 §13.4 |
| `Assets/Scripts/UI/InteractableListHud.cs` | `[已实现]`：读取聚合视图与 `Version`，在屏幕右侧显示待交互名称列表；首行带固定 F 图标，空列表淡出隐藏 |
| `Assets/Scripts/playercontroller/PlayerData.cs` | `[已实现]` 玩家数据：血量、三种弹药与真实能源；实现 `IEnergyCarrier`，持有 `Energy / TotalEnergy` 并按配置速率衰减 `Energy` |
| `Assets/Scripts/Bullet/Shoot/Shoot.cs` | `[已实现]` 弹药不在武器上：`RemainingCount` 从 `PlayerData` 读、发射成功扣一发；`WeaponSlot` 由三个武器叶各实现 |
| `Assets/Scripts/Bullet/BulletWork/BulletWork.cs` | `[已实现]` 池契约 + 四相位 + 本发数据 + `MoveByGravity`（精确步）/ `Sweep`（球扫掠）等工具；相位私有 setter、只能经 `Mark*` 迁移 |
| `Assets/Scripts/Bullet/BulletWork/GrenadeBulletWork.cs` | `[已实现]` 脚本段抛物线 + 首次接触交物理（`EnterPhysicsOnContact` 贴面外推）、`EnterPoolPhysicsState` 复位、引信定时器 |
| `Assets/Scripts/Bullet/BulletManager/BulletManager.cs` | `[已实现]` 管理器：借池 → 领养 → 每帧调度 → 终态复位归还；倒序 + swap-remove 维护在飞列表；开发期告警节流 |
| `Assets/Scripts/Pool/` | `[已实现]` `PoolBase<T>` / `IPooledElement` / `PoolManager`（EDF 预算）/ `PoolSettings` / `PoolStats`；`Rent` 激活、`Release` 挂回容器并 `SetActive(false)` |
| `Assets/Scripts/playercontroller/PlayerInputState.cs` | `[已实现]` `Signal.Interact`（F 键，action 名拼作 `Interacct`）已接入适配层，并由正常地面手部状态转发到聚合视图第一项 |
| `Assets/Scripts/playercontroller/PlayerStateMachine.cs` | `[已实现]` 扁平状态机；三种边（信号边 / 持久边 / 请求边）；合法性由"状态是否存在 + 边是否存在"编码 |
| `projectFJ/ProjectSettings/DynamicsManager.asset` | `Auto Sync Transforms = 0`；`Default Solver Iterations = 6`；`Sleep Threshold = 0.005`；`Queries Hit Triggers = 1` |
| `projectFJ/ProjectSettings/TimeManager.asset` | `Fixed Timestep = 0.02`（50Hz）；`Maximum Allowed Timestep = 0.333` |

## 3. 总体结构 `[定案]`

```text
InteractableManager（场景级服务，唯一驱动者）
 ├─ 入口①生成：Launch(in request｛编号, 数量, 位姿, 初速, 重力｝)
 │     └─ 注册表（编号 → 预制体 + 资源类型）──► 预制体 ──PoolManager──► 池 ──► 借出
 ├─ 入口②固定：fixedInteractables / RegisterFixed → 存活集合（不走池）
 ├─ 同类数量 > bulkCollectThreshold → 汇总数量投递给 Interacter + 整类回收
 ├─ 存活集合：全部在外实例（几十 ~ 几百）  ── 每帧 Tick 一次：位姿推进 + 可交互性检测
 └─ Waiting List：本帧可被角色主动交互的（唯一写者）
        ↑ 只读（不持有、不缓存）
   角色状态机 / UI / 高亮

InteractableWork（池化元素，挂在预制体根上）
 ├─ 运动侧：脚本段 → 物理段 → 静止段（kinematic）
 ├─ 交互侧：Unready → Ready →（Waiting →） Working → Consumed
 └─ 池契约：IPooledElement（与子弹同一份契约、同一套写法）

Interacter（角色侧，实现 IInteractor）
 ├─ 检测：给元素提供距离基准点（DetectionCenter）
 ├─ 投递：按"编号"查注册表 → 落到 PlayerData
 └─ ResourceGained 事件 → 左侧 InteractablePickupHud

InteractableAggregator（角色侧独立组件，§10.1）
 └─ 每帧从各管理器拉 Waiting 快照 → 连续 N 帧才算变化 → 产出稳定的聚合视图
        ↓ 只读
InteractableListHud（Assets/Scripts/UI）
 └─ Version 变化时重建名称行；空列表淡出，首行显示固定 F 键图标
```

## 4. 组件职责 `[定案]`

| 组件 | 职责 | 不做 |
|---|---|---|
| `InteractableManager` | 两条接入路径（生成走池 / 固定不走池，§13.1）；启动时把注册表预解析成"编号 → 池"；每帧驱动存活集合（一具一次 `Tick`）；写入 Waiting List；终态按归属回收（池化复位归还、固定退役）；归还时从 List 摘除 | 不判断命中语义、不做玩家输入裁决、不碰表现；不自己列池数组、不认识具体池类 |
| `InteractableWork`（基类） | 池契约 + 运动侧 + 交互侧 + **可交互检测（含交互半径与射线豁免层的配置）**；位姿与状态只由自己经 `Mark*` 改写 | 不碰池、不自行归池、不认识玩家状态机 |
| 具体交互物叶（补给 / 强化 / 建筑） | 结算行为（给什么、做什么表现）、各自的数值与视觉 | 不重复基类的检测与物理逻辑 |
| `InteractablePool` | `PoolBase<InteractableWork>` 的类型绑定 | 不复位元素（复位归业务，见 PoolDesign §4.5） |
| `Interacter`（角色侧，实现 `IInteractor` / `IEnergyCarrier`） | 给检测提供距离基准点；把补给按编号投到 `PlayerData`；真实能源调用只转发给 `PlayerData` | 不检测、不裁决、不持有能源状态、不认识管理器 |
| `InteractablePickupHud`（`Assets/Scripts/UI`） | 监听 `Interacter.ResourceGained`，屏幕左侧按编号合并数量显示获得提示；每个条目独立超时淡出 | 不读取 Waiting List、不显示交互键、不修改背包 |
| `InteractableAggregator`（角色侧独立组件，§10.1） | 从各管理器拉 Waiting 快照，产出**稳定**（连续 N 帧）且**按距离分档**的聚合视图；**同时是交互目标的来源**（`TryRequestFirstInteraction` 发给视图第一个） | 不做元素级状态迁移、不持有元素、不碰 UI、不自己挑目标（目标由视图顺序决定） |
| `InteractableListHud`（`Assets/Scripts/UI`） | 只读 `Items` / `Version`，按顺序显示交互物名称；首行显示 F 图标，空列表时整体淡出 | 不修改聚合视图、不读取 Waiting List、不裁决交互目标 |
| 角色状态机 | 只有"正在交互"这一个状态；按键能否生效由边的存在性裁决 | 不维护候选集合、不写 Waiting List |

## 5. 状态模型 `[定案]`

### 5.1 三条正交状态链

| 链 | 状态 | 驱动者 | 谁写 |
|---|---|---|---|
| 运动 | `Flying` / `Rested` | 接触、速度、落定定时器 | 元素自己（经 `Mark*`） |
| 交互 | `Unready` / `Ready` / `Waiting` / `Working` / `Consumed` | 落定、检测结果、玩家按键 | 元素自己（经 `Mark*`） |
| 池 | `Idle` / `Active` | 借出与归还 | 池（已有契约） |

三条互不解释对方——与 `BulletWork.Phase`（子弹自己的生命周期）和 `PooledState`（池的借用状态）的关系同构。
唯一耦合点是**一条只读守卫**：交互迁移要求运动侧已落定（§7.4）。

**迁移都幂等**：两条链的每一个 `Mark*` 重复调用与调用一次效果相同，不会重复触发 `Enter*` / `Exit*`；
理由（一次性副作用）与代价（"要再触发一次"得另开入口）见 §5.3。

**命名约定**：不使用 `Idle` 作为交互状态名。项目里已有 `PooledState.Idle`（池内闲置）与 `BulletPhase.Idle`（未发射），
两者语义都是"不工作"，而交互侧的待命态语义正相反。

### 5.2 运动侧

- `Flying`：位姿由脚本写（§9.1）。
- `Rested`：位姿已交给物理并被判定落定（§9.4）。
- **位姿唯一写入者**：与手雷的 `physicsActive` 同构——任一时刻只有一个写入者（脚本 / PhysX 二选一），
  否则两边同时写位姿会表现为抖动。这是技术约束，不是设计取舍。
- 运动侧的具体形态（是否与交互侧拆成两条独立字段）见 §16-①。

### 5.3 交互侧与两条路径

```text
共同：  Unready ──(落定)──> Ready
立即型：Ready ──(检测确认可交互)──────────────────> Working → Consumed
按键型：Ready ──(检测确认可交互)──> Waiting ──(按键)──> Working → Consumed
                                      ↑ 失去焦点 / 离开范围
                                      └────────── Ready
```

- 两条路径的差别只在"有没有 `Waiting` 这一跳"，因此不需要 `InteractTriggerMode` 之类的模式字段，
  加第三种交互方式（长按、需要道具）也只是加节点或加迁移条件。
- `Unready` 是**默认相位、不可交互**：出生与复位都停在这里，只有就绪条件满足后才转 `Ready`（§7.4）。
  固定防御设施也可在 `Working` 因耐久归零进入 `Unready`，由业务恢复后再转回 `Ready`。
- `Waiting` 的 `Enter` / `Exit` 是**高亮与 UI 提示的唯一挂点**（不需要额外的焦点回调接口）。
- `Working` = 正在结算（可能跨若干帧的表现，例如飞向玩家）。**它不是终态**，管理器不能一见 `Working` 就归池（§16-②）。
- 迁移一律经 `Mark*` 方法，相位私有 setter；**每一个 `Mark*` 都幂等**——重复调用与调用一次效果相同，
  不会重复触发 `Enter*` / `Exit*`。
  理由是回调里装的都是**一次性副作用**（复位速度、关碰撞体、切 kinematic、收高亮）：重复触发会把"已经交给物理 /
  已经收掉的状态"再改一遍，而且会把调用方"多走了一次迁移"的逻辑错误掩盖成"行为怪怪的"。
  代价是：**"要再触发一次"的场景不能靠重复调 `Mark*`**——比如"落定后被爆炸掀飞、要重新走一次出生路径"，
  得另开显式入口（如 `Relaunch(in request)`），而不是再调一次 `MarkFlying`。
- 每帧至多一次迁移，迁移结果下一帧才被观察（与子弹同一约定）。

## 6. 驱动模型 `[定案]`

### 6.1 一帧的时序

管理器 `Update` 内固定三步：

1. **推进位姿 + 检测可交互性**：遍历全部在外实例各一次（`Tick`），先距离后射线（§7）；按结果迁移交互侧状态。
2. **写 Waiting List**：按存活集合的顺序写入（**定案：本清单不排序**，§16-⑨）。
3. **回收终态**：`Consumed` 的元素复位并归还池；归还时从 Waiting List 摘除。

### 6.2 一个循环，还是"运动 / 检测"两个循环

当前是**一个循环**：管理器遍历全部在外实例，每具一次 `Tick`，元素内部按自己的相位决定做什么
（位姿推进 / 检测 / 结算）——与 `BulletWork` 的形状一致（基类不写分派，子类自己按相位调）。

**为什么不分"运动集合"与"检测集合"**：检测本来就要覆盖全部在外实例，所以无论分不分集合，
每具每帧都至少被调用一次；分开只会多维护一份集合、多一个 swap-remove 的出错面，**省不下调用**。

**什么时候才该分**：两者的节奏真正分叉时。运动要跟着物理步（落定前每帧都推进），而检测可以错峰
（每帧只查 1/N，见 §7.6 与 §16-⑦）。到那时再拆集合、把 `Tick` 拆成两半。

### 6.3 读写时机

Waiting List 是权威数据，读到上一帧的快照就会出错（目标可能已经被拿走）。因此管理器必须先 tick、读方后读：
用 Script Execution Order（或让读方放在 `LateUpdate`）钉死顺序，**不依赖 Unity 的默认 Update 顺序**。

## 7. 可交互检测 `[定案]`

### 7.1 顺序：先距离过滤，再射线确认

顺序不能反。距离是常数级比较，射线是场景查询；只对"距离已通过"的少数候选做射线，成本才是 O(附近数) 而不是 O(总数)。

### 7.2 几何口径 `[已实现]`

- 距离基准点：主体 `CharacterController.center` 的**世界坐标**（角色胶囊中段），不是角色根节点（脚底通常在地面上）。
- 半径：`InteractableWork.interactRadius`（Inspector 可调；强化物通常比补给品大，按预制体各配一份）。
- 调参时要意识到垂直分量：躺在地上的物品到胶囊中心天然带约 0.9m 的垂直距离，半径按这个口径标定。

### 7.3 遮挡射线 `[已实现]`

- 方向：**从主体的交互基准点射向本具**。选这个方向是因为主体自己的碰撞体就在射线起点内部、不会被报告；
  反方向（物品 → 主体）会让射线终点正好落在主体身上，得靠掩码或余量去躲。
- 射程 = 两点距离 − **本具碰撞体半径** − `rayEndMargin`（默认 0.05m）。
  刨掉自己的半径是关键：否则射程末端会落进自己的碰撞体里，射线命中的是**自己**，永远判成"被遮挡"
  （实测踩到过：物品半径 0.051、余量 0.05，只差 1mm 就复现）。
- 掩码 = `~rayExcludeLayers`：**除了给定的豁免层，命中任何东西都视为被遮挡**。
  豁免层至少要包含交互物自己那一层（否则堆在一起的物品互相遮挡，压在下面的永远检测不到），玩家层也建议放进来。
- **每帧射线预算不做**：交付版保持"距离通过就发一条"。它原本服务的是"脚边堆了二十个"的情形，
  按距离取最近的若干条封顶即可；该优化已列为 §16 不做项。

### 7.4 可交互的前提：已落定（`Unready → Ready`）`[已实现]`

交互侧的默认相位是 `Unready`，**不参与检测**；只有落定（运动侧 `Flying → Rested`）时才一起转 `Ready`，从那一帧起才开始算距离。于是：

- 飞行中的物品不会被顺手捡走——**相位本身就是守卫**，不需要额外的"速度阈值 / 接触过地面"判据。
- 两条链的推进顺序不能反：先 `MarkRested()`，再 `MarkReady()`。

### 7.5 迟滞（防抖动）

站在检测半径边界上时，距离在阈值附近抖动会让 `Ready ↔ Waiting` 每帧来回切、高亮闪烁。
进入与退出应使用**两个不同的半径**（进入半径 < 退出半径）或叠加最短停留时间。具体口径见 §16-⑥。

### 7.6 成本与扩展

- 距离检测 O(总数)：300 具约 30μs/帧（约 0.2% 帧预算），可接受。
- 射线 O(附近数)，且被 §7.3 的预算封顶。
- 若总数升到千级以上，给检测加**错峰轮转**（每帧 1/3，按帧序号取模）。因此检测必须写在独立方法里，
  以便后续加轮转时不改结构。

## 8. Waiting List `[定案]`

- **唯一写者是管理器**。角色、状态机、UI 一律只读，不持有、不缓存引用（缓存会在下一帧重建后失效）。
- 每帧 `Clear()` + `Add` 复用同一个 List：`Clear` 不缩容，全程零分配。
- **本清单不排序**（§16-⑨ 定案）：它只回答"有哪些"；"谁更靠前"由聚合视图按距离提供（§10.1）。
  所以读方不要假设 `[0]` 是"最近"或"最优先"的那一个。
- 对外只读暴露；元素类型建议用窄接口（角色侧不应依赖具体的元素类，参照 `IBulletLauncher` 的先例）。
- **归还池时必须从 List 摘除**：物体被结算后 `SetActive(false)`，List 里的引用会变成池里的死物。
- **同一帧重复结算守卫**：进入 `Working` / `Consumed` 后不再被检测为可交互，避免同一具被两个消费者各结算一次。

## 9. 物理段落 `[已实现：掉落物 FlyingInteractableWork]`

### 9.1 飞行段（脚本驱动）

- 位姿由脚本写，复用 `BulletWork.MoveByGravity` 的精确步口径（`p += v·dt + ½a·dt²`）；碰撞体关闭。
- 重力取**生成请求里的 `Gravity`**（发射器默认填 `Physics.gravity`，于是与物理段 `useGravity = true` 同源、
  交接那一帧速度不跳变）。做成参数只为调弧线：**与 `Physics.gravity` 不一致时交接那一帧会有一次速度跳变**，
  交互物会开发期告警一次。（手雷用 `GrenadeData.gravity` 是为了与落点预测同口径，交互物没有预览要跟。）
- 接触判定 = 本帧位移的一次球扫掠（半径 `sweepRadius`，`collisionMask` 只放静态世界几何）。
- `sweepRadius` 是**世界空间的绝对距离**（米），不是比例；留 0 时自动取碰撞体的世界半径（球 / 胶囊），
  于是「判定半径」与「摆位半径」天然相等（§9.2）。非球 / 胶囊的碰撞体推导不出半径，只能手填或退回包围盒估算。
- 碰撞体关闭的附带效果：飞行中不与任何东西产生接触、不进入任何接触求解。
  飞行段不是"可交互"的（相位是 `Unready`），所以也不需要额外守卫（§7.4）。

### 9.2 接触交接

沿用 `GrenadeBulletWork.EnterPhysicsOnContact` 的口径：
球扫掠命中 → 沿法线外推到"碰撞体刚好贴面"（`碰撞体半径 − 扫掠半径 + 安全余量`）→ 打开碰撞体 →
`isKinematic = false` → 把脚本段速度交给刚体 → 清零角速度 → 唤醒刚体。

**摆位半径的实测口径**（`FlyingInteractableWork` 已按这条落地）：`hit.point` 是障碍**表面**上的接触点，
球心应放在它沿法线一个**摆位半径**之外——球 / 胶囊取它的等效半径，其它形状（凸网格等，半径无从推导）
退回 `sweepRadius`，也就是"球心停在原地、不瞬移"。
**不要**写成 `碰撞体半径 − 扫掠半径`：在碰撞体半径未知（凸网格）时它恒为 0，位姿会被拉到接触点上方几毫米，
等于往下跳了一整个 `sweepRadius`（表现就是"飞到一半突然落地"）。

交接位置的精度完全取决于 `sweepRadius` 与碰撞体半径是否一致，所以两者相差超过 20mm、或碰撞体不是球 / 胶囊时，
元素会开发期告警一次——**配球碰撞体并把 `sweepRadius` 配成它的世界半径**，两个半径自动对齐，交接最干净。

同一帧交接的几具如果位置重叠，穿透恢复会把它们弹开——这恰好是想要的"炸开"效果，但速度不可控，
所以飞行段的初始方向要散开，别让它们在同一帧叠在同一个点上。

### 9.3 物理段

- `isKinematic = false`、**`useGravity = true`**。不要照抄手雷的"每实例 `FixedUpdate` 施加 `Data.gravity`"：
  手雷那样写是为了让脚本段抛物线与预览落点同口径，交互物没有这个理由，几百具的每实例 `FixedUpdate` 是白给。
- 碰撞体：**一个基本体**（球 / 胶囊 / 盒）。不用 mesh 碰撞体、不用多个碰撞体。
- 碰撞检测模式：**`Discrete`**。CCD 的判据是"每步位移明显超过碰撞体半径"——手雷当初必须开
  Continuous Speculative，是因为 0.04m 半径 + 反弹后约 20m/s（每步位移约 0.4m）。
  掉落物半径通常 0.15~0.3m、反弹后速度只有几 m/s，`Discrete` 足够；真观察到穿透再开。

### 9.4 落定

- 判据：刚体**线速度低于 `stopSpeed` 并持续 `stopHoldSeconds`**（默认 0.1 m/s / 0.15s）判为停稳。
  不能用瞬时速度（抛物线顶点与弹跳最高点的速度也接近 0），也不用 `IsSleeping()`（堆叠时邻居的微抖会让它永远睡不成）。
- 落定动作：清速度 → `isKinematic = true` → **保留碰撞体**。
- 静止态取运动学体的三个好处：不参与求解（每步成本 ≈0）、被动态体推不动（怪物踢不走）、
  且运动学-运动学、运动学-静态之间默认不生成接触对（几百具互相穿插也不产生接触对）。
- 静止态**不会自动响应爆炸/冲击**（无限质量）。要让它重新动，必须由事件源主动通知（子弹/爆炸已命中它，或由管理器下发），
  这正好与"被击飞是单向的"设计一致。

### 9.5 归还池的复位清单

| 侧 | 复位内容 |
|---|---|
| 运动 | `isKinematic = true`、`useGravity = false`、速度与角速度清零、碰撞体关闭、落定定时器清零 |
| 交互 | 交互相位复位、检测标志与迟滞计时清零、从 Waiting List 摘除 |
| 池 | 由池做（挂回容器 + `SetActive(false)`） |

注意 `Rent` 时池会先 `SetActive(true)`：此时元素必须已经处于"kinematic + 碰撞体关闭"，否则它会在池容器原点
实打实地参与一帧物理。手雷的 `Awake` 就是这个形态（`EnterPoolPhysicsState`）。

## 10. 与角色状态机的接口 `[定案]`

- 玩家侧只新增一个"正在交互"状态（承载玩家动作：开箱、拾取动画）。
  **不把"等待"做成玩家状态**：玩家状态机的 `Current` 只有一个，而"正在等哪一具"天然是多份的，那份数据归 Waiting List。
- "按键能不能生效"由状态机的边裁决（合法性靠边的存在性），**不由管理器读全局输入**。
- 目标从 Waiting List 取（**顺序未定义**：管理器不排序，§16-⑨；它只回答"有哪些"）；
  需要"最近 / 最优先"时用聚合视图的顺序（§10.1），或让状态类自己挑。
- `PlayerInputState.Signal.Interact`（F 键）已接入，无需新输入；帧内边沿走 `HadSignalThisFrame` 的既有口径。
- **补给投递面**（`IInteractor.AddResource(string id, float amount)`）：交互物结算时只给"编号 + 数量"，
  而**编号 = 注册表的 id = 资源 id**；交互主体拿它去查**同一张注册表**（`Interacter.registry`）拿到资源类型，
  再落到 `PlayerData`。**交互物不认识数据字段名**，加一种补给不需要改代码，也没有第二张表要对。
  投递是纯数据操作，不占用玩家状态，所以立即型路径（§5.3）不需要玩家侧配合。

**当前的角色侧接线（临时直通版）**：`NormalGroundStateBase.Tick`（非瞄准 × 正常手部的地面状态族）在帧首读
`HadSignalThisFrame(Interact)`，调 `ctx.Interactables.TryRequestFirstInteraction()`——
**目标取自聚合视图的第一个**（= HUD 列表最上面那一个），再由**持有它的那个管理器**校验（是否仍在本帧 `Waiting`）
并转发给元素，最后打一条 DEBUG。**还没有"正在交互"玩家状态**：按键不产生玩家动作、不占状态、不进走廊；
`RequestInteract` 目前是基类空壳（恒 false），所以按键型交互物还不会被消费掉（炮塔那一类落地后才有意义）。

**目标必须取自聚合视图（§10.1）**：HUD 列出的就是那份顺序，玩家按 F 期待交互的是"列表最上面 / 眼前那一个"；
若改去问管理器那份没排序的清单，就会出现"看着面前的东西、却交互到别的上去"。
代价是视图的 `enterFrames` 帧稳定延迟（默认 5 帧 ≈ 0.08s）：刚进范围立刻按 F 可能扑空，重按一次即可——
比"交互错对象"轻得多；嫌钝就把 `enterFrames` 降到 2~3。

**路由**：视图可能汇总多个管理器，所以聚合器依次问各管理器"这一具是不是你的"，
由持有它的那个校验并转发——管理器**不自己挑目标**，它只回答"是不是我的、能不能发"。

### 10.1 Waiting 聚合与 UI `[已实现]`

**目标效果**：HUD 屏幕右侧列出**当前所有范围内的 waiting 类交互物**（不是"唯一焦点"，是**全部**）。

**三条口径**：

1. **聚合视图**。`InteractableAggregator`（角色侧独立组件）把若干管理器的 Waiting List
   汇总成一份只读列表；它**不替角色状态机选唯一高亮目标**，但视图的**第一个就是交互目标**
   （`TryRequestFirstInteraction`，§10）——"看到的"与"交互到的"必须是同一个东西。
2. **拉取，不接收写入**。每帧从各管理器的只读 `Waiting` 拉快照、**重建**自己的候选集合：

   ```text
   各管理器：每帧重建自己的 Waiting List（自己数据的唯一写者，只读暴露，§8）
        ↑ 只读拉取
   InteractableAggregator：每帧重建聚合视图（自己数据的唯一写者）
        ↑ 只读
   InteractableListHud：Version 变化时重建屏幕名称列表
   ```

   **没有跨对象写入 ⇒ 不存在竞态**，所以既不需要"修改申请 + 裁定"，也不需要加锁。
   拉比推简单一个量级：没有申请顺序、没有同帧重复申请、没有"后到的申请要不要覆盖先到的"这类语义。
3. **连续 N 帧才算变化**。某具要在候选里连续 `enterFrames` 帧才进视图、连续 `exitFrames` 帧都不在才出视图。
   **量化依据**：走路单帧位移 ≈ 速度 × 帧时长（跑 6 m/s @60fps ≈ **0.1m**），
   若进出用同一阈值，站在半径边界上会每帧进出一次；N 帧逻辑把这种抖动吸收掉。

**不需要运行时去重**：聚合是**幂等重建**，不是增量增删，重复 Add 的问题不存在。
但"同一具被两个管理器持有"是**装配错误**（唯一入口是 `RegisterFixed` 把同一个实例注册给两个管理器，
那会让它被 Tick 两次），所以要的是**一条开发期告警**，不是默默去重——去重会把错误掩盖成"行为怪怪的"。

**"离开"的判据是"不在场上"**：销毁、**停用**、或已归池（池的归还就是 `SetActive(false)`，不销毁）都算离开，
并且**立刻**从视图里摘掉、不等 N 帧计数——已经不在场上的东西留在列表里就是错的。

**两层稳定，别互相替代**：

- 聚合侧的 N 帧逻辑稳的是 **UI 列表**；
- 元素侧的迟滞（进/出半径，§16-⑥）稳的是**元素自己的状态与高亮**——元素每帧 `Ready ↔ Waiting` 抖，
  高亮就会闪，聚合器管不到它。

**顺序：按距离分档（近的在前），同档保持进入顺序**。

- **管理器不做排序**（§16-⑨ 定案）：Waiting List 只回答"有哪些"；
- **顺序在这里决定**：按"到 `IInteractor.DetectionCenter` 的距离"分档（`distanceSortBucket`，默认 0.25m）
  从近到远；同档内保持进入顺序；
- **为什么要分档**：直接按距离实时排，两个距离接近的物品会在玩家小幅移动时反复换位，UI 列表就会跳；
  分档之后只有跨过档位才换位；
- **实现**：插入排序（稳定、无分配、n 小；`List.Sort` 不稳定，同档内会换位），每帧重算
  （距离随玩家移动变化），**顺序变化也计入 `Version`**。没指派交互主体时不排序、保持进入顺序。

**UI 接入 `[已实现]`**：`Assets/Scripts/UI/InteractableListHud.cs` 读 `Items`
（`IReadOnlyList<IInteractable>`）与 `Version`；每帧只比 `Version`，变了才重建名称行。

- 屏幕右侧纵向排列，顺序与 `Items` 完全一致；第一行就是按 F 交互的目标；
- 第一行左侧显示固定 F 键图标，后续行用等宽占位保持名称列对齐；
- 列表非空时在 `fadeDuration` 内整体淡入；列表为空时保留最后一批行淡出，完全透明后隐藏；
- HUD 只读聚合器与交互物宿主 Transform 的名称，不改状态、不直接发交互请求。

**视图同时是交互目标的来源**：`TryRequestFirstInteraction()` 把交互请求发给 `Items[0]`，
所以"UI 上看到的顺序"与"按 F 交互到的是谁"天然一致（§10）。

**用它验证**：使用一个具体固定交互物叶子（例如未启动的炮塔）即可验证这一节。固定物业务初始化完成后
把基类交互相位切到 `Ready`，随后由 `FixedInteractableWork` 的通用检测在 `Ready ↔ Waiting` 之间迁移。
靠近（且无遮挡）→ 进聚合视图；走开 / 被遮挡 → 在连续 `exitFrames` 帧后离开视图。
这正是"元素侧抖动被聚合侧 N 帧吸收"的观察点。

## 11. 与既有模块的复用关系 `[定案]`

| 来源 | 复用什么 |
|---|---|
| `BulletWork` | `MoveByGravity` 精确步、`Sweep` 球扫掠、相位 `Mark*` 写法、`IPooledElement` 全套契约与 `DestroyClaim` 写法 |
| `GrenadeBulletWork` | 脚本段 → 物理段的交接、`EnterPoolPhysicsState` 复位口径、定时器判死（这里是判落定） |
| `BulletManager` | 管理器调度范式、倒序 + swap-remove 的列表维护、终态回收、开发期告警节流 |
| `PoolBase` / `PoolManager` | 池化与契约校验、预热与创建耗时标定、EDF 预算分配、`PoolStats`、报丧 |
| `PlayerInputState` | `Signal.Interact`（F 键） |

## 12. 性能预算 `[定案]`

参考量级（单次 50Hz 物理步；误差可达数倍，定参数时应实测标定）：

| 状态 | 单具 | 300 具合计 |
|---|---|---|
| 池内闲置（`SetActive(false)`） | 0 | 0 |
| 静止 + `isKinematic` | ≈0（宽相一个 AABB） | <0.1 ms |
| 飞行段（脚本、碰撞体关） | 一次积分 + 一次球扫掠 | 只取决于同时飞行数 |
| 物理段落地 / 弹跳 | 每接触对 1~5μs 窄相 + 求解 | — |
| 10 具同时物理段 | — | 0.1~0.5 ms / 步 |
| 100 具同时物理段 | — | 1~5 ms / 步；挤成一团 3~10 ms |
| 可交互检测（距离） | 约 0.1μs | 约 30μs |

结论：**稳态成本由"同时处于物理段的数量"决定，而不是由交互物总数决定**。因此数量上去的关键是
错峰交接、落定即转 `isKinematic`、以及给物理段一个活跃上限（§16-⑤）。

标定方法：`Physics.simulationMode = SimulationMode.Script` + `Stopwatch` 包 `Physics.Simulate(0.02f)`，
在 50 / 100 / 200 / 300 / 500 具各跑几十步；实时观测看 Profiler 的 `Physics.Processing` / `Physics.Simulate`。

## 13. 装配与层 `[已完成]`

### 13.1 两条接入路径（区分两类交互物）

| | 生成交互物（掉落物） | 固定交互物（炮塔、补给箱） |
|---|---|---|
| 入口 | `Launch(in request)`（编号在请求里） | `fixedInteractables`（场景预置）/ `RegisterFixed(work)`（运行时放下，如建造系统） |
| 池 | 借池生成，终态归还 | **不走池**：不借、不领养、不归还 |
| 领养 | 挂到管理器节点下 | 保持原父级（不动层级） |
| 位姿 | `Init` 写出生位姿与初速 | 就地，由场景 / 建造系统决定 |
| 终态 `Consumed` | 复位 → 归还池 | 等于"从管理器退役"：只从存活集合摘除，**不复位**——`ResetForPool` 会把相位打回 `Ready`，对一具已经用尽的炮塔是错的 |

**编号是什么**：字符串（Inspector 里可读、日志里可读），**它同时就是资源 id**——
一行注册表说清"这个编号是什么交互物（预制体）、补什么（资源类型）"，两个消费者各取所需：

```text
编号 ──注册表资产（InteractableRegistry）──┬─► 池化预制体 ──PoolManager.TryGetPool──► PoolBase<InteractableWork>
                                         │                                    （生成侧：InteractableManager）
                                         └─► 资源类型（PlayerResource）──► 落到 PlayerData
                                                                      （投递侧：Interacter）
```

表存在**资产**里，因为 **`ScriptableObject` 存不下场景对象的引用**（池是挂在场景里的组件，写进资产会丢）；
预制体是资产，所以能安全入表。生成侧的第二跳用池模块**现成**的"预制体根 → 池"查找表（键是 `IPool.PooledPrefabRoot`，
内部惰性初始化、不依赖脚本顺序），管理器启动时把两跳合成 `编号 → 池` 缓存下来
（`TryGetPool` 的文档要求拿到的池要缓存、别放进热路径）。所以本组件既不需要自己列池数组，
也不需要认识具体的池类——`PoolBase<InteractableWork>` 上就有 `Rent` / `Release`。

**编号与数量都由 `Launch` 给，不在 Inspector 配**：出生请求里带着"编号 + 数量"，`Init` 存下来，
结算时直接拿去查表与投递（`InteractableWork.ResourceId` / `ResourceAmount`）——
同一个编号一用到底，不存在两份编号对不齐的问题；数量由生成方决定，同一编号在掉落 / 波次奖励可以给不同的量。
固定交互物没有出生请求，它的编号与数量由那一类自己解决（当前为空 / 0）。

**加一种生成交互物 = 建一个池 + 建一个预制体 + 注册表加一行，零改码。**

### 13.1.1 同类超量结算 `[已实现 2026-10-31]`

注册表每行提供：

```text
displayName
bulkCollectThreshold
```

`bulkCollectThreshold` 统计的是场上同一 `id` 的**池化实例个数**，不是池容量。
每次 `Launch` 后检查该类型数量；严格超过阈值时：

1. 扫描 live，累计该类型所有未 `Consumed` 实例的 `ResourceAmount`；
2. 调用一次 `IInteractor.AddResource(id, totalAmount)`；
3. 将这些实例直接推进到 `Consumed`，从 Waiting 摘除并归还池；
4. 本次 `Launch` 返回 null，因为新实例也属于被清场的那一类。

没有交互主体时不回收，避免资源无人接收而丢失。阈值为 `0` 表示关闭。

正常单拾取与超量结算都通过 `Interacter.AddResource`，成功后触发
`ResourceGained(id, amount)`。`InteractablePickupHud` 监听该事件，在屏幕左侧显示
“显示名 × 数量”；同编号未消失的提示合并数量，每个条目独立计时后淡出。

**代价与兜底**：一个池要出现在两处——`PoolManager` 的场景数组（预算用）与注册表的一行（编号用）。
管理器启动时逐条校验，注册表里有预制体但 `PoolManager` 查不到池时，该条告警一次并跳过
（`TryGetPool` 自己也会报一次"预制体没有对应的池"），不静默失败。

**为什么固定交互物也要进存活集合**：它照样参与可交互检测与 Waiting List（炮塔正是按键交互那一类），
所以必须在 `live` 里；两者的区别只在生命周期与归属，不在 Tick 路径。

### 13.2 怪物死亡掉落生成器 `[已实现 2026-10-22]`

[EnemyDropGenerator](../../Enemy/Drops/EnemyDropGenerator.cs) 是怪物层死亡事件与交互物生成面的桥：

```text
EnemyManager 统一死亡交割
  → IEnemyDeathObserver.OnEnemyDeath(handover)
  → EnemyDropGenerator 随机出本次掉落类别数
  → 随机选不重复的若干编号
  → 每个编号按自己的资源值范围随机一具
  → InteractableManager.Launch(编号, 资源值, Hips, 上半球速度, gravity)
  → 注册表编号 → 池 → 生成
```

口径：

- **只持有编号**：掉落表条目是 `id + minAmount + maxAmount`，不持池、不持预制体；
  编号 → 池的换算仍由 `InteractableManager` 统一拥有（§13.1）。
- **先决定类别数**：生成器顶层 `minDropTypes / maxDropTypes` 决定本次死亡掉几类，
  超过有效配置条数时自动夹取；类别不重复。
- **每类只生成一具**：在非空编号中等概率选出不重复的类别，每个中选类别只生成一个实体。
- **条目的范围是资源值**：`minAmount / maxAmount` 是该具携带的补给值，不是实体数量。
- **Hips 出生**：读取 `EnemyCorpseHandover.HipsWorld` 的平移；A/B 两档都在死亡交割前已准备好该矩阵。
- **上半球喷射**：方向 Y 分量在 `[minUpwardY, 1]` 均匀采样，环绕角在 `[0, 2π)` 均匀采样，
  因此方向在指定球带内按立体角均匀分布；每具独立随机速度和方向。
- **统一生成路径**：每具都构造 `InteractableSpawnRequest` 调 `InteractableManager.Launch`，
  不直接 `Rent` 池。
- 总资源量 = 各中选类别随机资源值之和；实体数量始终等于本次选中的类别数。

`EnemyManager` 通过 `IEnemyDeathObserver` 广播死亡，与唯一尸体接收方 `IEnemyCorpseSink` 分离；
旁路异常会被隔离，不会阻断尸体交割。

### 13.3 层与资源

- **层**：交互物单独一层（如 `Interactable`）。碰撞矩阵里关掉 `Interactable × 怪物` 与 `Interactable × 玩家`，
  避免掉落物被怪物踢走、被玩家踩到或绊住。
  **矩阵只管接触生成，不管查询**：子弹的 `hitLayerMask` 是独立参数，把交互物层加进去就仍能命中；爆炸的
  `OverlapSphere` 同理。所以"怪物踩不过去"和"子弹打得到"并不冲突。
- **预制体组件**：`InteractableWork` + `Rigidbody` + 一个基本体 `Collider` + `PhysicMaterial`。
  视觉网格不做碰撞体。
- **池**：`InteractablePool : PoolBase<InteractableWork>` + 独立 `PoolSettings` 资产，登记到 `PoolManager`。
  预热数量按**单波峰值掉落数**取，不要按上限取（预热远超实际负载会把闲置率顶到 50% 以上，见 PoolDesign §5.6 的读数）。
- **序列化字段名一旦上预制体就不能改名**（会被场景/预制体 override 按名引用，见 code-conventions §2）。
- 池容器建议放在离玩法区域很远的位置：`Rent` 的激活瞬间如果在原点参与物理，会推开附近的东西。

### 13.4 固定中继器 `[按键主流程、材质表现与射击受击已实现；Target 待接入]`

中继器当前已实现按键交互主流程，并把能源权威状态集中到 `EnergyRepeaterWork`：

1. `Empty / Energy / Temporary` 能源轴；
2. 通过 `IEnergyCarrier` 存取真实能源；
3. `Temporary` 状态按固定速率流失临时能量；
4. `EnergyRepeaterMaterialController` 引用 `EnergyRepeaterWork`，维护本中继器独立的材质副本。

独立表现、射击和怪物 Target 脚本只允许单向引用 `EnergyRepeaterWork` 并读取 / 调用它，
`EnergyRepeaterWork` 不反向依赖它们。

#### 13.4.1 模块结构

```text
EnergyRepeaterWork : FixedInteractableWork
 ├─ EnergyRepeaterState：Empty / Energy / Temporary
 ├─ IsEnergyWaiting：Energy 且不在 Working（Ready / Waiting 都仍属于业务 EnergyWaiting）
 ├─ RequestInteract()：真实能源存入、取出及事件分发
 ├─ TickFixed()：EnergyWorking 计时与 Temporary 能量流失
 ├─ TryApplyTemporaryEnergy()：玩家线弹受击的临时能量入口
 ├─ TryApplyTemporaryDamage()：怪物攻击扣减临时能量，并返回是否打空
 └─ ForceEnergyWaiting()：关卡流程直接恢复真实能源并强制进入 EnergyWaiting

EnergyRepeaterWork Inspector
 ├─ realEnergyAmount
 ├─ energyWorkingDuration
 ├─ temporaryEnergyInitialValue
 └─ temporaryEnergyDrainPerSecond

IEnergyCarrier
 └─ 玩家侧真实能源检查 / 移出 / 接收契约

EnergyRepeaterMaterialController : MonoBehaviour
 ├─ 显式引用 EnergyRepeaterWork / 模板 Material / Renderer[]
 ├─ 创建每个中继器独占的运行时 Material 副本
 └─ 根据 EnergyState + InteractablePhase 驱动颜色、发光与脉冲

EnergyRepeaterVisualSettings : ScriptableObject
 └─ 四种表现的颜色、发光、单程耗时与过渡时间

EnergyRepeaterBulletReceiver : MonoBehaviour, IBulletHitReceiver
 ├─ 显式引用 EnergyRepeaterWork / LevelFlowController / HitRepeaterEventID
 ├─ Inspector Enable Receiver：关卡流程开关，关闭后整条受击路径阻断
 └─ 仅 Power 子弹成功写入临时能量后分发命中事件

EnergyRepeaterTarget : FlowFieldTargetProvider, ITarget
 ├─ 显式引用 EnergyRepeaterWork / LevelFlowController / TemporaryEnergyDepletedEventID
 ├─ 仅 TemporaryWaiting 查询为可导航、可攻击目标
 └─ 怪物攻击扣减临时能量；仅伤害导致归零时分发自己的事件

EnergyRepeaterBuffRangeIndicator
 ├─ EnergyWaiting 时显示 5m、宽 0.1m 的运行时白色圆环并淡入淡出
 └─ 编辑器选中时预览内外圆环，不改变运行时显示逻辑
```

#### 13.4.2 能源业务轴

能源状态是独立于 `InteractablePhase` 的一条业务轴：

```text
EnergyRepeaterState
├─ Empty
├─ Energy
└─ Temporary
```

其含义：

| 状态 | 真实能源 | 临时充能 | 可用于关卡传递 |
|---|---:|---:|---:|
| `Empty` | 无 | 无 | 否 |
| `Energy` | 有 | 无 | 是 |
| `Temporary` | 无 | 有 | 否 |

强制规则：

- 三态互斥，不存在真实能源与临时能量同时存在的组合；
- 临时充能不推进关卡，也不能被当作真实能源取出；
- `Temporary` 持有临时能量值；该值随时间流逝而衰减，归零后回到 `Empty`；
- 玩家在 `Temporary` 下存入真实能源时，中继器进入 `Energy`，同时清空临时能量；
- `Empty` 是旧中继器的正常状态，玩家不能从 `Empty` 取出能源。

材质混合 / 过渡统一体现 `Empty / Temporary / Energy` 三种能源状态，并叠加 `Working / Waiting`
形成四种表现。材质脚本只单向读取 `EnergyRepeaterWork.EnergyState`、`Phase` 和
`TemporaryEnergyNormalized`，不维护第二份能源状态。

#### 13.4.3 按键存取规则

中继器的两种按键行为共用一个 `Waiting` 入口。`Waiting` 只表示玩家当前可以按 F，
不表示中继器处于何种能源状态。

玩家侧新增窄能力接口，不让中继器依赖具体玩家组件：

```csharp
public interface IEnergyCarrier
{
    float Energy { get; }
    bool HasRealEnergy { get; }
    bool TryRemoveRealEnergy(out float amount);
    bool TryAcceptRealEnergy(float amount);
}
```

`EnergyRepeaterWork.RequestInteract(IInteractor interactor)` 的基本判断：

| 中继器状态 | 玩家携带真实能源 | 结果 |
|---|---:|---|
| `Empty` | 无 | 拒绝，无状态变化 |
| `Empty` | 有 | 存入：玩家移除能源 → 中继器进入 `EnergyWorking` |
| `Temporary` | 无 | 拒绝，无状态变化 |
| `Temporary` | 有 | 存入：玩家移除能源 → 清空临时能量 → 中继器进入 `EnergyWorking` |
| `Energy` | 无 | 取出：玩家先接受能源 → 中继器进入 `TemporaryWaiting` |
| `Energy` | 有 | 拒绝，无状态变化 |

交互动作必须保持原子性：

- 存入时，玩家侧成功移除能源后，中继器才写入真实能源；
- 取出时，玩家侧成功接受能源后，中继器才清除真实能源；
- 任意一侧失败时，两边都不改变，`RequestInteract()` 返回 `false`。

`Empty / Temporary → Energy` 会进入 `Working`，调用 `GetEnergyEventID`，等待
`energyWorkingDuration` 后进入 `EnergyWaiting` 并调用 `EnergySettleEventID`。
`Energy → Temporary` 不经过 `EmptyWorking`，直接进入 `TemporaryWaiting` 并调用
`EnergyLostEventID`。中继器不应进入 `Consumed`，否则会从固定物存活集合永久退役。

`ForceEnergyWaiting()` 是关卡流程使用的直接业务重置入口，不是交互或调试路径：它把
`storedRealEnergy` 恢复为当前中继器配置的 `realEnergyAmount`，清空临时能量和 Working
计时，并把组合状态直接置为 `EnergyWaiting`。它不模拟 `EnergyWorking`，也不分发
`GetEnergyEventID / EnergySettleEventID`。典型用途是玩家能源流失事件发生后，由关卡流程
控制器重置某个固定中继器。

玩家侧由 `PlayerData` 实现 `IEnergyCarrier` 并保存真实能源，`Interacter` 实现同一接口并
只向 `PlayerData` 转发。中继器使用自身 Inspector 字段 `realEnergyAmount` 作为本次
可提供的独立能源数量；玩家接收时把 `Energy` 与 `TotalEnergy` 同时设为该数量，持有期间
只有 `Energy` 按配置速率流失，`TotalEnergy` 保持为本次能源条总量；全部交出后两者归零。

`PlayerData` 有两类归零路径：

- 时间流逝使 `Energy` 从正数降到 0：先清空 `TotalEnergy`，再分发
  `PlayerLostEnergyEventID`；
- 通过 `TryRemoveRealEnergy()` 存入中继器：清空 `Energy / TotalEnergy`，不分发该事件。

`PlayerEnergyHud` 在 `TotalEnergy > 0` 时淡入屏幕中下方能量条，显示白色边框、透明背景
和淡蓝色填充；填充比例是 `Energy / TotalEnergy`，归零后淡出。

#### 13.4.4 Tick 规则

`FixedInteractableWork.Tick()` 已经统一执行“通用检测 → `TickFixed()`”。中继器只在自己的
业务轴内分派，不重写通用检测：

| 能源状态 | `TickFixed()` 行为 |
|---|---|
| `Empty` | 无计时；保持可检测 |
| `Energy` | 仅 `Working` 阶段推进真实能源交接计时；结束后进入 `Waiting` |
| `Temporary` | 临时能量按时间持续衰减；归零 → `Empty` |

业务组合状态只有四种：

```text
EmptyWaiting
EnergyWorking
EnergyWaiting
TemporaryWaiting
```

`EnergyWaiting` 的业务定义为 `EnergyState == Energy && Phase != Working`。
底层通用检测仍会在 `Waiting ↔ Ready` 间维护“玩家是否进入交互半径”，
但 `Ready` 不是独立的能源业务相位；玩家离开交互半径时中继器仍然处于业务 `EnergyWaiting`。

#### 13.4.5 仅玩家子弹受击交互

临时充能由独立的 `EnergyRepeaterBulletReceiver` 写入：

```text
玩家线弹环境命中
  → EnergyRepeaterBulletReceiver.OnBulletHit()
  → EnergyRepeaterWork.TryApplyTemporaryEnergy()
  → Empty / Temporary 进入或重置 Temporary
  → EnergyRepeaterBulletReceiver 分发 HitRepeaterEventID
```

规则：

- `EnergyRepeaterBulletReceiver` 显式引用 Work、LevelFlowController 和 `HitRepeaterEventID`；
- Receiver 的 Inspector `Enable Receiver` 是关卡流程开关，不是调试选项；它用于按关卡或
  关卡阶段控制玩家线弹能否给该中继器充能。例如第一关关闭、第二关开启；
- `Enable Receiver` 为 false 时，即使子弹带 Power 也不会写入中继器或分发命中事件；
- 只有 `IBulletHitReceiver.OnBulletHit(..., power: true)` 才允许继续；
- 只有 Work 成功接受临时能量后才分发 `HitRepeaterEventID`；
- 受击不触发 `GetEnergyEventID / EnergySettleEventID / EnergyLostEventID`；
- 每次玩家线弹命中都把临时能量设置到同一个固定值，不做累加；
- 临时能量从该固定值开始随时间流逝而衰减，归零后进入 `Empty`；
- 固定值与衰减速率直接由 `EnergyRepeaterWork` 的 Inspector 字段提供；
- 真实能源在中继器内时 `TryApplyTemporaryEnergy()` 返回 `false`，不产生受击事件；
- Work 通过递增 `TemporaryEnergyResetVersion` 告诉材质控制器重新执行 Temporary 入场混合，
  不使用刷新事件回调。

#### 13.4.6 怪物导航与伤害目标

`EnergyRepeaterTarget` 派生自 `FlowFieldTargetProvider` 并实现 `ITarget`，因此可以进入
现有 AI 的目标注册链。目标是否出现在场景注册与 AI 的 `targetProviders` 中由关卡装配决定；
业务状态不会动态注册或注销流场目标，只改变状态查询结果。

`targetIndex` 默认是 `-1`，表示该中继器实例在业务上不注册为 Target；需要注册的实例必须
配置非负索引，并同时指定有效的 `targetCatalog`。流场服务会拒绝被列入目标列表但仍保持
`-1` 的实例，以暴露接线遗漏。

| 中继器状态 | Valid | Attackable | Health | MaxHealth |
|---|---:|---:|---:|---:|
| `TemporaryWaiting` | true | true | 当前临时能量 | 临时能量初始值 |
| 其余状态 | true | false | 0 | 0 |

怪物伤害路径：

```text
MonsterAttack 物理扫掠
  → EnergyRepeaterTarget.ReceiveDamage()
  → EnergyRepeaterWork.TryApplyTemporaryDamage()
  → TemporaryEnergy 扣减
  → 若本次伤害归零：进入 EmptyWaiting
  → EnergyRepeaterTarget 分发 TemporaryEnergyDepletedEventID
```

规则：

- 只有 `TemporaryWaiting` 能被 AI 查询为可导航、可受伤目标；
- 伤害扣除量等于 `TemporaryEnergy` 的减少量，最低夹到 0；
- 归零事件由 Target 自己持有 `LevelFlowController` 与事件 ID；
- 归零不触发 `GetEnergyEventID / EnergySettleEventID / EnergyLostEventID`；
- 时间自然流失归零不触发 `TemporaryEnergyDepletedEventID`；
- 目标被打空后的下一次查询即变为不可攻击，但流场注册身份保持；
- 中继器物理层必须加入怪物近战 `attackTargetLayers`，否则 `MonsterAttack` 无法发现该目标。

中继器还可以被机枪塔 `FixedDefenseWork.energyRepeater` 可选引用，形成充能连接：
机枪塔重新启动要求中继器 `IsEnergyWaiting`，已启动后可由真实或临时能量维持，
只有中继器完全为空才强制停用。该分支不改变中继器状态机，详见
[固定防御设施-设计文档.md](固定防御设施-设计文档.md) §4.2。

#### 13.4.7 材质表现

`EnergyRepeaterMaterialController` 使用显式引用装配，不在运行时做组件、层级或 Shader 属性查找：

- `energyRepeater`：状态与临时能量来源；
- `sourceMaterial`：作为模板的共享材质资产，控制器不会直接修改它；
- `targetRenderers`：所有需要写入状态的 Renderer；
- `visualSettings`：颜色、HDR 发光、脉冲单程耗时和过渡时长。

初始化时从模板创建**一个属于本中继器的运行时 Material 副本**，并通过 `sharedMaterial`
赋给全部目标 Renderer。之后只修改该副本；不同中继器之间互不影响，也不改变模板资产。
若以后同一中继器需要多个不同模板，则把该字段扩展为逐 Renderer 的模板数组。

| 组合状态 | 表现 |
|---|---|
| `Empty + Waiting` | 黑色、低发光 |
| `Energy + Working` | 白色 / 黑色等速线性脉冲 |
| `Energy + Waiting` | 稳定白色 |
| `Temporary + Waiting` | White / Black / BaseColor 线性三色混合；亮度与底色权重随临时能量生命周期衰减 |

`EnergyWorking` 的闪烁参数使用“单程耗时”：例如 `0.1s` 表示黑色到白色需要 `0.1s`，
白色再回到黑色还需要 `0.1s`，完整周期为 `0.2s`。`Temporary` 不做脉冲。
`temporaryEmptyBrightnessScale` 控制临时能量耗尽前白色亮度仍保留的比例。
进入 `EnergyWorking` 时相位从白色峰值开始，避免先停在黑色等待半个周期。

Temporary 的底色权重按生命周期先增后减：

- 起点为 0；
- 生命周期 `temporaryBaseColorPeakProgress`（默认 20%）达到
  `temporaryBaseColorMaxWeight`；
- 之后线性下降到终点 0。

混合顺序是白 / 黑先在线性亮度轴上生成灰阶基底，再用底色按先增后减的权重覆盖：

```text
Decay = Remaining / (1 + Sharpness * (1 - Remaining))
Grayscale = Lerp(Black, BrightColor, Lerp(EmptyBrightness, 1, Decay))
FinalBase = Lerp(Grayscale, BaseColor, BaseColorWeight)
```

白色和黑色在灰阶基底中地位对等；底色不参与白黑竞争，只作为第二层覆盖。
`temporaryEmptyBrightnessScale` 默认改为 0，因此完整生命周期结束时灰阶基底回到纯黑。
最终自发光由 `FinalBase` 乘统一 HDR 强度得到，不独立相加白色与底色发光。

进入 Temporary 时先用 `temporaryEntryBlendDuration` 从当前状态颜色快速混合到亮色基底，
再开始衰减。灰阶亮度使用反比例曲线：

```text
remaining = TemporaryEnergyNormalized
progress = 1 - remaining
decay = remaining / (1 + temporaryDecaySharpness * progress)
grayBrightness = Lerp(temporaryEmptyBrightnessScale, 1, decay)
```

`temporaryDecaySharpness` 越大，前半段下降越陡、后半段越平缓。

过渡从控制器当前显示颜色开始，而不是从上一个状态的配置颜色开始：

- `EnergyWorking → EnergyWaiting`：当前闪烁颜色快速混合到稳定白色；
- `EnergyWaiting → TemporaryWaiting`：先从当前颜色在
  `temporaryEntryBlendDuration` 内快速混合到亮色基底，再进入反比例衰减；底色权重在
  Temporary 生命周期前段快速上升；
- 其他状态进入 `EmptyWaiting`：从当前颜色混合到黑色。

材质属性通过类初始化时缓存的 `Shader.PropertyToID` 写入 `_BaseColor` / `_Color`、
`_EmissionColor` 和 `_UseEmission`。运行期间创建的材料副本在组件销毁时销毁。

#### 13.4.8 Buff 范围提示

`EnergyRepeaterBuffRangeIndicator` 是运行时场景物体，不是 Scene Gizmo：

- 以中继器为中心、平行地面；
- 外半径 5m，边框宽度 0.1m；
- 白色半透明 Mesh 圆环；
- 业务状态 `EnergyWaiting` 时淡入，离开后淡出；
- 玩家是否在 2m 交互半径内不影响显示，`Ready` 也不会让提示圈消失。

编辑器选中该组件时，用 `OnDrawGizmosSelected` 绘制同样的外圈与内圈作为配置预览；
这只是编辑期辅助线，不参与运行时显示。中继器本身不再包含运行时 Gizmo。

#### 13.4.9 日志与配置检查

`EnergyRepeaterWork`、`PlayerData`、`EnergyRepeaterMaterialController` 均采用
“总开关 + 分项开关”的日志结构：

- Work：生命周期、状态变化、按键请求、能源转移、Working / Temporary 进度与关卡事件；
- PlayerData：能源初始化、接收、给出、每秒衰减、衰减归零；
- MaterialController：状态切换，以及 Empty / EnergyWorking / EnergyWaiting / Temporary 各自的采样值、
  实际材质颜色和发光。
- Target：被忽略的非 Temporary 命中、实际伤害扣减、归零事件分发及缺失引用告警。

持续状态日志使用可调输出间隔。Work、PlayerData 和 MaterialController 都提供右键输出当前状态的菜单。
中继器不提供强制业务状态或自动状态循环组件；状态只通过按键、玩家受击、怪物伤害和
关卡流程的正式入口推进。

`FlowFieldTargetProvider` 的 `targetIndex=-1` 表示实例明确不注册为 Target；
非负值必须能由 `targetCatalog` 解析出稳定 id。流场初始化和 AI 绑定会检查该配置。

## 14. 范围与暂缓项

### 14.1 暂缓

- **联机同步**：本轮不写任何网络代码（见 §14.2）。
- **防御建筑的具体玩法**（购买 / 升级 / 拆除的界面与数值）：本模块只提供"重叠 → 按键 → 结算"的通路。
- **异步拾取表现**（飞向玩家、拖尾、音效）：掉落物当前是"投递完立刻转 `Consumed`"（同帧走完 `Ready → Working → Consumed`）；
  要做表现就让 `Working` 跨几帧，相位与回收判据都不用改。
- **交互物的推拉玩法**（`project-schedule.md` 的"推拉交互"）：依赖玩家侧姿态与状态，另行设计。

### 14.2 为联机保留的三条缝

本轮不做联机，但以下三条现在就要守住，代价为零、以后省一次重构：

1. **检测与裁决分离**：检测是逐物体的本地事实收集，裁决是管理器的唯一决定。联网时只需把"候选从哪来"换成权威端的实现。
2. **管理器是唯一写出点**：Waiting List 与焦点都只有管理器写，迁移到权威端时不需要重新确定写者。
3. **Waiting List 与检测结果都是纯本地的运行时数据**，读方只借读、不持有，不进同步状态
   （联网时要同步的是交互物本身的存在与位姿，而不是"谁当前可交互"）。

真正决定联网成本的是**物理同步**（几百具同步 transform 不可行，通行做法是只同步出生时的位置/速度/种子，
之后各端本地模拟），而不是检测点在哪一端。

## 15. 调试与观测 `[当前交付范围]`

按池模块 `PoolStats` + 右键输出统计的样式，提供：

存活数 / 飞行中数 / Waiting 数 / `Working` 数 / 每帧检测次数 / 每帧射线次数与预算命中次数 /
被遮挡剔除次数 / 结算次数 / 单帧峰值。

另加一个 Inspector 开关的场景 Gizmos：画出每具的检测半径与遮挡射线（命中红、通过绿），
调半径与遮挡层时用。

## 16. 结项裁决与不做项

1. **运动侧与交互侧是否拆成两条独立字段**：当前倾向拆（§5.1 的两条链），但运动侧形态未定；
   若拆，需要定义非法组合的开发期检查规则。
2. **终态是哪个相位**：**已按掉落物定案** —— `Working` 是结算相位、`Consumed` 才是终态（管理器只认它；
   `FlyingInteractableWork` 投递完立刻转 `Consumed`）。若以后出现"结算要开界面 / 长驻"的类型（炮塔），
   再单独决定那一类要不要另一种出口。
3. **防御建筑是否也走池**：掉落物确定走池；建筑常驻场景，需要单独的容量诉求。
4. **交互半径、落定阈值、迟滞口径**的具体数值，以及"每具覆盖"的粒度。
5. **物理段的活跃上限**：**不做**；交付版由同类超量回收与池预算控制。
6. **Waiting 的迟滞**：**不做**，使用当前单半径检测。
7. **检测错峰轮转**：**不做**。
8. **每帧射线预算**：**不做**；当前数量与分布已通过发布包验收。
   **量级参考**：一次射线约 2~5µs，几十条/帧无感、上百条开始显眼（占 60fps 预算 1~3%）、上千条会咬帧；
   而距离遍历本身到千级也只有 0.1ms 量级。所以只有"半径放大 / 多主体 / 掉落物密集堆一点 / 总数上千"时才需要它。
9. **Waiting List 的排序**：**已定案** —— 管理器**不做排序**（Waiting List 只回答"有哪些"）；
   顺序由聚合视图按"到检测基准点的距离分档"提供，同档保持进入顺序（§10.1）。

## 17. 实施状态 `[当前交付范围已完成]`

> 本节状态按 2026-10-31 发布包验收更新：`[已实现]` 表示代码已写且完整流程跑通；
> 剩余未列实现项均已在 §16 标为不做。

| 步骤 | 内容 | 状态 |
|---|---|---|
| 1 | 契约与元素骨架：`InteractableWork` 三条状态链与 `Mark*`、`IPooledElement` 实现 | `[已实现]` |
| 2 | 池与管理器：`InteractablePool` + `PoolSettings` 资产 + `InteractableRegistry` 注册表资产 + `InteractableManager`（编号预解析、固定注册、存活集合与三步时序） | `[已实现]` |
| 3 | 可交互检测：距离 + 遮挡射线 | `[已实现]`；射线预算、迟滞与检测错峰不做 |
| 4 | 物理段落：脚本飞行 → 接触交接 → 物理段 → 速度阈值停稳（`FlyingInteractableWork`） | `[已实现]` |
| 5 | Waiting 聚合与角色接线：管理器产出只读 Waiting List、`InteractableAggregator`、列表 HUD、同类超量回收与左侧获得提示已完成；正式“正在交互”状态与高亮不做 | `[已实现]` |
| 6 | 两类交互物叶：立即型（`FlyingInteractableWork` + 补给投递已跑通）/ 固定按键型（`FixedInteractableWork` 提供公共基类，`FixedDefenseWork` 实现防御业务） | `[已实现]` |
| 7 | 场景装配、层与碰撞矩阵、完整实机验收 | `[已实现]`（掉落、拾取、高数量回收和 UI 均通过发布包验收） |
| 8 | 怪物死亡掉落：`IEnemyDeathObserver` 旁路广播、按编号配置掉落表、Hips 上半球喷射、统一 `InteractableManager.Launch` | `[已实现]` 2026-10-22 |
| 9 | 固定中继器：按键能源循环、PlayerData / Interacter 能源载体、独立材质副本与状态过渡、玩家线弹受击与事件、5m Buff 范围提示、能量流失事件与能量条、分级日志、怪物导航 Target 与伤害扣减 | `[脚本已完成]` 2026-11-22；场景目标注册和 AI 接线按关卡装配 |
