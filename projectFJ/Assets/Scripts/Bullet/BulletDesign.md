# 子弹系统设计文档（Shoot、BulletManager、BulletWork）

> **结项状态（2026-10-31）：已完成。** 枪弹、手雷、命中裁决、特效与落点绘制均已接入发布包；
> 未实现扩展按 [设计文档结项审计](../设计文档结项审计-2026-10-31.md)标为不做。
>
> 面向 `Assets/Scripts/Bullet/` 的正式设计，是子弹模块的**权威来源**；代码注释只保留简要契约并指向本文档。
> 正文中的旧状态标记只用于解释历史设计；当前最终状态以本文开头的结项状态与
> [设计文档结项审计](../设计文档结项审计-2026-10-31.md)为准。
> 关联文件：[Shoot/Shoot.cs](Shoot/Shoot.cs)（武器侧射击组件基类，2026-09-13 由 BulletManage 改名）、
> [ShootDesign.md](ShootDesign.md)（射击侧：开火分发、弹道落点、后坐与晃动表现）、
> [BulletWork/BulletWork.cs](BulletWork/BulletWork.cs)（被池化子弹元素）、
> [BulletData/BulletData.cs](BulletData/BulletData.cs)（子弹数值资产）、
> [../Pool/BulletPool.cs](../Pool/BulletPool.cs)（子弹池）、
> [../Pool/PoolDesign.md](../Pool/PoolDesign.md)（对象池与池管理器）、
> [../playercontroller/player-controller-design.md](../playercontroller/player-controller-design.md)（角色控制器与瞄准）、
> [../playercontroller/code-conventions.md](../playercontroller/code-conventions.md)（代码规范）。

---

## 1. 目标与职责边界

- **判定不用物理子弹**：不做带 Rigidbody 的物理子弹飞行，命中判定走**射线 / 胶囊体查询**。
  理由：大量物理子弹要进物理场景注册、按物理步进采样，高速时还必须开 CCD（内部同样是扫掠），
  而触发回调又不提供穿透需要的命中顺序（见 §9.5）。
- **判定与表现分离**：判定只产出"命中结果"；曳光、命中特效、枪械抖动等表现由各自的持有者消费（§7、§8）。
- **判定路径零托管分配**：查询本身不产生堆分配（§9.2）。
- **子弹元素走对象池**：子弹本体（GameObject）由 `BulletPool` 复用；判定与池无关，池也解决不了判定（§9.3）。
- **数值数据驱动**：初速、散布、胶囊体参数、寿命等进 ScriptableObject / Inspector 可调参数（见根 `AGENTS.md`）。
- **不开火状态机**：不为"开火"在角色状态机或动画状态机中新增状态（§8.3）。

**本轮范围**：步枪弹、手枪弹，以及手雷的定时引信与爆炸结算；手雷细节见 §10.1。

## 2. 现状（代码事实）

| 文件 | 现状 |
|---|---|
| `Assets/Scripts/Bullet/Shoot/Shoot.cs` | 射击组件基类（抽象，含属下的 `GunShoot` / `RifleShoot` / `PistolShoot` / `GrenadeShoot`）：节奏裁决、表现输出骨架已落地，数值走 `ShootData`；被 `GrenadeArcPreview` 经 `GetComponentInChildren` 读取初速 |
| `Assets/Scripts/Bullet/BulletData/BulletData.cs` | 弹道 `bulletInitialSpeed`、`gravity`、`bulletWeight`；怪物命中冲量 = `bulletWeight × 当前速度大小`，速度已包含重力累积；另有临时 `damage`；判定 `sweepRadius` / `hitLayerMask` |
| `BulletData` 资产 | `PistolData.asset` / `RifleBulletData.asset` / `GrenadeData.asset` 是同一个类的实例，靠命名区分用途 |
| `Assets/Scripts/Bullet/BulletWork/BulletWork.cs` | `[已实现]` 2026-09-15：池契约 + 四相位（Idle / Live / Work / Death）+ 本发数据 + 初始化 `Init` + 无参状态边回调 `EnterLive` / `EnterWork` / `EnterDeath` + `Tick`（分派 `TickLive` / `TickWork`）+ `ResetForPool`；2026-10-22 增加枪弹 / 爆炸怪物查询、代理反查与带仰角施加受击入口 |
| `Assets/Scripts/Bullet/BulletManager/BulletManager.cs` | `[已实现]`：`IBulletLauncher` 实现；一种弹一个管理器，借出 → 注入可选怪物命中查询服务 → 交给子弹 → 每帧按相位调度 → 终态复位并归还；执行顺序 1200 |
| `Assets/Scripts/Pool/BulletPool.cs` | 只有 `PoolBase<BulletWork>` 类型绑定；不复位元素（复位归业务，见 [PoolDesign.md](../Pool/PoolDesign.md) §4.5） |
| `Assets/Scripts/Bullet/BulletWork/LineBulletWork.cs` | `[已实现]`：`TickLive → TryResolveHit → ApplySelectedHit` 三段；查询填充列表，`TrySelectEnemyHit` 选择目标，选定后才施加伤害/冲量；子弹自身 TrailRenderer 随 `Live / Work / Death / ResetForPool` 启停与清理 |
| `Assets/Scripts/Bullet/BulletWork/RifleBulletWork.cs` / `PistolBulletWork.cs` | `[已实现]`：两个身份叶，行为继承 `LineBulletWork`；环境命中走 `OnHit`，怪物命中走 `OnEnemyHit`，当前都只追加调试日志 |
| `Assets/Scripts/Bullet/BulletWork/EnemyHitQueryService.cs` | `[已实现]`：BulletManager 持有的复用查询服务；空间哈希粗筛 → `EnemyManager.QueryHits` → 可选 `TriggerHit` |
| `Assets/Scripts/Bullet/BulletData/GrenadeThrowPath.cs` / `GrenadeThrowPathData.cs` + `Tools/bake_grenade_throw_path.py` | `[已实现]` 2026-09-16：手雷出手点的运行时求解（Hips 局部 + 俯仰旋转）、自动生成的数据表（由逐帧采集烘焙，可实测均值覆盖）与烘焙脚本；见 §10.1.1 |
| `Assets/Scripts/Bullet/BulletData/GrenadeExplosionSettings.cs/.asset` | `[已实现]` 2026-10-22：弹片数量 / 范围 / 半径、中心与边缘伤害 / 冲量、击飞距离 / 抬升 / 时长 |
| `Assets/prefabs/RifleBullet.prefab` / `PistolBullet.prefab` | 根节点挂 `RifleBulletWork` / `PistolBulletWork`（2026-09-15 由基类换为叶子）；子节点是一个 capsule（Transform + MeshFilter + MeshRenderer，**没有 Collider**、没有 Rigidbody —— 子弹自身不参与物理，判定全在子弹自己的扫掠里） |
| `PlayerInputState` | `FireHeld`（连续）/ `FirePressed`（边沿）已由 `AimingGroundStateBase.TickShoot` 消费（边沿走本帧信号副本 `HadSignalThisFrame`） |
| 角色状态机 | 瞄准态每帧产出准星射线（`LastAimPoint` / `LastAimHit`）；开火与投掷相关转换边已接入（投掷走廊见 [player-controller-design.md](../playercontroller/player-controller-design.md) §6.6） |

另：射击组件挂在 `grenade` / `pistol` / `rifle` 三个武器预制体上，各配一份 `bulletData`（子弹物理）与
`shootData`（武器手感，三把武器各一份）；三个预制体的 `m_Script` 已分别指向 `RifleShoot` / `PistolShoot` /
`GrenadeShoot`；字段名 `bulletData` / `shootData` 被预制体按名序列化，**改字段名会静默丢值**。

### 2.1 玩家 Shoot 能量 Buff `[已实现]`

Buff 只对玩家武器生效，机枪塔等固定防御不参与：

```text
Shoot.CommitShot()
  → PlayerData.HasPowerBuff()
     ├─ PlayerData.Energy > 0
     └─ 或固定半径内存在业务状态为 EnergyWaiting 的中继器
  → CurrentShotPower
  → ShotRequest.Power
  → BulletWork.Power
```

- 查询只在每次真正提交射击前发生一次，子弹飞行中不再查询玩家或中继器；
- `EnergyWaiting` 表示能源轴为 Energy 且不处于 Working；底层检测相位是 Ready 或 Waiting
  不影响这个业务语义，Ready 不是独立的能源业务相位；
- 固定半径使用 `Physics.OverlapSphereNonAlloc`，只查 `FixedInteractable` 层；
- 步枪、手枪的 `ShotRequest` 直接读取 `Shoot.CurrentShotPower`；
- 手雷在 `Shoot.CommitShot()` 时查询并缓存 Power；动画出手事件只把出手点与朝向交给
  `GrenadeShoot.LaunchProjectile()`。`GrenadeShoot.ExecuteShot()` 会把当时的 Power 保存为
  pending 值，避免退出瞄准时的 `AbortShotCycle()` 清空 Power；真正出手时由 Shoot 构造
  `ShotRequest` 并写入该 pending 值；
- `MachineGunShoot` 不继承玩家 `Shoot`，固定传 `Power = false`。

`BulletWork.Power` 由 `ShotRequest` 写入，归还池时清空。伤害统一使用：

```text
CurrentDamage = BulletData.damage × PowerDamageMultiplier
```

`BulletData.powerDamageMultiplier` 是 SO 参数。手雷爆炸虽不读取 `BulletData.damage`，
但其中心 / 边缘爆炸伤害也应用同一个倍率。

直线弹环境命中接口携带 `Power`；玩家线弹有 Power 时才允许中继器 Receiver 写入临时能量。
手雷不通过该命中接口，因此只获得额外伤害，不触发中继器。

