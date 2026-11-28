# 怪物侧 CPU · 实现架构（v1）

> **定位**：怪物层 CPU 侧的**实现级设计**——单位的存在与生命周期、状态与计时、档位（A/B）归属与仲裁、
> 每帧提交。**GPU 侧的一切**（状态数组布局、剔除、姿态、蒙皮、绘制提交）见
> [../GPU/GPU绘制-实现架构.md](../GPU/GPU绘制-实现架构.md)；
> 为什么要去 GameObject 化、容量与复用的原则见 [../Unit/单位数据化-设计文档.md](../Unit/单位数据化-设计文档.md)；
> 层间契约见 [../README.md](../README.md)（怪物层总纲）；排期见 [../怪物单位-GPU化改造方案.md](../怪物单位-GPU化改造方案.md)。
>
> **状态：架构定稿 + 已落地**（对应改造方案 P5）：`CPU/` 下脚本已实现。

---

## 0. 范围与对外面

**负责**：单位的存在与生命周期、状态机与计时、档位（A/B）归属与仲裁、A 档实体化槽位的申请与归还、每帧提交。

**不做**：

| 不做 | 归属 |
|---|---|
| 高层 Utility AI / 寻路 / 避障（空间哈希、流场、场景高度场查询） | Utility AI 独立实现 `IEnemyAIController`；寻路与场景查询移出本层。管理器只提供代理视图和终端状态（§8） |
| 状态数组布局、剔除、姿态混合、蒙皮、绘制提交 | [GPU 侧](../GPU/GPU绘制-实现架构.md) |
| 布娃娃的力学、窗口曲线、混合 | [RagdollBlend](../Ragdoll/README.md)（**一行不改**） |
| 尸体本身（数据 / 管理 / 表现 / 动画 / 翻滚） | **交割出去**：单位死亡时一次性交给尸体侧（§5.1），本层不再持有尸体 |

**对外三面**：

| 面 | 谁用 | 形状 |
|---|---|---|
| **业务面** | 波次生成器 / 伤害结算 | `Spawn(...)` / `Kill(proxy)`（死亡）/ `Despawn(proxy)`（强制回收，跳过交割）（§5） |
| **AI 面** | `IEnemyAIController` | 每帧接收 `ArraySegment<EnemyProxy>`；Utility 候选与评分只留在 AI 侧（§8） |
| **尸体面（已实现）** | 尸体侧（档 C） | `IEnemyCorpseSink.TakeCorpse(交割包)`：下一帧统一交割一次（§5.1） |

## 1. 本文对旧文档的覆盖

