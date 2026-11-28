# 尸体滚落与表现层设计（活文档）

> **文档性质：活文档** —— 这一层会随美术表现、物理方案、性能预算频繁调整，所以**单独成篇**，
> 不与两份冻结/模块文档混在一起。
>
> **上游/相关**：
> - 定稿规格 [SceneLayeredHeightfieldDesign.md](Heightfield/SceneLayeredHeightfieldDesign.md) §7.6 ⑨（尸体滚动路径与单格盖印）
> - 全局收敛证明与候选策略：[CorpseRampGlobalConvergenceDesign.md](CorpseRampGlobalConvergenceDesign.md)
> - 模块设计 [SceneDesign.md](SceneDesign.md) §3.5（四条判据）、§4.4（直达/源格一对场与涌现式摘要）
> - 本文只决定**表现与落点**；**导航真相永远是高度场**（`payload` + 掩码 + 位图）。
> - **下游实现**：尸体层的 Dying/Pool、姿态池、脚本滚动与留存规则见
>   [../Enemy/Corpse/尸体模块-设计文档.md](../Enemy/Corpse/尸体模块-设计文档.md)。本文 §3/§4 的档位与四肢物理
>   是表现层建议，不是硬规则；§1 四条与高度场滚动路径规则仍是硬约束。
>
> 状态：原则、流水线与交付参数已定；剩余扩展项在 §10 标为不做。最后审计更新 2026-10-31。

> **当前实现状态（以尸体模块与实际代码为准）**：`Dying → Pool` 的 GPU 绘制、姿态混合、死亡交割和视锥剔除已完成；
> 运行时 Source 路径查询、路径消费、查询时高度贡献、旧尸体释放、落地通知和坡道碰撞体均已接入。
> 本文 §3 / §4 中的“近处四肢物理”等档位是历史选型参考，不是最终运行时方案。最终口径采用
> [尸体模块设计](../Enemy/Corpse/尸体模块-设计文档.md)：运行时无逐尸体 GameObject / Animator / Rigidbody，
> 滚动只旋转和移动脚本持有的 Anchor/Hips。

---

## 1. 四条硬规则（先看这个）

| # | 规则 | 为什么 |
| --- | --- | --- |
| **①** | **位置与落点由最陡下坡滚动规则决定，物理只做表现** —— **禁止把物理几何（布娃娃/胶囊/盒的包围体）光栅化进高度场** | 尸体尺寸（躯干 0.4~0.6m、全身伸开 1.3m）**大于台阶 0.5m** ⇒ 按物理外形盖印，堆面必然出现 > 台阶 的局部台阶 ⇒ 大量格"不可站立 / 没有边" ⇒ **坡顶孤立、够不着**（已实测复现过同一类故障）。而且物理堆的坡度由摩擦决定，可以远陡于 45° |
| **②** | **一具尸体 = 一格**，格 = **最陡下坡滚动规则算出的落点格**（不是视觉投影、不是死亡格） | 视觉上四肢伸到邻格上方**不影响任何计算**；路径中间格不写高度场 |
| **③** | **到点才盖印**：停下判定通过后才写高度场，盖印量取**配置的“每具尸体增加高度”参数**（不做体积换算），且**只统计"死在源带附近"的尸体** | 早盖印会被后续位移推翻（高度场与视觉不一致 ⇒ 单位走空/悬空）；"只在源带附近"同时解决"坑洼遍地"与"落点不可控" |
| **④** | **落定后的尸体没有 collider，也没有逐尸体刚体**：最终运行时只剩 GPU 渲染；它占的那一格由**场景侧坡道碰撞体**代表（顶面 = 高度场在该格的高度） | 后来的尸体落在"与导航一致的面"上，而不是落在某具尸体的胳膊上 ⇒ **物理落点与导航坡面不再发散**；尸体自身物理成本为零 |