枪口、命中与手雷爆炸通过 `BulletEffectManager` 把 Power 传入池化特效；
`BulletEffectWork` 在 Inspector 中按 `ParticleSystem → Normal / Power 首材质` 做一对一替换；
运行时从粒子系统所在物体获取 `ParticleSystemRenderer` 并替换首材质，多粒子系统可添加多条映射。
播放前应用，停播、归还和再次借出时恢复原始材质。
子弹自身由 `BulletWork` 在 Init 时按 Power 切换 `TrailRenderer` 和 `ParticleSystem` 首材质，
归池时恢复原始材质；步枪弹 / 手枪弹 prefab 已接好 Normal / Buff 拖尾材质。

## 3. 总体结构 `[已实现]`

> **实现状态**（2026-09-15 落地 / 2026-09-16 接线完成）：`BulletWork`（基类：工具 + 空壳）与
> `BulletManager`（`IBulletLauncher` 实现）已落地，池模块第一次有了 `Rent` / `Release` 调用者；
> 场景装配已完成（步枪 / 手枪 / 手雷三个管理器 + 各自池，管理器已指派到武器 `Shoot.bulletManager`）。
> **枪口 / 命中特效已接线**：独立池、运行时注入、枪弹发射与命中触发见 §8.5 / §11.4。
> 直线飞行弹的子类已落地（`LineBulletWork` → `RifleBulletWork` / `PistolBulletWork`，预制体已换指叶子）。

```text
玩家状态机（已有）
  姿态与输入；不新增开火状态（§8.3）
        ↓
开火组件 Shoot（武器侧，抽象基类：枪械 GunShoot / 手雷 GrenadeShoot）
  节奏裁决 · 弹道参数 · 出弹点 · 落点与方向解算 · 枪械 offset 输出
  （开火输入由玩家状态机上报，见 ShootDesign.md §4）
        ↓ 发射请求（BulletManager.Launch）
BulletManager（场景级）
  借池 · 注册 · 每帧只判终态并调 Tick · 终态复位与归池
  ——不推进、不检测、不判断命中语义、不认识子弹种类
        ↓ Rent / Release                 ↑ 每帧调用 Tick（分派与行为由子类自己写）
BulletPool（已有）                 BulletWork（基类 = 工具 + 空壳）
  只借出与归还                     工具：SetPosition / SetPreviousPosition / SetHit / Sweep /
  不复位元素（PoolDesign §4.5）          MarkLive / MarkWork / MarkDeath / ClearShotState …
                                  空壳：Tick / TickLive / TickWork / EnterLive / EnterWork /
                                        EnterDeath / ResetForPool
                                  子类：用工具写自己的调度（相位 Idle / Live / Work / Death）
```

数据流单向：**开火组件提交发射请求 → BulletManager 借池并注册 → 每帧由管理器统一调 Tick →
子弹自己推进、检测并迁移相位 → 终态由管理器复位与归还**。子弹元素不反向调用开火组件，也不认识武器。

**仿真的归属（2026-09-15 定案）**：推进、检测、命中后的后续工作**全部在子弹元素内**（`Tick` 分派到
`TickLive` / `TickWork`，状态边 `Enter*` 由元素自己触发），管理器只做调度与池的接入。这样每种子弹的差异都封在元素
里，加一种子弹不用改管理器；同时"管理器统一驱动"的好处（顺序可控、归池出口唯一、循环安全）全部保留。
代价是一处已知的：将来若要换成数组 + 批量查询（`CapsulecastCommand` / Job），需要把推进与检测从元素
搬回调度侧（§5.3）。

> **取池形状已定案（2026-09-15）：直连池组件**。`BulletManager` 在 Inspector 上持一个 `BulletPool`
> 引用，管理器与弹种 **1:1**（池持有预制体）——武器只持管理器、管理器只持池、池持预制体。
> 代价是加一种弹药要改配线；`PoolDesign` §3.4 的"按资源查找"（`TryGetPool`）在子弹侧不使用
> （它仍可用于其它池）。另注：**池仍必须登记进 `PoolManager.pools`** —— 水位线时钟、首帧预热、
> 每帧容量步进都由 `PoolManager` 驱动，没登记的池会退化成"只会当场新建"。

## 4. 组件职责 `[已实现]`

| 组件 | 持有 | 职责 | 禁止 |
|---|---|---|---|
| **开火组件**（`Shoot` 抽象基类 → `GunShoot` 枪械 / `GrenadeShoot` 手雷，武器侧） | 武器数值资产、枪口 Transform、**`BulletManager` 引用**（`Shoot.bulletManager`，唯一的发射提交入口；2026-09-15 起取代旧的 `GunShoot.bulletLauncher`）、**`PlayerData` 引用**（`Shoot.playerData`：弹药总数在背包里读与扣，武器不持弹药、不做换弹） | 接收状态机上报的开火输入 → 节奏裁决（射速 / 单发连发 / 冷却 / 背包余弹）→ 计算本发落点与方向（瞄点周围圆内随机）→ 把发射请求交给 `bulletManager`（起点 / 朝向 / `BulletData`）→ 输出枪械 offset 与后坐参数 | 不读输入、不借池、不摆放子弹、不推进、不检测、不操作相机、不持有弹药 |
| **BulletManager**（场景级，`[已实现]`） | 子弹池引用、EnemyManager / SpatialHashManager 引用、复用的 `EnemyHitQueryService`、在飞子弹列表 | 接收发射请求 → `Rent` → 把怪物查询服务注入子弹 → `Init` → 注册 → 每帧按相位调度 → 终态复位并归还 | 不决定子弹种类、不计算散布；具体命中合并与受击语义在子弹子类 |
| **BulletWork**（子弹元素**基类**） | 本发请求与弹药资产、单发状态、四相位、环境 `RaycastHit` / 怪物 `EnemyBoneHit` 结果、怪物查询服务引用、`ExcludeLayers` | 工具与空壳；`QueryEnemyHits` 只填充结果，`TryGetQueriedEnemyHit` 供策略读取，`ApplyEnemyHit` 才施加受击 | 不碰池、不自行归池、不认识武器与输入 |
| **BulletPool**（已有） | 内置 `ObjectPool<BulletWork>` | `Rent` / `Release` / 预热 / 容量步进；**只借出与归还，不复位元素**（复位归业务，见 [PoolDesign.md](../Pool/PoolDesign.md) §4.5） | 不参与判定，不认识命中结果 |

`BulletManager` 是场景级服务，与 `PoolManager` 同层（场景常驻节点），不挂在武器上；武器只持一个引用。
场景中的三个 BulletManager 实例都需要指派 `enemyManager` 与 `spatialHash`；缺任一项会告警并退化为只做
环境物理扫掠。

**在飞子弹的父级（2026-09-15）**：借出后子弹直接挂到管理器**自身**节点下（不再另建中间节点），
归还时由池把它挂回池容器（`PoolBase.OnReleaseInstance` 的 `SetParent(container, false)`）——
所以层级只表示"现在谁持有它"，往返由管理器与池各自负责一段。
位姿不受父级影响：`Init` 与 `SetPosition` 写的都是**世界**位姿（同 `Transform.position` 口径），
因此池容器 / 管理器的位置都不必是 000；会被父级传染的只有**缩放**（两个节点当前都是 1，无影响）。

**命名**：子弹自己的生命周期相位叫 `Phase`（`Live` / `Work` / `Death`），与池写入元素的 `State`
（`PooledState`：`Idle` / `Active`）**是两件事**，字段名必须区分开——一个由子弹自己写、一个由池写。

> **实现状态**：`BulletManager` 已落地（2026-09-15），池模块第一次有了 `Rent` / `Release` 调用者。
> 场景装配已完成（2026-09-16）：每个弹种一个管理器节点 + 一个池，池登记进 `PoolManager`，
> 管理器指派到武器的 `Shoot.bulletManager` 上 —— 武器活在 `player.prefab` 里、预制体不能持有场景
> 对象引用，所以这一步在场景实例上做（`HTJ_testScene` 已配好：步枪 / 手枪 / 手雷各一套）。

## 5. 驱动模型 `[已实现]`

### 5.1 子弹自带三相位，管理器只调度 `[已实现 2026-09-15]`

**推进与检测在子弹元素内，管理器只按相位调度。** 四个相位、每个相位一个 `Enter` 状态边与一个每帧入口：

| 相位 | 含义 | 进入时的状态边（触发一次） | 每帧（由子类在自己的 `Tick` 里决定） |
|---|---|---|---|
| `Idle` | 未发射 / 刚归还 —— **表示"不做工作"** | 无（由 `ClearShotState` 回到） | 不做 |
| `Live` | 飞行中 | `EnterLive()`（无参、空壳） | 子类自己写（惯例名 `TickLive`） |
| `Work` | 命中之后（引信 / 停驻 / 结算等） | `EnterWork()`（无参、空壳） | 子类自己写（惯例名 `TickWork`） |
| `Death` | 终态 | `EnterDeath()`（无参、空壳，幂等） | 不做（等管理器回收） |

进入各状态的数据**已是变量**（`Request` / `HitInfo`），所以 `Enter` 系列无参；迁移由三个出口完成
（`MarkLive()` / `MarkWork()` / `MarkDeath()`）—— 它们只做"迁移相位 + 触发对应 `Enter`"，不碰数据也不摆位置。
命中数据的记录（`SetHit`）与"是否停位"（子类自己调 `SetPosition`）也各自独立 —— 基类不预设任何命中处置。

**管理器只认"终态"这一件事** —— `Death` 就复位 + 归还，其余一律交给子弹的 `Tick`：

```text
for (i = flying.Count - 1; i >= 0; i--)        // 倒序：swap-remove 天然安全，不需要 i-- 补偿
    Death → 复位（业务侧）+ 归还池 + swap-remove
    Idle  → 复位 + 归还（状态流出错：子弹自己离不开 Idle，不归还就会永久悬空）
    Live / Work → Tick(dt)                      // 统一入口；分派由子类在重写的 Tick 里写
```

