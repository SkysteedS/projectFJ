# 射击系统设计文档（开火分发 · 弹道落点 · 后坐表现）

> **结项状态（2026-10-31）：已完成。** 开火、散布、后坐、准星、炮塔提前量与手雷投掷已完成；
> 未实现扩展按 [设计文档结项审计](../设计文档结项审计-2026-10-31.md)标为不做。
>
> 面向 `Assets/Scripts/Bullet/` 射击侧与角色/相机接线的正式设计，是**射击侧的权威来源**；代码注释只保留简要契约并指向本文档。
> 分工：本文管"谁在何时开火、打出什么方向、后坐与晃动怎么表现"；
> [BulletDesign.md](BulletDesign.md) 管"子弹元素怎么被推进、检测与归池"。
> 状态标记：`[已实现]` = 已落地并完成行为检查；`[定案]` = 设计已定、代码未写；
> 正文中的旧状态标记只用于解释历史设计；当前最终状态以本文开头的结项状态与
> [设计文档结项审计](../设计文档结项审计-2026-10-31.md)为准。
> `[留白]` = 本期明确不做，只保留结构缝；`[暂缓]` = 本期明确不做（连结构缝也不保留，见各节）。
> 关联文件：[Shoot/Shoot.cs](Shoot/Shoot.cs)（射击组件基类）、
> [Shoot/GunShoot.cs](Shoot/GunShoot.cs)（枪械公共流程）、
> [Shoot/ShootContracts.cs](Shoot/ShootContracts.cs)（射击契约：输入 / 发射请求 / 射击结果 / 发射口）、
> [ShootData/ShootData.cs](ShootData/ShootData.cs)（武器手感数值资产）、
> [BulletData/BulletData.cs](BulletData/BulletData.cs)（子弹物理数值资产）、
> [BulletDesign.md](BulletDesign.md)（子弹判定与池）、
> [../playercontroller/States/HandPosture/AimingGroundStateBase.cs](../playercontroller/States/HandPosture/AimingGroundStateBase.cs)
> （瞄准态公共流程：开火分发与枪根位姿写入）、
> [../playercontroller/PlayerInputState.cs](../playercontroller/PlayerInputState.cs)（帧快照与边沿信号）、
> [../playercontroller/PlayerStateMachine.cs](../playercontroller/PlayerStateMachine.cs)（信号消费时机）、
> [../Camera/StandbyOrientationSync.cs](../Camera/StandbyOrientationSync.cs)（相机朝向同步与 DeRoll）、
> [../Camera/CameraRecoil.cs](../Camera/CameraRecoil.cs)（相机后坐执行端：上抬匀速推进 + roll 脉冲）、
> [../Camera/ICameraRecoil.cs](../Camera/ICameraRecoil.cs)（相机后坐执行口）、
> [../playercontroller/code-conventions.md](../playercontroller/code-conventions.md)（代码规范）。

---

## 1. 目标与职责边界

- **可射击时机由姿态编码**：只有 `Rifle/Pistol/Grenade × Aiming × Ground` 三个状态开火（§3），
  非法时机无代码路径，不做运行期规则表（沿用 player-controller-design §6.4 的口径）。
- **开火输入只由角色侧消费**：`Shoot` 不读输入；瞄准状态类取输入 → 上报给 `Shoot` → 把产生的
  射击事件分发给相机侧（§4）。
- **落点决定方向**：子弹不沿枪口前方发射，而是"枪口 → 瞄点周围散布圆内的落点"（§6）。
- **后坐分三条通道，只有一条进弹道**（§7）：
  - **相机上抬** = 真实后坐：改 forward → 改瞄点 → 改落点；
  - **枪械 offset** = 表现：步枪沿枪管轴位移 / 手枪上扬旋转；
  - **相机 roll offset** = 表现：绕 forward 自转，forward 不变。
- **不开火状态机**：不在角色状态机、也不在动画状态机中新增开火状态（沿用 BulletDesign §8.3）。
- **组件分两支**：`Shoot` 是**抽象基类**（只承载"节奏与表现参数"的骨架），
  `GunShoot`（步枪 / 手枪）与 `GrenadeShoot`（手雷）各自实现"发射 / 投掷"（§5）；
  其中**手雷**只保留"投出即扣储备 + 起 CD"的节奏语义 —— 投掷物生成在出手帧的动画事件里由投掷走廊做（§7.6），
  定时引信、范围命中与伤害/冲量/击飞已完成（§12.7）。
- **判定在子弹元素内、调度由管理器**：推进与球扫掠由子弹子类用基类工具自己写（`BulletWork` 只提供
  工具 + 空壳）；`BulletManager` 只判相位并负责借出 / 归还（BulletDesign §3~§5）。

## 2. 总览

```text
角色状态机（唯一可射击时机：Handing × Aiming × Ground 三态）
  ├─ 取开火输入（FireHeld 持续 / FirePressed 本帧边沿快照）
  ├─ 上报 Shoot（枪口 / 瞄点）
  ├─ 接收本发结果（枪械 offset 叠进枪根位姿）
  └─ 把相机侧参数分发给 CameraRecoil（上抬匀速推进 / roll 脉冲，§7.4 / §7.5）
        ↓
Shoot（武器侧，抽象基类）
  ├─ 共用骨架：射击间隔 CD、剩余次数、单发 / 连发裁决、每帧 Tick、表现参数输出
  ├── GunShoot（枪械公共）
  │     ├─ RifleShoot（抵肩：offset = 沿枪管轴位移）
  │     └─ PistolShoot（不抵肩：offset = 枪口上扬）
│        弹道：瞄点 → 散布圆内落点 → 方向 = 枪口 → 落点 → BulletManager.Launch
  └── GrenadeShoot（投掷：无枪械 offset、无相机 roll、无上抬；投出后取下一颗）
        ↓
BulletManager（场景级）：借池 → Init（写数据与位姿、进 Live）→ 注册 → 每帧只判相位并调 Tick → 归池
BulletWork（基类 = 工具 + 空壳）：子类用工具自己写调度（SetPosition / Sweep / SetHit / MarkWork / MarkDeath …）
```

