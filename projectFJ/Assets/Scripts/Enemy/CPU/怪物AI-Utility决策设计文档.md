# 怪物 AI · Utility 决策设计

> 状态：**行为边界与首版评分 / 分流框架已落地**（2026-10-29）。
>
> 本文只定义怪物 AI 如何根据当前格身份、最终目标、间接通路和流场查询做出高层选择。
> 具体权重参数放在 `EnemyAISettings`；本文记录公式、语义和不可破坏的候选规则。
>
> 相关实现与文档：
> - 代理 / 管理器：[CPU侧-实现架构.md](CPU侧-实现架构.md)
> - 当前接口盘点：[../对外接口-设计文档.md](../对外接口-设计文档.md)
> - 流场规则：[../../Scene/Navigation/FlowFieldDesign.md](../../Scene/Navigation/FlowFieldDesign.md)
> - 尸体坡道：[../../Scene/CorpseRampGlobalConvergenceDesign.md](../../Scene/CorpseRampGlobalConvergenceDesign.md)

---

## 0. 一句话

AI 使用“三阶段选择 + 两种随机化”：

1. 在**普通格**上枚举目标与全部 Path 候选：Direct 只保留连通的；**每个同体型 EdgeIngress 无论是否连通都保留**。
2. 用 Utility 计算每个 Target 的 `Score`，再通过 **Gumbel-Softmax** 形成单单位目标概率，避免同一阈值下所有单位整批切换。
3. 在选中目标后计算各 Path 的 `PathScore`，再叠加一次很小的**均匀随机容差**做最终路径排名。
4. 一旦进入某条 Source 通路，就把间接通路固定为该 Source 所属的边缘带，沿源格场走向高优先级源格，不再重新比较最终目标。
5. 到达边缘带后只选最终目标，并只读 Direct 场。

查询层只给原始路径成本、可达性和格身份；拥挤、目标状态、粘性与最终比较全部在 AI 内部完成。

---

## 1. 两个目标概念

| 概念 | 身份 | 回答的问题 | 典型来源 |
|---|---|---|---|
| **最终目标 Final Target** | `targetIndex` / `targetId` | 最终要追谁、攻击谁 | 玩家、已放置防御设施 |
| **间接通路 Indirect Route** | `edgeBandId` + `bodyType` | 通过哪条尸体坡道 / 边缘带接近某个目标 | `FlowFieldService.RegisteredEdgeBands` |

二者不是同级候选：

* 最终目标是业务目标。
* 边缘带是把单位带到目标所在可达区域的间接路线。
* 同一最终目标可以有多条 EdgeIngress 路线。
* 进入 Source 场后，当前 EdgeBand 是路线身份，不再重新选最终目标。

代理只保存最终选择：

```text
CurrentPath = EnemyAIPath
    TargetIndex
    EdgeBandId（可为空）
```

`EdgeBandId == null` 表示直达路径，非空表示先走 EdgeIngress。候选路径、各分项分数
和排序结果均留在 AI 内部。`EdgeConnected / SourceReachable / Unreachable` 是查询时状态，
不写进代理；同一 `Target + Edge` 可随坡道高度变化从 SourceReachable 升级为 EdgeConnected。

---

## 2. 格身份

AI 只承认三种导航身份：

| 身份 | 判定 | 决策含义 |
|---|---|---|
| **普通格** | 可移动，且不是 Source 格，也不是边缘带格 | 目标与路线都可选 |
| **Source 格** | `IsSourceCell(edgeBandId, bodyType, cellId)` | 间接通路已确定，沿 Source 场推进 |
| **边缘带格** | `IsSourceEdgeCell(edgeBandId, bodyType, cellId)` | 已到达边缘终止区，只读 Direct 场 |

`RimCells`、`ConnectionTargets` 等只是流场内部的边缘采样与可站立 fallback，
**不是额外游戏身份**。对 AI 而言它们统一属于边缘带格。

### 2.1 优先级

Source 格与边缘带格集合不重叠。以下顺序仅作为防御性裁决，不用于表达正常场景中的组合身份：

```text
边缘带格 > Source 格 > 普通格
```

若未来配置错误或集合发生意外重叠，边缘终止优先；正常数据不应依赖这条兜底。

不可移动格不是普通格，应进入位置恢复流程。

### 2.2 查询入口