> **一句话**：尸体姿态与滚动表现负责"**好看地躺下**"，滚动规则负责"**尸体从哪里落到哪一格**"，
> 坡道碰撞体负责"**后来的尸体落在哪儿**"（且与导航同面）。三者不能互相替代。
>
> ⚠ **一具尸体只改变最终落点这一格的高度。** 滚动路径用于位置与表现，
> 路径中间格和落点周围都不写高度场。
>
> **当前落点选择策略（2026-10-27 定稿）：** 源格内部允许自然下坡转移；离开源带后，
> 以边缘带源格搜索方向为中心，按两个 Source 圈数阈值切换 2 / 4 / 6 个对称方向档位，
> 并在候选为 Source Seed 时叠加源格优先级权重。具体档位、实测与边界见
> [CorpseRampGlobalConvergenceDesign.md](CorpseRampGlobalConvergenceDesign.md) §5 策略 F。
>
> **运行时首版（2026-10-28）：** 查询路径成功时立即提交怪物高度场，尸体侧只播放返回路径；
> 尸体实际落地后通过 `CorpseRollPlanner.NotifyCorpseLanded` 将该落点提交给玩家使用的
> 坡道 MeshCollider。怪物高度场实时更新，玩家碰撞面则按完整的落地/发布流水线更新。

> **投放门槛（2026-10-28）：** 死亡位置必须是 SourceCell，且该具体源格当前没有通往对应
> 边缘带的路径，才生成尸体滚落计划并贡献高度。判定同时检查已发布的 Source 策略和最新高度
> 场上的直接连通性；任一已连通即返回 `source-already-connected`，尸体不再继续叠高坡道。

---

## 2. 尺寸与姿态约束

| 量 | 值 | 说明 |
| --- | --- | --- |
| 体型 | 身高 1.3m、半径 0.3m（当前体型表） | 伸展状态最长边 1.3m |
| 格距 | **0.5m**（以当前 `SceneNavData.asset` 为准） | 内切半径 = 格距/2 = 0.25m |
| 台阶 | 0.5m | > 它的邻接高差 = 不可站立 + 无边 |
| 安息坡度 | `Corpse Repose Drop`（每相邻格的最小下坡高差） | 下坡高差小于该值时，尸体不向该方向滚动 |

**结论**：伸展开的尸体（1.3m）和蜷缩体（约 0.6~0.8m）都可能越出单个 0.5m 格；
按规则 ②，**视觉越格不影响计算**。运行时只认滚动规则算出的落点格，不按视觉包围体额外占格。

> 顺带：真人从坡上滚下来本来就是蜷着的 ⇒ **蜷缩体滚动比伸展体更像真的**，这不是妥协。

---

## 3. 表现层档位参考（历史选型；当前未采用四肢物理）

| 档 | 做法 | 关键 API | 路径可控性 | 观感 | 单具成本 | 适用 |
| --- | --- | --- | --- | --- | --- | --- |
| **0 位置驱动** | kinematic 刚体沿**规则算出的路径**走；滚动视觉 = 按位移量转刚体 | `isKinematic` + `MovePosition/MoveRotation`（`interpolation = Interpolate`） | **100%**（落点就是要的那一格） | 中 | ≈ 静态碰撞体 | **主力：所有尸体的位置与落点** |
| **1 力驱动** | dynamic + 引导力/力矩把速度朝下一路径点拉，临近落点减力 | `AddForce/AddTorque`（`ForceMode.Acceleration` 与质量解耦） | ~80% | 好（会翻滚/被挤） | 高（≥10× 档 0） | 近处极少 |
| **2 躯干位置驱动 + 四肢物理** | 躯干 kinematic 走路径，**四肢 dynamic 用关节挂在躯干上跟着甩** | `ConfigurableJoint`（或 `ArticulationBody` 各轴 Drive） | 躯干 100%，四肢自由 | **最好** | 中（5~8 刚体/具，仅"滚动"那 1~2 秒） | **近处主力**（见 §3.2） |
| **3 全物理** | 撒手不管 | —— | ✗ | 最好 | 最高 | 只作参考，不做主力 |

**当前采用边界**：最终尸体模块只保留“档 0 的脚本根变换”思想；档 1/2/3 的 Rigidbody、关节和四肢物理
均不进入当前运行时。下表中的档 2 描述保留为未来若重新引入布娃娃表现时的对照，不是待实现承诺。

### 3.1 躯干（`RollPivot`）的具体做法

```
RollPivot（kinematic Rigidbody，无 collider）
   ├── 视觉骨骼（蜷缩姿态）
   └── 四肢 = dynamic Rigidbody + ConfigurableJoint 挂到 RollPivot
```

- **当前实现的 Hips 就是蜷缩体视觉中心** —— 滚转绕 Hips 自身进行；Anchor 只负责路径位移，
  不承担尸体或肢体的视觉旋转；