数据流单向：**状态类上报 → Shoot 裁决并提交 → BulletManager 调度（子弹自己推进与检测）→ 状态类分发表现**。
子弹元素不反向调用 `Shoot`，也不认识武器（BulletDesign §3）。

## 3. 可射击时机 `[定案]`

- 合法状态组合共 15 个（player-controller-design §6.1），其中 **Aiming × Ground 的三个**
  （`Rifle/Pistol/Grenade_Aiming_Ground_State`）才有开火处理；投掷手雷走廊（×ThrowingGrenade×Ground）
  是"开火命中之后的动作状态"，不接收开火输入。
- 由状态存在性天然排除的时机：跳跃（`Aiming → Normal×Jumping` 信号边会取消瞄准）、
  瞄准中切枪（Aiming 组合无槽位出边）、持枪攀爬（无对应组合）。
- **落地位置** `[已实现]`：`AimingGroundStateBase.Tick` 开头的 `TickShoot(ctx)`（三态共用）；
  射击组件按枪根解析（`rigRoot.GetComponentInChildren<Shoot>(true)`，与 `GrenadeArcPreview` 同一做法），
  因此叶子不需要新增差异缝 —— 组件就挂在叶子已经解析出的枪根上。
- **进瞄准的过渡期允许开火**：过渡期基准本身仍在插值，offset 直接叠在过渡位姿之上（§7.3）。

## 4. 开火输入的分发 `[定案]`

| 输入 | 类型 | 用途 |
|---|---|---|
| `FireHeld` | 持续值 | 连发武器读它（按住即持续触发，受 CD 与背包弹药限制） |
| `FirePressed` | 边沿信号 | 单发武器读它（扣扳机的瞬间） |

**已实现（`PlayerInputState`）**：`PlayerStateMachine.EvaluateSignalEdges` 在状态 Tick 之前会把本帧所有信号
统一 `Consume`（信号消费与裁决分离，见 player-controller-design §6.3），因此状态类 Tick 里读
`GetSignal(FirePressed)` **恒为 false**。`Capture()` 现在另存一份"本帧信号副本"，
状态类经 `HadSignalThisFrame(signal)` 读取；机器照旧消费，切状态语义不变（两者读的是不同层）。

分发约定：

- 状态类**上报**输入，不做节奏裁决（裁决在 `Shoot`）；
- `Shoot` 不认识输入系统，也不认识相机 —— 相机侧的施加由状态类分发；
- `FirePressed` 在瞄准态被状态类读取后，其"切状态"用途不受影响（两者读的是不同层：机器读信号、状态类读快照）。

## 5. 组件层级与基类契约 `[定案]`

### 5.1 类层级

```text
Shoot（抽象基类：挂点本体挂不上，只承载共用骨架）
├── GunShoot（枪械公共：出弹点、落点与方向解算、提交 BulletManager、offset 与后坐参数）
│    ├── RifleShoot（抵肩：offset = 沿枪管轴（枪根局部 Z）位移）
│    └── PistolShoot（不抵肩：offset = 枪口上扬（枪根局部 X 旋转））
└── GrenadeShoot（只扣储备 + 起 CD；三条表现通道为 0；投掷物由出手事件经走廊发射，见 §7.6）
```

- **基类为什么是抽象类**：步枪 / 手枪与手雷的"执行"完全不同（子弹 vs 投掷），
  三者共享的只有"节奏裁决 + 表现参数"这条骨架，骨架进基类、行为进子类。
- **差异落点沿用项目既有风格**（player-controller-design §6.7）：基类写流程、子类只写差异；
  `RifleShoot` / `PistolShoot` 是**身份叶**（只声明晃动形态），与状态类叶子同一思路。

### 5.2 基类契约（谁负责什么）

| 归属 | 内容 |
|---|---|
| 基类 `Shoot` | `bulletData` 数值资产、运行期 CD 计时、剩余次数、单发 / 连发裁决、每帧 Tick（CD 与 offset 相位推进）、表现参数的对外只读 |
| 抽象缝 `ExecuteShot` | 真正执行一次发射 / 投掷（枪：取落点并交发射口；手雷：只扣储备 + 起 CD，投掷物由出手事件发射） |
| 虚缝 `TickEffects` | 每帧表现推进（枪械 offset 曲线、散布累积与回落）；默认空 —— 手雷不覆写 |
| 虚缝 `OnResetShoot` | 复位扩展（枪械把散布半径退回起始值）；默认空 |
| **禁止** | 读输入（状态机上报）、借池 / 摆放 / 推进 / 检测（`BulletManager`）、写枪根位姿（状态类写）、操作相机 |

接口（已落地，见 `Shoot.cs` / `ShootContracts.cs`）：

- `bool SubmitFireInput(bool held, bool pressedThisFrame, in ShootTarget target, out ShootShot shot)`：
  状态机唯一入口，内部裁决（CD / 次数 / 单发连发）后调用 `ExecuteShot`；
- `void Tick(float deltaTime)`：推进 CD 与 offset 曲线相位，由状态机在 Tick 早段调用（§8）；
- `void AbortShotCycle()`：状态类退出瞄准时调用 —— 清表现偏移、CD 与散布累积（回到起始半径；不改剩余次数）；
- `Vector3 ShakeLocalPosition` / `ShakeLocalEuler`：本帧枪械 offset，状态类叠加到枪根位姿（§7.3）；
- `float ShotInterval`：射击间隔（= `ShootData.shootInterval`），相机侧据它推算上抬速度与 roll 回落时长（§7.4 / §7.5）；
- `ShootShot`（只读结构体，`out` 参数）：`Request`（`ShotRequest` 发射请求）、`RecoilUpDeg`、
  `RollDeg`（相机侧，状态机分发，§7.4 / §7.5）、`RequiresRigRebind`（手雷换新，§7.6）；
- `int RemainingCount` / `bool IsReady`：剩余次数与开火条件查询。