```text
EnemyUtilityAI.TryGetCellIdentity(position, bodyType, out identity)
EnemyUtilityAI.TryGetCellIdentityAtCell(cellId, bodyType, out identity)
```

返回：

* `IsSourceCell` / `SourceEdgeBandId` / `SourceEdgeBandCount`
* `IsEdgeBandCell` / `EdgeBandId` / `EdgeBandCount`
* `Moveable`
* `IsOrdinaryCell`

多重命中时保留数量；首个 id 只用于稳定调试，不应被当成唯一归属。

---

## 3. 查询层与 Utility 层的边界

### 3.1 查询层只提供事实

| 查询 | 输出 |
|---|---|
| 格身份 | 普通 / Source / 边缘带，以及命中的边缘带 |
| Direct 目标成本 | 是否可达、`PathCost`、`NormalizedCost`、近似米数、起点格 / 目标格 |
| Source 场成本 | 是否可达、到最近源格成本、`NormalizedCost`、源格 id |
| 边缘到目标链成本 | 当前格 → 源格 → 优先级交接 → 边缘入口 → 目标 Direct 的完整成本与 `NormalizedCost` |

`PathCost` 是流场广义路径成本；当前基础边代价为 1。`ApproxMeters` 只由格距换算，不等价于真实几何路径长度。

### 3.2 Utility 层负责比较

以下因素只在 AI 评分阶段使用：

* 路径成本。
* 拥挤程度。
* 目标状态与威胁。
* 路线风险。
* 当前目标 / 路线的粘性。
* 其他后续新增的权重。

查询层**不得**：

* 选最低成本目标。
* 选最低成本边缘带。
* 替 AI 决定 Direct 还是 EdgeIngress。

### 3.3 未连通边缘路线

EdgePath 的候选身份和它当前是否完整连通是两件事。以下完整链路只决定
`EdgeConnected / SourceReachable / Unreachable` 状态，**不决定 Edge 是否进入候选**：

```text
当前格 → 最近源格 → 优先级交接 → 边缘入口 → Direct 目标
```

每个 `(BodyType, EdgeBandId)` 去重后的 Edge 都必须为该目标生成候选：

| 状态 | 判定 | 路径成本 |
|---|---|---|
| `EdgeConnected` | 完整链路连通 | 完整链路成本 |
| `SourceReachable` | 当前格能到最近源格，但源格尚未接通边缘带 | 当前格到最近源格的成本 |
| `Unreachable` | 连 Source 主段都不可达 | `InfiniteCost`，仍保留候选 |

这样尚未由尸体接通边缘带时，单位仍会主动前往 Source 格并承担形成坡道的角色。
只有 **Direct** 可以因为不可达而完全不进入候选。

### 3.4 EnemyTarget 状态对齐

AI 组件的 `targetProviders` 显式引用场景 EnemyTarget。内部不以数组顺序作为身份，而是：

```text
provider.TryResolveTargetId()
  → 在 FlowFieldService.RegisteredTargets 中按 targetId 查找
  → 保存 targetId / flowTargetIndex / ITarget 的内部绑定
```

AI 只读取两类目标状态：

* `Attackable`：当前是否允许成为攻击目标。
* `Health / MaxHealth`：当前血量。

规则：

* 玩家始终返回可被攻击；生命归零后的流程由 `GameFlowController` 统一结束游戏，AI 不重复维护死亡过滤。
* 固定防御设施只有 `FixedDefenseState.Working` 可被攻击；
  `Ready` 与 `Unready` 均不可进入攻击目标候选。
* `Valid=false` 表示查询组件配置不完整，和“当前不可攻击”分开处理。

每条具体路径还记录上一轮需求：

```text
(BodyType, TargetIndex, Direct, EdgeBandId=null)
(BodyType, TargetIndex, EdgeIngress, EdgeBandId)
→ PriorSelectedCount
→ PriorSelectedCount / TotalActiveEnemies
```

目标周围密度回答“目标附近现在多挤”；Target + 可选 Edge 的上一轮选择数量回答
“这条路径之后可能多挤”。

### 3.5 查询归一化

所有后续评分输入必须先归一化到 `[0, 1]`：