**`Idle` 出现在在飞列表 = 状态流出错，必须归还**：子弹自己无法离开 `Idle`（只有管理器经 `Init` 能把它带出去），
所以只把它从列表摘掉会让它永久悬空 —— 既不在池里可用、又不在列表里被处理。管理器走同一条回收路径
（复位 + 归还）并打一条开发期告警，线索是"有代码绕过 `MarkLive` / `MarkWork` / `MarkDeath` 改相位，
或 `ResetForPool` 之后没从在飞列表摘出"。

子弹的 `Tick` 在进入时读一次相位、选定本帧分支，所以**每帧每弹至多一次相位迁移**，迁移结果下一帧才被
观察到。由此得到两条可预期的行为：

- 命中当帧进 `Work`，同一帧不会再执行 `TickWork`；
- `TickWork` 判死当帧进 `Death`，同一帧不会被归还 —— **子弹在命中之后多活两帧**（一次 `TickWork` +
  一次回收），这是规则的结果，不是刻意的延迟。

**状态边由子弹自己触发**：`Enter` 回调在迁移发生的那一刻（`MarkLive` / `MarkWork` / `MarkDeath` 内部）被调用，
不由管理器做边检测 —— 那要求调度侧记"上次分发过的相位"，是调度器的账，写在元素上会污染元素状态
（复位还得清）。好处是"命中当刻开始读秒"这类一次性动作不需要子类自己判断"是不是第一帧"。

**`Death` 不是唯一出口**：`TickLive` 判定寿命 / 射程用尽时**直接**转 `Death`，不必经过 `Work`。

子弹种类之间的差异（弹道有无重力、检测形态、命中后的行为）全部封在元素的 `TickLive` / `TickWork` / `Enter*` 里，
管理器不出现任何按种类的分支（手雷的复用见 §10.1）。

**为什么是倒序**：摘除用 swap-remove（末尾元素搬到被摘位置 + 删末位，`List.RemoveAt(末位)` 零位移，
回收 O(1)）。倒序走到下标 `i` 时，下标大于 `i` 的元素本帧都已处理过，而搬进 `i` 的正是那个末尾元素 ——
跳过它就是对的，无需任何补偿；正序则要靠 `i--` 抵消循环的 `i++`，漏写就是"漏处理末尾元素"的经典 BUG。

### 5.2 管理器必须自己接手的保护

Manager 模式省掉了引擎逐对象调用的开销，同时也失去了引擎的保护。循环内必须自己处理：

- **循环中被销毁**：元素可能在推进过程中归池或被外部销毁，遍历要用下标 + swap-remove，不做增量枚举；
- **循环中新增**：倒序遍历只会往更小的下标走，因此**遍历过程中新增的子弹本次不会被推进**（追加在末尾，
  留到下一帧）——"同一颗子弹一帧内不被推进两次"因此是结构性成立的，不依赖注册时机。
- **相位迁移不要在同帧二次分发**：调用返回后不要再读一次相位接着处理（那会让一颗子弹在一帧内跑完
  `Live → Work → Death`），保持"每帧至多一次迁移"的可预测性。

### 5.3 为什么是管理器（口径澄清）

**不是**因为"每个子弹自己 `Update` 开销很大"，也不是因为"托管调用比引擎调用便宜多少"。已查证的官方
数据显示（§9.1）：10,000 个 `Update` 里 99.6% 花在**引擎发起调用**的机器上（Behaviour 列表遍历、
有效性检查、`ScriptingInvocation` 构造、参数校验、方法查找），用户代码只占 0.4%。而本设计**仍然每帧
每弹做一次托管方法调用**，省掉的只是上面那台机器 —— 在几十发的量级上这笔账是小数点后两位（100 发约
0.17% 的一个核），**不要拿它当性能卖点**。

管理器模式的价值在架构：

- 推进与检测的**顺序可控**，不依赖 Script Execution Order；
- 借出与归还的**唯一接入点**（子弹不碰池，"归池出口唯一"由一处保证）；
- 循环安全（遍历中归池、本帧新增）由一处兜住；
- 调试观测集中在一处；
- **子弹种类的差异不外溢到调度侧**：加一种子弹只写元素，调度侧不动。

已知代价（明确接受）：将来若要换成数组 + 批量查询（`CapsulecastCommand` / Job），需要把推进与检测从
元素搬回调度侧。在子弹这个量级上不值得为它牺牲可读性；真要上量时，下一步是把单发数据从组件字段搬到
调度侧的数组 / `NativeArray`。

### 5.4 一发子弹的时序（步枪弹 / 手枪弹）

```text
1. 玩家状态机出帧 → FireHeld / FirePressed 可读
2. 开火组件：节奏裁决通过 → 取准星基准点 → 圆内随机取偏移点 → 得到方向
                → 提交发射请求（起点 / 方向 / 初速 / BulletData）
3. BulletManager.Launch：
        Rent 一具 → 领养（挂到管理器自身节点下；归还时由池挂回池容器）
        → bullet.Init(本发请求)：请求存成变量、摆到枪口（起点 + 朝向）、相位 = Live、触发 EnterLive
        → 注册进在飞列表
4. 每帧调度（§5.1）：管理器只判终态，其余交给 bullet.Tick(dt)
   Tick  → 由子类自己写分派（基类 Tick 是空壳）；下面以"直线飞行弹"子类为例：
   Live  → SetPreviousPosition → MoveByGravity(重力, dt) → Sweep 检测
           命中 → SetHit 记录结果 → SetPosition(hit.point) 退回命中点 → MarkWork（相位 = Work）
           寿命或射程用尽 → MarkDeath（相位 = Death、触发 EnterDeath）
   Work  → 命中后的后续工作（引信 / 停驻 / 特效…），结束时 MarkDeath
   Death → 复位（业务侧：清单发状态 / 命中结果 / 清轨迹等复用表现）+ 归还池 + 摘出在飞列表（下一帧观察到）
5. 归还后回到闲置，等下一次 Rent；池只借出与归还，不复位元素（PoolDesign §4.5）
```

### 5.5 子类扩展缝：`BulletWork` 是基类 `[已实现 2026-09-15]`

`BulletWork` 是所有子弹的基类，但它**只提供"工具"与"空壳"，不含任何调度、不含任何策略**：

| 层 | 成员 | 规则 |
|---|---|---|
| **工具**（非虚） | 写状态 `SetPosition` / `SetPreviousPosition` / `SetHit` / `AddAge` / `AddDistance` / `ClearShotState`；运动 `AddVelocity` / `Move` / `MoveByVelocity` / `MoveByGravity`；迁相位 `MarkLive` / `MarkWork` / `MarkDeath`；查询 `StepDistance` / `StepDirection` / `Sweep` / `IsPreviousHit` | 每个**只做一件事、只认入参、不含任何流程与业务判断**；子类随便调、随便组合 |
| **空壳**（虚） | `EnterLive` / `EnterWork` / `EnterDeath` / `Tick` / `TickLive` / `TickWork` / `ResetForPool` | **全部是空方法体** |
| **初始化流程**（非虚） | `Init` | 唯一的非虚流程：管理器 `Rent` 之后的固定入口（写基类状态 + `MarkLive`） |

**调度完全在子类手里**：基类的 `Tick` 是空壳、不写任何分派，子类自己决定"按相位调什么、什么时候迁相位、
什么时候结束"；`TickLive` / `TickWork` 只是两个惯例名（同样空壳），想用就用、不想用就完全不碰。

子类用这些工具能拼出来的典型形态：

| 想要的行为 | 子类怎么写 |
|---|---|
| 直线飞行弹（`[已实现]`：`LineBulletWork`，两个叶子见 §12） | `Tick` 按相位分派；`TickLive`：`SetPreviousPosition(Position)` → `MoveByGravity(Data.gravity, dt)` → `Sweep(PreviousPosition, StepDirection(), StepDistance(), Data.sweepRadius, Data.hitLayerMask.value, out hit)`；命中则 `SetHit` + `SetPosition(hit.point)` + `OnHit`（命中处置扩展缝）+ `MarkWork`；再 `AddAge` / `AddDistance`，寿命 / 射程到点 `MarkDeath` |
| 穿甲（命中不停） | 同上，但命中分支先滤掉同一个目标：`IsPreviousHit(hit.collider)` 为真就跳过；否则只 `SetHit`（不 `MarkWork`、不停位），子弹继续飞 |
| 跳弹 | 命中分支 `SetHit` + 反射 `Velocity` |
| 引信弹 | 命中分支 `SetHit` + `MarkWork`；`EnterWork` 开始读秒；`TickWork` 到点 `MarkDeath` |
| 手雷（抛物线） | 脚本段：`MoveByGravity(Data.gravity, dt)`（**恒定加速度精确步**，轨迹与解析抛物线逐点重合；重力**以手雷自己的 `GrenadeData` 为准**）+ 逐段球扫掠，接触即停；**接触后交物理**（打开碰撞体 + 把接触瞬间速度交给 Rigidbody，反弹 / 滚动由 PhysX 算）→ `Work` 等引信；到点执行一次空间哈希范围粗筛 + 批量弹片精测 |
| 射线 / 激光 | `Sweep` 换参数，或直接调 `Physics.Raycast` |
| 追踪 / 减速 | 推进前改 `Velocity` |

**手雷的"脚本段 → 物理段"交接契约**（`GrenadeBulletWork`，`[已实现]` 2026-09-16）：

- **飞行段 = 脚本接管**（`isKinematic = true` + 碰撞体关闭）：位姿由脚本写、PhysX 不插手、也不推挤路上的
  其它刚体；轨迹是恒定加速度精确步 ⇒ **第一段落点与预览同口径**（详见 §10.1.1）。
- **接触帧 `EnterPhysicsOnContact`**：位置从球扫掠接触点沿法线外推到"碰撞体刚好贴面"
  （`碰撞体半径 − 扫掠半径 + 5mm 安全余量`，避免带着穿透进物理 → 穿透恢复会灌能量、表现为莫名弹一下）
  → 打开碰撞体 → `isKinematic = false` → 速度交给刚体（= 脚本算出的接触速度）、角速度清零、唤醒；
  之后的反弹 / 滚动 / 二次碰撞全由 PhysX 算。