- `FixedUpdate` 里 `MovePosition(p)` / `MoveRotation(q)`；
- 滚动视觉：`角度 = 移动距离 / 蜷缩半径`，轴 = `Vector3.Cross(Vector3.up, 速度).normalized`；
- 地面高度直接查高度场（`SampleHeight`）⇒ **路径几乎零成本**；
- ⚠ **不能直接改 `transform`**：运动学刚体若被别的刚体用关节连着，直接写 `transform` 会跳过 PhysX 的内部速度计算，
  求解器会给出"弹一下"的怪结果（Unity 官方 *Joint And Ragdoll Stability* 明确警告）——必须走 `MovePosition/MoveRotation`；
- `useFullKinematicContacts = true`：kinematic 才会与 dynamic 出碰撞事件；它仍然会**推开**堆上的 dynamic 物体。

### 3.2 两种驱动的开销对照（每次讨论物理都会回到这张表）

| | 机制 | 物理在算什么 | 单具开销 | 能上多少具 | 位置可控 |
| --- | --- | --- | --- | --- | --- |
| **位置驱动**（档 0 / 躯干） | `isKinematic` + `MovePosition/MoveRotation`；物理**不给它积分** | 只有 broadphase（+被碰到时生成接触；kinematic 质量视为无穷 ⇒ **推开** dynamic，自己不受力） | ≈ 静态碰撞体 | **上千** | **100%** |
| **力驱动**（档 1） | dynamic + `AddForce/AddTorque`（PD 引导） | 全解算：重力 / 接触 / 约束 / 睡眠岛 | 高（≥10×） | 几十 | ~80% |
| **四肢物理**（档 2 的四肢） | 少量 dynamic 刚体 + 关节 drive 挂到 kinematic 躯干 | 只算那几个肢体 | 中 | 几十 | 躯干 100%，四肢自由 |

**两条要记住的推论**：
- **kinematic 不做碰撞阻挡** ⇒ 会穿墙；贴地/不穿墙必须我们自己保证 —— 正好由**高度场**提供（`SampleHeight`），
  所以“路径由滚动规则算”这件事在表现层是**近零成本**的；
- "看起来像物理"不需要真解算：**滚动 = 位移/半径转角**；弹跳/翻滚/四肢乱甩才需要真物理（档 2 的四肢）。

---

## 4. 滚落流水线（设计参考；运行时脚本滚动已实现）

```
① 死亡瞬间
   近处（半径 R 内 且 同时活跃数 < N）⇒ 允许一小段真布娃娃（吃冲击力），1~2 秒
   远处 ⇒ 直接生成"蜷缩静态尸体"（预烘姿态），不开物理

② 滚动（路径由规则算，物理只表现）
   躯干 RollPivot 沿最陡下坡规则的“格序列 + 到达时刻”走（档 0）
   只有邻格下坡高差 ≥ Corpse Repose Drop 才继续；
   在最陡落差附近 Corpse Roll Choice Band 内的候选邻格中随机选择一个
   四肢 dynamic + 关节，跟着甩（档 2）

③ 落定
   到落点格 + 速度阈值持续 0.5~1s ⇒ 拆关节 ⇒ 全部转 kinematic ⇒ **永不再唤醒**

④ 盖印（一格）
   Δh = 配置的“每具尸体增加高度”参数，写入【落点格】；只统计"死在源带附近"的尸体
   ⇒ 路径中间格与落点周围均不修改

⑤ 替换成"纯渲染 + 坡道碰撞体"（见 §4.1、§4.2）

⑥ 降级
   超出距离/数量预算 ⇒ 只留渲染 + 导航数据；或连渲染一起回收
```

**停止判定的细节**：`velocity < 阈值 && angularVelocity < 阈值` **持续 0.5~1s** 才转 kinematic。
太早转会把"还在慢慢挪"的尸体当成落定，盖印随即过期（布娃娃的"静止"是渐近的）。

**撤销**：若尸体被再次唤醒（爆炸、再次被撞），必须**先撤销盖印**（`ApplyDeltaY` 负增量）再放开物理，
否则高度场与视觉脱钩。

### 4.1 落定后的替换（"纯渲染 + 坡道碰撞体"）