| 输入 | 归一化 |
|---|---|
| 目标血量 | `Health01 = Hp / MaxHp` |
| 目标受损程度 | `DamageProgress01 = 1 - Health01` |
| 上一轮目标需求 | `PriorSelectedCount / TotalActiveEnemies` |
| 目标周围当前密度 | `NearbyEnemyCount / TotalActiveEnemies` |
| Direct 单段路径成本 | `cost / (cost + pathCostNormalizationReference)` |
| EdgeIngress → 目标全链路成本 | 使用同一个成本归一化公式 |
| Source 到最近源格成本 | 使用同一个成本归一化公式 |
| Target–Edge 亲和度 | `1 - clamp01(目标到边缘带线段的水平最近距离 / 参考距离)` |

路径成本归一化输出的是 `NormalizedCost`：0 表示低成本，向 1 逼近表示高成本；
不可达固定为 1。评分使用 `CostOpportunity = 1 - NormalizedCost`，因此 1 表示低成本机会最高。

Target–Edge 亲和度中，0 表示目标达到或超过参考距离，1 表示目标贴在边缘带上。
其距离只取 XZ 平面，并且取目标点到 `edgeFrom → edgeTo` 线段的最短距离。

不可攻击目标不做“低分处理”，而是直接跳过，不进入候选集合。

---

## 4. 决策模式

```text
                         ┌─ 普通格
                         │   1. 选最终目标
                         │   2. 选 Direct / EdgeIngress
                         │
当前格身份 ──────────────┼─ Source 格
                         │   1. 固定 EdgeBand
                         │   2. 只选 Source 场路线
                         │   3. 不再比较最终目标
                         │
                         └─ 边缘带格
                             1. 只重新选最终目标
                             2. 只读 Direct 场
```

### 4.1 普通格

普通格是唯一同时拥有“目标选择权”和“路线选择权”的位置。

#### 第一步：生成最终目标候选

硬过滤：

* 目标是该 `bodyType` 已注册的流场目标。
* 目标状态查询有效，且当前 `Attackable=true`。
* 至少存在一条候选 Path：
  * Direct 可达；或
  * 至少一条同体型 EdgeIngress 已注册。该 Edge 即使是
    `SourceReachable` / `Unreachable` 也不能被候选筛选删除。

候选事实：

```text
目标身份
Direct 成本 / 可达性
每条 EdgeIngress 到该目标的 EdgeConnected / SourceReachable / Unreachable 状态与可用成本
目标状态快照
目标到各 EdgeIngress 线段的水平距离与亲和度
```

#### 第二步：选择最终目标

目标 Utility 当前使用的输入：

```text
targetScore = normalize(
    targetBaselineWeight      × targetBasePreference
  + targetHealthWeight      × DamageProgress01
  + targetPathCostWeight    × bestPathCostOpportunity
  + targetGlobalDemandWeight× (1 - targetDemand01)
  + targetDensityWeight     × (1 - targetDensity01)
  + targetStickinessWeight  × currentTargetStickiness
)
```

`targetBasePreference` 来自 SO 的 `targetIndex + targetId` 成对匹配列表。
该列表是场景目标配置，不应把某张地图的具体基准值写死为架构不变量；未匹配目标使用
`defaultTargetBaselineWeight`。全局/分项权重全部由 `EnemyAISettings` 控制。

要求：

* `bestPathCostOpportunity` 从该目标全部 Path 候选中取最大值。没有可用成本信息的
  `Unreachable` Edge 贡献为 0，但不会让目标失去候选资格。
* 同一目标有多条边缘路线时分别保留状态与成本供第二阶段选择。
* 当前目标仍有效时应有粘性，避免轻微分数变化导致来回切换。

#### 第三步：将 Target Score 转成软选择

目标不是直接取原始 `Score` 最大的一个，而是对每个单位独立执行
**Gumbel-Softmax 随机对比**：

```text
GumbelNoise_i = -ln(-ln(U_i)),  U_i ∈ (0,1)
TargetRank_i = Score_i + targetSelectionTemperature × GumbelNoise_i
选择 TargetRank 最大的目标
```

该 argmax 形式与以下类别分布等价：

```text
P(i) = softmax(Score_i / targetSelectionTemperature)
```

含义：

* 温度越接近 0，越接近硬选最高分。
* 温度升高时，低分目标也获得可见选择概率，多个单位会自然分流。
* 随机流键由 `UnitId + 决策帧 + TargetIndex` 生成，不使用共享全局 RNG；
  同一帧可复现，不同单位不会得到同一个样本。