- **物理段重力**：`FixedUpdate` 里按 `Data.gravity` 每步施加（`useGravity` 恒 false，不改全局 `Physics.gravity`）。
- **引信**：接触后进 `Work` 倒计时 `GrenadeBulletWork.fuseSeconds`（Inspector 可调）→ 先执行爆炸结算，再判死归池。
- **必须开连续碰撞检测**：预制体的 `Collision Detection` 用 `Continuous Speculative` ——
  运动学刚体不支持 `Continuous / ContinuousDynamic`，而 `Discrete` 下"小半径胶囊 + 反弹后 ~20m/s
  （每步位移 ≈ 0.4m）"会穿过薄平台（已实测复现；`Continuous Speculative` 修复）。三档检测策略的差别见下文 §10.1.1。
- **摩擦 / 弹性**：由 CapsuleCollider 上的 `PhysicMaterial` 决定（`GrenadePhysicsMaterial`：静 0.8 /
  动 0.7 / 弹性 0.45 / `Friction Combine` 与 `Bounce Combine` 均 Maximum，避免被地面默认材质平均掉）；
  PhysX **不建模滚动阻力**，"滚太远"要用 `Rigidbody.angularDrag` 刹（或将来加"仅在接触期间生效的滚动阻力"）。
- **调试**：`GrenadeBulletWork.physicsDebug` 打开后，物理段每 0.25s 打印 `|速度| / |角速度|` 并在 Scene 视图
  画速度（红）与角速度轴（青）—— 用来判断"太滑"是在滑还是在滚。
- **池拆除静音**：退出播放 / 应用退出时"在外实例被销毁"的告警已静音（池侧 `tearingDown` 标记，
  见 [PoolDesign.md](../Pool/PoolDesign.md) §4.7.1）。

**工具都是"参数驱动"的**：`Sweep(origin, direction, distance, radius, hitLayers, excludeLayers, out hit)`、
`AddVelocity(delta)`、`MoveByGravity(gravity, dt)` 都不从弹药资产偷读任何东西（半径 / 层 / 加速度由调用方给），
所以同一种弹的宽/窄扫掠、枪弹与手雷都能复用同一批工具。运动工具是分开的几件（加速度累加 / 通用平移 /
沿速度平移 / 带加速度位移），子类要哪件拿哪件。

**命中历史**：`SetHit` 会把上一次的 `HitInfo` 滚进 `PreviousHitInfo`，配合 `IsPreviousHit(collider)`
就能实现穿透 —— 停在目标表面后，下一帧的扫掠会再次命中同一个对象，用这个工具滤掉它即可。
`SetPosition` 同时更新内部位置与宿主 Transform（内部位置是唯一真相，Transform 只是它的表现，子类不要直接写
`CachedTransform`）。
`MarkDeath` 是唯一带判断的工具 —— 那个判断是"终态只触发一次"的不变量，不是业务策略。

`Idle` 没有对应的 `Enter`（它就是"不做工作"的状态）；`ClearShotState()` 是回到 `Idle` 的工具。
子类自己的每发状态：在 `EnterLive` 里清（下次发射时清），或在 `ResetForPool` 里清（归还时清，顺带可调
`ClearShotState()` 把基类状态一起清）。

> 写子类时的两条注意：① 相位迁移后不要在同一个 `Tick` 里立刻再分派（否则一颗子弹一帧内会跑完
> Live → Work → Death）；② 一般枪弹的 `Work` 不再做物理查询（命中即停，§6.3）；手雷的爆炸范围查询
> 属于 `GrenadeBulletWork.TickWork` 的结算工作，是明确例外。

### 5.6 弹种 Work 与怪物侧接线 `[已实现 2026-10-22]`

这一节是子弹类与怪物层之间的**实现接线口径**。查询、选择、施加三段不能混：

```text
BulletManager
  └─ 向子弹注入 EnemyHitQueryService
       ├─ 读取空间哈希候选
       ├─ 调 EnemyManager 做骨骼精测
       └─ 命中选择完成后，才允许调用 TriggerHit
```

#### 类型职责

| 类型 | 负责 | 不负责 |
|---|---|---|
| `BulletWork` | 池契约、四相位、本发数据、`HitInfo` / `EnemyHitInfo`、扫掠工具；提供枪弹 `QueryEnemyHits`、爆炸 `QueryEnemyExplosion`、`TryGetEnemyProxy`、`ApplyEnemyHit` 四个怪物入口 | 不决定命中谁、不决定是否停位、不自行归池 |
| `LineBulletWork` | 枪弹默认流程：`Live` 按重力推进 → 环境球扫掠与怪物单线段查询 → 比较最早接触 → 停位 / 施加 / 进 `Work`；`TickWork` 默认直接 `Death` | 不实现具体枪械身份；不把手雷爆炸逻辑混进来 |
| `RifleBulletWork` / `PistolBulletWork` | 枪弹身份叶；当前只消费环境 / 怪物命中日志扩展缝 | 不改变查询、伤害、死亡语义 |
| `GrenadeBulletWork` | 脚本抛物线 → 环境首次接触转 PhysX → `Work` 引信倒计时 → 到点执行爆炸 → `Death`。怪物飞行扫掠查询当前临时注释保留；实际爆炸命中使用完整爆炸球 | 不按射线重复查询空间哈希；不直接读怪物数组 |
| `EnemyHitQueryService` | 子弹侧唯一适配层：持有空间哈希与 `EnemyManager` 引用，复用候选 / 结果 Native 容器；提供 `Query`、`QueryExplosion`、`ApplyHit`、`TryGetProxy` | 不决定最终目标，不计算伤害公式，不推进怪物状态 |
| `EnemyManager` | `QueryHits` 做枪弹单线段精测；`QueryExplosionHits` 做爆炸批量精测；`TriggerHit` 做骨映射、倍率伤害、死亡标记与受击表现登记 | 不认识具体弹种或 Work 相位 |
| `EnemyProxy` | 受击窗口、`PendingHit`、脚本击飞位移、`MovementState`；A/B 表现分别交给布娃娃或烘焙表 | 不持 `BulletData` / `GrenadeExplosionSettings`，不做发射与命中查询 |

#### 枪弹接线：`LineBulletWork`

```text
TickLive(dt)
  ├─ SetPreviousPosition(Position)
  ├─ MoveByGravity(Data.gravity, dt)
  ├─ Physics.SphereCast（环境候选）
  ├─ QueryEnemyHits(PreviousPosition, Position, sweepRadius)
  │    └─ EnemyHitQueryService.Query
  │         ├─ SpatialHash.QuerySegment（一次）
  │         └─ EnemyManager.QueryHits
  ├─ 比较环境距离与 EnemyBoneHit.Distance
  ├─ 选中环境：OnHit → MarkWork
  └─ 选中怪物：SetEnemyHit → SetPosition → AddDistance
       → ApplyEnemyHit（伤害 + 冲量）
       → OnEnemyHit → MarkWork

TickWork(dt)
  └─ MarkDeath
```

约束：

* `EnemyHitQueryService.Query`、`EnemyManager.QueryHits` 都是只读查询，不扣血、不施力。
* `TrySelectEnemyHit` 当前取查询结果第一项；`QueryHits` 已按沿线距离升序返回。
* `ApplyEnemyHit` 才进入怪物侧副作用链：`TriggerHit → ApplyDamage / KillPending → EnemyProxy.Hit`。
* 冲量来自 `BulletData.bulletWeight × 当前速度大小`；伤害来自
  `BulletData.damage × EnemyHitBoneMap.damageMultiplier`。

#### 手雷接线：`GrenadeBulletWork`

```text
TickLive(dt)
  ├─ MoveByGravity(Data.gravity, dt)
  ├─ 环境首次接触裁决
  ├─ 环境接触：OnHit → EnterPhysicsOnContact
  ├─ 怪物解析查询：⚠ 当前临时注释关闭，原实现保留
  └─ MarkWork（首次接触本身不扣血、不施加受击）

TickWork(dt)
  ├─ fuseRemaining -= dt
  └─ 到点 Explode()
       ├─ QueryEnemyExplosion(center, shrapnelRange, shrapnelRadius)
       │    └─ EnemyHitQueryService.QueryExplosion
       │         ├─ SpatialHash.QueryCircle（一次）
       │         └─ EnemyManager.QueryExplosionHits
       │              ├─ 每单位骨骼形状只构建一次
       │              ├─ 每个单位骨骼形状与爆炸球做 Burst 求交
       │              └─ 每个 UnitId 最多一条最近命中
       ├─ 防御性 UnitId 去重
       ├─ 距离衰减：伤害 / 冲量 / 水平击飞距离 / 抬升高度
       ├─ EnemyProxy.ApplyKnockback（脚本位移，锁定导航）
       ├─ ApplyEnemyHit（TriggerHit，使用弹片世界方向与仰角）
       └─ MarkDeath → BulletManager 回收
```

这里有两个必须保持的硬约束：

1. **空间哈希只查一次。** 弹片射线只在怪物侧精确几何测试中使用；不能每条方向各自
   `QuerySegment`，否则格子候选、骨骼姿态和 Native 查询准备都会重复。
2. **一个单位一次爆炸只命中一次。** 同单位多条弹片只取距离中心最近者；受击窗口内骨骼不会变化，
   重复调用 `TriggerHit` 既不会换骨，也不应重复施力。

#### 怪物侧接收顺序

```text
EnemyManager.TriggerHit
  ├─ 按 EnemyHitBoneMap 计算伤害倍率并 ApplyDamage
  ├─ Hp <= 0 → KillPending
  ├─ 解析 A/B 实际受力骨与 AlongBone
  └─ EnemyProxy.Hit
       ├─ 新窗口：锁定骨 / 方位 / 相位 / 冲量
       ├─ A 档：PendingHit，在 LateUpdate 开布娃娃窗口
       └─ 窗口内再次受击：只续期，不换骨、不重新施力
```