| 步骤 | 做什么 | 为什么 |
| --- | --- | --- |
| 1 | 四肢：`isKinematic = true`，`collider.enabled = false` | 落定后不再需要解算；**关掉 collider 是关键** |
| 2 | 躯干：保持 kinematic（本来就无碰撞需求） | 位置已固定 |
| 3 | **所有 Renderer 保留** | 视觉不变 |
| 4 | **不给这具尸体加任何 collider** | 它占的那一格由**坡道碰撞体**代表（规则 ④） |
| 5 | 盖印到高度场（§4 第 ④ 步） | 导航真相 |
| 6 | 让所在 chunk 的坡道碰撞体按需重建（§4.2） | 后来的尸体落在与导航一致的面 |

**为什么第 4/5/6 步这么设计**：如果把每具尸体都留成碰撞体，后来的尸体会落在"某具尸体的胳膊"上 ⇒ 物理堆面
与导航坡面**各自演化、越差越远**；换成"坡道贡献格由统一动态 MeshCollider 表达、顶面 = 高度场高度"之后，
**物理落点与导航坡面同源**，堆体形状收敛到同一个面上 ✓。

### 4.2 坡道碰撞体（坡道专用动态 MeshCollider）

**状态（2026-10-28）：拓扑验证和运行时流水线均已完成，并已接入
`CorpseRollPlanner`。**

最终候选不再使用每格 primitive collider。第一版采用**一个坡道专用的非凸动态
`MeshCollider`**，只覆盖尸体实际贡献形成的坡道及一圈衔接区域；场景原有静态地面碰撞保持不变。

#### 18 点六边形拓扑

每个活动六边形包含 18 个顶点：

1. **内侧 6 点**：位于格中心到六个六边形顶点的中点，高度严格等于该格高度；
2. **边中点 6 点**：每条六边形边中点，高度等于边两侧两个六边形高度的平均值；
3. **共角 6 点**：六边形六个顶点，高度等于共角三个六边形高度的平均值。

共享关系：

- 边中点由相邻两个格共享；
- 共角点由相邻三个格共享；
- 内侧 6 点只属于当前格。

每个格使用内侧平面六边形、内侧点到边中点的三角形，以及内侧点、边中点、共角点之间的
三角形连接。由于边和共角顶点直接共享，活动坡道内部不会出现裂缝，也不再需要独立“补洞面”。

#### 边界封闭

坡道与空格之间的边界边按：

```text
共角点 A -> 边中点 -> 共角点 B
```

拆成两段，每条边界的顶部顶点都向同一 XZ 位置复制底部顶点：

```text
bottomY = rampColliderBottomWorldY
```

上下顶点之间生成侧墙，因此坡顶、坡道两侧和坡底都不能从下方或侧面穿入。所有侧墙仍属于同一个
Source 场坡道。底部高度是世界空间固定值，不随坡道最低格变化。

#### 扩张与预算

- 一个 `(edgeBandId, bodyType)` Source 场对应一套坡道，整体充当该场的 chunk；
  不同 Source 场各自独立，避免整个场景共用一个大 Collider。
- 已有格高度变化时，拓扑和索引不变，只更新该格内侧 6 点、最多 6 个共享边中点和
  最多 6 个共角点，共最多 18 个顶点位置。
- MeshCollider 没有局部 recook API，因此顶点更新后仍需生成完整 cooked triangle data。
- 运行时只保留逻辑拓扑和顶点列表的增量更新；发布时把当前完整顶点列表写入新 Mesh。
- 新增坡道格会改变顶点、三角形和边界侧墙拓扑，此时重建逻辑 Mesh 数据并重新 cook。
- 侧墙底部使用固定的 `rampColliderBottomWorldY`，不能使用当前最低坡道格高度，否则任何最低点
  变化都会移动所有侧墙底顶点，破坏增量收益。
- 运行时记录最近一次实际写入的顶点数、三角形数、边界段数和完整更新耗时。

#### 软预算与 Collider 生命周期

运行时每个 Source 场采用双 MeshCollider；Collider 长期复用，Mesh 每个版本新建：

1. 一个 working Collider 持续参与玩家碰撞，一个 idle Collider 保持禁用；
2. 顶点任务按 `rampColliderFrameBudgetMs` 软预算跨帧处理，超过预算立即停止安排新格；
3. 完整拓扑重建、Mesh 上传和 Collider cook/swap 都是不可拆分的大型任务，各自独占一帧；
4. 发布一个版本时，先解绑 idle Collider 的旧 Mesh，再根据当前逻辑顶点列表创建新 Mesh；
5. 新 Mesh 先执行 `Physics.BakeMesh`，再绑定到长期复用的 idle MeshCollider；
6. cook 成功后启用 idle Collider、禁用旧 working Collider，并交换两者身份；
7. 已退役且已解绑的旧 Mesh 延迟销毁，不修改 working Collider 正在使用的 Mesh。