* `Noise` 和最终 `Rank` 只用于目标排名，不修改可解释的原始 `Score`。

#### 第四步：为已选目标选择路线

路线候选：

* `Direct`：Direct 场可达时加入。
* `EdgeIngress(edge)`：该体型注册的每条 Edge 都加入，并标记
  `EdgeConnected / SourceReachable / Unreachable`。

路线 Utility 当前使用的输入：

```text
pathScore = normalize(
    pathModeWeight     × pathModeBasePreference
  + targetEdgeInteractionWeight × targetEdgeInteraction
  + pathCostWeight     × pathCostOpportunity
  + pathDemandWeight   × (1 - pathDemand01)
  + pathStickinessWeight × currentPathStickiness
)
```

`pathModeBasePreference` 按完成状态取值：

| Path 状态 | 基础偏好 |
|---|---|
| Direct | `directBaseWeight` |
| EdgeConnected | `edgeBaseWeight` |
| SourceReachable | 与 Direct 使用同一基准，由 Target–Edge 亲和度决定谁更有吸引力 |
| Unreachable | 0；候选仍存在，但不获得 Edge 模式奖励 |

`targetEdgeInteraction`：

```text
Edge Path：
    1 - clamp01(TargetToEdgeHorizontalDistance / targetEdgeInteractionReferenceDistance)

Direct Path：
    directTargetEdgeInteractionValue
```

因此目标是靠近这条边缘带时，Edge 交互值可以高于 Direct 固定值；目标远离时低于它。
SourceReachable 使用较低的 `sourcePathStickinessValue`，避免第一次选中“去源格”后永久锁死，
同时抑制分流决策在相邻快照之间来回换边。
EdgeConnected 和 Direct 可以使用各自的路径粘性。

得到确定性 `pathScore` 后，加入按 `UnitId + Path` 稳定生成的有界均匀容差：

```text
pathJitter = Uniform(-pathSelectionJitter, +pathSelectionJitter)
pathRank = pathScore + pathJitter
```

不再直接选择 `pathRank` 最大的 Path，而是把同目标下可用 Path 的 Rank 转为稳定权重：

```text
eligible = pathScore >= pathDistributionMinScore
pathWeight = eligible
    ? exp((pathRank - maxPathRank) / pathSelectionTemperature)
    : 0
```

每个单位用稳定的 `UnitId` 分位在累计权重中选一条 Path。分位不随帧变化，因此拥挤快照
改变时只会让跨越概率边界的少数单位换路，不会同一帧整批翻转。

阈值检查使用未叠加 Jitter 的原始 `pathScore`。若全部可用 Path 都低于阈值，则关闭分流，
直接选择 `pathRank` 最高的一条作为保底；最高分候选不会因为阈值配置过高而丢失。

当前 Path 仍可用时还有两层迟滞：

- 未达到 `pathMinimumHoldSeconds` 时不换路；
- 新 Path 的 Rank 优势不足 `pathSwitchScoreMargin` 时不换路。

Path 随机流与 Target 的 Gumbel 流分离；同一单位、同一目标下结果稳定可复现。

选择结果作为一条 Path 写回代理：

```text
CurrentPath = EnemyAIPath(chosenTarget, chosenEdge 或 null)
```

当 Path 状态为 `SourceReachable` 时，`TargetIndex` 仍要保留，但高层意图是“先到该 Edge 的
最近源格”。导航只消费 Source 主场到源格；尸体改变高度并接通边缘带后，下一次流场查询会把
同一 `Target + Edge` 升级为 `EdgeConnected`，再继续消费交接、边缘和最终 Direct 段。

普通格上没有可用目标时：

* `ClearPath()`。
* 原地等待或进入后续位置恢复。
* 不得把 `SourceReachable` 伪装成完整 Edge 路线；只允许读取其 Source 主场到最近源格。

### 4.2 Source 格

Source 格表示单位已经进入某条间接通路。

#### 固定规则

1. 读取当前格命中的 Source 边缘带。
2. 优先保持进入该 Source 前的路线所对应的 EdgeBand。
3. 若一个 Source 格同时属于多条边缘带且没有上下文边，则只能在这些“所属边缘带”中选择；
   不允许跳出当前 Source 集合重新比较所有最终目标。