发射请求由 `Shoot.bulletManager`（`BulletManager`）承接 —— 武器侧直接持管理器引用调用 `Launch`
（管理器与弹种 1:1，见 [BulletDesign.md](BulletDesign.md) §3~§5）；发射契约另有 `IBulletLauncher`
接口（`ShootContracts.cs`），当前没有多态消费者。

### 5.3 子类差异

| 类 | 覆写内容 | 说明 |
|---|---|---|
| `GunShoot` | `ExecuteShot`（取落点 → 组装 `ShotRequest` → 交 `bulletManager`）、`TickEffects`（offset 曲线 + 散布回落）、`OnResetShoot`（散布回起始）、出弹点 `muzzle` | 枪械公共流程；晃动**形态**由叶子给、**幅度**由 `ShootData` 给；散布半径的累积与回落也在这里 |
| `RifleShoot` | 只声明晃动形态 = 沿枪管轴（局部 Z）位移 | 抵肩：后坐被肩膀抑制，不做上扬 |
| `PistolShoot` | 只声明晃动形态 = 枪口上扬（局部 X 旋转） | 不抵肩：表现为上扬，不做 Z 位移 |
| `GrenadeShoot` | `[已实现]`：不覆写任何表现缝（无后坐 / 晃动 / 散布累积）；`ExecuteShot` 只扣储备 + 起 CD，投掷物生成在出手事件里由走廊做 | 见 §7.6 |

> 若希望步枪与手枪共用一个具体类（差异只靠 `BulletData` 的位移 / 旋转字段区分），删掉两个身份叶即可：
> 代价是"不混用"从类型保证降级为数据约定，收益是少两个类、少两次预制体改动。

### 5.4 装配、迁移与引用

- **迁移已完成**：`Shoot` 变抽象类后不能挂在武器上 —— 三个武器预制体的 `m_Script` 已分别指向
  `RifleShoot` / `PistolShoot` / `GrenadeShoot`，`bulletData:` 字段行保持不动（按字段名反序列化，指派值不丢）；
  `rifle.prefab` / `pistol.prefab` 另已指派 `shootData` 与 `muzzle`。
- **字段名锁定**：`shootData` / `bulletData` 留在基类且不得改名（预制体按名序列化，BulletDesign §2）。
- **子弹管理器引用（2026-09-15）**：`Shoot.bulletManager`（`BulletManager`）挂在**基类**上，是本武器唯一的
  发射提交入口 —— 本武器打出的子弹由它创建与管理（管理器与弹种 1:1）。**旧的 `GunShoot.bulletLauncher`
  字段已删除**；`IBulletLauncher` 接口保留为管理器的发射契约（当前没有多态消费者）。
- **指派方式**：`bulletManager` 由场景内指派，当前留空 —— 未指派时只在 Console 提示一次（丢弃本发），
  不阻断射击节奏与表现。武器活在 `player.prefab` 里、预制体不能持有场景对象引用，因此这一步得在场景实例上做。
- **出弹点**：`muzzle` 字段在 `GunShoot`，已指向两个枪械预制体各自的 `Muzzle` 子节点。
- **耗尽只做"不射"**：换弹、空仓提示本期不做（§12.5）。

### 5.5 调试自动开火（`GunShoot`，观察子弹用）`[已实现]`

- **为什么有它**：开火节奏本来只由状态机驱动（`AimingGroundStateBase.TickShoot` → `Shoot.Tick` /
  `SubmitFireInput`，§4 / §8），因此武器一旦离开瞄准态就既不推进也不开火。要先把"发射效果"看出来的话，
  不必每次都拉满输入链路。
- **是什么**：`GunShoot` 上的 Inspector 开关「调试自动开火」（`debugAutoFire`，**默认关**）。勾选后本组件
  自己每帧驱动：`Tick` → 余弹耗尽则往背包补 `DebugAutoFireRefill` 发（**只有这个调试工具会自己补弹**，
  正式流程由拾取补给加）→ 就绪就 `TryFireStandalone`；落点圆心 = 枪口前方
  `PreviewDistance`（与未进入瞄准时的散布预览圆同一处），视线 = 枪口前方。
- **不是第二套节奏**：CD、单发 / 连发、余弹、冲击曲线全部仍走基类那一套，间隔就是 `ShootData.shootInterval`。
  为此只新增两处：`Shoot.TryFireStandalone`（同一套裁决，只是不接输入 —— 单发武器因此也能按间隔自连，
  不必伪造一个玩家）与 `CommitShot`（两个开火入口共用的收尾）。
- **每帧只推进一次**：`Shoot.Tick` 以帧号幂等 —— 瞄准中状态机与调试循环同帧各调一次也只走一步，
  否则 CD 与曲线一帧走两步、开火间隔会被压成一半。
- **与状态机的关系**：调试循环不做让位判断 —— 勾选期间瞄准中也会自动开火。正式玩法取消勾选即回到
  "只有状态机 + 输入"的原状（默认关，不勾选时 `Update` 立刻返回）。
- **收纳即停**：武器被 `WeaponSwitch` 收纳时 GameObject 被停用，`Update` 不跑 —— 背上的枪不会自己开枪。

## 6. 弹道与落点 `[定案]`