实测确认，持续复用同一组 `Mesh + MeshCollider` 进行 recook 会间歇性发布失败；仅复用
Collider、每个版本新建 Mesh 在 60 次真实坡道更新中保持 100% 成功，且优于每次新建
Collider。软预算不能切分 PhysX 的完整 cook，只能把顶点生成、新 Mesh 上传和 cook
分到不同帧。极端 cook 失败时保留上一版 working Collider，并允许替换 idle Collider
作为兜底；失败状态不会在没有新尸体时循环重试。

#### 运行时接口与调度

- `CorpseRollPlanner.NotifyCorpseLanded(plan)` 是尸体侧唯一的坡道碰撞提交 API；
- 尸体查询时已完成高度场更新，落地通知只负责让对应 Source 场坡道消费该格；
- `plan.EdgeBandId + plan.BodyType` 唯一确定需要更新的坡道；
- 所有 Source 场坡道共用 `CorpseRollPlanner.Update` 中的同一条软预算流水线；
- 每个坡道内部维护自己的 landed cell、coverage cell、顶点索引和 working/idle Collider；
- cooking options 固定使用
  `CookForFasterSimulation + WeldColocatedVertices + UseFastMidphase`，并在赋值前显式
  `Physics.BakeMesh`；
- Scene Gizmo 用橙色点绘制每条坡道侧墙底部顶点的固定世界位置，青色线框显示当前 Bounds。

坡道拓扑、扩张、侧墙、物理球和 CharacterController 行走验证已经完成；使用的临时独立测试器
已移除。当前实现以 `CorpseRampColliderRuntime` 的运行时流水线为准。

### 4.3 2026-10-28 代码审计事实

当前接受的零分配口径：

- `new Vector3 / Matrix4x4 / CorpseRollPlan 引用变量` 等结构体/局部值属于栈值，不计入托管堆；
- 容器首次扩容、日志、Debug/Tester 和 GPU Pool 容量增长不属于本次“稳定帧零分配”要求；
- 后续尸体不再消失是产品设计，Pool 永久保留代理、路径快照和起点矩阵不属于泄漏。

已经复用、只会因容量不足增长的分配路径：

- `CorpseManager` 在首次就绪时预建 `maxDying` 个代理；非留存尸体的代理回收后进入空闲栈。
  留存进 Pool 的尸体按设计永久占用代理，因此后续永久留存尸体仍可能需要新建代理；
- A 档骨骼矩阵使用数组池；GPU 上传完成后矩阵数组立即归还；
- `CorpseRollPlan`、`Waypoints` 和 `CumulativeDistances` 使用对象/数组池；落地通知完成后归还；

仍属于实际事件帧堆分配的路径：

- 完整坡道拓扑重建每次创建新的 Dictionary/List/逐格六点数组；这些不是单纯 List 扩容；
- 每个坡道版本创建新 Mesh，名称拼接也会产生字符串；失败兜底还会创建 GameObject/MeshCollider。

Mesh 生命周期是闭环的：idle Collider 先解绑旧 Mesh，再销毁；场景销毁时销毁当前两槽仍持有的
Mesh。没有发现新 Mesh 或退役 Mesh 泄漏。

坡道流水线使用 FIFO `rampWorkQueue`：每个 Source 场最多一个队内条目；大任务独占帧，
顶点增量使用剩余软预算，未完成时回到队尾，避免固定从 `rampList[0]` 扫描造成饥饿。

源格滚落按纯几何高度执行，不检查 `moveBits`、邻接掩码和净空，这是明确的产品语义。
每个 Source 坡道按“一个 XZ 列一个表面格”建模，因此当前也不把多层同列同时落地视为有效输入。

---

## 5. Layer 与碰撞