4. 最终目标选择暂停，但代理保留 `CurrentPath.TargetIndex`。该目标不参与 Source 场路线读取，
   而是作为后续到达边缘带、重新选择最终目标时的粘性与目标权重先验。
5. 只读 Source 场，沿最近源格与源格优先级交接继续走向边缘入口。

代理终端状态：

```text
CurrentPath.TargetIndex = retainedTarget
CurrentPath.EdgeBandId = fixedEdge
```

#### 尸体坡道职责

Source 阶段的高层意图是“沿当前 Source 集合向高优先级源格 / 边缘带推进，并在死亡时提供坡道贡献”。

边界：

* AI 不直接调用 `ApplyDeltaY`。
* AI 不自行生成尸体或坡道 Mesh。
* 单位死亡后仍经现有 `EnemyManager → CorpseManager → CorpseRollPlanner` 链路处理。
* 只有尸体在 SourceCell 且该源格尚未连通边缘带时，才产生坡道贡献。
* 若死亡时已经连通，则不继续堆坡。

Source 阶段不负责协调“谁先去死”或跨单位任务分配；本轮只保证单只怪物沿正确间接通路行动。

### 4.3 边缘带格

进入边缘带后表示间接路线已完成，当前设计没有多层 Source 场可继续读取。

规则：

1. 清空先前的 Source 路线约束。
2. 重新选择最终目标；进入 Source 前保留的目标作为首选候选和粘性权重，
   但允许在边缘带上根据新的目标状态、拥挤与 Direct 可达性切换。
3. 目标硬过滤只检查 Direct 场是否可达。
4. 只读 Direct 场，不再选择 EdgeIngress。
5. 若当前边缘带没有任何 Direct 可达目标，停止并等待重决策。

代理终端状态：

```text
CurrentPath = EnemyAIPath(chosenTarget, null)
```

这里不能回退到“再来一次 Source 场”：当前场景不存在跨多层边缘带的路由设计。

---

## 5. 流场读取映射

| 当前决策模式 | 目标选择 | 读取的场 | 移动查询 |
|---|---|---|---|
| 普通格 · Direct | 已选最终目标 | Direct(Target, Body) | `TryGetDirectNext` |
| 普通格 · EdgeConnected | 已选最终目标，Edge 为路线 | Source(Edge, Body) → 交接 → Edge → Direct | `TryGetEdgeIngressNext` |
| 普通格 · SourceReachable | 已选最终目标，但当前只承诺到源格 | Source(Edge, Body) → 最近源格 | `TryGetEdgeIngressNext`；到源格后等待接通 |
| 普通格 · Unreachable | Edge 候选保留但不具推进能力 | 无可消费链路 | 不应产生速度 |
| Source 格 | 不选最终目标 | Source(Edge, Body) → 源格交接 | `TryGetEdgeIngressNext` |
| 边缘带格 | 只选最终目标 | Direct(Target, Body) | `TryGetDirectNext` |

流场只负责单步 `NextCell` 与可达性；AI 不构造持久路径对象，也不逐格保存路线。

---

## 6. 重决策与粘性

### 6.1 普通格重决策时机

至少包括：

* 定时到达重决策窗口。
* 当前目标失效。
* Direct 路线变为不可达；Edge 路径只有退化到 `Unreachable` 才失去 Source 段推进能力，
  单纯从 `EdgeConnected` 变为 `SourceReachable` 不会清空路径。
* 格身份切换。
* 拥挤状态发生超过阈值的显著变化。
* 卡住或临时不可达。

不额外限制多单位是否同帧决策；只要求每个单位自身不会连续重复决策。

每个代理保存：

```text
AIDecisionElapsedSeconds
AIDecisionRequested
```

普通状态下，只有 `AIDecisionElapsedSeconds >= decisionIntervalSeconds` 才开放决策槽；
未到间隔时保留现有 `CurrentPath`。若当前 Path 的 Target 变为无效或不可攻击，
`CurrentPathTargetIsUnavailable` 会设置 `AIDecisionRequested`，让下一次 AI Tick 无条件接管。

强制接管与普通决策使用同一评分与 Path 写入流程，区别只在于跳过冷却检查。

### 6.2 Source / 边缘带强制重决策

以下事件立即触发：

* 普通格 → Source：固定 EdgeBand。
* Source → 边缘带：切换为 Direct 目标选择。
* 边缘带 → Source / 普通格：重新按新身份建立上下文。