- **瞄点** = 瞄准态每帧产出的 `ctx.LastAimPoint`（射线命中则取命中点；未命中时是视线远点）。
  - 命中候选来自两条查询：场景 PhysX 射线（负责墙体 / 地面遮挡）与当前枪械 `BulletManager`
    的空间哈希怪物线段查询（GPU 单位没有可靠的逐单位 PhysX 碰撞体）。
  - 两者按沿相机射线的距离取最近；怪物查询只读取 `EnemyBoneHit.Point`，不施加伤害 / 冲量，
    真正受击仍只由子弹命中链路负责。空间哈希查询允许使用上一帧索引，瞄准侧不做额外重建。
  - 当前移动目标追踪辅助：把怪物速度投影到当前视平面，再减去相机旋转在目标深度处造成的
    视平面速度，得到玩家尚未追上的残余追及速度；乘预计飞行时间与
    `movingAimTargetVelocityScale` 后偏移内部瞄点。为避免玩家稳定追踪时残差被相机速度全部
    抵消，再按 `movingAimTargetCameraTrackingScale` 回流玩家追踪速度；该值为 1 时等效采用
    目标完整视平面移动量。贴地目标默认只取 XZ 世界速度
    （`movingAimTargetUsePlanarVelocityOnly`），再投影到相机右/上轴；水平轴使用基础比例，
    竖直轴额外乘 `movingAimTargetVerticalScale`，速度与骨缘合并后的竖直位移再夹到
    `movingAimTargetMaxVerticalOffset`。目标视平面速度通过
    `movingAimTargetMinAssistSpeed → movingAimTargetFullAssistSpeed` 平滑启用。另沿目标视平面运动方向增加
    `EnemyBoneHit.HitRadius × movingAimTargetBoneRadiusScale` 的骨缘余量。开关为
    `PlayerMotionValuesSO.movingAimTargetRadiusCompensation`；静止目标与环境命中保持原口径。
    该辅助只修改后续落点圆心，不修改准星命中判定，也不放宽子弹的真实骨骼命中体积。
  - 瞄准诊断：`PlayerMotionValuesSO.aimTargetDebugLog` 打开后**只在真正射出一发枪弹时**打印
    贴地平面速度、目标视平面速度、相机视平面速度、残余追及速度、回流后的辅助视平面速度、
    右/上轴辅助速度、启用权重、飞行时间、竖直上限、骨半径、场景命中、补偿点、内部瞄点、
    枪口、实际散布落点与子弹方向；瞄准过程本身不输出日志。
  - 手雷例外：其瞄准语义是"角色身前点"（`AlwaysAimToFront`，抛掷偏航占位）；**投掷方向 = 视线远点 − 出手点**
    （`GrenadeThrowPath.TryGetThrowAimPoint`，与头 / 胸 / 枪口同一口径；不用命中点——命中点会在射线离开表面
    那一瞬跳成远点，方向跟着瞬移），落点由手雷弧线模块沿弹道扫掠给出（[BulletDesign.md](BulletDesign.md) §10.1.1）。
- **落点**：在**垂直于视线**、以瞄点为圆心的平面内，取**当前散布半径**（m，见下方累积与回落）的圆内随机点
  （按面积均匀）。圆取在**视线平面**而不是弹道平面 —— 散布是"准星周围的一个圈"，
  不是"沿弹道轴的锥"；先定落点、再定方向（BulletDesign.md §5.4 的时序）。
  半径使用交付资产冻结值（§12.1）；腰射档本期用不到（腰射不可射击）。
- **方向** = `(落点 − 枪口).normalized`，起点 = 枪口 —— 因此枪口与相机的肩位视差不会让落点偏离准星。
- **半径是米、不是角度**：散布不随距离放大（准星圈在屏幕上的大小随距离自然收缩）；
  若某武器要"越远越散"，在传半径时乘系数即可，口径本身不变。
- **连发累积与回落** `[定案]`：半径不是常量 —— 起始 `start`，**每发增加 `(end − start) / x`**（参数 `x` = 发数，
  第 x 发到达 `end`）；回落是**匀速**的，速率 `= (end − start) / t`（参数 `t` = 秒），
  即"从 `end` 恰好用 `t` 秒回到 `start`"。回落与继续射击同时发生（持续连发会稳定在某个中间半径）。
  本发用的是**累积前**的半径（首发 = 起始值），发射后再累加。
- **本发用抖动施加前的基准**解算：抖动是纯表现，且方向始终指向落点，所以抖与不抖落点相同。
- **调试可视化** `[已实现]`：`GunShoot.OnDrawGizmos` 在 Scene 视图画出瞄点、**当前散布圆**
  （瞄点处、垂直于视线、半径 = 当前半径）、最近一发落点与弹道线、以及最近 16 个落点痕迹 ——
  勾选武器上的「调试 Gizmos / 散布调试」开关（默认开）。
- **屏幕准星** `[已实现]`：`CrosshairHud` 在相机预制体上创建屏幕空间 Canvas，读取当前启用的
  `GunShoot.CurrentSpreadRadius`。中心圆固定；外圈把当前米制散布半径投影到瞄准平面的屏幕上，
  **内半径始终等于该投影半径**，线宽再向外扩展。因此散布为 0 时外圈收成中心处的小点，连发时随
  实时散布和瞄准距离变化；枪械退出瞄准（`HasAimTarget=false`）或切换到手雷时隐藏。
  线宽 / 颜色等视觉参数仍在相机预制体上调；散布的真实大小与屏幕映射均以武器实时散布和相机投影为准。
- **相机上抬如何进弹道**：上抬 → `ctx.GunAimPoint` 抬高 → 轴点旋转抬 → 枪基准抬高 →
  下一发瞄点与落点更高。这是后坐力唯一的真实传导路径（§7.5）。
- 命中即停、超时 / 超射程归池等判定细节见 BulletDesign §5~§6。

## 7. 后坐表现 `[定案]`

### 7.1 三条通道

| 通道 | 内容 | 改 forward / 瞄点 | 归属 | 触发 |
|---|---|---|---|---|
| 枪械 offset | 步枪：枪根局部 Z 前后位移；手枪：枪根局部 X 上扬旋转 | 否（方向仍指向瞄点） | 表现；`Shoot` 出 offset，状态类写入枪根 | 每发一次 |
| 相机 roll offset | 绕 forward 的小幅自转 | 否（roll 不改 forward） | 表现；相机侧执行 | 每发一次，左右交替 |
| 相机上抬 | 瞄准相机 POV 垂直轴上抬 | **是**（唯一真实后坐） | 手感；状态类分发、相机侧执行（写瞄准 POV 轴） | 每发一次：进入 / 延续上抬推进（时长 = 射击间隔，不自动回落） |

即：**枪械 offset + 相机 roll offset = 后坐力的观感表现；相机上抬 = 后坐力的实质**。

**本期实现范围** `[已实现]`：三条通道全部落地 ——