手雷在调用 `TriggerHit` 前先调用 `EnemyProxy.ApplyKnockback`。击飞负责整单位 `Position`，
受击负责骨骼姿态；两者不能互相替代：

* `MovementState = KnockbackLocked` 时暂停导航积分，`DesiredVelocity` 保留；
* `Velocity` 表示实际导航移动速度，锁定期间为零；
* 击飞不写入 `Velocity`，不会被空间哈希速度快照或移动动画误判为寻路速度；
* Hips 固定的布娃娃不会提供整单位位移，因此这种分离是硬约束。

#### 帧序

`BulletManager` 保持 `Update(1200)`，晚于 `EnemyManager(1000)` 与 `SpatialHashManager(1100)`：

```text
EnemyManager.Update       单位位置 / 档位 / B 相位
SpatialHashManager.Update 本帧快照重建
BulletManager.Update      枪弹 / 手雷查询与施加
Animator                  档 A 动画求值
EnemyManager.LateUpdate   档 A PendingHit / 布娃娃窗口 / GPU 提交
```

因此枪弹和手雷读到的是本帧单位位置与 B 档相位；A 档命中读取上一帧 Animator 姿态 + 本帧根变换，
该一帧差已被接受。手雷爆炸在 Update 中写入击飞状态后，位置积分从下一帧开始推进。

## 6. 弹道与命中检测 `[定案]`

### 6.1 弹道

| 弹药 | 弹道 | 说明 |
|---|---|---|
| 步枪弹 / 手枪弹 | **不做弹道模拟**（无重力、无下坠） | 子弹仍是真实在飞的元素，位置由子弹自己的 `Tick` 逐帧推进（管理器调用）；只有**落点随机** |
| 手雷 | 抛物线弹道模拟 | 脚本段精确步 + 首次接触交 PhysX + 引信起爆，见 §10.1 |

### 6.2 散布

- **命中位置落在以准星为中心的一个圆内**。
- 散布与枪械抖动**不同步**：抖动是表现，散布是真实的弹道偏差，两者各自独立（§8.1）。
- 数值口径 `[定案]`：落点 = **垂直于视线**、以瞄点为圆心的**半径（m）**圆内随机点（先定落点、再定方向），
  子弹方向 = 枪口 → 落点；半径随连发累积增长（每发 `+(上限−起始)/x`）并按 `t` 秒匀速回落至起始值，
  见 [ShootDesign.md](ShootDesign.md) §6；各参数已冻结为交付资产值。

### 6.3 命中检测

- **形态：球扫掠**（`Physics.SphereCast`），半径 = `BulletData.sweepRadius`。
  子弹体积很小，扫掠形状取球即可；需要更长弹体时再改 `Physics.CapsuleCast`（半径 + 长度）。
- **检测定义：从子弹当前位置出发，向前一段距离做命中检测**——每帧对"上一帧位置 → 本帧位置"
  这一条线段做扫掠，而不是在本帧位置做一次点查询。
- 必要性：800 m/s 的子弹一帧走约 13m，点查询必然穿模；线段扫掠是唯一可靠的形态。
- **命中即停**：命中后子弹不再推进、不再做物理查询，相位转入 `Work`（§5.1）——因此不存在"持续命中
  同一目标重复造成伤害"。若将来要做"子弹插在命中点停驻"的表现，停驻期间同样不做检测。
- **检测是工具**：`BulletWork.Sweep(origin, direction, distance, radius, hitLayers, excludeLayers, out hit)`
  是纯查询、参数全部来自入参；子类自己决定用它做球扫掠，还是换成射线 / 多段扫掠 / 目标过滤（§5.5）。
- **掩码口径** `[已实现]` 2026-09-29：有效掩码 = **`hitLayers & ~excludeLayers`** —— **命中层是允许清单、
  排除层在其上做减法**；`excludeLayers` 传 0 表示不排除。这样表达"除了某一层（射击者自己 / 盟友 /
  触发器层）之外全打"时，不必把允许清单枚举出来。
- **排除层由组件持有、向外暴露** `[已实现]` 2026-09-29：`BulletWork` 上有 **组件级配置**
  `ExcludeLayers`（`LayerMask`，可读可写，Inspector 可配）——**放组件而不是放 `BulletData`**：
  同一套弹数据服务不同发射者（玩家 / 防御物 / 敌人）时，由外部在发射前后改写它即可，不必为每种发射者
  各造一份资产、也不必由子弹模块替使用方规定"哪些层不能打"。
  两个子类（`LineBulletWork` / `GrenadeBulletWork`）当前都传 `Data.hitLayerMask.value` + `ExcludeLayers.value`。
  **注意**：`ExcludeLayers` 是组件级配置、**不是每发状态**，池复用时不自动复位；外部若按发修改需自行复位。

### 6.4 查询的分配事实

- `Ray` / `RaycastHit` / 胶囊参数都是**结构体**，逐帧构造与 `out` 返回**不产生堆分配**；
  单发查询没有"射线实例"这种东西。
- 会分配的是 `*All` 系列（每次返回新数组）；官方文档在 `Physics.RaycastNonAlloc` 页面写明
  它 "generates no garbage"。本项目使用带 `out` 的单发查询，天然零分配。
- 若将来要缓冲区（批量接口的 `NativeArray`），用**一次性分配 + 每帧复用**，与 `PoolManager` 里
  `states[]` / `budgets[]` 同一种模式；**不需要也不应该用对象池**（§9.3）。

## 7. 命中结果的消费 `[定案，已实现]`

- **命中结果由子弹自己持有与消费**：环境命中经 `SetHit` 写入 `HitInfo`；解析怪物命中经 `SetEnemyHit`
  写入 `EnemyHitInfo`。批量查询缓冲仍归 `EnemyHitQueryService` 复用，只在本次爆炸/本次线段结果有效。
  是否停位（`SetPosition`）、是否立刻进 `Work`（`MarkWork`）、后续后果（伤害、停驻、命中特效）全部由子类
  决定；`BulletManager` 不接触这些命中结果，也不知道这一发为什么结束（§5.1）。
- **怪物查询上下文由管理器注入**：`BulletManager` 持有 `EnemyManager / SpatialHashManager`，
  每次 `Launch` 把复用的 `EnemyHitQueryService` 交给子弹。子弹主动查询候选与骨骼，但管理器不替子弹选择最终命中。
- **查询、裁决、施加三段分离**：
  - `EnemyHitQueryService.Query`：只做空间哈希粗筛和 `EnemyManager.QueryHits`，填充结果；
  - `LineBulletWork.TryResolveHit / TrySelectEnemyHit`：比较环境与怪物候选，选择最终目标；
  - `ApplySelectedHit / TriggerHit`：选定后才停位、扣血、施加冲量。
- 当前结果结构：环境命中保留 `RaycastHit`；怪物命中使用 `EnemyBoneHit`
  （`UnitId / Bone / Point / Normal / T / Distance / AlongBone`）；二者由 `ProjectileHitCandidate` 统一裁决。
- **怪物解析命中已接入 `[已实现]`**：
  - 枪弹每段同时执行场景 `Physics.SphereCast` 和 `EnemyManager.QueryHits`，取两者中沿线段更早的接触；
  - 怪物更早命中时停位、进入 `Work`，通过 `TriggerHit` 施加
    `BulletData.damage × EnemyHitBoneMap.damageMultiplier` 的伤害与
    `bulletWeight × 当前速度大小` 的冲量；
  - 场景物理更早命中时仍走原 `OnHit` 路径；
  - 手雷飞行阶段当前只检测环境；怪物解析查询已临时注释关闭（原代码保留），引信到点后单独执行爆炸范围结算；
  - 子弹查询半径统一使用 `BulletData.sweepRadius`。
- **穿透本轮不做**：命中 / 穿透状态区分、穿透后伤害和穿透反馈均已移出缩减版范围（§10.2）。
- **怪物解析命中已接线**：BulletManager 继续由 Update 调度，当前使用
  `DefaultExecutionOrder(1200)`，晚于 `EnemyManager(1000)` 与 `SpatialHashManager(1100)`。
  A 档因 Animator 在全部 Update 后求值而保留一帧姿态差；完整契约见
  [Enemy 单位解析命中接口](../Enemy/ExternalInterface/单位解析命中接口-设计文档.md) §6。
- **逐类接线与调用顺序**：见 §5.6；枪弹走 `LineBulletWork` 单线段裁决，手雷走
  `GrenadeBulletWork.TickWork → QueryExplosion → 单位级唯一命中 → ApplyKnockback + TriggerHit`。

## 8. 表现 `[定案]`

### 8.1 后坐与晃动表现（详见 [ShootDesign.md](ShootDesign.md) §7）

- **抖动与弹道扩散不同步**，两者独立：抖动是表现，散布是弹道。
- 表现分三条通道，**只有一条进弹道**：
  - **枪械 offset**（表现）：步枪抵肩 → 只剩沿枪管轴（枪根局部 Z）的前后位移；手枪不抵肩 →
    表现为枪口上扬（绕枪根局部 X 的旋转）。两者共用一套字段、各自只填一种，不混用。
  - **相机 roll offset**（表现）：只绕 forward 自转、forward 不变，因此不影响瞄点；方向左右交替。
  - **相机上抬**（真实后坐）：改相机朝向 → 改瞄点 → 改落点；是否回落参数化（默认不回落）。
- **实现范围** `[已实现]`：三条通道全部落地 —— 枪械 offset 由武器侧 `Shoot` 出数值、瞄准状态类写进枪根位姿；
  相机 roll 与相机上抬由相机侧 `CameraRecoil` 施加（状态类命中一发时分发，见 [ShootDesign.md](ShootDesign.md) §7）。