格身份检查先于流场读取。AI 每次 Tick 观测当前格号；格号变化时查询格身份，
首次从非边缘格进入边缘带会立即 `RequestAIDecision()`，不等待普通决策冷却。

导航消费端另有同帧守卫：若旧 Edge Path 尚未刷新，但当前格已经满足
`IsSourceEdgeCell`，则直接使用 Path 中保留的 TargetIndex 读取 Direct 场，避免在边缘入口
停驻一整个决策周期。

### 6.3 粘性

至少需要：

* 当前最终目标粘性；Source 阶段保留的目标会直接影响边缘带上的目标选择。
* 当前 EdgeIngress 路线粘性。
* 未来可增加显式切换阈值或最短保持时间；当前先由粘性、Gumbel 温度和 Path 容差控制。

没有粘性时，拥挤与目标状态的变化会让目标、边缘带和 Direct 模式高频抖动。

### 6.4 随机分流

随机性只在两个最终排名点使用：

| 阶段 | 方法 | 目的 |
|---|---|---|
| Target | Gumbel-Softmax | 按分数形成稳定概率分布，让同类单位按比例分到不同目标 |
| Path | 有界均匀容差 | 打断 Direct / Edge / Edge 之间的硬阈值，只在分数接近时分流 |

约束：

* 不修改原始 `Score / PathScore`，只产生 `Rank`。
* Target 使用 `UnitId + 决策帧 + TargetIndex`；Path 使用
  `UnitId + 决策帧 + BodyType + TargetIndex + 可选 EdgeBandId`，不使用临时 `pathIndex`。
  两阶段使用不同的确定性随机流键。
* 不把 Gumbel 同时叠加到 Path；否则两层随机会放大路线抖动。
* 调试日志必须同时输出原始分数、随机分量和最终排名。

---

## 7. 代理终端契约

AI 是以下终端状态的唯一业务写入者：

```text
CurrentPath
AI 决策计时 / 强制定决策请求
```

代理可以维护位置、速度、状态计时、攻击冷却等运行结果，但不得保存：

* 目标 / 路径候选与 Utility。
* 各评分分项和 Direct / EdgeIngress 比较结果。
* 目标周围密度与上一轮路径需求的未归一化内部工作数据。

AI 只写高层 `CurrentPath`。流场消费与后续视觉追踪在路径选择之后产出每帧 SteeringVelocity；
局部避障低频产出并保存速度偏移；二者由 Composer 合成后才写最终 `DesiredVelocity`。
这些运动层都不能改写 AI 路径。

### 7.1 转向

导航后处理不单独写目标朝向，而是用最终 `DesiredVelocity` 的方向表达移动朝向。
代理每帧执行：

```text
desiredYaw = atan2(DesiredVelocity.x, DesiredVelocity.z)
Yaw = MoveTowardsAngle(Yaw, desiredYaw, turnSpeed × deltaTime)
```

约束：

* 没有水平速度时不改变朝向。
* 攻击、击飞等阻断导航位移的状态不产生新的速度方向，因此也不额外转向。
* 导航 / 转向后处理可通过 `SetTurnSpeedDegreesPerSecond` 写每单位转向速度；Utility AI 不写该值。
* 未写覆盖值时使用 `EnemySettings.turnSpeedDegreesPerSecond`。
* 不再把 `Yaw` 瞬时设成速度方向。

---

## 8. 攻击与档位约束

攻击只在档 A 执行。

必须保持：

```text
EnemySettings.attackTriggerDistance（XZ 水平中心距） < tierAEnterDistance
```

当前 `EnemySettings.attackTriggerDistance = 0.75m`。因此 B 档可以继续接近、选择路线，但不能发起攻击。
管理器在位置积分和 A/B 仲裁之后，用 AI `CurrentPath.TargetIndex` 的实时目标位置消费攻击；
只有 A 档且水平距离不大于阈值时调用 `TryBeginAttack`。代理写入 `Attack Method` 与
`Attacking=true`，并按 `attackDurationSeconds` 到时写回 false。
攻击期间由代理终端门阻断导航位移；AI 不通过把 `DesiredVelocity` 写成零来模拟攻击停步。
A→B 还必须等待 Animator 的 Current / Next 状态均不再属于 `Attack` Tag，避免混入或混出阶段被
错误切回 B 档。