- **枪械 offset**：武器侧 `Shoot` 输出数值、瞄准状态类写进枪根位姿（§7.3）；
- **相机上抬**：相机侧 `CameraRecoil`（CinemachineExtension，`[ICameraRecoil](../Camera/ICameraRecoil.cs)`）
  逐帧写进**瞄准 POV 垂直轴**（真实后坐，§7.5）；
- **相机 roll**：同一组件的 Finalize 阶段对相机最终朝向做相机局部后乘（表现，§7.4）；
- 两者都由瞄准状态类命中一发时把本发参数分发过去（`PlayerContext.CameraRecoil`）。

### 7.2 冲击曲线（枪械 offset 专用）

- 形态：`0 →（快起）→ 上限 →（快落）→ 0`，**单调，不带回弹 / 振荡**
  （已叠加枪抖与相机抖两重效果，再加回弹表现过载）。
- **总时长 = 射击间隔 CD**：连发时必须回落到原位才触发下一发，因此结构上不存在两发叠加；
  参数上二者是同一个值，另给一个"起振占比"（前 x% 起振、其余回落）。**只有枪械 offset 用这条曲线**。
- 表现上"连发"是逐发重复同一条曲线，而不是叠加振幅。
- 相机通道各有自己的形态：**roll** = 开火即到位、在一个射击间隔内线性回落（§7.4）；
  **上抬** = 在一个射击间隔内匀速推进、到位后保持（§7.5）。上抬不能用本条曲线：曲线总时长与 CD 同长、
  且下一发恰好在曲线归零时才允许开火 → 用曲线则上抬永远赶不上下一次弹道解算，后坐就改不了弹道。

### 7.3 枪械 offset（表现）

- **步枪（抵肩）**：后坐力被肩膀抑制，效果只剩**沿枪管轴（枪根局部 Z）的前后位移**；不做上扬旋转。
- **手枪（不抵肩）**：没有肩膀吸收，表现为**枪口上扬** —— 绕枪根局部横轴（X）的**旋转**；不做 Z 位移。
- **两者不混用**：共用一套字段、各自只填一种 —— `shakeLocalOffset`（步枪填、手枪留 0）与
  `shakeLocalEuler`（手枪填、步枪留 0），"不混合"由数据编码，不在代码里加武器分支。
- **写入权**：枪根位姿的唯一写入者仍是瞄准状态类，写的时候叠加
  （`localPosition = rigOffset + shakePos`、`localRotation = 基准旋转 × shakeRot`）；
  `Shoot` 只提供 offset，不写枪根 —— 避免与 `TickAimRigTransition` 每帧的基准写入互相覆盖。
- **手部跟随**：瞄准态双手 ChainIK target 由枪根位姿推算（`gunPos + gunRot × 腕局部量`），
  因此抖枪根时手跟着抖，不脱手、不在枪上滑动。反之抖武器根下的模型子节点会让手不跟随
  （BulletDesign §8.1 反对的错位），故不采用。

### 7.4 相机 roll offset（表现）

- **只做 roll**：绕 forward 自转、**保持 forward 不变** —— 因此不改变瞄点、不改变枪的基准
  （任何位移或非 forward 轴旋转都会改 forward，故一律不做）。
- **方向左右交替**：每发取反（`GunShoot` 的 `rollSign`），幅度进 `ShootShot.RollDeg`。
- **形态**：开火瞬间取本发幅度，在一个**射击间隔**（`ShootData.shootInterval`）内线性回落到 0
  （逐发脉冲、不累积；下一发开火时恰好回零，与 CD 同拍）。
- **施加点**：`CameraRecoil` 在父机（StateDrivenCamera）的 Finalize 阶段对最终朝向做相机局部后乘
  `Euler(0, 0, roll)`。**必须排在 `StandbyOrientationSync` 之后**：后者在**混合期**会对 `stateDriven`
  的朝向做 `DeRoll`（只保留 yaw/pitch），排在它之前的话 roll 会被剥掉（稳定期无此问题，见 §11）。
  `CameraRecoil` 在 Awake / Start 把自身重排到扩展列表末尾来强制满足该顺序。
- **状态** `[已实现]`：2026-09-13（相机侧 `CameraRecoil`）。

### 7.5 相机上抬（真实后坐）

- **上抬 = 逐帧写进瞄准 POV 的垂直轴**（`CameraRecoil` 每帧 `m_VerticalAxis.Value -= 速度 × 帧时长`；
  该轴值就是相机俯仰角，正 = 俯视，故上抬取负）。这条选择决定三个性质：
  - **上下限固定**：仍是 POV 轴自身的范围（当前垂直 -15..20），不会随后坐整体漂移
    （若给相机朝向叠外部偏移，"能看多高 / 多低"会整段被抬高）；
  - **压枪成立**：抬上去的角度就是玩家当前的瞄准朝向，鼠标下压直接把它压回来；
  - **到限即停**：撞到轴限位由轴自身钳制，不会攒着"欠抬的量"事后再补。
- **速度不用新参数，由武器数据算出**：每发上抬量 = `ShootData.recoilUpPerShot`，上抬时长 = `ShootData.shootInterval`
  （射击间隔），速度 = 两者相除。状态类随每发参数把这两个值传给相机侧（`Shoot.ShotInterval`）。
- **连发延续的是"上抬状态"、不是"待抬的量"**：每命中一发只把剩余上抬时长重置为一个射击间隔（**不累加角度**）。
  连发时保持同一速度持续抬升；**停火后最多再抬一个射击间隔即停**（不给停火后补课）。
- **只在瞄准相机 live 时推进**：standby 期间该轴由 `StandbyOrientationSync` 从 live 相机回写，抢写会互相覆盖。
- 上抬使 `forward` 变化 → 瞄点抬高 → 落点抬高；上抬**同时抬高枪的基准**
  （瞄点 → 轴点旋转 → 枪基准位姿），这条链路已由现有瞄准实现提供，无需额外接线。
- **停火 / 退出瞄准**：状态类调 `StopRecoil` 结束推进并清掉 roll；**不回收已经抬上去的角度** ——
  它已进入玩家瞄准轴（就是玩家当前的瞄准朝向），退出瞄准后第三人称朝向也延续该俯仰，语义一致。