| 对 | 碰不碰 | 理由 |
| --- | --- | --- |
| 下落中的尸体 ↔ **坡道碰撞体** | **碰** | 后来的尸体要落在"与导航同源的面"上 |
| 下落中的尸体 ↔ 下落中的尸体 | 碰（可选） | 近处少量、时间短；若嫌开销可只与坡道碰 |
| 已落定尸体（无 collider） ↔ 任何东西 | **不碰**（它已经没有 collider） | 规则 ④ |
| **尸体 ↔ 单位** | **不碰** | 单位走导航场；否则几百具尸体会把单位顶得乱飞。尸体对单位的影响通过**高度场**表达 |
| 尸体 ↔ 玩家 / 子弹 | 由玩法定 | 命中判定走自己的逻辑，与物理无关 |

---

## 6. LOD / 预算分档（建议起点，待实测）

| 档位 | 表现 | 是否开物理 | 估计成本 |
| --- | --- | --- | --- |
| 刚死（≤ 1~2s） | 真布娃娃（吃冲击） | ✓（限同时 ≤ 少量） | 高但短 |
| 近处（≤ 20~40 具） | 躯干路径驱动 + 四肢关节甩动（档 2） | ✓（5~8 刚体/具） | 中；落定后归零 |
| 中距离 | 躯干路径驱动，四肢用**预烘翻滚动画** | ✗ | ≈0 |
| 远处 / 超预算 | 蜷缩静态尸体（预烘姿态，直接贴落点格） | ✗ | ≈0 |
| 全部落定后 | 纯渲染（+ 每 Source 场坡道碰撞体） | ✗ | ≈0（仅渲染 + 低频坡道重建） |

> 滚动这件事，肉眼主要看**轮廓在翻**，所以"预烘翻滚动画"替代四肢物理，观感损失很小 —— 省成本的第一选择。

---

## 7. Unity 物理可介入手段清单（想加控制时先查这张表）

| 手段 | 作用 | 备注 |
| --- | --- | --- |
| `Physics.simulationMode = Script` + `Physics.Simulate(dt)` | **接管时间轴**：暂停/变速/按需步进 | `Simulate` 是全场景的，要局部化只能靠 Layer 隔离或冻结其它物体 |
| `isKinematic` + `MovePosition/MoveRotation` | 位置**完全指定**，同时参与碰撞、推挤 dynamic | 首选；`interpolation = Interpolate`；**别直接改 `transform`** |
| `AddForce/AddTorque`（`ForceMode.Acceleration`） | 动态体的引导（PD 控制到目标速度） | 与质量解耦 |
| `ConfigurableJoint` 的 `slerpDrive/positionDrive` | 把四肢"驱动"到躯干上（档 2） | 路径不要太快，否则会拉开 |
| `ArticulationBody` + 各轴 `xDrive`（`target/targetVelocity/stiffness/damping`） | 同上但更稳（reduced-coordinate） | 成本更高 |
| `Rigidbody.solverIterations` / `solverVelocityIterations`（2022.2+，**逐刚体**） | 抖动/穿透的细调 | 全局另有 `Physics.solverIterationCount` |
| `maxDepenetrationVelocity` / `maxAngularVelocity` / `drag` / `angularDrag` | 穿透弹出速度、转速上限、阻尼 | `angularDrag` 是"球停不下来"的常用兜底 |
| `PhysicMaterial`（摩擦/弹性 + Combine） | 摩擦决定**物理安息角**（`tanθ ≤ μ`） | ⚠ **Unity 材质没有"滚动摩擦"**，球/胶囊在坡上没有滚阻 |
| Layer 矩阵 / `Rigidbody.includeLayers·excludeLayers`（2022.2+）/ `Physics.IgnoreCollision` | 碰撞隔离 | 尸体 vs 单位必须隔离 |
| `Rigidbody.Sleep()/WakeUp()` + `sleepThreshold` | 睡眠控制 | 睡眠成岛：一具动了会唤醒整片 |
| `Physics.ContactModifyEvent`（2022.2+） | 求解前**改写接触** | 高级白盒手段，慎用 |
| `Physics.SyncTransforms()` | 立即把 transform 改动同步给物理（查询前） | 直接改 transform 时才需要 |

---

## 8. 已知坑 / 明确不做