---

## 9. 暂不定义的内容

本次暂不定义：

* 超出当前线性加权与饱和归一化之外的单项非线性曲线。
* 显式配额 / 中央调度式任务分配。
* 多只怪物之间“谁承担造坡”的任务分配。
* 多层边缘带 / 多层流场路线。
* 局部避障、视觉追踪和卡住恢复的具体算法。

当前已实现查询事实、归一化数据、单代理决策冷却、Target / Path 评分、
Edge 三态候选、Target–Edge 亲和度、Gumbel 目标分流、Path 稳定加权分配、切换迟滞和最终 Path 写入。
全部权重、目标基准及归一化参数位于 `EnemyAISettings`。

当前测试资产调参快照（2026-10-29，仅用于复现，不是架构契约）：

| 分组 | 当前值 |
|---|---|
| Target 基准 | Player 与 MachineGun1–4 均为 `0.5`；未匹配 `0.5` |
| Target 权重 | baseline/damage/path/demand/density/stickiness = `1.0 / 0.2 / 0.35 / 0.15 / 0.15 / 0.15` |
| Target 分流 | `targetSelectionTemperature = 0.03` |
| Path 模式 | Direct `0.6`；EdgeConnected `0.4` |
| Path 权重 | mode/cost/demand/stickiness = `1.0 / 0.6 / 0.2 / 0.4` |
| Path 分流 | 最低分发分 `0.5`；temperature `0.08`；jitter `0.02`；Source 粘性值 `0.2`；最短保持 `0.75s` |
| Target–Edge | weight `1.0`；Direct 固定值 `0.5`；参考距离 `15m` |

详细决策日志由 `EnemyUtilityAI.logDecisionDetails` 控制。每次实际重算输出：

* UnitId / BodyType / Cell / 阶段。
* 每个目标状态、Direct 成本和每条 Edge 状态 / 失败阶段。
* Target 原始分、Gumbel Noise、最终 Rank。
* 每个 Path 的成本、需求、Target–Edge 交互、PathScore、Jitter、Rank 和稳定分配权重。
* 最终 Target、Path、完成状态。

---

## 10. 验收场景

| 场景 | 期望 |
|---|---|
| 普通格、目标 Direct 可达 | 目标候选包含 Direct，可输出 Direct 模式 |
| 普通格、目标 Direct 不可达 | Direct 候选不加入；其他目标仍可继续比较 |
| 普通格、Edge 未完全连通 | 保留 `SourceReachable` 或 `Unreachable` Edge 候选，不得删除 |
| 目标同时具备 Direct 与 Edge 路线 | 先软选择目标，再由 Path 稳定加权分配选择路线 |
| 多个目标分数接近 | Gumbel-Softmax 按温度产生分流，不要求所有单位选同一个目标 |
| 目标靠近 Edge | Target–Edge 亲和度升高，Edge 相对 Direct 更有吸引力 |
| 目标远离 Edge | Target–Edge 亲和度降低，SourceOnly Edge 吸引力可低于 Direct |
| 多条 Path 分数接近 | 稳定 `UnitId` 分位按 softmax(Rank / Temperature) 分流，不使用每帧重掷 |
| 只有一条 Path 达到 `pathDistributionMinScore` | 不分流，所有单位走该路线 |
| 所有 Path 均低于 `pathDistributionMinScore` | 关闭分流，硬选 `pathRank` 最高的一条作为保底 |
| 进入 Source 格 | 固定所属 Edge，停止比较但保留最终目标，转读 Source 场 |
| Source 尚未连通边缘带 | 使用 SourceOnly 候选走到最近源格，尸体接通后升级为 EdgeConnected |
| 进入边缘带格 | 只重新选最终目标并读 Direct 场；Source 前保留目标参与粘性权重 |
| 边缘带无 Direct 可达目标 | 停止，等待重决策 |
| 同类目标状态小幅变化 | 目标粘性抑制切换，Gumbel 温度决定剩余分流程度 |
| 拥挤导致当前路线变差 | 在重决策窗口内重新加权，不在查询层硬选最低路径 |
| B 档进入攻击距离 | 不能攻击，继续等待进入 A 档 |
| 攻击开始 | 导航位移被终端门阻断，`DesiredVelocity` 不被 AI 清零 |