- **状态** `[已实现]`：2026-09-13（相机侧 `CameraRecoil`）。

### 7.6 手雷（`GrenadeShoot`）`[已实现]`

- **现状 `[已实现]`**：投掷已接入状态机**投掷走廊（两段）**（Handing 叶子按库存二分：
  `Grenade_ThrowingGrenade_Ground_State`（投掷段）/ `Unarmed_ThrowingGrenade_Ground_State`（最后一颗），
  再经 `Grenade_RegetGrenade_Ground_State`（回收段），
  见 [player-controller-design.md](../playercontroller/player-controller-design.md) §6.6）：
  瞄准态命中一发 → 按 `Shoot.RemainingCount` 提议进对应走廊（移动沿用瞄准族，枪根/双手交给投掷动画）
  → **每段的收尾时刻跟动画同步**（走廊每帧看 Animator：投掷段盯 Tag `ThrowGrenade` 的 `Throw Grenade`，
  回收段盯 Tag `RegetGrenade` 的 `Reget Grenade`，本段状态切向不带本段 Tag 的状态即收尾；
  Tag 名配置在 `PlayerMotionValuesSO.grenadeThrowAnimTag` / `grenadeRegetAnimTag`；
  不匹配时按 `ShootData.shootInterval` 兜底并告警）
  → 投掷段结束 → **回收段**（把下一颗挂回手上：走廊进入即 `GrabWeaponToHand()`，即 `SwitchToInUse()`）
  → 回收段结束 → 回手雷瞄准（重新接管枪根）；
  没有 → 先经 `WeaponSwitch.SwitchToStored()` 收纳手雷（切未使用挂点 + SetActive(false)），再回空手待机。
  为什么要同步而不是计时：走廊里 `TakesOverAimRig = false`（手臂交给动画），收尾晚于动画交棒就会出现
  "手臂穿回 base layer 的持枪位"。
  为什么分两段：武器父级要在走廊内先挂回手腕、回瞄准再交给瞄准接管（挂点事件不再落进瞄准期抢父级）；
  同时身体层（body layer）的投掷状态以 `hand posture == 2` 为门，投掷段一结束门就关，
  身体按自己的 Exit Time 混合回正、不会被重新进入（一段走廊时会重播投掷）。
  收纳为什么由脚本显式做：平时收枪由动画事件（`PutGrenade`）驱动，而这条路径没有 `put grenade`（clip）动画帧
  （动画直接走 DoNothing）。
  为什么库存要在**投掷当帧**就决定 Handing：动画的 `Throw Grenade` 状态有两条出边，按 `player handing` 分流 ——
  `== 0`（手上已无雷）→ `DoNothing`（`m_ExitTime: 0.5`）；`!= 0`（还有雷要掏）→ `Reget Grenade`
  （`m_ExitTime: 0.75`，该状态播的 clip 是 `get grenade`）。两条出边出口时间不同，晚于它写就会先播一段掏雷动画。
  `GrenadeShoot.ExecuteShot` 返回 true（扣储备 + 起 CD），**投掷物不在这一步生成**。
- **投掷物生成 `[已实现]`（2026-09-16）**：时机 = 出手帧的动画事件 `OnThrowGrenade`
  （`throw grenade.anim`，t = `GrenadeThrowPathData.ReleaseTime`）→ `PlayerControllerScript` 的事件入口
  转发给当前投掷走廊 → `ThrowingGrenadeGroundStateBase.NotifyThrowReleased` 完成三件事：
  ① 起点 = **手持手雷此刻的世界坐标**（出手点由动画给出）；② 按 `ShotRequest` 发射（
  `Shoot.bulletManager.Launch`：借池 → `GrenadeBulletWork.Init` 进 `Live`，初速/重力读 `GrenadeData`）；
  ③ **收纳手上那具**（`WeaponSwitch.SwitchToStored`）。方向 = 视线远点 − 手雷位置（与落点预测同口径）；
  朝向经 `ShotRequest.Rotation` 传入（`BulletWork.Init` 用 `Rotation * forward` 定初速方向）。
  **手上的是武器、投出的是子弹**（池里的 `GrenadeBullet`），回收段再把武器挂回手上。
  投掷物行为（BulletDesign §10.1）：**脚本段**抛物线飞行（恒定加速度精确步，与落点预测同口径）+ 球扫掠 →
  **首次接触那一帧交给物理**（打开碰撞体、把接触速度交给 Rigidbody，反弹 / 滚动由 PhysX 算）→
  进 `Work` 等引信 x 秒（`GrenadeBulletWork.fuseSeconds`）→ 执行单次范围粗筛 + 批量弹片精测与爆炸结算 → 归池。
- **三条表现通道全部为 0**：手雷不是后坐现象 —— 无枪械 offset、无相机 roll、默认也无相机上抬
  （不覆写任何表现缝）。若实机需要一点投掷推镜，另开参数再谈。
- **`ExecuteShot` = 投掷**：弹道是抛物线、检测形态也不同；复用同一套三相位骨架与调度，差异写在
  子类的 `Tick` / `TickWork` / `EnterWork` 里；定时引信与爆炸参数见 BulletDesign §10.1。
- **投出后取下一颗**：剩余次数 −1；仍有储备 → 取出下一颗手雷接回手部，并以
  `Feedback.RequiresRigRebind` 要求状态类**重新执行瞄准接管**（基准会按新实例重新捕获）；
  储备为 0 → 手雷空并保持空手投掷走廊；交付版不再扩展空手收纳逻辑。
- **节奏**：投掷间隔 CD 与"取出下一颗"的动作时长对齐；取样与取用动作由投掷 / 取用**动画事件**驱动，
  沿用 2026-09-03 记录的 `OnWeaponEvent` 动画事件分发模式。

## 8. 一帧内的时序（`AimingGroundStateBase.Tick` 内）`[已实现]`