- 枪械 offset 走冲击曲线：**快起快落、单调回 0，不带回弹 / 振荡**；总时长 = 射击间隔 CD
  （连发必须回落到 0 才能触发下一发，结构上不存在叠加）。相机两条通道各有形态：roll = 开火即到位、
  一个射击间隔内线性回落；上抬 = **一个射击间隔内匀速写进瞄准 POV 轴**（到限即停、可压枪）——
  上抬不能用那条曲线，否则曲线归零时刻恰好等于下一发开火时刻，后坐永远改不了弹道
  （[ShootDesign.md](ShootDesign.md) §7.4 / §7.5）。
- 与 IK 的关系：瞄准态下双手 IK target 由枪的位姿推算（枪动 → 手跟着动），所以"抖枪"天然与
  IK 同步，不需要额外处理；反之只抖手会让手在枪上滑动。枪根位姿的唯一写入者仍是瞄准状态类，
  `Shoot` 只提供 offset。

### 8.2 与瞄准态既有实现的衔接

瞄准态每帧产出的 `ctx.AxisPointRotation`（轴点确定性旋转）与 `ctx.GunAimPoint` 是枪械姿态与瞄准方向的
权威来源；抖动只能叠加在**显示位姿**上，不能改变真实瞄准方向，否则抖动会与散布混在一起（§8.1）。

### 8.3 不引入开火状态

**不在角色状态机、也不在动画状态机中新增开火状态**。抖动由脚本控制，因此不需要额外的动画状态。

### 8.4 枪弹拖尾 `[已实现]`

- **不是独立特效池**：步枪弹 / 手枪弹预制体自身挂 `TrailRenderer + ParticleSystem`，随子弹一起借出与归还；
  拖尾不会单独 `Rent`，也不在射击时 `Instantiate`。
- **双层结构**：细的 `TrailRenderer` 保持连续彗星轨迹；同物体的八面体 `ParticleSystem` 按移动距离发射棱形，
  提供真实体积，避免单条 Ribbon 看起来只有一张平面。
- **宽度**：中心 Ribbon 的 `widthMultiplier = BulletData.sweepRadius × 2`；
  棱形粒子的截面半径 = `BulletData.sweepRadius × 0.5`。两者都只缩放视觉表现，**不修改 `BulletData.sweepRadius`**。
- **长度**：`TrailRenderer.time` 以参考速度为基准按当前子弹速度缩放，并夹在下限 / 上限之间；
  棱形 ParticleSystem 的发射寿命与中心 Ribbon 同步；当前直线枪弹速度恒定，因此同一弹种稳定为固定视觉长度，
  速度参数变化时自动跟随。
- **生命周期**：`EnterLive` 先清空旧轨迹并保持两种发射关闭；飞行满 `trailStartDelay`（默认 `0.1s`）后再同时启动，
  避免弹道起点与枪口特效连成一条。若在此之前命中或结束，则本发不生成拖尾；`EnterWork` / `EnterDeath`
  停止继续增长，`ResetForPool` 再次清空并复位延迟状态。
- **预制体**：中心 Ribbon 的宽度 / 颜色曲线与棱形粒子参数均在手枪 / 步枪弹 Prefab 内序列化，可按弹种单独调整。

### 8.5 枪口 / 命中特效池元素 `[已实现池接口]`

- 枪口 `MuzzleFlash_CelShot` 与命中 `HitFlash_CelShot` 根节点均挂 `BulletEffectWork`，
  实现 `IPooledElement`；二者使用各自独立的 `BulletEffectPool`。
- Prefab 内所有 ParticleSystem 关闭 `Play On Awake`，避免池 `Rent` 激活时先误播一次。
- 调用方在 `Rent` 后执行 `BulletEffectWork.Launch(position, rotation)`：
  只摆放世界位姿，清空全部子粒子系统并从时间 0 统一播放；尺寸、颜色、速度、播放时长等全部由 Prefab 决定。
- 回收时 `PoolBase` 会 `SetActive(false)`，`BulletEffectWork.OnDisable` 随即执行 `StopAndClear()`；
  因此 `BulletEffectPool` 保持普通池的纯继承，不重写取还钩子。
- 池参数：`MuzzleFlashPoolData.asset` / `HitFlashPoolData.asset` / `GrenadeExplosionPoolData.asset`；
  三个池已作为独立子对象登记进 `PoolManager.prefab`。
- `BulletEffectManager` 直接持有枪口池、命中池与爆炸池三个引用，不经过 `PoolManager` 二次查找。
- `BulletManager` 持有特效管理器的运行时引用，并向 `LineBulletWork` / `GrenadeBulletWork` 注入；
  子弹 Prefab 不序列化任何场景实例。
- 枪弹 `EnterLive` 用当前速度方向申请一次枪口特效；命中环境或怪物时用速度反方向申请一次命中特效。
- `GrenadeBulletWork.Explode` 在引信到点时先以起爆位置申请一次爆炸特效，再执行伤害结算；
  即使爆炸设置缺失、特效管理器缺失，起爆流程仍按原逻辑继续且不会空引用。
- 管理器只负责 `position + forward`、租用与结束归还；粒子尺寸、时长、速度、颜色和形状全部由 Prefab 决定。
- 回收时机取 `BulletEffectWork.IsPlaying == false`；`maxPlaybackGuardSeconds` 只作为异常 Prefab 的兜底。

## 9. 性能与工程约束（已查证官方来源）

### 9.1 逐对象 `Update` 的真实开销