| 项 | 处置 |
| --- | --- |
| **胶囊做主力** | ✗ 不做。材质无滚动摩擦 ⇒ 胶囊堆会**摊平 + 蠕动**、停不稳；社区常态是"球停不下来"，解法是角阻尼硬刹 |
| **盒做主力 collider** | △ 可用（面接触才堆得住、坡度由摩擦定），但轮廓是有棱角的台阶不像尸体 ⇒ 若用，必须 **collider 与视觉分离** |
| **把物理几何光栅化进高度场** | ✗ **硬禁止**（规则 ①）：局部台阶 0.5~1.3m > 台阶 0.5m ⇒ 顶点站不住 |
| **全物理堆** | ✗ 不做：数量撑不住、睡眠抖动、落点不可控。旁证：Counter-Strike 2 直接**去掉了 ragdoll 之间的碰撞**（玩家堆"尸山"引发性能与玩法问题） |
| **已落定尸体保留 collider** | ✗ 不做（规则 ④）：会让物理堆面与导航坡面发散 |
| **频繁移动静态碰撞体** | ⚠ 避免：静态碰撞体每次移动都会重建静态 AABB 树；要用 kinematic 或分块重建 |
| 关节质量比过大 / 缩放 ≠ 1 | ⚠ 避免（Unity 建议质量差别超过 10 倍会抖；缩放不稳） |

---

## 9. 与高度场的接口

| 用途 | 接口 |
| --- | --- |
| 查地面高度（驱路径、贴地） | `SampleHeight(x, y, z)` / `ResolveCell(x, y, z)` |
| 盖印 / 撤销盖印 | `ApplyDeltaY(x, y, z, Δ)`（唯一写入口；撤销传负增量） |
| 坡道碰撞体的数据源 | 只读 `Payload` + 几何标量；重建按**脏列/chunk** 驱动，低频 |

**本层不碰**：掩码、位图、判据、源带推导、场 —— 那些由滚动路径规则与 §7.6 负责。
**坡道碰撞体也不进判据**：它只是物理世界的表面。

---

## 10. 结项冻结参数与不做项

| # | 历史决策项 | 最终影响 |
| --- | --- | --- |
| 1 | 配置的**每具尸体增加高度** | 冻结为交付资产值；不做体积 ÷ 格面积换算 |
| 2 | 蜷缩基姿态实现方式 | 已完成姿态资产烘焙 |
| 3 | 滚动速度曲线与到达时刻 | 已完成路径时长与根旋转控制，参数冻结 |
| 4 | 同时活跃上限、距离阈值、LOD 数值 | 冻结为交付资产值 |
| 5 | 远处尸体表现 | 接受当前 GPU 剔除 + Pool 留存方案 |
| 6 | 物理参数具体取值 | 当前交付版不启用尸体布娃娃物理，参数不影响主链路 |
| 7 | 尸体再次受扰动 | **不做** |
| 8 | 四肢物理甩动 / 预烘翻滚 | 采用当前脚本滚落方案，四肢物理与预烘翻滚不做 |
| 9 | **坡道碰撞体**：已完成 18 点共享顶点、边界侧墙、每 Source 场独立动态 MeshCollider、运行时接入及顶点增量索引；采用复用双 Collider + 每版本新 Mesh 的生命周期 | 已完成并通过发布包验收；参数冻结，不再继续调优 |
| 10 | 下落中尸体之间互碰 | **不做** |

---

## 11. 参考

- Unity：*Building OffMesh Links Automatically*（Drop-Down / Jump-Across 的落差处理，行业对照）—— https://docs.unity3d.com/2021.3/Documentation/Manual/nav-BuildingOffMeshLinksAutomatically.html
- Recast：`rcFilterLedgeSpans` / `rcErodeWalkableArea`（崖边判不可走 + 按半径侵蚀）—— https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Navmesh/rcFilterLedgeSpans
- Unity：*Joint And Ragdoll Stability*（质量比、solver iterations、kinematic 关节的正确驱动方式）—— https://docs.unity3d.com/520/Documentation/Manual/RagdollStability.html
- Unity Discussions：*Spheres won't stop rolling*（缺滚动摩擦的常态与兜底）—— https://discussions.unity.com/t/spheres-wont-stop-rolling/1533703/2
- PhysX：`PxMaterial`（材质参数集合，含摩擦/弹性/combine）—— https://nvidia-omniverse.github.io/PhysX/physx/5.3.1/_api_build/file_include_PxMaterial.h.html
- 报道：Counter-Strike 2 去掉 ragdoll 之间的碰撞（"尸山"引发的性能与玩法问题）—— https://www.thegamer.com/counter-strike-2-ragdoll-collision-physics-removed-update/