```text
TickShoot(ctx)             ① 上报开火输入（FireHeld / 本帧 FirePressed 副本）
                           ② Shoot 内裁决：CD、剩余次数、单发 / 连发；命中一发则
                              取瞄点（上一帧产出的 LastAimPoint）+ 本帧视线方向 → 落点 → 方向
→ 交子弹管理器（`bulletManager`）→ 返回本发结果
                           ③ 命中一发 → 状态类把本发参数分发给 CameraRecoil（相机侧）：
                              上抬逐帧写进瞄准 POV 轴（时长 = 射击间隔）、roll 逐帧后乘（同间隔回落）
TickAimRigTransition(ctx)  ④ 写枪根位姿 = 基准（offset / 过渡插值）+ 射击 offset（Shoot 只给数值）
UpdateAimTargets(ctx)      ⑤ 本帧瞄点 / 枪口目标 / 轴点旋转 / 双手 ChainIK（由 ④ 的枪根位姿推算）
其余流程                    ⑥ 移动、落地提议、动画参数
```

- 顺序约束：①②③ 必须在 ④ 之前，本发 offset 才会在同一帧写进枪根位姿并被手部推算读到；
- 瞄点用**上一帧**的 `LastAimPoint`：相机位姿本身在 `LateUpdate` 才写入，上一帧的落点正是玩家扣扳机时
  屏幕上看到的那一点，帧内先后关系与渲染一致。

## 9. 数值归属

| 参数 | 归属 | 说明 |
|---|---|---|
| 射击间隔 CD | `ShootData`（每把武器一份） | 同时是冲击曲线总时长（§7.2） |
| 弹药总数（含手雷储备） | **`PlayerData`（玩家背包）** | 武器只读与扣：开火条件读 `HasAmmo`、发射成功扣一发；**不区分弹匣与备弹、不做换弹**（§5.6） |
| 单发 / 连发 | `ShootData` | 单发读 `FirePressed`、连发读 `FireHeld` |
| 曲线起振占比 | `ShootData` | 枪械 offset 专用（§7.2；相机两条通道各有自己的形态，见 §7.4 / §7.5） |
| 散布：起始 / 上限半径（m）、发数 x、回落时长 t | `ShootData` | 落点圆半径（圆垂直于视线）；每发累加 `(上限−起始)/x`、按 `t` 秒匀速回落（§6） |
| 子弹寿命 / 最大射程 | `BulletData` | 归池口径属于子弹自身；管理器从 `ShotRequest.Bullet` 读取 |
| 每发相机上抬角度 | `ShootData` | §7.5 |
| 枪械 offset（位移 / 旋转） | `ShootData` | 步枪填位移、手枪填旋转（§7.3） |
| 相机 roll 幅度 | `ShootData` | §7.4（左右交替由代码实现） |
| 相机上抬速度（°/s） | 派生值：`ShootData.recoilUpPerShot ÷ shootInterval` | §7.5；不单独配参数 —— 上抬时长就是射击间隔 |
| 上抬是否回落 | 不回落（角度写进瞄准轴，玩家压枪） | §7.5；自动回落 **不做** |
| roll 回落时长 | 派生值：`ShootData.shootInterval` | §7.4（逐发脉冲在一个射击间隔内回落完） |

**职责按"谁的语义"划分**：子弹自身的东西进 `BulletData`（初速 / 重量 / 归池寿命与最大射程，
后续的胶囊体参数同理）；武器手感进 `ShootData`（节奏 / 冲击曲线 / 散布 / 后坐 / 晃动）。
两者按武器各配一份，符合根 `AGENTS.md` 的"数值管理优先 ScriptableObject"。

## 10. 装配与引用

| 对象 | 新增 | 说明 |
|---|---|---|
| `Shoot`（基类，武器实体上） | `shootData`、`bulletData`（字段名锁定）、`bulletManager`（`BulletManager` 引用） | 三项都已接线：枪械在 `GunShoot.ExecuteShot` 提交发射；手雷在出手事件里由投掷走廊提交（§7.6） |
| `GunShoot` | `muzzle` | `muzzle` 已指向 `Muzzle` 子节点；发射提交走基类的 `bulletManager`（管理器与弹种 1:1，场景已指派） |
| `GrenadeShoot` | `bulletData`（`GrenadeData`）+ 基类 `bulletManager`（手雷管理器） | 两者都已指派：出手事件里由投掷走廊读它们发射投掷物（§7.6 / §12.7） |
| 瞄准状态基类 | 按枪根解析本武器 `Shoot`（`rigShoot`） | `rigRoot.GetComponentInChildren<Shoot>(true)`，进入瞄准解析一次、退出清空 |
| 相机 prefab（"player camera"） | `CameraRecoil`（与 `StandbyOrientationSync` 同对象） | 已挂在 StateDrivenCamera 所在对象；**组件无可调数值**（只有 `logRecoil` 调试开关），上抬速度与 roll 回落时长由武器数据推算（§7.4 / §7.5） |
| 相机 prefab（"player camera"） | `CrosshairHud` | 运行时创建同心圆准星 Canvas；中心圆固定，外圈跟随当前枪械散布（§6） |
| `PlayerControllerScript` / `PlayerContext` | `cameraRecoil` 引用槽 → `ctx.CameraRecoil` | Start 一次性解析（Inspector 未指派时在场景内查找 `CameraRecoil`），运行期不再查询 |

运行期不做物体 / 路径查询（code-conventions §3）。

## 11. 与既有系统的关系

- **`StandbyOrientationSync`**：混合期对 `stateDriven` 朝向做 `DeRoll`（只处理混合期，稳定期不动朝向）
  → `CameraRecoil` 的施加点排在它之后（组件顺序在其后 + 组件内 Awake/Start 重排扩展列表末尾），
  否则混合期 roll 会被 `DeRoll` 剥掉（§7.4）。
- **`WeaponSwitch`**：管非瞄准的持 / 背切换，与瞄准态的枪根接管互斥（2026-09-03 记录）；
  射击只在瞄准态，两者互不干扰。
- **`GrenadeArcPreview`**：进瞄准时经 `GetComponentInChildren<Shoot>` 读投掷初速，
  字段名 `bulletData` 保持不变（BulletDesign §2）。