官方唯一给出量化数据的来源是 Unity 官方文章 [10000 Update() calls](https://unity.com/blog/engine-platform/10000-update-calls)；
官方手册（2022.3《Order of execution for event functions》）只描述调用时机与顺序，不含开销数据。

文章实测（10,000 个 MonoBehaviour，iOS，Unity 5.2.2f1，Release、非 Development、Mono 与 IL2CPP）：
60 秒区间内 10,000 个 `Update` 合计消耗约 **9979ms CPU**，拆解为

| 环节 | 时间 |
|---|---|
| 遍历 Behaviour 列表（SafeIterator） | 1517 ms |
| 检查调用是否有效（激活 / 循环中被销毁 / Start 是否已调用） | 2188 ms |
| 准备调用（构造 `ScriptingInvocationNoArgs` 等） | 2061 ms |
| `scripting_method_invoke` 参数校验 | 900 ms |
| `Runtime::Invoke`（含查方法 1018 ms + RuntimeInvoker 283 ms） | 1520 ms |
| **真正执行用户代码（i++）** | **42 ms** |

即 **99.6% 的时间花在"发起调用"上，用户代码只占 0.4%**。折算单次调用约 0.28µs（2015 年 iPhone）。

**结论**：真正开始有感觉的量级是**数千到上万**个对象（500 个约 0.14ms/帧，100 个约 0.028ms/帧）。
按 §6.1 的设计，在飞子弹数量是个位数到几十发，逐对象 `Update` 的开销**可以忽略**。
管理器模式的理由因此不是"省 Update 开销"，而是 §5.3 的架构理由。

同理，**调用本身不是子弹成本的大头**：每发子弹真正贵的是那次物理查询（微秒级），
而它由架构决定，管理器循环与逐对象 `Update` 完全相同。本设计每帧每弹仍有一次托管方法调用
（管理器调一次 `Tick`，内部再分派），省掉的只是**引擎发起调用**那台机器，口径见 §5.3。

### 9.2 查询的分配（见 §6.4）

单发 `CapsuleCast(..., out hit)` 零堆分配；只有 `*All` 系列每次返回新数组。

### 9.3 现有对象池与射线的关系

`PoolBase<T>` 的约束是 `T : Component, IPooledElement`，池化的是**组件 / GameObject**，
收益来自省掉 `Instantiate` / `Destroy`。结构体、托管数组、`NativeArray` 都不满足该约束，
**塞不进现有池**；`PoolManager` 的每帧预算也是按"每实例 Instantiate 工时"标定的，对内存分配没有意义。

需要池化的是**子弹元素本身与命中特效**（它们真的走 `Instantiate`），这正是 `BulletPool` 的职责。
**判定路径与池无关。**

### 9.4 射线不能随物体移动

`Ray` / capsule 只是**一次查询的入参**：调用那一刻对物理世界采样一次就结束，没有身份、不注册进物理世界，
因此不会"跟着某个物体移动"。物理世界中能持续存在、由引擎自动检测的只有 **Collider**，
而那正是 §1 否掉的物理子弹路线。

**因此必须每帧用子弹的当前位置构造并调用一次查询。** 另外不要在字段里跨帧缓存 `Ray` / 胶囊参数，
每帧现算，避免"用了上一帧射线"的隐性错误。

### 9.5 物理世界的位置同步（命中准不准的前提）

官方文档（`Physics.autoSyncTransforms`）：

> 当 `autoSyncTransforms` 为 false 时，同步**只发生在 FixedUpdate 里的物理模拟步进之前**；
> 也可以用 `Physics.SyncTransforms` 手动把 Transform 改动刷进物理引擎。

即**查询读的是物理世界的状态，不是 Transform 的瞬时值**；Unity 默认 `autoSyncTransforms = false`。
官方还提示：打开 autoSyncTransforms 后"反复改 Transform 再做物理查询会造成性能损失"。

对本项目的影响：

- **子弹侧无影响**：子弹不是 collider，扫掠的起点 / 终点都是脚本给定的数值；
- **玩家侧无影响**：用 `CharacterController.Move`，位置随物理世界更新；
- **需要确认的是被检测目标**（敌人、防御物、掉落物）：若用**直接改 Transform** 的方式移动，
  检测会滞后一个物理步。将来怪物移动方式定稿时必须一并确认（见 §11.6）。

## 10. 范围与暂缓项

### 10.1 手雷 `[已实现]`

手雷**要做弹道模拟**，检测形态为**射线 / 爆炸判定**。它与枪弹**共用同一套三相位骨架与同一套调度**
（§5.1）——差异全在元素内的 `TickLive` / `TickWork` / `Enter*`：重力项、检测形态、引信与爆炸判定、爆炸范围查询。

引信到点后的爆炸链路（2026-10-22）：

1. **空间哈希只查一次**：以手雷当前 `Rigidbody` 位置为球心，调用一次 `QueryCircle(shrapnelRange)`。
2. **怪物侧一次批量精测**：`EnemyManager.QueryExplosionHits` 每个候选单位只解析一次骨骼姿态，
   然后用爆炸球与每根骨骼命中胶囊 / 球体求交。远近距离不会改变命中资格，只要骨骼表面进入爆炸球就命中。
   Fibonacci 球面射线只用于调试显示，不参与命中；默认 64 条，打开
   `GrenadeExplosionSettings.drawShrapnelDebug` 后会在 Scene 视图显示 2 秒。
3. **单位级唯一命中**：同一单位在一次爆炸中只保留距离中心最近的一条弹片；后续只调用一次 `TriggerHit`。
4. **伤害 / 冲量衰减**：中心值与边缘值按命中距离线性插值：

   ```text
   t = clamp01(爆炸中心到命中点的距离 / shrapnelRange)
   damage = Lerp(damageAtCenter, damageAtEdge, t)
   impulse = Lerp(impulseAtCenter, impulseAtEdge, t)
   水平击飞距离 = Lerp(knockbackDistanceAtCenter, knockbackDistanceAtEdge, t)
   抬升高度 = Lerp(knockbackLiftAtCenter, knockbackLiftAtEdge, t)
   ```
5. **脚本击飞**：`EnemyProxy.ApplyKnockback` 直接叠加 `Position` 的水平位移与抛物线抬升；
   `MovementState = KnockbackLocked` 期间暂停导航积分，但保留 `DesiredVelocity`，不改写为爆炸速度。
6. **参数资产**：`GrenadeExplosionSettings` 持有弹片数 / 范围 / 判定半径 / 伤害 / 冲量 / 击飞参数。
7. **受击骨统一为 Head**：全身骨骼仍参与弹片相交检测，但结算时强制使用 `Head + AlongBone=1`；
   入射方向仍取“爆炸中心 → 实际命中点”，所以骨骼受力和倒地方向按单位位置变化。

第一版**不做**环境遮挡、爆炸粒子 / 音效和连锁爆炸；它们不改变当前查询与位移契约。

#### 10.1.1 投掷落点预测与瞄准弧线（2026-09-16）

**落点预测 `[已实现]`**：预览与将来的投掷物都从**出手点**起算弹道。

| 环节 | 做法 |
|---|---|
| 出手点 | 手雷在 **Hips 骨骼局部空间**的位置（`GrenadeThrowPathData.ReleaseInHipsSpace`，由 `Tools/bake_grenade_throw_path.py` 从 unity-anim-edit 的逐帧采集烘焙；走廊里实测几轮后取均值覆盖），再按**当前俯仰角**绕角色右轴旋转（基准 −5°：**抬头 ⇒ 出手点上移后移；低头 ⇒ 下移前移**） |
| 投掷方向 | **视线远点 − 出手点**（`GrenadeThrowPath.TryGetThrowAimPoint`：相机位置 + forward × `aimMissPointDistance`）—— 与头 / 胸 / 枪口"统一到视线远点"的口径一致，**不用准星命中点**（见下方 2026-09-16 方向口径修复）。`grenadeThrowAimAtHitPoint` 打开可退回旧口径 |
| 落点解算 | 从出手点出发，方向见上，初速 `Shoot.bulletData.bulletInitialSpeed`、重力 `PlayerMotionValuesSO.gravity`；**沿弹道逐段线扫**（0.1s 一段，命中即落点）+ 段内**二分逼出首个接触时刻**；整条弹道都没碰到东西才走兜底（落到起点下方 `grenadeArcFallbackDropDistance`） |
| 实测精度 | 同一俯仰下"预测落点 vs 实际落点"间距：**扫掠口径 0.03 / 0.05m**（近距、落在墙面），此前"探地面 + 容差带"口径 0.07~0.20m。预测与投掷之间改视角会造成"预测过期"（俯仰差 7~12° 时 0.3~0.4m），属预期行为；残余量主要来自**出手点模型**（模型估计 vs 实际出手位置差 0.1~0.3m），与探测口径无关 |

> **2026-09-16 修复（三轮，最终口径 = 扫掠）**：① 细步网格（`grenadeArcDetectTimeStep = 0.02`）的相位固定在
> 全局刻度上 ⇒ 视角微动时落点整格跳 0.02s × 20m/s ≈ 0.37m；② 改成"垂直探地面 + 容差带"后仍有两个后果：
> 采样点进到箱子 / 台阶内部时向下射线打不出命中 → 退回"上一次探明的地面高度" ⇒ **落点被按到物体内部**，
> 而"命中面 ↔ 退回高度"的切换随视角微动来回翻 ⇒ 又跳；③ 最终改为**沿弹道逐段线扫**（段与碰撞体相交是
> 连续判据，命中点永远在表面上）+ 段内二分。随之删除的参数：`grenadeArcDetectTimeStep`、
> `grenadeArcGroundProbeUp`、`grenadeArcGroundProbeDistance`、`grenadeArcLandingTolerance`、`grenadeArcApexSpanRatio`。

**瞄准弧线（绘制）`[已实现]`（2026-09-16 改口径）**：**单条二次贝塞尔**，只由三个量决定 ——
**起点 = aim 手雷位置**、**终点 = 预测落点（视线中心）**、**起始俯仰角 = 当前视角俯仰 + `PlayerMotionValuesSO.grenadeArcPitchOffsetDeg`**
（默认 0，即与真实投掷角重合）；控制点 = 起点 + 起始方向 × **控制柄**，其中**控制柄 = 水平弦长 ÷ (2·cos 起始俯仰)**。

- **为什么是这个控制柄长度**（不是拟合参数）：起点取出手点且起始俯仰 = 真实投掷角时，它正是抛物线
  "起点切线与终点切线的交点"（= 初速 × 飞行时间 ÷ 2；而飞行时间 = 水平弦长 ÷ 水平速度），此时二次贝塞尔
  与真实弹道**逐点重合**。本实现起点取 **aim 手雷**（与出手点相差 0.2~0.4m）⇒ 等于把这条抛物线平移到手上，
  形状仍是同一套抛物线口径、末端仍精确落在预测落点；起始俯仰带偏移时，同一套口径按新角度重新拱一次。
- **取消顶点 / 高度约束**：此前"顶点只取真实最高点的高度与水平距离 + 水平距离占全程比例下限 + 最小抬升"
  有三个问题：① 平视 / 低头时真实最高点退化成出手点本身，而出手点比手上手雷高 ~0.2~0.4m ⇒ 弧顶被抬到
  出手点高度之上（弧顶偏高）；② 抬头时顶点水平距离被压到全程 1/4 ⇒ 最高点比真实更早到顶；
  ③ 这些夹逼量都挂在"会跳动的落点"上 ⇒ 视角微动时弧度与最高点整段跳。现在最高点就是这条贝塞尔自己的
  最高点，低角度自然接近"直线下降"，形状里没有任何可夹逼的量。
- **起点 / 落点的口径不变**：起点仍是 aim 手雷（不经过出手点），方向与落点仍由出手点模型解算（上表）。
  曲线水平朝向取"起点 → 落点"的弦向（不是相机 yaw）：弧线自己收口，手与出手点的偏移不会让它横向甩。
- **末端**：末点 = 扫掠出来的**接触面交点**（就在表面上，不再是"弹道点 + 吸附"两个来源），
  曲线末点处**用同一个 LineRenderer** 再补一个贴在命中面上的**小圆环**（`grenadeArcEndRingRadius`，
  默认 0.2m）：地面 / 箱顶 / 墙 / 坡面都不会竖着飘，淡入与配色自动一致，
  也不需要第二个物体、第二个材质或任何装配步骤。
  > 2026-09-16 走过的弯路：先做过"另建一个球体 + 专门的标记组件" —— 那个组件会写"挂着它自己的物体"的
  > 位姿，挂在手雷上就直接把手雷搬到落点去了。已删除，改为同一条线画圆环。
- **探测不到落点也要继续画**：沿弹道一路往下，直到比曲线起点低出
  `PlayerMotionValuesSO.grenadeArcFallbackDropDistance`（默认 8m）为止。
  旧实现用"起点正下方那层地面高度"收尾 ⇒ 该层是玩家脚下这层（平台 / 坡顶），崖边往外投时弧线会在半空
  突然断掉（观感就是"到某个高度之后就不画了"）。
- **末段守卫**：起始俯仰向下且控制柄过长时，控制点会落到落点下方（曲线先降到落点之下再勾回来），
  此时按"控制点不低于落点"截短控制柄（控制点始终在起点射线上，截短不改起始角度）。

**落点探测 = 扫掠 `[2026-09-16 定案]`**：落点不再是"高度接近地面的点"，而是**沿弹道的第一次接触** ——
与手雷真飞出去时"撞到谁算谁"同口径，也与子弹侧的 `BulletWork.Sweep`（`Physics.SphereCast`）同思路。

> 为什么必须这样：只有"段与碰撞体相交"才是随视角连续变化的判据。任何"探某点下方的地面高度 + 容差"的写法，
> 都会在采样点钻进物体内部时打不出命中，只能退回一个**陈旧的高度**，于是落点被按到物体里面去，
> 而"命中面 ↔ 退回高度"的切换又随视角微动来回翻 ⇒ 弧线与最高点跟着跳。
> 掩码用 `aimRayMask = ~(1<<6)`（玩家所有物体都在 layer 6），所以扫掠不会打到玩家自己。

> **2026-09-16 方向口径修复（视差切换）**：原先方向 = `ctx.LastAimPoint − 出手点`，而 `LastAimPoint` 在命中时是
> **准星命中点**、未命中时是 **100m 视线远点**（[AimingGroundStateBase.cs:321](../playercontroller/States/HandPosture/AimingGroundStateBase.cs)）。
> 沿近处斜面横划时，射线离开斜面那一帧命中点从 ~5m 跳成 100m，而出手点与相机有 0.3~0.5m 视差 ⇒
> 方向瞬移 `≈ |横向视差| ÷ 命中距离`（5m 处可达几度），落点甩到视线里别的物体表面上。
> 现在方向**只跟视线走**（与 `UpdateAimTargets` 里"头 / 胸 / 枪口统一到视线远点"同一处根源修复一致）。
> 代价：弧线不再严格穿过准星点，近处（~5m）约 0.2~0.4m 视差，远处基本无差。
> 这条口径同时决定真正的投掷方向（将来的投掷物、以及走廊里"预测落点 vs 实际落点"的比对），
> 三处都调 `GrenadeThrowPath` 里的同一个方法。

**调试**（两个开关各自独立）：
**① 弧线 dump** `PlayerMotionValuesSO.grenadePathDumpDebug`（默认开）：
瞄准时打印关键点（视角俯仰 / 曲线起始角 / **方向依据（含口径标签：视线远点 or 准星命中点）** / 准星命中 /
起点 / 出手点 / 弹道方向 / 落点（含**命中面法线**或"兜底下落 Xm"）/ 控制点 / 水平弦长 /
真实弹道最高点 / 绘制曲线最高点）；
**② 落点比对** `PlayerMotionValuesSO.grenadeLandingCompareDebug`（**默认关**，2026-09-16 起）：
出手帧打印"预测落点 vs 实际落点"间距与"模型估计出手位置 vs 实际出手位置"的差。
（落点口径已验收：实测间距 0.03~0.2m，残余量来自出手点模型，平时不必开。）
**只对投掷段生效**：回收段（`RegetGrenade`）的手雷位置是"重新抓回手上"的动作，拿它做落点比对会得到误导数据。

> **旧口径（保留备用 —— 走"修改投掷动画"路线时回退到这条基线）**：
> 既有约束：`GrenadeArcPreview` 已经确立了抛物线口径 `p(t) = origin + dir·v·t + ½g·t²`，
> 初速取自手雷上 `Shoot.bulletData.bulletInitialSpeed`。手雷的实际飞行必须与这套口径一致，
> 否则弧线预览与实际落点不符。

### 10.2 穿透 `[本轮不做]`

穿透相关的全部内容——命中 / 穿透状态区分、穿透后伤害、穿透反馈——已移出缩减版交付范围。
当前子弹命中即停，不再为穿透保留待办。

## 11. 结项冻结参数与不做项

| # | 历史决策项 | 最终影响 |
|---|---|---|
| 11.1 | ~~命中后果处理器的形态~~ | `[已定案并落地]`：`EnemyHitQueryService` 注入；查询 / 选择 / 施加三段；环境与怪物结果由 `ProjectileHitCandidate` 裁决（§7） |
| 11.2 | **单发子弹的模拟数据放哪** | `[定案 2026-09-15]`：放 `BulletWork` 自身字段（含计时与命中结果），推进与检测也在元素内、由管理器按相位调度（§5.1）。代价是将来换批量查询需要把逻辑搬回调度侧（§5.3） |
| 11.3 | **开火触发点** | `[定案]`：由角色状态机在 `Aiming × Ground` 三态分发（瞄准状态类上报、`Shoot` 不读输入），见 [ShootDesign.md](ShootDesign.md) §3~§5 |
| 11.4 | **子弹视觉形态** | `[已实现 2026-10-23]` 枪弹拖尾挂在子弹本体；枪口 / 命中通过独立池由 `BulletEffectManager` 播放并按 Prefab 时长回收（§8.4 / §8.5） |
| 11.5 | **散布的数值模型** | `[已实现并冻结]`：落点 = 垂直于视线、以瞄点为圆心的半径（m）圆内随机，方向 = 枪口 → 落点；连发累积与回落参数使用交付资产值 |
| 11.6 | **被检测目标的移动方式** | 怪物已走解析查询，不受 `autoSyncTransforms` 影响；其它物理目标仍按 §9.5，必要时显式 `Physics.SyncTransforms` |
| 11.7 | **手雷的全部细节** | `[已实现]`：投掷、飞行、反弹、引信、爆炸命中、冲量、击飞和落点绘制见 §10.1 |

## 12. 实施状态

| 模块 | 状态 |
|---|---|
| 本设计文档 | `[已实现]` |
| 开火组件 `Shoot`（原 `BulletManage`） | 改名 `[已实现]`（2026-09-13）；类层级与骨架 `[已实现]`：`Shoot` 抽象基类 + `GunShoot` / `RifleShoot` / `PistolShoot` / `GrenadeShoot`，数值走 `ShootData`，见 [ShootDesign.md](ShootDesign.md) §5 / §13 |
| 驱动模型：子弹自带三相位（Idle / Live / Work / Death）、管理器只调度 | `[已实现]`：2026-09-15，见 §3 / §4 / §5 |
| `BulletManager`（借池 / 注入怪物查询 / 按相位调度 / 复位并归池） | `[已实现]`：`BulletManager.cs` 实现 `IBulletLauncher`，持有 EnemyManager / SpatialHashManager 与复用查询服务，执行顺序 1200；场景中三个管理器与池仍按原方式装配 |
| `BulletWork`（基类：工具 + 空壳）四相位 + 本发数据 + `Init` + 工具（`SetPosition` / `SetPreviousPosition` / `SetHit` / `AddAge` / `AddDistance` / `StepDistance` / `Sweep` / `MarkLive` / `MarkWork` / `MarkDeath` / `ClearShotState`）+ 空壳（`Tick` / `TickLive` / `TickWork` / `Enter*` / `ResetForPool`） | `[已实现]`：2026-09-15 重构为"工具 + 空壳"；各工具与子类写法见 §5.5 |
| 直线飞行弹的**具体子类** | `[已实现]`：物理扫掠 + 怪物解析命中取最早者；怪物命中施加伤害与骨骼冲量，命中即停并进入 `Work` |
| 枪弹拖尾（子弹自身 TrailRenderer，无独立池） | `[已实现]`：宽度取子弹半径、时长按速度缩放；发射清轨迹并保持关闭，满 `trailStartDelay` 后开启；命中 / 死亡 / 归池关闭并清理（§8.4） |
| 枪口 / 命中特效池与触发 | `[已实现]`：`BulletEffectManager` 直接持有两池；枪弹发射 / 命中时传入位置与方向，播放结束自动归还，停用即停播清理（§8.5） |
| `BulletData` 数值字段扩充 | `[已实现]`：新增临时 `damage`；冲量不新增参数，由 `bulletWeight × 当前速度大小` 计算，重力通过速度累积参与；触发半径复用 `sweepRadius` |
| `BulletWork.Sweep` 掩码口径（命中层 + 排除层） | `[已实现]`：有效掩码 = `hitLayers & ~excludeLayers`。`Enemy` 为 Layer 8，当前 `hitLayerMask = 63` 不包含该层，因此枪弹忽略 A 档整体胶囊。该胶囊只用于阻碍玩家移动，不参与枪弹 / 怪物解析命中 / 空间哈希 / 布娃娃骨碰撞；怪物统一由解析查询处理 |
| 子弹预制体的 Collider / 视觉形态调整 | `[已实现]`：`RifleBullet` / `PistolBullet` 使用 `TrailRenderer + ParticleSystem` 双层拖尾，无 Collider、无胶囊外观 |
| 后坐表现（枪械 offset / 相机 roll / 相机上抬） | `[已实现]`：2026-09-13，见 [ShootDesign.md](ShootDesign.md) §7（相机侧 `CameraRecoil`） |
| 命中特效接入 | `[已实现]`：`BulletEffectManager` 按命中事件播放 `HitFlash_CelShot`，完成后自动归池 |
| 手雷投掷落点预测（出手点随俯仰旋转 + **方向 = 视线远点 − 出手点** + **沿线扫掠 + 段内二分** + 预测/实际比对调试） | `[已实现]`：2026-09-16，见 §10.1.1（实测同俯仰间距 0.03~0.20m，残余量来自出手点模型；扫掠取代"探地面 + 容差带"；方向统一到视线远点，消除"离开表面瞬间落点跳变"） |
| 手雷瞄准弧线形状（单条二次贝塞尔：起点 + 落点 + 起始俯仰；顶点/高度约束已取消；末端用同一 LineRenderer 画圆环） | `[已实现]`：2026-09-16 —— 视角微动不再出现弧度/最高点跳变，落点不再落到物体内部，末端不再拉扯，见 §10.1.1 |
| 手雷投掷物本体 | `[已实现]`：脚本段抛物线 + 环境接触判断；怪物飞行扫掠当前临时关闭并保留原代码；反弹/滚动由 PhysX 接管；引信到点执行爆炸后归池 |
| `BulletWork.MoveByGravity` 积分口径 | `[已实现]`：2026-09-16 —— 由半隐式欧拉改为**恒定加速度精确步**（`p += v·dt + ½a·dt²`、`v += a·dt`），去掉"离散积分比解析抛物线少下落 ½a·dt·t"的系统性偏差（1/60 s、1 s 飞行 ≈ 12.5cm）；枪弹 `gravity = 0` ⇒ 行为不变 |
| 手雷爆炸判定 / 起爆方式 / 命中后果 | `[已实现]` 2026-10-22：定时引信起爆、单次范围粗筛、批量弹片精测、单位级唯一命中、伤害 / 冲量衰减与脚本击飞，见 §10.1 |
| 玩家 Shoot 能量 Buff | `[已实现 2026-11-21]`：PlayerData 查询玩家能源 / 附近 EnergyWaiting 中继器；Power 随 ShotRequest 进入全部玩家子弹与手雷；伤害应用 `powerDamageMultiplier`；Power 直线弹才可触发中继器 Receiver。池化枪口 / 命中 / 爆炸特效与子弹自身拖尾均支持 Normal / Power 材质映射 |

实现顺序已全部完成：`BulletData`、开火分发、`Shoot` 裁决、相机后坐、`BulletWork` 相位、`BulletManager`
调度/归池、解析命中、特效与曳光均已接入发布包。射击侧见 [ShootDesign.md](ShootDesign.md) §13。