| # | 旧写法 | 现口径 | 理由 |
|---|---|---|---|
| 1 | [单位数据化 §3.2](../Unit/单位数据化-设计文档.md)「状态机 / 移动积分 / 计时跑在 `IJobParallelFor` + Burst」 | **常规状态/移动推进无 Job**：单线程托管循环（§4.1）；纯只读的骨骼命中查询是例外，使用 Burst 并行 | 常规推进工作量小且在提交关键路径；命中查询不阻塞提交状态，候选数可并行摊薄 |
| 2 | 同文档 §3.1「`EnemyState` SoA（`NativeArray`）」 | **代理自己装字段（AoS）**；需要连续内存的只有"提交记录"那一块（§7） | 没有 Job 就没有"Job 只认连续内存"的约束；500 个对象集中分配后扫描本身已近似顺序访问 |
| 3 | 同文档 §3.2「单位间避让 / 空间哈希」 | 移出本层：由**寻路 / 避障侧**处理，与怪物侧无关 | 本层只承诺"消费一个期望速度" |
| 4 | [GPU 文档 §12 #1](../GPU/GPU绘制-实现架构.md)「派发注入点」 | **已定案：提交段放 LateUpdate、排在相机之后**（§4.2） | 剔除在 GPU 做，但全局参数里的相机矩阵要用本帧的 |

## 2. 角色

```
场景 / 波次生成器 ──Spawn(request)──► EnemyManager（MonoBehaviour · 场景唯一 · 唯一每帧驱动者）
                                        ├─ proxies[]：EnemyProxy（**启动期定长** = 活体上限；活跃区稠密）
                                        ├─ records：连续提交缓冲（每帧紧凑重写 · GPU 的唯一输入 · 定长）
                                        ├─ 尸体交割：死亡时一次性交给 IEnemyCorpseSink（尸体侧独立、变长管理）
                                        ├─ 档位：距离双阈值 + 门控 / A 档槽位借还 / 交接
                                        ├─ 统计：只读值类型（开发期）
                                        └─ 引用：相机、档 A 关注目标列表、EnemyPool、寻路写入面

EnemyProxy（纯 C# 类 · 一单位一个 · 不挂 GameObject · 不继承 MonoBehaviour）
EnemyBody（组件 · 挂 qiuqiu.prefab 根 · A 档实体；数量由两条距离阈值卡住，**不设上限**）
EnemyPool : PoolBase<EnemyBody>（A 档槽位池 · 登记进 PoolManager）
```

| 角色 | 职责 | 不做 |
|---|---|---|
| `EnemyManager` | 唯一每帧驱动者；两段时序（§4.2）；档位仲裁；借还槽位；写提交缓冲与全局参数；发命令 | 不做寻路、不做布娃娃力学、不认识具体池类（只认 `PoolBase<EnemyBody>`） |
| `EnemyProxy` | 装本单位的状态与标量；对外是稳定引用；提供档位资格判定 | 不持池引用、不订阅事件、不碰渲染、不认识 GPU |
| `EnemyBody` | A 档实体的组件入口（Animator、RagdollBlend、碰撞体都在 prefab 上） | 不含任何 AI / 状态逻辑（那些在代理里） |
| `EnemyPool` | `PoolBase<EnemyBody>` 的类型绑定 | 不复位元素（复位归管理器，见 [PoolDesign](../../Pool/PoolDesign.md) §4.5） |

**不变量**：单位本体的数量变化**永远不触发** `Instantiate` / `Destroy`；预制体实例的创建只发生在槽位池里。

### 2.1 责任边界（管理器 ↔ 代理）

| 活 | 归谁 | 说明 |
|---|---|---|
| 计时 / 积分 / 状态机 / 相位推进 / 受击窗口 / 档位资格（**每单位每帧的规则**） | **代理**（`EnemyProxy.Tick`） | 代理自决：算完把 `Intent` 摆出来，管理器只读它去裁决 |
| 自己那点状态变化（置死 / 进档 A / 回档 B / 相位与窗口从实体抄回 / 位姿与相位写到实体上） | **代理**（`MarkDead` / `MarkTierA` / `MarkTierB` / `SyncFromBody` / `ApplyToBody`） | 管理器只负责**编排**（何时调、什么顺序） |
| 数组与容量（定长分配、活跃区 / 空闲区、swap-remove、生成 / 回收） | 管理器 | 容器职责 |
| 资产口径的换算（`trackLength` 按表插值、受击表参数进 `EnemyFrame`、冲量用的仰角 / 力度 / `alongBone`）+ **受击骨映射**（命中骨 → 两档各自实际使用的骨，[EnemyHitBoneMap](Runtime/EnemyHitBoneMap.cs)） | 管理器 | **代理不持资产**：需要什么由 `EnemyFrame` 或方法参数传进去 |
| 档位裁决（借还 `EnemyPool`、交接编排） | 管理器 | 稀缺资源 + Unity 对象交互 |
| 死亡交割的**编排**（打包 → 交给 `IEnemyCorpseSink` → 回收格位）；打包本身在代理 | 管理器 | 跨边界的编排 |
| 提交缓冲、AI 注入时序、统计与告警 | 管理器 | 对外面 / 观测 |
| **窗口时钟 τ、权重 w、档 A 的驱动权重**（A 档逐帧喂实体、B 档进提交记录）、**移速**（喂 Animator 混合参数） | **代理** | 这几样都是"每单位各自算各的"，且下游有三方依赖它（实体混合 / GPU 记录 / 交接）⇒ 权威必须在代理。**窗口三段（首击 / 保持 / 回正）也在这里**（§5.2） |
| **窗口形状 `w(τ)` 的唯一实现**（`EnemyWindowCurve.Shape` / `ShapeInverse`） | CPU 侧静态类 | 实体（`RagdollBlend`）与烘焙工具（`HitBakeAsset.WindowShape`）**只转发、不重写**：公式只留一处才不会两端漂移（契约见 [总纲 §5](../README.md) 契约 1；档 B 的记录由代理直接调它） |
| **参与集合 / 骨骼表 / 物理执行顺序 / 偏移滤波** | **实例（`RagdollBlend`）** | 它是这些信息的拥有者，且 GPU 侧不依赖这一份 ⇒ 不必收归 CPU |

> **判据**：一条规则若"每个单位各自算各的"，它属于代理；若"全场景只有一个决定"（容量、裁决、池、提交、交割编排），它属于管理器。
> **权威归"拥有其信息的依赖方"，不是"把每一步都做掉"**：窗口 / τ / w / 移速被实体混合、GPU 记录、交接三方依赖 ⇒ 收归代理；
> 参与集合与物理执行只服务实物自身、GPU 不依赖 ⇒ 留在实例。
> 代理的**唯一每帧入口**是 `Tick(in EnemyFrame, float trackLength)`；管理器不实现里面的任何一条规则。

## 3. 代理（`EnemyProxy`）

**每帧入口是 `Tick(in EnemyFrame, float trackLength)`**：计时 → 积分 → 状态机 → 相位（档 B）→ 受击窗口 → 档位意图，
全在里面（§2.1）。管理器只负责组装 `EnemyFrame`、按档位把周期长度算好传进来，然后读 `Intent` 去裁决。

| 组 | 字段 |
|---|---|
| 身份与归属 | `unitId`（稳定标识）、`slotIndex`（**数组下标，会变**）、`tier`（A/B）、**`proxyState`（休眠 / 承载中）** |
| 运动与状态 | 位置、朝向（yaw）、速度、`desiredVelocity`、每单位转向速度覆盖、**运动控制权（Movable / KnockbackLocked）**、**状态枚举（Idle / Move / Attack / Dead / WaitingRecycle）**、状态计时、攻击 CD、HP；位置 / 状态 / 攻击通过受控方法写入 |
| 动画标量（= 提交记录的内容） | 相位、速度值、受击骨、受击方位角、受击锁定相位、τ、w |
| 引用 | `body`（仅 A 档非空，配 `slotOwnerId` 归属校验）、`recordIndex`（提交缓冲内的位置） |
| AI 终端状态 | `CurrentPath`（TargetIndex + 可选 EdgeBandId）与单代理决策计时；Edge 完成态由导航查询流场，不保存 Utility 候选或分数 |
| 每帧意图（本帧重写） | 档位意图（`WantA` / `WantB` / `Hold`）、到最近档 A 关注目标的距离 |

> `alive` **不单独存字段**：由状态推出（`Dead` 与 `WaitingRecycle` 都不算活着），存两份必然漂移。

**两条性质**（都不许破）：

1. **引用稳定**：`swap-remove` 会改 `slotIndex`，但对象本身不换 ⇒ **对外一律给引用、不给下标**。这是"代理必须是类"的真正理由（也是它不能是组件的原因：组件意味着 GameObject，等于把已经拿掉的引擎实例账又要回来）。
2. **不注册**：不进任何字典、不发事件、没有 `OnEnable` / `OnDisable`、没有逐单位 `Update`。生命周期完全由数组槽位表达。

## 4. 每帧形状

### 4.1 为什么常规推进没有 Job

每单位每帧的活拆开看【推算】：

| 项 | 大约 |
|---|---|
| 相位推进（速度值 → 档位坐标 → 查周期长度 → 加 dt / 取模） | 30–60 ns |
| 计时器 / 攻击 CD / 受击 τ 与 w | 10–20 ns |
| 档位资格（到最近关注目标距离 + 两个状态门） | 30–60 ns（另加目标列表扫描） |
| 写 64 B 提交记录（16 次 float 写） | 20–40 ns |
| **合计** | **50–130 ns/单位** ⇒ 500 单位 **25–65 µs** |

**关键论证**：这份工作的结果必须**本帧立刻用**（写完状态缓冲马上上传、马上派发），它在提交的**关键路径**上。`Schedule` + `Complete` 的固定成本（调度、worker 唤醒、依赖完成）就在 10–30 µs 量级，与总工作量同阶；并行省下的时间会被"主线程等它"吃回去。所以：**单线程、一条直线扫过去**。

只读的 `EnemyManager.QueryHits` 是明确例外：它不推进代理状态，只把候选单位展开成骨骼形状并做纯数学测试，
因此使用 `[BurstCompile] IJobParallelFor`，调用点在取得命中列表前 `Complete()`。

除此之外，若某一步将来上量级，仍先从 `[BurstCompile] + job.Run()` 评估；只有实测证明并行收益足够才 `Schedule`。

### 4.2 帧相位（两段）

引擎的相位顺序：

```
FixedUpdate / 物理步
Update（脚本）
  └─【引擎】动画求值 = PreLateUpdate.DirectorUpdateAnimationBegin / End   ← 99 骨在这里被写出来
LateUpdate（脚本）
  ├─ EnemyManager 提交段：逐档 A 成员 → 代理 AdvanceTierAWindow
  │    ├─ 首击：Body.BeginHitWindow（复位到本帧动画姿态 + 施力）      ← 只有首击
  │    └─ 每帧：AdvanceWindowExternal(τ, w, driveWeight)（跟锚点 + 喂驱动 + 混合）
  │        （RagdollBlend **自己不再注册 LateUpdate**：由这里显式调用，见 §5.2）
  └─ Cinemachine：相机在这里才最终确定
剔除 / 渲染
```

管理器**不放在单一相位**，而是拆两段——因为有两件互相冲突的约束：

| 相位 | 做什么 | 为什么必须在这里 |
|---|---|---|
| **Update 段**（管理器，正 order，排在普通脚本之后） | 先处理上一帧的 `killPending`；AI 选路 → 导航/避障写期望速度 → **一次扫描**：逐代理 `Tick`（积分、状态机、档位意图，§2.1）+ 维护提交记录 → 档位裁决与切换 → **攻击距离消费**（只遍历 A 档）→ **档 A 每帧驱动**（代理 `ApplyTierAFrame`：写实体位姿 + 驱动 Animator 混合参数）；`Kill` 本身只打标记（§5.1） | 必须**早于本帧动画求值**：A 档实体位姿与攻击 Bool 都写在这里，写晚一帧引擎就按旧状态落骨 |
| **LateUpdate 段**（提交，排在相机之后） | **档 A 窗口推进**（代理 `AdvanceTierAWindow`：首击开窗 → 窗口三段推进 → 算出 w 与**驱动权重**喂实体 → 到点关窗）+ **相位抄回**（代理 `SyncPhaseFromBody`）→ 写全局参数（本帧相机矩阵 / 视锥参数 / `count`）→ 2 趟派发 → 1–3 次间接绘制 | 窗口推进必须**晚于动画求值**：A 档开窗的复位基准就是这一帧的蒙皮姿态（§4.4）；提交段晚于相机则是为了用本帧相机做剔除 |

**硬约束**：交接与 A 档位姿写入**一律在 Update 段**。挪到 LateUpdate 就会错过本帧动画求值，症状是 A 档单位整体晚一帧。

**顺序钉法**：两段各用一个 `[DefaultExecutionOrder]`（Update 段正数靠后，保证读到本帧最新的关注目标位姿与本帧伤害事件；提交段排在 Cinemachine 之后）。**不要**把派发挂在相机回调上——那会变成每相机执行一次（Scene View 也会触发）。将来若需要更精确的注入点，把提交段换成 RenderFeature（顺带解决多相机重复）。

**档位判定不用相机**：A 档准入只看**到关注目标列表的最小距离**（§5），所以不存在"用上一帧相机"的问题；相机只在提交段供 GPU 剔除用，那时它已经是本帧的。

### 4.3 一次扫描 + 仲裁 + O(k) 改账

提交缓冲必须**紧凑**（GPU 侧只认前 `count` 条，见 §7），而 A/B 归属要等仲裁结束才最终确定。做法：

1. **扫描时**：对"当前不在 A 档"的代理顺手写记录（**没在缓冲里就追加，已在缓冲里就按本帧状态刷新**），
   并把 `recordIndex` 写回代理。⚠ 记录是**本帧快照**、不是一次性注册：曾写成"已有记录就 return"，
   结果进档 B 那一刻的数据被冻住、GPU 永远画旧姿态；
2. **仲裁时**：只对**归属发生变化的**代理改账——**进 A** 的把它那条记录用"末位搬过来"删掉（`records[i] = records[--count]`，同时修正被搬动那条的 `recordIndex`）；**出 A** 的追加一条；
3. 因为**顺序不承载任何语义**（§7），swap-remove 合法。

于是每帧只有**一次 500 的扫描 + O(≤12) 的改账**。若实现时觉得绕，退化为"仲裁后再扫一遍只写记录"——代价约多 15–30 µs【推算】。

### 4.4 A 档链路（与布娃娃组件的分工）

```
Update 段（管理器 → 代理）：Scan/积分 → A/B 仲裁 → 攻击距离消费 → ApplyTierAFrame
        ├─ TryBeginAttack：写 Attack Method + Attacking=true，进入停移攻击状态
        └─ ApplyTierAFrame：写实体位姿 + 驱动 Locomotion；攻击结束帧写 Attacking=false
【引擎】动画求值：99 骨按该相位落骨                                ← 不是我们的代码
LateUpdate 段（管理器 → 代理）：AdvanceTierAWindow
        ⓪ 攻击期：实体按 Unity AnimationEvent 的 Begin / End 状态，扫掠右手或右脚
        ① 本帧登记的那一击在这里**开窗**（复位到本帧动画姿态 + 施力）
        ② 窗口推进（首击 / 保持 / 回正，§5.2）→ 算出 **w 与驱动权重** → 喂给实体
           （外部驱动路径：`AdvanceWindowExternal(τ, w, driveWeight)`）
        ③ 窗口结束（或回正到 0）关窗；随后 SyncPhaseFromBody 把相位从 Animator 抄回
剔除 / 渲染
```

两点结论：

1. **受击不需要调用方迁就相位**：业务在任意相位调 `EnemyManager.TriggerHit(...)` 都对 —— 代理只登记 `PendingHit`（窗口时钟当场就位，甚至 B 档没有实体也照走），真正的开窗（复位到本帧动画姿态 + 施力）由管理器在 **LateUpdate 段**交给实体。**档 A 走组件的"外部驱动"路径**：开窗 / 逐帧喂 τ、w 与驱动权重 / 关窗全由代理发起，组件只负责物理执行（两条驱动路径见 [RagDoll/README.md](../RagDoll/README.md)）。
   **只有首击会开窗**：窗口内再次受击在 `Hit()` 里就被处理掉了（只续期），不会再走到实体（§5.2）。
2. **`animator.Update(0f)` 从"必须"降为可选保险丝**：交接只要在 Update 段写好位姿与相位，引擎这一帧就会按新相位落骨，LateUpdate 的复位基准自然正确。**交接当帧若有 ≤1 帧的相位偏差，已确认可接受**（不再为此加保险丝；需要时保留 `Update(0f)` 亦可）。

**A 档近战攻击（2026-10-23 已接入骨骼扫掠，2026-10-30 补触发）**：`MonsterAttack` 挂在怪物 Prefab 根上，引用右手动画骨骼、右脚动画骨骼与 `EnemySettings`。Unity AnimationEvent 直接调用
`MonsterHitBegin` / `MonsterHitEnd` / `MonsterKickBegin` / `MonsterKickEnd`；四个事件分别开启和结束对应骨骼的扫掠，不使用怪物受击窗口、连续受击或布娃娃参数。
`EnemyBody` 只持有该组件引用，管理器在 Animator 求值后的 LateUpdate 段调用一次 `TickAttack()`，用骨骼上一位置到当前位置的胶囊体扫掠查找目标。
命中的目标通过独立 `ITarget.ReceiveDamage(GameObject source, float damage)` 结算；玩家与固定防御设施各自实现该目标接口，不与怪物侧 `TriggerHit` 合并。
同一 Begin / End 事件区间内按 `ITarget` 实例去重，多碰撞体目标不会重复受击；A→B 与池复用时清空攻击状态。

攻击只允许在档 A 进入。`EnemyProxy.TryBeginAttack` 会拒绝 B 档、受击、击飞、冷却中或已在攻击的请求；
近战触发读取 AI `CurrentPath.TargetIndex` 对应的实时目标位置，只在 XZ 距离不大于
`attackTriggerDistance` 时触发；`attackDurationSeconds` 到时把 `Attacking` 写回 false，
`attackCooldownSeconds` 从动作结束开始计时。攻击期间 `CanMove == false`，导航速度被清零，
`DesiredVelocity` 保留到攻击结束后恢复。

`Attacking` 通过 Animator Bool 驱动 Hit / Kick；两种攻击状态都打 `Attack` Tag。A→B 不仅检查代理
`State == Attack`，还检查 Base Layer 的当前状态和 Transition 目标状态：当前是 Attack 表示动作仍
在播放或正在混出，下一状态是 Attack 表示正在混入；两者任一成立都禁止回 B。

攻击触发只消费追踪状态：`NavigationState.IsTracking == true` 后才检查
`attackTriggerDistance`，因此追踪阶段已经验证的高度差、Direct 格链通行性与物理视线会直接
复用于攻击准入，不在战斗侧另建一套弱判定。

## 5. 档位判定与切换

**判据只有最近关注目标距离 + 两个状态门**（不做"谁更该占槽"的排序，**不设数量上限**）。
关注目标列表包含玩家、已放置防御设施等；每只怪物取到列表中任意目标的**最小距离**：

```
距离 ≤ enterDistance  → WantA
距离 ≥ exitDistance   → WantB
两者之间              → Hold（保持现状：迟滞）
受击窗口内 / 攻击期    → Hold（门控：不换档）
```

**两条距离是可配参数，本文不给具体值** —— 它们随**观感**与**攻击 AI 需求**标定
（档 A 的观感、攻击距离、以及"用距离卡住档 A 数量"的目标都会影响它）。
档 A 判距每帧直接读取关注目标的实时 `Transform.position`，再与代理本帧积分前的世界位置做三维距离；
**不读取流场的目标提交锚点**，因此流场的大方向导航滞后不会让 A/B 档切换变模糊。
**不变的只有一条约束**：`exitDistance ≥ enterDistance`（迟滞带 = 退出 − 进入；
`OnValidate` 用 `Max` 夹取保证它）。**相等 = 零迟滞带**：合法、但贴着阈值的单位会来回换档
（运行时会提醒）—— 所以要的是"退出比进入大 2–3 m"，只是**下限**是相等。

**为什么不用屏幕占比**：数量由两条距离阈值自己卡住（多几个不影响整体效率），而"看不清"这件事在进档 A 的那个尺度上不是主要矛盾；投影占比需要相机，反而把判定绑到了"相机是否已定稿"的时序上。

**为什么门控写成"意图 = Hold"**：这样**不需要挂起队列** —— 窗口内 / 攻击期的单位只是"没意见"，槽位自然保留到窗口结束（`WantB` 也不会在窗口内生效）。

**申请 ≠ 拿到**：借槽位走 `EnemyPool.Rent()`，池按水位线**自我增长**（不设上限、不与管理器取小）；某一帧还没长出来时 `Rent` 返回 null ⇒ 留在档 B、计入**欠配计数**（池的创建预算是每帧 EDF 额度，下一帧就会补上）。

**交接清单**：

| 方向 | 动作（全在 Update 段） |
|---|---|
| B → A | 领养（挂到管理器下）→ 绑归属（`Bind(unitId)`）→ 绑槽位（`body` + `slotOwnerId`）→ 写位姿 + 摆相位（可选 `Update(0f)`）→ 摘提交记录 |
| A → B | 从 Animator 读回相位（CPU 侧 API）→ 写回代理（相位、受击参数）→ 归还槽位 → 清 `body` |

**槽位归属校验**：池实体是复用的，代理里存的 `EnemyBody` 必须配一个"租用的 `unitId`"；归还或复用后旧代理不得再写它。**这是"看见上一具怪物残留"的唯一防线。**

**相位与 τ 的权威始终在 CPU**：B 档由 CPU 积分；A 档在 LateUpdate 段从 Animator 抄回（`GetCurrentAnimatorStateInfo(0).normalizedTime`，CPU 侧 API）。两条都是 CPU 侧信息 ⇒ 交接精确、**零回读**。

### 5.1 死亡：**交割出去**（尸体侧独立管理；档 C 已接通）

**两条前提**（这一节的全部形状都由它们决定）：

1. **活体是定长的**：`proxies` / `records` / `recordOwners` 三个平行数组全部在启动期按
   `EnemySettings.capacity` 一次分配、**运行期绝不增长** —— 直给 GPU 的数组必须定长（整块上传、只改 `Count`）。
   满员时 `Spawn` **拒绝并告警**（活体上限是玩法配置，不是引擎问题）。
   新生成单位的默认生命值来自 `EnemySettings.maxHealth`；`EnemyProxy` 同时快照 `Hp` 与 `MaxHp`。
2. **尸体不是可以淘汰的东西**：本项目里尸体有**独立的表现工作**（继续躺在场上、与地形接触、翻滚；
   之后动画还要改，布娃娃可能也不合适），**不能 FIFO 淘汰、也不该塞回活体池**。

⇒ 所以给尸体一条**独立的交割出口**：它自己变长管理、有自己的代理与回收时机；活体数组保持定长，
两边的容量互不挤占。

```
帧 N：活着 ──伤害结算至 Hp ≤ 0──► Kill(proxy) ──► 置 killPending（活体本帧继续正常绘制）
帧 N+1：EnemyManager.Update 开头
                     ① 打包 handover
                     ② 广播 IEnemyDeathObserver.OnEnemyDeath(handover)
                     ③ corpseSink.TakeCorpse(handover)
                     ④ 置 Dead → 活体格位 swap-remove（下一帧可复用）
                     ⑤ 尸体侧从帧 N+1 开始从 d=0 绘制
```

| 项 | 口径 |
|---|---|
| **交割时机** | `Kill` 只打 `killPending`；下一帧 `EnemyManager.Update` 开头统一交割。活体在标记帧画完，尸体在交割帧从 `d=0` 开始 |
| **交割内容** | `EnemyCorpseHandover`：`UnitId` / `BodyType` / 位置 / 完整朝向 / 速度 / 冻结相位 / 交割时刻 / 同一份 `EnemySubmitRecord`；A 额外带 99 骨 Hips-local 矩阵，B 的矩阵载荷为空。详见 [尸体模块设计](../Corpse/尸体模块-设计文档.md) |
| **尸体侧** | 数据、代理、容量、淘汰、表现（翻滚 / 姿态混合 / 实例绘制；运行时不做布娃娃）**全部归它**；本层不设尸体字段、不设尸体清单、不管回收时机 |
| **未接接收方** | 开发期告警一次，尸体直接消失；其余功能照常 |
| **死亡观察者** | `IEnemyDeathObserver` 是与唯一尸体接收槽分离的旁路广播；掉落、统计等系统可注册。观察者异常被隔离，不阻断尸体交割 |
| **`Despawn`** | 退化为**显式强制回收**（跳过交割），只给波次重置 / 场景卸载 / 调试用 |
| **`WaitingRecycle`** | **口径保留**：现在归**尸体侧**（"表现结束、可以销毁"）；怪物侧不再产生这一格 |
| **档 C** | 尸体层已接通 `Dying` → `Pool` → 滚落/留存/盖印全链路；怪物侧只交 Anchor/Hips/record，A 另交 99 骨矩阵，交接时机保持不变 |

> **本层不猜尸体的需求**：尸体数据与尸体管理另立（延后考虑）。这里只保证
> "死亡 ⇒ 下一帧统一交割 ⇒ 活体格位回收"这一条不被将来推翻；标记帧仍属于活体绘制。
>
> **尸体侧实现（2026-10-19）**：Dying/Pool、姿态烘焙、滚动与留存规则见
> [../Corpse/尸体模块-设计文档.md](../Corpse/尸体模块-设计文档.md)。交割包当前已包含
> 怪物层档 B 的提交记录与档 A 的 99 骨快照，**交割时机不变**。

### 5.2 受击窗口三段（**首击 / 保持 / 回正**，A / B 同一套语义）

业务侧调 `EnemyManager.TriggerHit(proxy, 骨, 世界方向, hit.AlongBone, impactImpulse, damage)`；管理器按
命中源骨读取 `EnemyHitBoneMap.damageMultiplier`，先扣 `damage × damageMultiplier`（归零时打 `KillPending`），
再做**受击骨映射与表现打包**（仰角来自受击表，冲量 / 基础伤害来自子弹数据，
沿骨位置来自命中查询并按映射关系修正），其余全在代理 `EnemyProxy.Hit` 与
`EnemyProxy.StepHitWindow`（**窗口时钟只有这一份实现，两档共用**）：

| 步骤 | 代理做什么 |
|---|---|
| **锁定** | **受击骨（两档各一根，见下）/ 方位角**（**模型本地系**：八向表就是按它烘的；仰角已烧进那八格，运行时只给平面角）/ 触发瞬间的相位 |
| **开窗** | `HitWindowOpen = true`；首帧 `τ = 0 ⇒ w = 0`（入窗不跳） |
| **开窗动作** | 档 A 只登记 `PendingHit`，真正的复位 + 施力在 LateUpdate 段交给实体（§4.4）；档 B 不需要实体 |
| **门控** | 窗口内不换档（§5）；攻击期同理 —— 门在这里表达一次，管理器不做第二份判定 |

**受击骨在管理器里解析一次**（[EnemyHitBoneMap](Runtime/EnemyHitBoneMap.cs)）：两档能用的骨集合不同 ——
**档 A** 只有布娃娃 `Muscles` 表里的 **12 根**能受力（给别的骨会走 `RagdollBlend` 的"骨表里没有 X"告警、
这一记白打）；**档 B** 只有受击表烘过的 **4 根**（Head / Chest / 左右上臂，`[dir][hitBone][track][phase][tau][bone]`
的 `hitBone` 轴就是这 4 格）。所以命中骨 → 两档各解析一根，**下游（档 A 施力、档 B 提交记录）拿到的都是
已解析的骨，不再做第二份映射**：

| 输入 | 解析结果 | 归属 |
|---|---|---|
| 伤害结算给的**命中骨**（标准 avatar 槽位） | 档 A 骨（⊆ 12 根布娃娃骨）+ 档 B 骨（⊆ 受击表 4 根） | 管理器 `TryResolveHitBones` |

* **解析规则**（[data/EnemyHitBoneMap.asset](data/EnemyHitBoneMap.asset) 已按这条规则把 55 个槽位填满，
  可逐条覆盖）：命中的骨**自己有**物理体 / 烘焙格就用自己；否则**沿层级往上找最近的**那根；
  往上到根都没有才往下找（例：`Spine` 的祖先只有 `Hips`（不在集合里）⇒ 最近的是子级 `Chest`）。

| 档 | 上半身 | 下半身（上腿 / 下腿 / 脚 / 脚趾） |
|---|---|---|
| **A** | 往上找最近的**有物理**的骨（颈 / 肩 → `Chest`、眼 / 下巴 → `Head`、手 / 手指 → 下臂） | **同样往上找**（上腿 → 上腿、脚 / 脚趾 → 下腿）—— 布娃娃本来就有腿 |
| **B** | 往上找最近的**有烘焙**的骨（颈 → `Chest`、眼 / 下巴 → `Head`、手 / 手指 / 肩 → 上臂、`Spine` / `Hips` → `Chest`） | **无映射**（编码 = `HumanBodyBones.LastBone`）：受击表是按"打上半身"烘的，没有腿的格 |

> ⚠ **"下半身对档 B 无映射"是有意口径**：与其拿躯干那一格硬凑（看起来像"打腿结果胸口在动"），
> 不如不演。代价是**打腿对档 B 单位完全没有受击表现** —— 管理器在打包时就把这一记丢弃并告警一次
> （`EnemyManager.TriggerHit`）。要改：补一张腿部烘焙表，或在映射表里把下半身指到某一格。
* 启动期会核对"档 B 实际会用到的骨"是否都在受击表的槽位里，不全就一次性告警（否则表现为"打上去没反应"）。
* **`alongBone`（施力点沿骨段的位置）**：
  - 命中查询对胶囊轴上的命中点给出真实比例 `[0,1]`；球体命中没有轴向，当前回退为 `1`。
  - **档 A**：命中骨本身就是布娃娃物理骨时保留真实值；源骨映射到后代骨时固定 `0`
    （取后代骨起点），映射到祖先骨时固定 `1`（取祖先骨末端）；跨分支映射回退 `1` 并告警。
  - **档 B**：仍固定为 `1`。受击姿态表就是按末端力臂烘焙的，运行时不使用传入的沿骨值。

窗口三段（`windowSeconds` / `riseFraction` / `peakW` 来自受击表；`hitHoldSeconds` / `hitReleaseSeconds` 来自
[EnemySettings](Runtime/EnemySettings.cs)）：

| 段 | 进入条件 | τ | w | 档 A 的驱动权重 |
|---|---|---|---|---|
| **首击** | 新窗口 | `τ += dt`，`τ ≥ windowSeconds` 即关窗 | `peakW × Shape(τ / window)`（现行曲线：上升 smoothstep → 线性衰减） | **1（满驱动）** |
| **保持** | 窗口内**再次受击** | 从当前值最多推进到**峰值点** `riseFraction × windowSeconds`，之后冻结 | **只升不降** `w = max(w, peakW × Shape(τ / window))`，到峰值后冻结 | **0（无驱动）** |
| **回正** | 距**末次**受击 ≥ `hitHoldSeconds` | 冻结 | 从保持值**线性**衰减到 0（时长 `hitReleaseSeconds`），归零即关窗 | 由 0 **渐变回 1**（按回正进度） |

**窗口内再次受击 = 只续期**（与旧口径"软重启 / 重开一格"的分水岭）：

| 不做 | 为什么 |
|---|---|
| 不重置 τ / w | 重置 ⇒ 形变一帧内消失，画面"啪"地弹回动画 |
| **不换格**（受击骨 / 方位角 / 锁定相位一律不动） | 换了就会跳：档 B 查到的是另一格姿态，档 A 的参与集合也跟着变 |
| **不重新施力** | 连击不该把形变叠得更深（越打越夸张），只该把当前姿势**保持住** |
| 只把"末击时刻"归零（`NoHitSeconds = 0`） | ⇒ 连击不断则保持段一直续着；停手满 `hitHoldSeconds` 才进回正段 |

**档 A 的"保持"是这么做到的**（不定住、不重置、不重新施力）：

| 手段 | 说明 |
|---|---|
| **无驱动** | `AdvanceWindowExternal(τ, w, driveWeight)` 传 `driveWeight = 0`：关节目标从"动画姿态"改成**物理骨当前姿态**（关节误差 = 0 ⇒ 弹簧不出力）⇒ 物理不再把骨拉回动画。**参与骨仍是 dynamic、照旧自由演化** —— 施力间隔可能很短，定住（kinematic）会让物理到不了位 |
| **回正 = 驱动渐变** | 回正段把 `driveWeight` 从 0 渐变到 1：目标在"当前姿态"与"动画姿态"之间插值 ⇒ 弹簧平缓接管，而不是对着一个大误差猛拉一下 |
| **首击一字不变** | 首击的 `driveWeight` 恒为 1 ⇒ **单次受击与烘焙口径逐字一致**，受击表仍是档 A 的权威口径（无需重烘） |

**为什么是"只续期"**：真布娃娃一旦被重复施力，形变会叠加放大（越打越夸张）；而"复位到动画姿态再施力"
（原来的软重启）会看得见一个"站回去再挨打"的动作。目标是**保持姿势**：仰着就一直仰着，新的一击只把
保持时间续上。**重触发不换格**是这条路线的代价：从另一侧打过来不会有新的方向反应（要不要做"接续"见 §12）。

> ⚠ **已知问题（先记录、暂不改）**：既然重触发不换格，**窗口内改打另一根骨不会有新表现** ——
> 例如第一击打胸口、窗口内再打头，画面里冻住的仍是**上一根骨（胸口）那一格的物理姿态**。
> 这是"只续期"的直接代价，要改就是 §12-#6 的"接续"（档 B 同时查旧格 + 新格并按凸组合过渡）。
> 重触发换骨同样受这条限制：**换骨只在下一记开窗时生效**。

**B 档的"保持点"问题（已定案）**：B 档的形变完全来自查表 —— 冻结 `(τ, w)` 就是"把当时查到的那一帧
姿态冻住"。若第二发来得很早（τ 还在上升段），冻住的是一记**还没长开的姿态**，看起来"打不动"：
保持段允许 τ 走到峰值点只保证 **w** 到位，保证不了**物理姿态**到位（表的 τ 轴是物理时间）。
定案口径（2026-10-14，取"便宜"一路的变体）：**τ 最多推进到峰值点 `riseFraction × windowSeconds` 即冻结，
同时 w 只升不降**；接受"冻住的是 τ≈0.05 s 那一帧"这一近似，**不重烘受击表** ⇒ 状态数组语义不变、GPU 管线零改动。
见 [GPU 实现架构 §7.1](../GPU/GPU绘制-实现架构.md)。

> **档 B 侧零管线改动**：提交记录里仍旧只有 τ 与 w（[GPU 文档 §4](../GPU/GPU绘制-实现架构.md)），
> 这一节改的只是 **τ 与 w 的生成规则**，记录布局、compute 与绘制一字不动。

**为什么 w 必须由 CPU 持有**：A 档实体要按 w 混合、B 档提交记录要带 w、受击表回放台也要 w。
三处各写一份公式必然漂移 ⇒ 公式只留 [EnemyWindowCurve](Runtime/EnemyWindowCurve.cs) 一处，
实体与回放台**只转发**（契约见 [总纲 §5](../README.md) 契约 1）。
**保持 / 回正这两段的姿态也同理**：它们只是"τ 与 w 怎么生成"的规则，所以一并留在代理，
下游（GPU 记录、A 档实体）拿到的仍然只有 τ 与 w —— 这是"档 B 零管线改动"成立的原因。

## 6. 与池模块的关系（两级，别混）

| 东西 | 用什么 | 为什么 |
|---|---|---|
| 单位本体（无 GameObject） | 管理器的**定长容量数组**（长度 = `EnemySettings.capacity`，启动期一次分配、运行期不增长）：活跃区 `[0, activeCount)` 稠密，空闲区就是它之后；生成 = 复用 `proxies[activeCount]`，销毁 = swap-remove（**不需要空闲索引栈**） | `PoolBase` 的元素契约是 `Component + 预制体根`，套不上没有 GameObject 的单位（[单位数据化文档](../Unit/单位数据化-设计文档.md) §3.4 已定案）；**定长是为了整块交给 GPU** |
| 尸体 | **不归本层**：`Kill` 时交割给尸体侧（§5.1） | 尸体有独立表现工作、且不是可淘汰内容 —— 不能塞回定长活体池，也不该占 Indirect 提交长度 |
| A 档实体化槽位（GameObject） | **`EnemyPool : PoolBase<EnemyBody>`**，登记进 `PoolManager` | 这才是预制体实例复用，天然享受预建 / 预热 / EDF 预算 / 水位线 / 报丧（[PoolDesign](../../Pool/PoolDesign.md) §3.3、§4）。**数量由两条距离阈值卡住，不设上限**；池按水位线按需增长，某一帧还没长出来就下一帧再试 |

**池引用不散落**：只有管理器持有 `PoolBase<EnemyBody>`（启动时经 `PoolManager.TryGetPool` 查得后缓存，[PoolDesign](../../Pool/PoolDesign.md) §3.4）；代理只申报意图。这样"申请可能拿不到"的处理点只有一处。

## 7. 与 GPU 侧的对接

* 提交缓冲的**记录布局、容量、`Count` 语义**全部定义在 [GPU 文档 §4](../GPU/GPU绘制-实现架构.md)，本文不重述。
* **唯一写者**：`records` 只有管理器写，且在同一个扫描里顺序追加。
* **顺序不承载语义**：GPU 侧没有按下标持久化的状态（[GPU 文档](../GPU/GPU绘制-实现架构.md) 不变量 2），所以 CPU 侧可以随意 swap-remove（§4.3），"单位进出 B 档不留残影"也由此天然成立。
* **全局参数**在 LateUpdate 段写（相机 / 视锥 / `count`）。

## 8. AI 接口（Utility AI）

AI 的目标 / 间接通路分层与三格决策规则见
[怪物AI-Utility决策设计文档.md](怪物AI-Utility决策设计文档.md)。

**数据形状：代理视图**。管理器在 Update 段、积分之前调用一次 `IEnemyAIController.Tick()`，直接传入当前存活代理的 `ArraySegment<EnemyProxy>`：

```text
ProcessPendingKills
  → IEnemyAIController.Tick(ActiveAgents)
       Utility 内部完成候选筛选、评分、目标 / 路线选择和终端状态写入
  → IEnemyNavigationController.Tick(ActiveAgents)
       消费 CurrentPath，读取 Direct / EdgeIngress 单步流场，产出 SteeringVelocity
  → EnemyVelocityComposer
       合成每帧 SteeringVelocity 与低频保存的 AvoidanceOffset，唯一写入 DesiredVelocity
  → EnemyProxy.Tick：积分、状态计时、受击窗口、档位意图
```

下标只在当前 Tick 内有效；AI 不得跨帧保存 `ArraySegment` 下标或代理引用。目的、边缘带、路线类型与其他每单位终端状态直接存在代理上，因此 swap-remove 不需要同步第二份数组。

代理提供给 AI 的终端读写面：

| 类别 | 只读 | 写入 |
|---|---|---|
| 路径 | `CurrentPath`（TargetIndex + 可选 EdgeBandId） | `SetPath` / `ClearPath` |
| 运动 | `WorldPosition` / `CurrentVelocity` / `DesiredVelocity` / `TurnSpeedDegreesPerSecond` / `CanMove` | `SetDesiredVelocity` / `SetWorldPose` / `SetTurnSpeedDegreesPerSecond` / `SetMovementState` |
| 状态 | `State` / `StateTimer` / `IsAttacking` / `AttackCooldown` / `CanStartAttack` | `TryBeginAttack` |

Utility 的候选、权重、子分数、排序队列和重决策缓存全部留在 `IEnemyAIController` 实现内部，代理不保存任何评分数值。

**首版决策**：`EnemyUtilityAI.Tick()` 周期刷新共享拥挤快照，并按单代理冷却选择高层 Path；
Target 使用 Gumbel-Softmax，Path 使用 Target–Edge 亲和与有界均匀容差：

* `FillDirectTargetRouteCosts`：每个目标返回 Direct 原始成本与归一化成本，不选择目标。
* `FillSourceRouteCosts`：每条同体型边缘带返回到最近源格的 Source 主场成本及归一化值。
* `FillEdgeTargetRouteCosts`：枚举全部“目标 × 边缘带”完整路线成本及归一化值。
* 单目标辅助：`TryGetDirectTargetCost` / `TryGetSourceRouteCost` / `TryGetEdgeTargetRouteCost`。
* 格身份：`TryGetCellIdentity` / `TryGetCellIdentityAtCell`，区分普通可移动格、Source 格、
  边缘带格，并分别返回命中的边缘带 id 与数量。AI 层使用 `IsSourceEdgeCell`：
  它覆盖边缘带采样格以及采样格站不住时的可站立 fallback，二者对 AI 都是同一个“边缘带格”身份。
* 目标状态：`EnemyUtilityAI` 显式引用 `FlowFieldTargetProvider[]`，按目标 id 与流场注册表对齐；
  `FillEnemyTargetObservations` 读取当前 `Attackable / Health01 / DamageProgress01`，
  以及上一轮目标需求比例与固定半径空间哈希密度。
* 路径需求：`TryGetPathDemandObservation` / `FillPathDemandObservations` 读取
  `(BodyType, TargetIndex, optional EdgeBandId)` 的上一轮选择数量及归一化比例。
* Edge 候选：每个同体型、去重 Edge 都保留为 `EdgeConnected / SourceReachable / Unreachable`；
  Direct 只有连通时加入。任何未完整连通的 Edge 都不能在候选枚举层删除。
* 决策冷却：代理保存 `AIDecisionElapsedSeconds / AIDecisionRequested`。普通决策间隔为
  `EnemyAISettings.decisionIntervalSeconds`；当前 Path 目标失效或不可攻击时强制请求接管。
* 位置解析：`TryResolvePosition` 先用 `SampleHeight` 向下找最高面，再解析格并检查该体型
  `MoveBits`；仍失败才调用 `TrySnapNearest` 做附近吸附。

`PathCost` 是流场广义路径成本（当前基础边代价为 1），`ApproxMeters` 仅按格距换算供展示与后续权重使用。
三种路线查询结果都同时输出饱和归一化的 `NormalizedCost`（0 低压力～1 高压力）。
查询函数本身不比较目标或路线；比较、权重和最终 Path 选择只发生在 `EnemyUtilityAI` 内部。
边缘组合查询复用四段路径容器，当前只允许主线程串行调用；在 500 单位逐帧消费前必须增加格级缓存，
不能直接对每只怪反复调用。

`TryGetEdgeTargetRouteCost` 不要求整个 `FlowFieldService.IsReady`，可随时读取当前已发布的 Source /
Direct 快照；但只有“当前格 → 最近源格 → 优先级交接 → 边缘入口 → 目标 Direct”整条链在当前版本
可用时才返回 `true`。任一段不可用时返回 `false`，状态为 `Disconnected`，成本为 `InfiniteCost`，
已走通的前缀格仍可作为诊断数据；这只是查询语义，不代表全局流场尚未构建完成。
Utility 候选层不能把这个 `false` 直接解释为“丢弃 Edge”：它会保留 `SourceReachable` /
`Unreachable` 候选，分别用 `TryGetSourceRouteCost` 或安全哨兵成本进入 AI 内部评分。

**攻击门控**：只有档 A 可攻击。`TryBeginAttack` 会拒绝 B 档、受击、击飞、冷却中和已在攻击的代理。
战斗侧的 `EnemySettings.attackTriggerDistance` 是 XZ 水平中心距，必须严格小于
`tierAEnterDistance`，管理器在启动期校验。AI 不持有攻击范围或攻击权限。
攻击期间 `CanMove == false`，`Velocity = 0`；`DesiredVelocity` 保留，攻击结束后下一帧恢复。

**运动控制权**：击飞由 `EnemyProxy.ApplyKnockback` 独立驱动 `Position`，不写入 `DesiredVelocity`。
击飞与攻击都禁止导航位移和 A/B 档切换。

**转向**：导航 / 避障后处理用 `DesiredVelocity` 的平面方向表达目标朝向；代理按每单位覆盖速度
`TurnSpeedDegreesPerSecond`（未覆盖时取 `EnemySettings.turnSpeedDegreesPerSecond`）
通过 `Mathf.MoveTowardsAngle` 平滑转到速度方向。水平速度接近 0 或导航位移被阻断时不额外转向。

> **开发期开关**：`EnemyManager.IgnoreAIInputs`（默认 false）跳过整条 AI → 导航链；
> `IgnoreNavigationInputs` 只跳过导航消费。两者都用于基准 / 调试直接写 `DesiredVelocity`，
> 不是玩法路径的一部分。

**导航消费首版**：`EnemyNavigationController` 在 AI 之后、代理积分之前运行。它按
`CurrentPath.HasEdge` 调用 `TryGetEdgeIngressNext` 或 `TryGetDirectNext`，每帧把下一格格心
方向转换为 `SteeringVelocity`。`EnemyVelocityComposer` 再把它与跨帧保存的低频避障偏移
合成，经过加速度、减速度和转向约束后唯一写入 `DesiredVelocity`。在 Source 格持续无有效位移时，
通过 `IEnemySourceStallSink` 向外部发送一次牺牲信号；死亡交割包保留 SourceCell / Edge
身份供尸体坡道规划使用。Direct 末端目标追踪首版已经接入，并根据前方地面坡度生成垂直
SteeringVelocity。流场路径已接入低频短漏斗：它只保存水平方向修正，不修改速度大小或
垂直分量。低频 Burst ORCA 已完成接入。

未接导航组件时：AI 仍只写 Path，期望速度不变，怪物原地待机，其余功能全部照常。

## 9. 命名与文件布局（建议）

```
Assets/Scripts/Enemy/CPU/
  Runtime/
    EnemyManager.cs        唯一每帧驱动者（两段时序）；含代理生命周期、尸体 / 死亡契约与 AI 注入点
    EnemyAI.cs            IEnemyAIController 与最终路线类型；具体 Utility 实现从这里接入
    EnemyUtilityAI.cs     Utility AI 首版：三种格身份决策、Edge 三态候选、Gumbel 目标分流与 Path 选择
    EnemyAISettings.cs    AI 数值资产：位置吸附、决策/拥挤刷新、路径成本归一化与后续评分权重
    EnemyAIRouteCost.cs   目标 / 源格 / 边缘组合路线的只读成本结果
    EnemyProxy.cs          代理（纯 C# 类）：每帧 Tick / 受击 Hit / 窗口三段 StepHitWindow / 交接 / 相位驱动
    EnemyBody.cs           A 档实体组件（位姿 / 相位 / 混合参数 / 外部驱动的受击窗口）
    MonsterAttack.cs       A 档近战攻击：AnimationEvent 控制右手 / 右脚扫掠、单位级去重、独立 ITarget 结算
    EnemyPool.cs           PoolBase<EnemyBody>
    EnemyWindowCurve.cs    窗口曲线（Shape / ShapeInverse）：**CPU 侧唯一实现**，实体与回放台只转发
    EnemySettings.cs       ScriptableObject：活体上限（**定长**）、两条距离阈值（进入 / 退出，**退出 ≥ 进入**；相等 = 零迟滞带）、
                           默认转向速度、连续受击的保持 / 回正时长（§5.2）、A 档近战伤害 / 扫掠半径 / 目标层、
                           体型表引用（仅开发期校验）、交接开关
    EnemyHitBoneMap.cs     ScriptableObject：**受击骨映射表**（命中骨 → 两档各自实际使用的骨，§5.2）
  data/                  参数与数据资产（当前：EnemyCPUJudgeSettings、EnemyAISettings、受击骨映射表）
  CPU侧-实现架构.md       本文件
```

命名前缀 `Enemy*` 与本目录一致（`Enemy/` 下同族：`EnemyPool` 与 `PoolDesign` 里举的例子同名）。

## 10. 开销（怪物侧 CPU，不含档 A 实体化的池成本）

| 项 | 预算【推算】 | 实测（500 个单位） |
|---|---|---|
| Update 段：一次扫描 500 代理（含写记录与档位资格）+ 仲裁 | 30–85 µs | — |
| 单位逻辑合计（历史口径：代理 Tick + 记录构建 + 档位仲裁 + 旧寻路镜像） | — | **≈0.58 ms**（≈1.2 µs/单位） |
| LateUpdate 段：写全局参数 + 上传约 32 KB | 5–10 µs | — |
| LateUpdate 段：命令（2 派发 + 1 收尾 + 1 提交） | 20–40 µs | — |
| 提交器内合计（打包 + 上传 + 视锥 + 派发 + 绘制提交） | — | **0.05 ms**（0.11 µs/单位） |
| **本层每帧合计** | —— | **≈0.6–0.8 ms** |

> 实测口径见 [基准说明](../benchmark/README.md)；注意它比原先的推算高 4–10 倍，
> 大头在**单位逻辑**（每个代理的 Tick、记录构建与当时的寻路镜像写入），不在提交；镜像已移除，下一轮基准需重新测量。
> 对照 [改造方案 §4](../怪物单位-GPU化改造方案.md) 的预算表时请用实测值。

## 11. 明确不做

常规单位推进的 Job / Burst、空间哈希 / 避障、寻路与流场本体、场景高度场查询、逐单位 MonoBehaviour、
事件与清单注册、状态数组的 CPU 侧回读。**骨骼命中查询**是纯查询例外，已使用 Burst Job；空间哈希本体和更新属于场景侧。

## 12. 待决项

| # | 项 | 影响 | 阻塞开工？ |
|---|---|---|---|
| 1 | ~~**攻击准入与档 A 的关系**~~ | ✅ **已定案并落地**：B 档不能攻击；攻击触发距离必须严格小于档 A 进入距离，攻击期停止导航移动 | — |
| 2 | 阈值标定（进入 / 退出距离与迟滞宽度） | 档 A 并发数（= 表现成本）与切换频率；值随观感与攻击 AI 需求变化 | 否（先给一组能跑的初值，P7/P8 标定） |
| 3 | 尸体侧的设计（数据 / 管理 / 表现 / 档 C） | **不归本层**：口径已定（§5.1）—— `Kill` 标记、下一帧统一交割、交割后回收；尸体侧自己变长管理、有独立代理与回收时机。具体设计见尸体模块 | 否 |
| 4 | 波次一次生成的最大量 | 决定槽位池的预热数量（[PoolDesign](../../Pool/PoolDesign.md) §5.6：预热远超峰值会把闲置率顶到 50%+） | 已冻结：总量上限 500、单批上限 50 |
| 5 | ~~A/B 重触发策略统一~~ ✅ **已定案并落地**：两档统一为**只续期**（首击 / 保持 / 回正三段，§5.2） | 观感一致性 | — |
| 6 | **重触发要不要"接续"到新方向**：现在不换格 ⇒ 从另一侧打过来没有新的方向反应 | 观感。要做就得让档 B 同时查"旧格 + 新格"两条轨迹并按凸组合过渡（记录 +16~24 B、compute 多一次查表），档 A 则要把混合基准从动画姿态换成"保持住的姿态" | 否 |
| 7 | ~~**档 B 的保持点 `τ_hold`**：冻结 `(τ, w)` 只能冻住"当时那一帧"的姿态，第二发来得早 ⇒ 冻住的是一记还没长开的姿势（§5.2 末）~~ | ✅ **已定案（2026-10-14）并落地**：τ 推进到**峰值点** `riseFraction × windowSeconds` 即冻结 + **w 只升不降**；接受"冻在 τ≈0.05 s"这一近似、不重烘表（[GPU 实现架构 §7.1](../GPU/GPU绘制-实现架构.md)） | — |
| 8 | **档 A 保持段的漂移**：无驱动期间物理自由演化，会有缓慢的下垂 / 摆动 | 观感。要收可以用"把目标改成当前姿态的**低速衰减版**"（给一点回正力而不是零驱动），或限一段最大保持时长 | 否 |

## 附：决策记录

| # | 决策 | 出处 |
|---|---|---|
| 1 | 代理是**纯 C# 类**：引用稳定、不注册、不是组件 | 用户口径 + §3 |
| 2 | **常规推进无 Job**：单线程一次直线扫描；纯查询 `QueryHits` 使用 Burst 并行 | §4.1、§5.2 |
| 3 | 热数据放**代理字段**（AoS），非 SoA | §1 覆盖 2 |
| 4 | 帧时序**两段**：Update 段（早于动画求值）+ LateUpdate 提交段（晚于相机） | §4.2 |
| 5 | 派发注入点**定案**：LateUpdate 段、排在相机之后（关闭 GPU 文档待决 #1） | §4.2 |
| 6 | `animator.Update(0f)` 降为可选；交接 ≤1 帧相位偏差**已确认可接受** | §4.4 |
| 7 | **管理器借还槽位**，代理只申报（池引用不散落） | §6 |
| 8 | AI 直接消费 `ArraySegment<EnemyProxy>`；代理保存 `CurrentPath` 与决策计时，Utility 候选、Gumbel 随机流和评分只在 AI 内部 | §8 |
| 9 | 场景查询 / 避障 / 流场**移出本层** | §0、§1 覆盖 3 |
| 10 | **档位判据 = 两条距离**（带迟滞：**退出 ≥ 进入**，相等即零迟滞带；具体值随观感与攻击 AI 需求标定，不在文档里定死）；**不设档 A 数量上限**，池按水位线自我增长 | §5、§6 |
| 11 | AI 在管理器积分前直接接收当前代理视图；只使用当前帧下标，不建立稳定身份映射，也不维护镜像状态数组 | §8 |
| 12 | 死亡：`Kill` 只打 `killPending`，下一帧统一交割；交割包 A/B 同核心字段，A 带 99 骨矩阵、B 为空；交割后回收活体格位；尸体侧独立变长管理 | §5.1 |
| 13 | 代理有**休眠 / 承载中**两态（`proxyState`）：怪物少时大量代理休眠，不参与任何遍历、零每帧开销 | §3 |
| 14 | **活体定长**：`EnemySettings.capacity` 是活体上限，启动期一次分配、运行期不增长（整块交给 GPU）；满员拒绝生成并告警 | §5.1、§6 |
| 15 | `EnemyState.WaitingRecycle` **口径保留**、归尸体侧；怪物侧不再产生这一格 | §5.1 |
| 16 | **责任边界**：每单位每帧的规则（计时 / 积分 / 状态机 / 相位 / 窗口 / 意图）与自己的状态变化归**代理**；容量、档位裁决、池、提交、死亡交割编排归**管理器**；代理不持资产（`EnemyFrame` 传入） | §2.1 |
| 17 | **窗口曲线（`Shape` / `ShapeInverse`）收归 CPU 侧唯一实现** `EnemyWindowCurve`；实体与受击表回放台只转发 | §2.1、§5.2 |
| 18 | **窗口时钟 τ / 权重 w / 移速的权威在代理**：A 档逐帧喂实体（`ApplyTierAFrame` / `AdvanceTierAWindow`），B 档直接进提交记录 | §2.1、§4.2、§5.2 |
| 19 | **参与集合 / 骨骼表 / 物理执行顺序 / 偏移滤波仍归实例**（`RagdollBlend`）：权威归"拥有其信息的依赖方"，不按"每一步都做掉"收权 | §2.1 |
| 20 | **窗口内再次受击 = 只续期**（两档同一套）：不重置 τ / w、不换格、不重新施力，只刷新末击时刻 ⇒ 形变被**保持住**；停手满 `hitHoldSeconds` 后按 `hitReleaseSeconds` 回正。窗口因此分成**首击 / 保持 / 回正**三段 | §5.2 |
| 21 | `RagdollBlend` **两条驱动路径**（互斥）：自驱动（烘焙 / 基准继续用，且**改成持有方显式调用** `TickSelfDriven()`，组件不再注册 Unity 生命周期回调）+ 外部驱动（A 档由代理驱动 τ / w / **驱动权重**） | §4.4、[RagDoll/README.md](../RagDoll/README.md) |
| 22 | **档 A 的保持 = 无驱动**（关节目标改成物理骨当前姿态 ⇒ 弹簧不出力），**不钉住**（参与骨保持 dynamic）；回正段把驱动权重由 0 渐变回 1 | §5.2 |
| 23 | **首击路径一字不改**：`driveWeight = 1` + 现行曲线 ⇒ 单次受击与烘焙口径逐字一致，**不需要重烘受击表** | §5.2 |