- **手雷**：是投掷而非射击，由 `GrenadeShoot` 实现、弹道与落点走另一套管理器（BulletDesign §10.1）；
  上报入口与枪械相同、执行体与表现不同（§7.6）。

## 12. 结项冻结参数与不做项

| # | 历史决策项 | 最终影响 |
|---|---|---|
| 12.1 | 散布参数初值（起始半径 / 上限半径 / 发数 x / 回落时长 t，瞄准档） | **已冻结**为交付资产值 |
| 12.2 | 射击间隔 CD 初值；背包各弹药初值（`PlayerData`） | **已冻结**为交付资产值 |
| 12.3 | 每发上抬角度、枪械 offset 幅度、相机 roll 幅度初值 | **已冻结**为交付资产值；不再追加手感调优 |
| 12.4 | 上抬是否回落 | **接受不回落**：角度写进瞄准轴，由玩家压枪 |
| 12.5 | 换弹 / 空仓提示 | 本期不做，只做"耗尽不射" |
| 12.6 | 命中接口（BulletDesign §11.1）、子弹视觉（§11.4） | **已完成**：解析命中、拖尾与命中特效均已接线 |
| 12.7 | `[定案 2026-09-16]` 手雷：**手上的是武器（单实例、投出即收纳、回收段挂回）、投出的是子弹（池里的 GrenadeBullet）**；时机 = `OnThrowGrenade` 动画事件；储备耗尽后的姿态沿用空手走廊（§7.6） | 已落地，见 §7.6 / BulletDesign §10.1；定时引信、范围命中、伤害/冲量与击飞已于 2026-10-22 完成 |

## 13. 实施状态

| 模块 | 状态 |
|---|---|
| 本设计文档 | `[已实现]`：2026-09-13 |
| `Shoot` 改名（原 `BulletManage`） | `[已实现]`（BulletDesign §12） |
| 类层级拆分（`Shoot` 抽象 / `GunShoot` / `RifleShoot` / `PistolShoot` / `GrenadeShoot`） | `[已实现]`：2026-09-13，预制体已迁移（§5.4） |
| 射击数值资产 `ShootData`（+ 步枪 / 手枪 / 手雷三份资产） | `[已实现]`：2026-09-13（§9；`grenade.prefab` 已引用 `GrenadeShootData`） |
| `Shoot` 基类骨架（CD / 次数 / 单发连发 / 表现输出 / 中止） | `[已实现]`：2026-09-13 |
| `GunShoot` 落点与方向解算、offset 曲线、发射请求 | `[已实现]`：2026-09-13；2026-09-15 起发射提交改为 `Shoot.bulletManager`（待场景指派） |
| 调试自动开火（`GunShoot.debugAutoFire`：脱离状态机按 `shootInterval` 循环开火） | `[已实现]`：2026-09-15（§5.5；默认关，勾选后不需输入即按间隔开火，用于观察子弹） |
| 枪械 offset（步枪 Z / 手枪上扬） | `[已实现]`：曲线与形态已落地，待实机调幅度 |
| 相机 roll offset（左右交替） | `[已实现]`：2026-09-13（相机侧 `CameraRecoil`，逐发脉冲，§7.4） |
| 相机上抬（真实后坐） | `[已实现]`：2026-09-13（相机侧 `CameraRecoil`：写瞄准 POV 轴，上下限不漂移、可压枪；速度 = 每发角度 ÷ 射击间隔，连发延续上抬状态，§7.5） |
| `PlayerInputState` 本帧信号副本（`HadSignalThisFrame`） | `[已实现]`：2026-09-13（§4） |
| 状态机开火分发（`TickShoot`：上报输入，武器侧执行射击） | `[已实现]`：2026-09-13（§3 / §8） |
| 枪根位姿叠加射击 offset（基准唯一写入者仍是状态类） | `[已实现]`：2026-09-13（§7.3） |
| 相机 roll / 上抬的**施加**（相机侧） | `[已实现]`：2026-09-13 —— `ICameraRecoil` + `PlayerContext.CameraRecoil` 槽 + 状态类开火分发（`TickShoot` 内 `AddRecoil`、退出瞄准 `StopRecoil`）重新接回（§7.4 / §7.5） |
| 瞄准落点的怪物空间哈希查询 | `[已实现]`：2026-10-22 —— 场景 PhysX 与怪物骨骼线段命中取最近者；只读，不施力（§6） |
| 屏幕空间同心圆准星（固定中心圆 + 随散布外圈） | `[已实现]`：2026-10-22（`CrosshairHud` / `CrosshairReticle`，§6） |
| `BulletWork` / `BulletManager`（三相位 + 调度） | `[已实现]`：2026-09-15；场景装配完成（三个管理器 + 三个池）；枪弹双层拖尾、延迟启动、枪口 / 命中 / 爆炸特效均已接入（BulletDesign §8.4 / §8.5 / §12） |
| `GrenadeShoot` 投掷与取下一颗 | `[已实现]`：投掷走廊、出手事件、抛物线与物理交接、引信爆炸、范围命中、伤害/冲量与击飞均已接通 |

实现顺序已全部完成：

1. ~~`BulletData` 扩字段~~ → 改为新增 `ShootData` 资产（已完成，§9）；
2. ~~`PlayerInputState` 本帧信号快照 + 只读查询~~（已完成，§4）；
3. ~~`Shoot` 基类骨架 → `GunShoot` → 身份叶与预制体迁移~~（已完成，§5）；
4. ~~相机侧后坐组件（上抬 + roll offset）~~（已完成，§7.4 / §7.5）；
5. ~~`AimingGroundStateBase`：开火分发 + 枪根位姿叠加 offset~~（已完成，§3 / §8）；
6. ~~`BulletWork` 基类（工具 + 空壳）+ 具体子类（用工具拼出位移 / 扫掠 / 命中 / 归池）→ `BulletManager` 借池 / 按相位调度 / 归池~~（已完成）；
7. ~~假目标验证与完整实机验收~~（已完成）。
