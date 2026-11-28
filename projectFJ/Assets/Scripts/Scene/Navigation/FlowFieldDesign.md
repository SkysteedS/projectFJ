# 流场与增量更新设计

> 状态：**流场核心、增量更新与动态目标提交已定稿**（2026-10-28 代码审计）。
>
> 定位：定义目标 Direct 场、边缘带 EdgeIngress 场、运行时不变量、局部增量算法、时间切片调度、
> 全量重建兜底、源格两种选路策略与验收口径。
> 当前默认预算为 `0.75ms`，动态目标提交半径为 2 格圈。移动目标接受分片 Full 的约
> 0.5～0.6 秒追踪滞后，不再把精确局部换根作为当前交付目标。
> 后续工作转入怪物 AI 消费、避障、视觉追踪、贴地与末段转向，不在本文继续扩展。
>
> 相关：
> - 高度场与图语义：[SceneLayeredHeightfieldDesign.md](../Heightfield/SceneLayeredHeightfieldDesign.md)
> - 场景模块总纲：[SceneDesign.md](../SceneDesign.md)
> - 尸体滚落与单格盖印：[SceneCorpseRollDesign.md](../SceneCorpseRollDesign.md)

---

## 0. 核心决定

1. **`ApplyDeltaY` 是导航地形变化的唯一入口。** 流场不监听其它高度写路径，也不直接改
   `payload`、邻接掩码或 `moveBits`。
2. **Direct 与 EdgeIngress 分开拥有。** `flowDirect(T,B)` 的键是 `(目标, 体型)`；
   `flowEdgeIngress(E,B)` 的键是 `(边缘带, 体型)`。边缘带不再从属于某个目标。
3. **Burst / Jobs 是正常执行路径。** 所有索引、转移、图更新与搜索内核都 Burst 编译；
   多个字段之间的 Full 切片可并行，精确边界识别使用 `IJobParallelFor`；单字段 Dijkstra
   和森林构建保持顺序。只有当并行调度开销高于实际工作时，小批量才退回直接 Burst 调用。
4. **直达场必须提供可达性答案。** `QueryDirectReachability(cell, bodyType)` 回答“当前已提交图版本下，
   该格能否沿真实可通行边到达目标”，不等价于视线判断。
5. **反向搜索必须检查反向边。** 从场源向外扩散时，若要得到 `flow[v] = u`，依据是
   `v -> u` 存在，而不是 `u -> v` 存在。跨格落也必须经过同一个逻辑转移函数。
6. **增量更新是主路径，不是可选优化。** 单格盖印、撤销、目标格变化、源格失效都优先做
   局部动态更新。
7. **依赖森林只负责“失效传播”。** 父路线失效或代价变大时，沿森林把依赖它的下游统一
   失效；代价下降仍通过扫描反向边松弛，不能只沿原树传播。
8. **禁止任何一次全量流场构建独占一帧。** Full 必须拆成
   `Reset / Seed / Dijkstra / BuildForest / CatchUp / Commit` 多个时间片。
9. **发布时间间隔与帧预算职责分离。** 间隔决定变化封批节奏；帧预算控制每帧追加多少切片。
   当前不按“距离下一发布点还有几帧”反推工作量。当前定稿间隔为 0.5s。
10. **更新量先压缩，再计算。** 高度量化未变、拓扑位未变、场源无关的列都不进入搜索。
11. **EdgeIngress 分为“最近源格主场 + 源格交接策略”两层。** Source 场根固定为当前活动的
    全部源格，普通格只按最短图路径选择最近源格；到达源格后，再由独立交接层按优先级档位
    寻找更高优先级源格，最终到边缘入口。源格高度变化只更新源格及其外一圈窗口和交接策略，
    不得沿依赖森林扩散成整片吸附区失效。
12. **通行规则按 `(目标, 体型)` 可配。** 默认 `BothEndsMoveable`；切到
    `LandingMoveableOnly` 时仍要求高差/掩码合法和落点可移动，但允许无效起点获得离开方向。
13. **动态移动目标接受 Full 兜底。** 当前配置使用 `commitRingRadius = 2`，目标锚点或槽层
    显著变化时提交新版本；大型开放场中精确局部换根若超过 8192 节点预算，直接走分片 Full。
    该策略以低 CPU 压力换取约一个 Full 构建周期的导航滞后，当前正式采用。
14. **诊断 Stopwatch 不是 Profiler 的替代。** `Flow.Pressure.*` 的墙钟值用于定位阶段和比较
    批处理，不作为 PlayerLoop CPU 结论；正式性能以 Unity Profiler 为准。

> 本文的建场方向口径优先于其它文档中的示意伪代码。旧文档若写成“从 `u` 展开
> `adjMask[u]` 得到 `flow[v]=u`”，必须改成“检查 `v -> u` 的反向边”。

---

## 1. 范围与边界

### 1.1 本轮范围

- Direct 按 `(目标, 体型)`、EdgeIngress 按 `(边缘带, 体型)` 独立增长；
- 流场向 AI 暴露目标列表、边缘带列表、边缘带候选目标以及具体入口格；
- 各体型分别读取自己的 `moveBits`，不共享可达性结论；
- 高度变化、目标格变化，以及固定源格的可移动性/权重变化引起的局部更新；
- 时间切片全量重建兜底；
- 源格两种优先级策略及其独立的源格交接层；
- `BothEndsMoveable / LandingMoveableOnly` 两种通行规则；
- 供怪物导航消费者使用的只读查询 API。

### 1.2 不在本文范围

- 尸体滚落路径与全局收敛策略；
- “谁去造坡、谁等直达”的任务分组；
- 多目标批量调度；
- 动态障碍层；
- RVO / 分离避障与最终视线追踪；
- 对完整反向邻接图做持久化 CSR。

尸体系统只需在落定时继续调用 `ApplyDeltaY`。流场负责让所有目标场在新图版本下逐步收敛，
不判断某具尸体该落哪里。

---

## 2. 图与转移语义

### 2.1 格图

```text
cellId       = col * K + slot
adjMask[u]   = u 可以走到哪些邻列槽
moveBits[v]  = v 对该体型是否可落脚
next[v]      = v 到当前场源集合的下一格
cost[v]      = v 到当前场源集合的广义代价
```

直接相邻边的基础代价恒为 `1`。Direct 场只有一个目标种子；EdgeIngress 主场的全部活动源格
都是 0 代价根，因此每格只按最短图步数选择最近源格，不受源格优先级影响。

边的体型检查由每个目标注册项的 `transitionRule` 控制：

```text
BothEndsMoveable（默认）：
    from.moveBits && to.moveBits

LandingMoveableOnly：
    mask / 高差合法 && to.moveBits
```

`LandingMoveableOnly` 用来给横向净空不足等无效格提供离开方向，避免 ORCA 把单位挤入后
完全无路可走。它仍要求落点对该体型可移动，不会让路线进入不可站立的中间格作为最终落点；
跨格落仍检查起跳方向、空中掩码、累计落差和最终落点。

### 2.2 反向搜索

当已知 `u` 能到场源，要寻找哪些格能先走到 `u`：

```text
for 六个方向的邻列:
    for 槽 slot:
        v = neighbourCol * K + slot
        if TryTransition(v -> u) == valid:
            candidateCost = cost[u] + 1
            relax(v, candidateCost, next = u)
```

不维护完整反向邻接表。每次最多检查 `6 × K` 个候选，K 当前为 4，常数很小。

⚠ 反向松弛**必须复用同一个转移内核**判断 `v → u`。`LandingMoveableOnly`
下即使起点 `v` 不要求可移动，作为落点的 `u` 仍必须通过该体型的 `moveBits`；
不能只手写掩码位。否则不可站立的源根会被可站立前驱错误连入，外层 Source 场就会给出
“走到无净空源格”的方向。

### 2.3 跨格落

跨格落不是独立图边，而是连续多个同方向掩码边组成一个逻辑转移。流场不能只处理单步相邻边，
否则 Tester 能走的落点路线在正式场里会消失。沿途候选面统一与**跨格落起点**比较，不得高于起点；
中间不可站立列允许起伏。最终可站立落点相对起点的净落差必须达到目标/Edge 独立的
`fallHopMinDropHeight`，并不得超过高度场的下落阈值。

所有路径搜索、全量构建、增量下降和局部重建都必须调用同一个：

```text
EnumerateLogicalOutgoing(cell) -> (nextCell, valid)
```

该函数同时覆盖普通相邻转移和跨格落。增量更新中若底层边变化可能影响某条跨格走廊：

1. 将走廊内所有可能起点加入受影响原点集合；
2. 逐项重新验证其逻辑转移；
3. 无法以有限走廊确认依赖时，升级为局部窗口重建或全量分片重建。

---

## 3. Direct 目标场与 EdgeIngress 边缘场分离

场的所有权键：

```text
DirectKey      = (TargetIndex, BodyType)
EdgeIngressKey = (EdgeBandId, BodyType)
```

| 场 | 根集合 | 对外语义 |
| --- | --- | --- |
| `flowDirect(T,B)` | `{T}` | 当前格能否直达目标 T，下一步去哪 |
| `flowEdgeIngress(E,B)` | 当前活动的全部固定源格 | 当前格怎样到最近的源格 |

约束：

- Direct 只属于目标，目标移动/切换只影响对应 Direct；
- EdgeIngress 只属于边缘带，与目标增删、目标移动完全解耦；
- 同一目标可组合多个边缘带，同一边缘带可服务多个目标；
- Direct 与 EdgeIngress 主场都只回答单 `NextCell`；源格优先级交接由独立策略层返回路径；
- 索引、邻接掩码可以共享，但 `moveBits[bodyType]`、可达性、下一格和源格有效种子不能共享；
- 高度图变化影响所有 Direct/EdgeIngress，但目标变化不会触发 EdgeIngress 更新；
- 边缘带和源格集合在 `Awake` 时确定，运行期不重扫、不重定位、不刷新成员；之后只有高度变化
  引起的源格高度、可移动性和源格优先级变化。
- Source 主场在最近源格终止；到达源格后由交接层继续寻找高优先级终止源格和本边缘带；
- 边缘带格和边缘衔接格不属于 Source 主场根；到边缘后由 Direct 场接管。
- AI 负责选择 `(目标, 边缘带)` 组合；流场只提供候选与下一步。

所有场共享同一 `HeightfieldGeometry`、`AdjacencyMask / MoveBits` 快照版本、
`TopologyChangeSet`、调度预算与转移内核。场数量为
`TargetCount × BodyCount + EdgeBandCount × BodyCount`。

组合路线：

```text
if Direct(T,B).IsReachable(currentCell):
    使用 Direct(T,B)
else:
    nearestSource = 沿 EdgeIngress(E,B).NextCell 到达的源格
    exitSource = SourcePolicy(nearestSource).终止源格
    entry = SourceToEdge(E,B,exitSource)
    if entry valid && Direct(T,B).IsReachable(entry):
        当前位置 → 最近源格 → 优先级交接 → entry → Direct(T,B) → 目标
```

“边缘带任意入口可到目标”只能作为 AI 粗筛，实际选路前必须在具体入口格复核 Direct 可达。

### 3.1 静止目标与动态目标

流场只消费“已经确认要提交的目标格”，不决定目标移动策略。目标移动阈值、迟滞区域、
选目标、视线与攻击距离判断都在目标 provider / AI 侧完成。

```text
FlowTargetKind
    Static      目标格首次解析后固定；只受目标失效、高度图变化影响
    Dynamic     外部 provider 决定何时提交新的目标格

FlowTargetInput
    targetId
    targetCell
    targetVersion
```

动态目标的目标 provider 可以采用“在某个区域/半径内移动时不提交”的策略；流场只要求：

- 未提交时，继续使用上一 `targetCell`；
- 提交时给出最终离散 `cellId` 和递增 `targetVersion`；
- 同一个 `cellId` 被重复提交时按版本去重，不产生流场搜索；
- 目标暂时无法解析或不可站立时提交明确的无效状态，不能静默沿用已失效格。

目标格变化只进入对应 Direct 场的 Desired 状态，与高度变化共用 `publishIntervalSeconds`
批处理节奏。当前正式路径是：

1. 场空闲时取最新 `DesiredTargetCell / DesiredTargetVersion`；
2. 先执行目标换根预检；不满足精确局部条件或超过 `maxTargetRelocationNodes` 时锁定 Full；
3. Full 在 Candidate 上构建目标快照，Published 继续服务旧目标；
4. 构建期间的新提交只覆盖最新 Desired，不修改正在构建的 Candidate；
5. Candidate 完成后发布构建开始时的目标版本，再在后续调度中追赶最新 Desired。

大型开放场中局部换根通常因“其余区域超过预算”回退 Full，这是当前接受且已验证的行为。

对每个体型分别验证新目标格是否可移动，因为同一目标格对不同体型可能一个有效、一个无效。

目标变化只影响 `flowDirect(T,B)`。`flowEdgeIngress(E,B)` 不因目标移动而更新，因为边缘带与源格
是场景 Awake 时固定的途径点；EdgeIngress 只响应可移动性、高度、权重和边缘连通状态变化。

动态目标的提交阈值、区域、槽层和高度变化判定已经由 provider 落地；流场只消费离散目标格和
版本，不读取 Transform，不影响边缘带和源格集合。

#### 3.1.1 动态目标提交锚点（2026-10-26 定）

动态目标不追求让流场逐格追随真实位置。目标 provider 在每次采样时读取当前格，但只把流场
实际使用的格作为**提交锚点**；锚点之间的细微位移由 AI 的大方向导航吸收。视觉追踪、近目标
直接转向与末端避障属于后处理，不在流场层实现。

```text
observedCell    = 本次采样得到的当前目标格
committedAnchor = 最近一次成功提交给流场的锚点格

提交条件（任一成立）：
1. 尚无 committedAnchor
2. observedCell 与 committedAnchor 的表面槽层不同
3. 六边形圈距离(observedCell, committedAnchor) > commitRingRadius
4. 同槽层高度差达到 heightDeltaCommitMeters
5. 目标从无效恢复为有效
```

规则：

- **比较基准必须是 `committedAnchor`，不能是上一次采样格。** 小位移不提交时不得推进锚点；
  否则逐步小 delta 永远不会越过提交阈值。
- **距离必须按格圈计算，不能比较世界平面距离。** 先转轴向坐标，再取
  `max(|dq|, |dr|, |dq+dr|)`。`commitRingRadius = N` 表示中心格及第 1…N 圈都属于
  不提交死区，走到第 N+1 圈才提交。同一 XZ 列可能同时有地面与桥面，槽位不同就是不同
  导航层；槽层变化必须立即提交。
- 正常采样不每帧产生目标版本。只有通过上述判定时才生成递增的 `targetVersion` 并调用
  `SubmitTargetCell`。
- 当前玩家配置为 `sampleIntervalSeconds = 0.5`、`commitRingRadius = 2`。采样频率可以与流场发布窗口不同。目标侧可以更低成本地检查锚点偏差，流场侧继续按
  `publishIntervalSeconds` 合批，避免把采样节拍误当成搜索节拍。
- 目标失效或无法解析时先保留短暂宽限；超过宽限必须提交明确的无效状态，不能永久静默沿用
  旧锚点。
- 高度场吸附只作为**保底**：正常路径使用当前格解析；只有目标短暂离开可解析面时才尝试附近
  可移动落点。吸附不参与每帧常规提交策略。

动态目标的锚点状态由 provider 保存；流场不读取 Transform，也不做距离阈值判断。

#### 3.1.2 目标期望值与已应用值

动态目标可能在场构建期间继续移动，因此必须把“外部最新想提交的值”和“Published 场实际
服务的值”分开：

```text
DesiredTargetCell / DesiredTargetVersion      外部最新提交，可能尚未应用
AppliedTargetCell / AppliedTargetVersion      Published 场当前服务的锚点
BuildingTargetCell / BuildingTargetVersion    当前 Candidate 正在应用的目标
```

- `SubmitTargetCell` 只覆盖 Desired；同一发布窗口内多次提交按版本和最终格合并，保持
  latest-wins。
- 高度图追赶始终以 Applied 目标为种子，不能让尚未应用的 Desired 目标把高度变化路径
  意外升级成全量重建。
- 高度图追平后，再处理 Desired → Applied 的目标换根。换根完成并发布后才能推进
  AppliedTargetVersion。
- `GraphVersion` 继续表示高度图版本；目标版本单独记录，不能用一个整数混合两类变化。
- 当前实现不会在 Target Full 构建中途修改 Candidate。构建期间的新提交只更新 Desired；
  本次构建发布后，如仍有新版本，再启动下一次换根。0.75ms 预算、半径 2 的实测发布延迟约
  0.54～0.62 秒，通常发布时只落后 0～1 个目标版本。

#### 3.1.3 与 EdgeIngress 场的关系

动态目标换根只影响 `flowDirect(T,B)`。`flowEdgeIngress(E,B)` 不因目标锚点移动而重建；它继续只
响应高度、体型可移动性与活动源格集合变化。

#### 3.1.4 目标提供器与移动提交器（2026-10-26 落地）

目标注册不再直接从 `Transform` 猜测目标身份，也不创建独立 marker 组件。注册项引用真实
业务组件上的目标提供器：

- 动态目标由 `PlayerEnemyTarget` 承担；它继承 `FlowFieldMovingTarget`，强制
  `TargetKind = Dynamic`；
- 固定防御目标由独立 `FixedDefenseEnemyTarget` 承担；它持有 `FixedDefenseWork` 引用，
  继承静态 `FlowFieldTargetProvider` 并实现 `ITarget`，受击时把伤害转发给 work；
- `FixedDefenseWork` 自己继续只负责交互、耐久和防御状态，不再兼任 `ITarget`；
- `FlowTargetSO` 保存所有目标稳定身份，id 必须是英文且全表唯一；
- provider 只保存 `targetCatalog + targetIndex`，身份就是目录对应下标，不再使用对象名或
  第二个字符串 id；
- `targetIndex` 默认 `-1`，表示该实例明确不参与业务 Target 注册；只有 `>= 0` 才算已声明注册，
  此时必须配置有效 `targetCatalog` 与目录下标。流场服务与 AI 绑定会分别检查：
  `-1` 的 provider 不应出现在 `FlowFieldService.targets`，而 AI 的 `targetProviders`
  中遇到 `-1` 会将其视为未注册并跳过；
- 可选 `targetPoint` 是高度场查询基准点，留空时使用 provider 所在 Transform；
- 旧场景的 Transform 字段只作隐藏兼容回退，不再作为新建注册的推荐方式；
- 一个 provider 可按多个体型分别注册。提交器调用
  `SubmitTargetCell(provider, cellId, version)` 时，服务把同一版本提交分发给该 provider
  对应的全部体型场，并分别处理各体型的可移动性。

`FlowFieldMovingTarget` 的状态与行为：

```text
committedAnchorCell   最后一次成功提交的目标格
observedCell          最近一次采样格
targetVersion         每次成功提交递增
sampleInterval        默认 0.5s
commitRingRadius      相对锚点允许停留的六边形格圈半径
heightDelta           同槽层高度突变阈值
invalidGrace          解析失败宽限期
```

采样优先使用 `ResolveCell` 读取真实当前格；只有常规解析失败时才走最近面吸附保底。注册
和目标提交都先吸附最近面；若最近面不是该体型可移动格，再退到附近最近可移动格。动态
目标每次成功提交都会把格子、版本和时间加入有限历史；运行时 Gizmo 绘制当前提交锚点、
最近一次观测格、锚点六边形圈边界和最近若干次提交格。流场仍只负责大方向导航，不在这里实现视觉
追踪或末端避障。

---

## 4. 数据结构

### 4.1 高度场变更接口

`ArenaHeightfield` 继续是唯一高度写者，并增加两类只读通知：

```text
HeightRevision
    每次 ApplyDeltaY 真实写入后递增。

AdjacencyRevision
    只有邻接位发生变化时递增，所有体型共享。

MoveBitsRevision[bodyType]
    该体型的 moveBits 位发生变化时递增。

HeightfieldChangeBatch
    changedColumns[]
    changedSlots[]         // col / slot / oldFixedY / newFixedY / HeightRevision
    changedOrigins[]       // adjMask 发生变化的源格
    changedDestinations[bodyType][]  // 各体型 moveBits 发生变化的格
    graphVersion
```

`ApplyDeltaY` 真实写入时记录 `(col, slot, oldFixedY, newFixedY, revision)`；帧末高度场完成
局部邻接/位图重算后，再提交实际翻转的 `changedOrigins` / `changedDestinations`。
短生命周期列表在高度场内部复用到下帧。

即使拓扑位没有变化，`FlowFieldService` 仍要检查：

- 变化列是否包含当前目标格；
- 变化列是否包含当前源格；
- 源格优先级、种子代价是否需要重新计算。

这样所有 `ApplyDeltaY` 都会经过全部 `(目标, 体型)` 场；共享邻接变化用于所有场，
`moveBits` 变化只进入对应体型；不相关的场只推进版本并零搜索退出。

目标侧不创建额外 batch 对象。每个 `TargetRuntime` 直接保存：

```text
TargetCell / TargetVersion          最新 Desired
TargetDirty                        是否等待启动一次换根
Direct.PublishedTarget*            当前已发布快照
Direct.BuildingTarget*             当前 Full/Local 正在应用的目标
```

同一发布窗口内多次提交是 latest-wins。场正在构建时只更新 Desired，不改变当前 Candidate。

### 4.2 单张场的双缓冲

每张场使用两份完全相同布局的缓冲：

```text
FlowFieldBuffer
    NativeArray<int>  NextCell
    NativeArray<long> RouteCost
    NativeArray<int>  SourceCell
    NativeArray<int>  FirstChild
    NativeArray<int>  NextSibling
    NativeArray<int>  PrevSibling
    NativeArray<int>  Heap
    NativeArray<int>  HeapPosition
    NativeArray<int>  HeapCount
    NativeArray<int>  BuildState
```

`Published` 对消费端可读；Full 只写 `Candidate`，完成后交换两个缓冲视图。Local 直接在
Published 上推进并保持 `State = Building`，消费端通过 `IsPending`/可达性处理临时不可达。
版本号存放在 `FlowField` 上，不在缓冲对象内部。

关键语义：

- `RouteCost < INF` = 可达；
- `NextCell = -1` 且 `RouteCost < INF` = 已位于场源；
- `NextCell = -1` 且 `RouteCost = INF` = 不可达；
- `SourceCell` 只用于源格场诊断、主源格查询和 Tester 对拍。

### 4.3 依赖森林

流场输出本身已经形成一片森林：

- 场源是根；
- 若 `NextCell[v] = u`，则 `v` 是 `u` 的子树节点；
- 每一格只有一个父节点；
- 一个父节点可以有多个子节点。

`FirstChild / NextSibling / PrevSibling` 是这棵树的索引：

| 用途 | 做法 |
| --- | --- |
| 父路线失效 / 代价变大 | 从该节点迭代使整棵子树失效 |
| 节点更换 `NextCell` | 从旧父的兄弟链摘下，挂到新父链 |
| 时间切片 | 失效和挂接进入工作队列，不递归占满一帧 |

它**不是**通用反向图：

- 不记录所有 `u -> v` 的入边；
- 只记录当前最短路线实际使用的父子关系；
- 代价下降时仍扫描反向边，因为可能存在更好的新入边或非当前子树来源。

### 4.4 临时工作区

以下容器由 `FlowFieldService` 全局复用：

```text
NativeList<int>       ChangedColumns
NativeList<int>       DirtyOrigins
NativeList<int>       InvalidNodes
NativeList<int>       RepairFrontier
NativeArray<int>      VisitGeneration
NativeArray<int>      FifoQueue              // 直达场 / 同权 BFS
MonotoneRadixHeap     SourceHeap             // 源格场 / long 代价
NativeArray<byte>     StepStage
```

持久 `NativeArray / NativeList` 与 C# 工作容器在初始化时创建并复用；但当前若干可变 List/
HashSet、route scratch 和诊断字符串仍可能因首次更大规模而扩容，尚不能宣称所有事件帧
绝对零托管分配。具体缺口见 §9.1.1。

---

## 5. 时间窗口与帧预算

### 5.1 可配置发布窗口

```text
publishIntervalSeconds = 0.5（Inspector 参数，可调）
flowFrameQuotaCapMs    = 0.75（当前正式配置，每帧调度切片软预算）
initialFlowFrameQuotaCapMs = 10（仅启动追赶阶段使用；首轮所有场 Ready 后自动切回正式预算）
```

时间关系：

```text
[T, T + interval)       持续收集 ApplyDeltaY 与拓扑变化
T + interval            封存一批 PendingChanges，并为每个字段冻结 BuildVersion 图快照
后续帧                  尽量用满 flowFrameQuotaCapMs，到线或预计下一片会超线时停止追加
当前 Candidate 分片完成  发布该字段固定的 BuildVersion 结果
发布之后                 用 BuildVersion → 当前 HeightRevision 的变化日志增量追赶
```

`flowFrameQuotaCapMs` 是软上限，不是可中断硬实时限制：

- 每片 Job/Burst 工作一旦启动就完整执行；
- 调度器在其中一片完成后再判断是否追加下一片；
- 单片可能少量超出预算，但一旦实测已达到预算，或“已耗时 + 上一片耗时”预计会超出，
  本帧停止追加；
- 未完成场保持 `Pending`，跨帧继续，不会为了追赶而单帧做完整场构建。
- 启动追赶阶段允许使用更高的 `initialFlowFrameQuotaCapMs` 缩短加载页停留时间；该预算只在
  所有 Direct / Source 场完成首轮发布并追到当前 `HeightRevision` 前生效。

`publishIntervalSeconds` 决定高度变化封批的节奏，不强制把工作量平均摊满整个 interval。
若预算足够，场可以在下一个发布点之前完成并发布。

### 5.2 动态帧配额

当前实现按阶段维护四套独立的吞吐自适应节点配额，而不是让 Reset、Dijkstra、BuildForest 和
Local Relax 共用一个值：

```text
activeFieldCount = 当前正在构建的 Direct / Source 场数量
quotaPerField(phase) = max(32, adaptiveQuota(phase) / max(1, activeFieldCount))

adaptiveQuota(phase) =
    clamp(
        measuredProcessedItemsPerMs * flowFrameQuotaCapMs,
        32,
        maxQuota(phase))
```

- `Reset / BuildForest` 使用线性阶段配额，初始 2048，上限 65536；
- `Dijkstra / Local` 使用前沿阶段配额，初始 256，上限 4096；
- 原先 Reset/Forest 的固定 `×8` 已删除；每阶段按真实处理节点和实测耗时独立校准。

这避免便宜阶段把配额抬高后，Dijkstra 在下一片一次处理数万节点。Burst 内核只接收节点配额，
不读时钟；C# 调度层在“调度 Job + Complete”外侧测时并更新对应阶段配额。

### 5.3 分片单位

不按“完整跑完一个阶段”切帧，而按以下可中断步骤切：

1. 首次或局部准备时同步当前图的 `Payload / AdjacencyMask / MoveBits` 快照；
2. 根据依赖森林收集失效子树并校验失效规模；
3. 并行识别真正连向有效区域的局部边界；
4. 在主线程完成有界失效清理和边界播种；
5. Local 阶段推进若干下降松弛节点；
6. Full 阶段推进 Reset、Seed、Dijkstra 或 BuildForest；
7. 原子交换 Published/Candidate，或完成原地 Local 更新；
8. 若构建期间高度继续变化，从保留的高度变化 journal 继续增量追赶。

Burst 内核不直接测时间，接收本帧 `NodeQuota`。C# 调度层在 Job 调度与 `Complete` 外侧
测墙钟时间，并只用于阶段配额校准和诊断。

### 5.4 Burst 多线程策略

所有图内核和搜索内核都标记 `[BurstCompile]`。当前实现采用“字段间并行、字段内有界串行”：

| 工作 | 当前并行方式 |
| --- | --- |
| 多个 Direct / EdgeIngress Full 场 | 每个场一个 `IJob`，同一轮统一调度后 `Complete` |
| Reset / Seed / Dijkstra / BuildForest | 单场内顺序推进，不并行修改共享堆和森林 |
| 局部失效边界识别 | `IJobParallelFor`，按失效节点并行 |
| Local 下降松弛 | 小块直接 Burst 调用，超过阈值使用单字段 `IJob` |

小规模局部更新低于 `minParallelItems` 时直接执行，避免 Job 调度与 `Complete` 固定开销。
所有本轮发起的 Job 必须在切片结束前完成，保证下一帧高度写入安全。

每个正在构建的字段持有自己的 `Payload / AdjacencyMask / MoveBits` 图快照；Full 写 Candidate，
Local 原地推进 Published。快照使旧 BuildVersion 可以安全完成并发布，不需要因
`HeightRevision` 已前进而作废。

### 5.5 调度优先级

当前实现没有单独的优先级队列或公平游标。每个调度轮次按目标注册顺序遍历所有场，
对每一张正在构建的 Direct / Source 场各推进一片，然后统一 `Complete`。因此：

- 同一阶段的所有活动场共享该阶段的自适应配额；Reset、Dijkstra、BuildForest、Local 配额互相独立；
- 单场配额为对应阶段 `adaptiveQuota / activeFieldCount`；
- Direct 与 Source 在同一轮内并行，不会固定让某一张场独占整帧预算；
- 预算软上限控制“是否追加下一轮”，而不是在 Job 内抢占式中断。

**字段级追赶纪律**：

- 某个字段正在构建时，只延后这个字段的新批次，不得阻塞同一目标的另一张场；
- 构建过程中高度版本继续变化时，不中途 Reset；
- 当前分片构建跑完后，先原子发布该字段固定的 `BuildingVersion`；即使它已经落后于
  `HeightRevision`，这份旧结果仍然是正确版本，不得丢弃；
- 发布后读取保留的高度变化日志，从 `PublishedVersion` 增量追赶当前 `HeightRevision`；
- 追赶若再次被新高度版本超越，同样先发布当前旧版本，再从新的 `PublishedVersion` 继续追赶；
- 直达场与源格场分别记录 Published/Building/GraphVersion，诊断必须能看出是哪一张场落后；
- 已进入构建的字段在同一调度轮统一推进；
- 从积压高度 journal 启动的 Local/Full 预检每次最多启动一个字段，避免同一帧对多个场做
  全图快照、失效收集和边界识别；
- `PlanHeightFieldChanges` 的发布窗口规划仍会遍历全部场，但只做轻量决策；真正的单场准备
  成本取决于失效规模和 Source 元数据刷新。

### 5.6 候选缓冲增量同步

当前没有维护 `TouchedCells` 增量页。

- Full 首次开始或排队时，为字段复制一份完整图快照；
- Local 开始前也复制当前完整图快照，随后直接在 Published 上失效、播种和推进；
- 双缓冲只用于 Full 的 Candidate/Published 隔离；
- 图快照复制是 O(CellCount)，当前单次约 0.27～0.37ms，已纳入高度准备成本；
- 还没有实现按页或按 touched cell 的图快照同步。

如果后续目标数量显著增加，优先考虑减少或切分这份整图快照复制；当前 7 张场、45 万格的实测
结果未构成明显 PlayerLoop 压力。

### 5.7 当前 Local / Full 决策

`PlanHeightFieldChanges` 是高度变化的发布窗口规划入口：

```text
OnHeightCellChanged
    → dirtyColumns / dirtyCells + 高度变化 journal
    → 0.5s 发布点 CollectAffectedCells
    → 邻列闭包 + 跨格落上游走廊
    → 对全部 Direct / Source 场做当前状态和失效规模判断
    → 启动 Local / Full，或在已有构建时 Deferred
```

当前不是完整的 `FlowImpactEstimate` 成本系统，而是精确失效子树 + 硬上限：

- 受影响格超过 `maxLocalAffectedCellRatio` 时，该批次不进入 Local；
- Local 先用依赖森林收集精确失效集合；超过 `maxLocalNodes` 直接放弃并转 Full；
- 未超限时并行识别精确边界，再原地清理、播种和推进下降传播；
- Direct 目标换根另有 `maxTargetRelocationNodes` 上限；
- Source 主场始终以 `SourceData.Seeds` 为固定候选根集合；`BothEndsMoveable` 下再按当前
  `moveBits` 过滤，`LandingMoveableOnly` 保留源格作为导出起点；
- 变化命中源格及其外一圈时使用有界 Local，只在本次受影响窗口内失效和重接边界；
- 源格窗口之外的地形变化继续使用完整依赖森林 Local；
- 同一批次同时包含窗口内外变化时，保守使用完整 Local；`BothEndsMoveable` 下源根
  可能因 `moveBits` 失效，也不走窗口有界传播；
- 源格优先级和交接策略独立刷新，不触发 Source 主场 `Full(Goals)`；
- 进入 Local 后不因队列变长中途改 Full。

发布窗口列表本身不是热点：当前实测每个窗口平均约 100 个受影响格、8 个场，正常的
`phase=publish` 规划中位数约 0.095ms。较大成本来自某个场当场执行的 Local 准备，例如
3 万多失效节点的边界识别、原地清理和播种。

### 5.8 启动发布与加载屏障

启动时，8 张场先在 `Awake` 以当时的 `HeightRevision` 固定快照执行分片 Full。初始构建耗时
期间仍可能有尸体或其他高度写入，因此完整构建只能保证其排队时的快照版本，不能自动包含
构建期间新产生的版本。

各字段完成初始 Full 后先发布该固定旧版本，再由高度变化 journal 从
`PublishedVersion` 增量追赶当前 `HeightRevision`。这段过程称为“启动追赶”，并不表示
初始化失败：

```text
Awake:
    所有字段以 H_start 快照排队 Full

初始 Full 期间:
    HeightRevision 继续推进
    Published 尚不可消费或仍为更旧版本

首个完整版本发布:
    消费端已经可以读取自洽的旧版本

启动追赶:
    各字段按 journal 追到当前 HeightRevision
```

正式进入 GameScene 时增加加载屏障：只有满足以下条件后才允许玩家进入和 AI 开始消费流场：

- 所有 Direct / Source 场均已有 Published 版本；
- 所有场 `GraphVersion == HeightRevision`；
- 没有 Building 场、待处理目标版本、目标脏标记或待处理 Source 配置；
- Source 候选策略已经随对应 Source 场版本发布，`SourcePolicyDirty == false`。

该条件与 `FlowFieldService.IsReady` 的判定保持一致。加载屏障用于隐藏初始 Full 和启动追赶
延迟；运行期仍保持旧 `Published` 可读、后台分片追赶的设计。

---

## 6. 增量更新流水线

### 6.1 更新量压缩

在进入任何搜索前依次过滤：

1. **量化过滤**：`ApplyDeltaY` 的定点高度没有变化 ⇒ 不记。
2. **列去重**：同一发布窗口内同一列只处理一次。
3. **拓扑过滤**：邻接位与相关 `moveBits` 均未变化，且不涉及目标/源格元数据 ⇒ 零搜索。
4. **场相关性过滤**：直达场忽略与目标格无关的源权重变化；源格场忽略无源格的纯拓扑外变化。
5. **子树压缩**：删边只失效依赖该边的子树，不全图标记。
6. **逻辑转移压缩**：按 `adjMask` 位移迭代，不构造邻接列表。
7. **冷场惰性**：没有消费者的源格场只记账，不抢占热场预算。
8. **调试场隔离**：两套源优先级对照只在 Debug/Tester 开启。

### 6.2 更新场源元数据

每个时间片开始时只做一次：

- 重新解析直达目标格；
- 检查源格几何身份是否仍有效；
- 用当前 `moveBits` 决定哪些源格可作为活动种子；
- 重新计算源格高度、到固定边缘带距离和优先级；
- 重新标记每个源格是否能连通边缘带，并推导当前终止源格；
- Source 主场候选根集合保持为全部固定源格，不随连通阶段或优先级切换；
- 源格优先级交接路径只保存在独立策略层，不写入 Source 主场；
- 当前没有任何可移动活动源格时，将场标记为 `NoSource`，不发一张全 `-1` 的伪有效场。

源格“身份冻结”不等于“种子永远启用”：

- `BothEndsMoveable`：当前不可站立 ⇒ 暂不作为 Dijkstra 种子；
- `LandingMoveableOnly`：源格身份仍是有效导出起点，即使当前格无净空，也允许枚举到可站立落点；
- 同一通行规则同时作用于 Source 外场、源格交接 BFS 和 source-to-edge BFS；
- 填高后重新可站立 ⇒ 在 `BothEndsMoveable` 下自动恢复为种子；
- 源格身份来自 Awake 固定集合，运行期不会因为源格变高、变矮或暂时不可站而移除；
- 源格排名变化只重建有界交接策略，不重建 Source 主场根集合；
- 命中源格本身的 Local 不跨出“源格 + 外一圈”窗口继续失效下游依赖树；
- 边缘格在 Source 场查询中始终视为终止，不允许 Source 场从边缘格反向导航；
- 当前场景运行期不改静态槽位，因此不设计“源格身份重定位”路径。

### 6.3 失效阶段

对每个 `DirtyOrigin` 和 `ChangedDestination`：

1. 验证其当前 `NextCell` 对应的逻辑转移；
2. 若目标格不可移动、边已删除、跨格走廊失效或源根失效，则固定该格为不可达；
3. 源格窗口 Local 只沿本次 `affectedCells` 内的依赖边扩展，禁止跨出窗口吞掉整片吸附区；
4. 普通外层地形 Local 通过依赖森林把所有 `Next` 链经过它的节点加入 `InvalidNodes`；
5. 从旧父节点的兄弟链摘除；
6. 将 `RouteCost` 置 `INF`、`NextCell` 置 `-1`；
7. 源格重新成为根前必须先 `DetachChild`，不能只把 `NextCell` 改为 `-1`；
8. 子链遍历带访问代次检测；发现重复节点立即拒绝 Local，由分片 Full 重建森林；
9. 若森林链接与 `NextCell` 不一致，标记该场需要 `BuildForest`，必要时升级全量重建。

失效阶段允许跨帧推进，但 `Candidate` 不发布，因此消费端不会看到半失效方向。

### 6.4 代价下降阶段

新增边、格重新可站、源种子变便宜等情况：

1. 对每个受影响原点枚举当前逻辑出边；
2. 若 `cost[next] + 1 < cost[origin]`，更新 `next/cost`；
3. 把改进节点入队；
4. 出队后扫描反向边，递归松弛所有能到达它的前驱；
5. 源种子自身变便宜时，只把该源入队，不在依赖森林上批量减代价；
6. 处理完降代方向后，才进入失效区域修复。

直接场使用 FIFO；源格场使用以 `RouteCost` 为键的单调堆。所有堆项带 generation，
过期项出堆时跳过，避免每次搜索整表清零。

### 6.5 失效区域修复

对失效集合中的格：

1. 若它是当前有效源，直接以种子代价恢复；
2. 否则检查它的逻辑出边，找到连向仍有效格的候选；
3. 从这些边界建立多源搜索；
4. 只在失效集合内扩散，避免把未受影响的全图重新访问；
5. 搜索结束后仍未赋值的格保持不可达；
6. 所有 `next` 发生变化的节点更新依赖森林位置。

Local / Full 的选择已经在 §5.7 的失效规模检查中锁定。进入阶段后，不再根据实际队列增长
改选全量；它只按当前计划继续分片完成。若发现森林与 `NextCell` 不一致、出现环或达到
故障保护上限，则中止候选、保持旧场并报告状态错误，不当成正常成本切换。

### 6.6 全量重建兜底

触发条件：

- 首次建场；
- 依赖森林损坏；
- §5.7 前检因失效规模或预计工作量选择 Full；
- 目标一次性跨越很远区域，导致直达场旧依赖子树整体失效；
- 对拍检测到候选场不满足不变量。

全量重建按帧切片：

```text
Reset
    → Seed
    → Dijkstra
    → BuildForest
    → SwapBuffers
    → 从构建开始快照追赶到当前 HeightRevision
```

构建期间 `Published` 继续服务。高度场仍可产生新变化，这些变化进入 journal；基础构建结束后
先发布固定快照，再从 `GraphVersion` 做后续增量追赶。

因此不存在“某帧一口气做完整场”的路径。当前 0.75ms 配置下，45 万格 Direct Full 的实测
墙钟发布周期约为 0.45～0.62 秒；总工作被拆到数百帧。

### 6.7 提交

只有以下条件全部满足才交换：

- 所有失效已处理；
- 搜索队列为空；
- 候选场完成自身固定图快照和固定目标快照；
- 每个已达格的 `NextCell` 转移在该快照中合法；
- 依赖森林与 `NextCell` 一致；
- Full 的 Candidate 已完成，或 Local 队列已经清空。

提交时交换 Full 缓冲视图或完成原地 Local 更新，并记录固定图版本、固定目标版本、处理节点数、
失效子树规模和实际发布延迟。Published 落后于最新高度/目标时继续追赶，不阻止旧快照先发布。

### 6.8 动态目标换根规则（实现保留，当前不作为默认策略）

目标格变化不能直接复用“脏边 + 失效依赖子树”的普通局部路径：旧目标是直达场森林的根，
按普通子树失效会把整个可达区域都算进去。直达场换根使用独立的局部流程，目标移动仍只修改
Published，不触碰 Source 场。

> **当前定稿结论：移动目标不继续追求局部换根。** §6.8.1–§6.8.5 保留为可证明正确的
> 候选/兜底实现；大型开放场命中预算时采用分片 Full。0.75ms 预算下该延迟已满足当前
> 大方向导航需求，末端精度交给视觉追踪与避障后处理。

#### 6.8.1 前置条件

开始换根前必须满足：

1. `Published` 已存在且处于 `Ready`；
2. 当前图版本已追平活动高度图版本；
3. 新目标在该体型下可移动；
4. 新目标在旧直达场中有有限 `RouteCost`，即可沿旧 `NextCell` 链走到旧目标；
5. 依赖森林与 `NextCell` 一致。

任一条件不满足时不做目标局部修补，按分片全量重建兜底。目标从不可达组件跨到另一组件、
旧场处于 NoTarget、森林损坏或图版本落后都属于全量路径。

#### 6.8.2 可复用子树

设旧目标为 `oldGoal`，新目标为 `newGoal`，`L = oldRouteCost[newGoal]`。旧场中所有路径
经过 `newGoal` 的节点，恰好组成依赖森林里以 `newGoal` 为根的子树。

对这棵子树：

```text
NextCell  保持不变
RouteCost newCost = oldCost - L
SourceCell = newGoal
```

`newGoal` 自身从旧父节点摘下并令 `NextCell = -1`，成为新根。

这段复用对当前有向转移同样成立：若子树内某节点到 `newGoal` 存在更短路线，则把该路线接到
旧场已有的 `newGoal → ... → oldGoal` 路径上，会得到比旧 `RouteCost` 更短的旧目标路线，
违背旧场最短路不变量。

#### 6.8.3 其余区域修复

1. 从 `oldGoal` 沿依赖森林遍历，跳过 `newGoal` 子树；其余节点是本轮的待失效集合。
2. 可复用子树与待失效集合的节点总数超过预算时，在任何数组被修改前直接锁定分片全量，
   不能先改一半再切换。
3. 未超预算时，把待失效节点的 `RouteCost / NextCell / SourceCell` 清为无效并摘出森林。
4. 把可复用子树全部压入局部堆。这些节点代价已经最终确定；Burst 松弛以内核不会改写它们，
   但会从其反向边找到待失效区域边界。
5. 复用现有反向松弛内核向待失效集合传播；可复用子树的方向不重新选择。
6. 队列为空后校验森林、转移和版本，再推进 `PublishedTargetVersion`。

局部修复的边界通过 Burst 边界识别 Job 精确求得：先用失效位图标记整个失效集合，再并行检查
失效格的当前逻辑出边；只有能到达仍有效可达格的失效格才进入边界集合。主线程的
`TrySeedCellFromOutgoing` 只处理受影响边和该边界集合，不再遍历整个失效集合。

这里不采用“以目标为中心固定半径”的近似修补。固定半径无法保证迷宫、坡道和跨格落的影响
范围，会发布指向旧目标的非法路线。正确做法是“复用可证明正确的子树，其余部分按预算重算，
超出预算转全量”。

#### 6.8.4 与高度变化合批

同一发布窗口同时存在高度与目标变化时，按以下顺序执行：

```text
先用 AppliedTargetCell 对高度图变化做局部追赶
    → 若高度追赶尚未完成，保持 DesiredTargetCell 等待
    → 高度图追平后，用当前图执行目标换根
    → 任一阶段失败或工作量超预算，整张直达场转分片全量
```

目标换根构建期间又收到新的 Desired 目标时，只覆盖最新 Desired 和版本；当前换根先完成并
发布，再追赶最新目标。不得中断当前换根后原地改种子。

#### 6.8.5 不变量与诊断

换根完成必须满足：

- 新根 `NextCell = -1`、`RouteCost = 0`；
- 可复用子树每个节点仍能沿 `NextCell` 到达新根；
- 所有仍可达节点的转移在当前图中合法；
- 依赖森林与 `NextCell` 一致且无环；
- `PublishedGraphVersion` 追平高度图版本，`PublishedTargetVersion` 等于本次应用版本；
- EdgeIngress 的 `PublishedGraphVersion` 与成员不受目标移动影响。

诊断至少记录：旧/新目标格、旧 `L`、复用子树节点数、待失效节点数、局部/全量决策、实际
松弛节点数，以及发布时最新 Desired 是否已再次领先。

#### 6.8.6 目标移动局部化的未决问题（2026-10-26）

**问题本质：目标移动不等于中间路径改变。**

- 高度场删边、增边只影响必须经过该边的依赖子树，因此普通局部更新的影响范围有明确图依赖；
- 目标移动改变的是整张反向最短路场的终点。旧目标森林几乎全部节点都以旧目标为最终根，
  新目标即使只移动一格，也可能改变大范围节点的距离和第一跳选择；
- “复用新目标旧路径上的子树”能证明这部分节点可以保留，但它不能限制**补集**的大小。
  在开放场中，新目标子树可能只有几十或几千个节点，其余区域仍可能有数万节点；
- 因此，“正确复用了一部分节点”不能等同于“这次更新是局部的”。

实测证据（同一张 Direct 场、`H=0`，`maxTargetRelocationNodes = 8192`）：

| 目标版本 | 旧目标 → 新目标 | 可复用节点 | 截至预算已扫描的待失效节点 | 决策 |
| --- | --- | ---: | ---: | --- |
| v10 | 25792 → 26616 | 53 | 8139 | Full |
| v11 | 26616 → 26624 | 1285 | 6907 | Full |
| v12 | 26624 → 26632 | 1179 | 7013 | Full |

三次都命中 `reused + invalid = cap`，日志原因为 `remaining-region-over-budget`。其中
`invalid` 只是扫描到上限时的数量，真实补集更大。与此同时 Direct 路径长度 `16 → 14 → 12`
正常更新，说明结果发布正确，失败的是“局部化”目标，不是目标提交或图可达性。

**结论：不能通过提高 cap 解决此问题。** 提高 `maxTargetRelocationNodes` 只会让主线程或
预检遍历更多节点；只要算法仍要求处理整张场的补集，大型开放地图就无法做到真正的局部更新。

局部化设计至少要同时回答以下问题：

1. 如何在不先扫描全图的前提下，确定目标移动真正可能影响的方向集合；
2. 局部修补后的边界如何与旧场拼接，且不产生回头、环、非法边或吸回旧目标；
3. 跨越桥、坡道、关卡瓶颈和连通区域时，何时必须升级为全量；
4. 场外区域允许保留多久、允许多少绕路误差，是否只要求 `NextCell` 大方向正确而不要求
   全局 `RouteCost` 精确；
5. 如何用全量重建对拍，量化“寻路大体效果没有明显变差”。

候选方向（均未定案，不得提前写成契约）：

| 方向 | 基本想法 | 主要风险 |
| --- | --- | --- |
| 区域锚点 | 目标在粗区域/格块内移动时不换种子；跨区域才更新到区域锚点 | 区域内终点精度下降；区域边界和跨层判定 |
| 影响域修补 | 只更新目标附近及一个过渡环，边界接入旧有效场 | 开放地形成立不代表迷宫成立；边界可能吸回旧目标 |
| 关口/Portal 分解 | 预计算区域或关键关口之间的宏观连接，近目标只更新局部场 | 关卡作者成本、数据量、跨层与动态高度维护 |
| 精确动态最短路树 | 使用真正的增量 SSSP / 根迁移算法 | 实现和验证成本高，最坏情况仍可能影响全图 |

无论选哪种方向，验收至少要包含：

- 局部场与同图全量重建对拍；
- 可达性不能出现假不可达，所有可达格 `NextCell` 必须指向合法边；
- 无环、无吸回旧目标、边界无方向抖动；
- 统计路径长度偏差、方向改变格占比和单位平均绕路；
- 只有在这些指标通过后，才允许把该策略称为“局部更新”；
- 进入新连通区域、目标跨槽层或关键拓扑变化时仍保留全量兜底。

在此之前：

- 当前 §6.8 子树复用方案只保留为**正确的候选/兜底规则**；
- 大型场命中预算时继续走分片全量；
- 不根据单次 `path` 变短来证明局部路径不存在质量问题；
- 不通过简单抬高 `maxTargetRelocationNodes` 宣称完成优化。

**当前交付决策（2026-10-26）**

- `commitRingRadius = 2`，目标位置只在离开死区、跨槽层、高度差超阈值或失效恢复时提交；
- 目标 Full 保持固定目标快照，构建期间的新提交 latest-wins；
- 0.75ms 预算实测 Full 发布延迟约 0.54～0.62 秒，发布时通常只落后 0～1 个提交版本；
- 当前接受该延迟，不再为移动目标实现固定半径近似或复杂增量 SSSP；
- 视觉追踪、转向抖动和末段避障均由怪物消费/后处理层处理，现已完成接入。

---

## 7. 两种源格优先级

边缘带与源格在场景 `Awake` 时按 Tester 当前扫圈方式一次性确定，运行期不重扫、不重定位、
不刷新成员。流场层只接收标准化后的固定 `SourceSeed`：

`FlowSourceProvider` 只提供 Awake 初始化与只读枚举，不提供运行期 Refresh / Relocate API。

方向限制是**整条边缘带共用的一个搜索梯形**，不是每个边缘格各自一个扇区：

```text
base     = edgeFrom → edgeTo
forward  = WorldDirection / EdgeNormalRight / EdgeNormalLeft
side     = forward 的右法线
forwardT = dot(candidate - baseMid, forward)
lateralT = abs(dot(candidate - baseMid, side))
```

候选必须满足：

```text
forwardT >= -halfCellSpacing
lateralT <= baseHalfLength + tan(halfAngle) * max(0, forwardT)
```

因此夹角只改变梯形的两条斜边；15° / 30° 不会因为最近边缘格不同而各自生成不同的
局部扇区，最内圈沿边缘带的候选关系保持稳定。

```text
SourceSeed
    cellId
    rimCell
    rimDistance
    height
    priorityRank
    seedCost
```

### 7.1 EdgeIngress 最近源格主场

正式 EdgeIngress 主场只输出一个 `NextCell`，根集合始终保持为当前活动的全部固定源格：

```text
roots = {
    SourceData.Seeds[i].SourceCell
    | BothEndsMoveable: 当前体型在该格可站立
    | LandingMoveableOnly: 源格身份有效，可从该格枚举可站立落点
}

普通格 → 图中路径最短的活动源格
到达源格 → NextCell = -1
```

全部根代价为 0，普通相邻边与跨格落每步加 1。普通格只走向最近活动源格，源格优先级、
终止源格集合和边缘连通状态都不会改写主场根。

源格之间的优先级交接和边缘入口由独立策略层计算：

```text
当前格
    → Source 主场 → 最近活动源格
    → SourcePolicy → 严格更高优先级源格链 → 终止源格
    → SourceToEdge → 本边缘带的边缘入口
    → Direct 场 → 目标
```

正式导航调用 `TryGetEdgeIngressNext`（通用 `TryGetNext(...Source)` 与其同义）：普通格读取
最近源格主场；进入源格后切换为源格交接与 edge leg 覆盖层；只有到达边缘带入口时才返回
`nextCell=-1`。`TryGetSourceMainNext` 才表示只读最近源格外场，仅供调试和内外分层诊断。

**Source 窗口 Local：** 当高度变化命中某个固定源格或该源格外一圈时，Source 主场取
`affectedCells` 与该一圈的**交集**，只在这个窗口内做失效与边界重接，不沿依赖森林递归到
窗口之外。源格窗口之外的高度变化仍按普通流场增量处理。后续 Dijkstra 的下降传播也使用
同一窗口位图，禁止从窗口边界重新扩散到整片吸附区。这样源格盖印不会把“最终流向该源格”
的整片吸附区一次性失效。只有整批 `affectedCells` 都属于该窗口时才启用这条路径；混合批次
保守退回完整 Local。`BothEndsMoveable` 下源格本身可能因 `moveBits` 失效，也必须走完整
Local，避免窗口外后代继续指向失效源根。

**Source 连通探测的工作区上限：**

```text
BFS 最大列数 = 3R(R+1) + 1
BFS 最大节点数 = BFS 最大列数 × slotCapacity
```

其中 `R = connectedSearchRings`。例如 `R=6, K=4` 时工作区最多约 508 项，不再按全图
453k Cell 分配，也不在每次 BFS 前清空全图数组。访问状态使用紧凑哈希 + generation/touched
重置，只清理本次访问过的槽位。

“寻找更高优先级源格”不是普通地形寻路，不执行 BFS、跨格落或跨圈搜索。源格先筛选六方向
周边源格，按严格更高优先级排序；然后对候选所在方向复用高度场同一个
`LogicalOutgoingCandidate` 内核检查直接出边。合法出边不要求落在候选源格的精确
`SourceCell`，只需落在该候选方向且落点可站立；`connectedSearchRings` 只用于
source-to-edge。若实际落点不是候选 `SourceCell`，交接覆盖层只负责把源格导向该落点；
离开该落点后继续读取同一版本的 Source 主场，不能再从落点直接跳到目标源的后续节点。

外部尸体规划通过 `IsSourceConnectedToEdge(edgeBandId, bodyType, sourceCell)` 判断该固定源格
是否已经存在通往本边缘带的 Source 策略；若已发布策略尚未追平最新高度，则再用当前高度场图
做一次直接 Source→边缘带探测。任一成立即视为已连通，不再生成尸体坡道贡献。

Source 策略缓存只在以下情况失效：

- 受影响格位于某个源格的 `connectedSearchRings` 范围内；
- 受影响格属于边缘带或边缘衔接格集合；
- 源格 priority revision 改变；
- 显式 Source 配置变化。

普通远处高度变化不得把全部 Source 策略版本无条件置为失效。
候选策略与 Source 主场同批提交：Building 期间消费者继续读取上一版策略，只有 Source
主场发布新版本时才切换候选策略，避免混合版本。

Source 主场根集合只在固定源格配置变化时走分片 Full；源格优先级、连通状态和交接路径变化
不构成 `Full(Goals)` 的理由。

### 7.2 源格优先级：只用于交接层

字典序排序键：

```text
1. source height descending
2. rim distance ascending
```

整数加权：

```text
sourcePriorityCost =
    heightDeficitCentimeters * sourceHeightWeight
  + rimDistanceSteps        * sourceRimDistanceWeight
```

整数加权模式只比较 `sourcePriorityCost`；权重和完全相同的源格属于同一档位。
字典序模式依次比较高度和边缘步数；两项都相同的源格属于同一档位。两种模式都不使用
`cellId` 再排名。档位不进入主 Source 场代价，只用于：

1. 判断某个源格是否还能前往严格更高优先级档位；
2. 推导源格交接链、终止源格和是否可继续前往本边缘带。

同档源格之间不建立前后关系，避免等高、同边缘距离的源格横向移动。
若目标档位中有多个可达源格，只在该目标档位内部选择实际路径最短的一个。

### 7.3 源格交接层：严格更高优先级接力

对每个固定源格按优先级档位递推：

```text
if 当前源格可连通边缘带：
    不参与未连通阶段
else:
在当前源格一圈内、存在直接合法转移的源格中，
选择优先级档位更高的最优候选；
若存在，正常走到该源格后继续执行同一规则；
    若不存在，当前源格是终止源格
```

同档源格不互相导航。源格不能像落地单位一样跨多格搜索，因此这里只处理相邻源格的一次
交接；交接链继续建立在下一源格的同规则判断上。

### 7.4 边缘入口段与场切换

交接链末端给出 `sourceExitCell`。仅当该源格能在本边缘带的有界 BFS 内到达边缘入口时：

```text
entryCell = SourceToEdge(edgeBand, bodyType, sourceExitCell)
```

`ConnectionTargets` 是边缘入口候选元数据，不是 Source 主场根集合。到达 `entryCell` 后消费端
切换到 Direct 场。

策略层会把“最近源格之后的交接路径”和“退出源格到边缘入口的 edge leg”合并为消费覆盖层。
`TryGetEdgeIngressNext` 优先读取该覆盖层，再回退到最近源格主场，因此源格节点不会成为
消费终点，唯一正常终点是边缘入口。

调试器分段绘制：青色为查询格到最近源格，紫色为源格优先级交接，绿色为退出源格到边缘入口，
黄色为边缘入口到 Direct 目标。

---

## 8. 消费 API 与新鲜度

目标注册与变化输入：

```text
FlowTargetHandle RegisterTarget(FlowTargetDescriptor descriptor);
void SubmitTargetCell(FlowTargetHandle target, int cellId, int targetVersion);
bool SubmitTargetCell(FlowFieldTargetProvider provider, int cellId, int targetVersion);
void UnregisterTarget(FlowTargetHandle target);
```

注册以真实业务组件上的 `FlowFieldTargetProvider` 为身份来源；身份由 `FlowTargetSO` 下标
解析，`Static / Dynamic` 由具体落地组件类型决定。按 provider 提交时，服务会把同一格子与
版本分发给该 provider 的所有体型场。运行时服务通过
`IReadOnlyList<FlowFieldTargetInfo> RegisteredTargets` 向 AI 开放已成功注册的目标身份、
下标和来源组件；`TargetCatalog` 暴露对应的 `FlowTargetSO` 全量身份表。服务还提供按下标
查询的 `TryGetNext / IsDirectlyReachable` 入口；`TargetIds` 直接转发全量英文 id 列表。

边缘带独立注册，通过 `RegisteredEdgeBands` 暴露 `(EdgeBandId, BodyType)`。每个边缘带
可按体型分别维护一张 EdgeIngress 场，不重复挂在目标上。

建议公开只读查询：

```text
bool TryGetDirectNext(TargetIndex target, BodyTypeId bodyType,
                      int cellId, out int nextCell);
bool TryGetEdgeIngressNext(EdgeBandId edgeBand, BodyTypeId bodyType,
                           int cellId, out int nextCell);
FlowReachability QueryDirectReachability(TargetId target, BodyTypeId bodyType, int cellId);
bool TryGetEdgeEntry(EdgeBandId edgeBand, BodyTypeId bodyType,
                     int currentCell, out int entryCell);
bool EdgeBandCanReachTarget(EdgeBandId edgeBand, BodyTypeId bodyType,
                            TargetIndex target);
bool CanReachTargetViaEdge(EdgeBandId edgeBand, BodyTypeId bodyType,
                           int currentCell, TargetIndex target);
int CopyReachableTargetsForEdge(EdgeBandId edgeBand, BodyTypeId bodyType,
                                List<int> destination);
int CopyReachableTargetsForEdgeEntry(EdgeBandId edgeBand, BodyTypeId bodyType,
                                     int entryCell, List<int> destination);
```

```text
FlowReachability:
    Reachable
    Unreachable
    NoField

FlowFieldStatus:
    PublishedGraphVersion
    BuildingGraphVersion
    AppliedTopologyVersion
    AgeSeconds
    IsPending
    Kind
```

规则：

- 查询只读 `Published` 缓冲；
- `IsPending = true` 表示自发布后又收到了高度或目标/源变化；
- `Published` 仍是完整自洽场，允许短暂过期；
- 没有首次完整场时返回 `NoField`，不能把“尚未建好”误报为“不可达”；
- `TryGetSourceMainNext` 在最近活动源格返回 `nextCell < 0`，它只表达外层最近源格关系；
- 正式 AI 消费使用 `TryGetEdgeIngressNext` / `TryGetNext(...Source)`：普通格走主场，
  源格及交接路径走组合覆盖层；
- `TryGetEdgeIngressNext` 只在边缘入口返回 `nextCell < 0`；源格未找到通往边缘的路线时返回
  `false`，不能把源格误报为正常导航终点；
- `CopyReachableTargetsForEdge` 是“该边缘带是否存在入口可到目标”的粗候选；
- `TryGetEdgeEntry + CanReachTargetViaEdge` 必须用于当前格的实际组合确认；
- 消费端负责把流场方向与末端避障、视线追踪组合；
- 如正在使用的下一格已被当前图判定无效，消费端可降级到追踪 / 等待，不继续执行已知危险边。

---

## 9. 性能预算与验收

### 9.1 硬约束与软预算

- `flowFrameQuotaCapMs` 是软预算：尽量用满；当前片完成后到线或预计下一片超线即停止追加，
  已启动切片允许少量超出；
- 当前正式预算为 `0.75ms`；完整全量建场不得单帧执行；
- 正常 `ApplyDeltaY` 峰值下，旧场必须持续可读；
- 搜索与图更新内核必须 Burst 编译；超过并行阈值的工作必须进入 Jobs，不以主线程逐项循环代替；
- 单帧内发起的 Job 必须在切片结束前完成，确保下一帧高度写入安全；
- 每帧零托管分配、零临时 Native 容器创建；
- 两套源格对照只能存在于 Debug/Tester。
- `Flow.Pressure.*` 的 Stopwatch 值只用于定位阶段和比较相对成本；真实 PlayerLoop CPU
  以 Unity Profiler 为准。

### 9.1.1 2026-10-28 代码审计口径

本项目当前接受的零分配口径是：

- 正式运行时关闭流场诊断日志后，稳定查询/建场路径不主动创建堆对象；
- `new` 结构体视为栈值，不算托管堆分配；
- 首次扩容、日志字符串和 Debug/Tester 分配不纳入稳态零分配要求；
- Native 容器仍必须在初始化阶段创建，不能在每帧临时创建或 Dispose。

局部更新期间 `Published` 允许短暂处于未完全收敛状态，消费端接受该有界滞后；当前项目也
不会在执行流程中对动态目标组件做 Disable/Enable，因此这两项不作为缺陷。

源格交接先由外层筛选并锁定一个更高优先级候选源格；`TryFindDirectOutgoingTowards` 只负责
返回从当前源格迈出的第一个直接相邻导航格。该导航格不需要等于候选源格本身；后续继续由
Source 主场推进。若没有任何合法直接出边，交接才停止。

### 9.2 验收场景与当前覆盖

| 场景 | 检查 |
| --- | --- |
| 0.5 秒内 100 次 `ApplyDeltaY` | 合并后只形成一批；到线后不追加下一片，允许最后一片少量超出 |
| 连续 10 秒持续盖印 | 源格场与直达场均能追上；不会因反复重启而永久饥饿 |
| `publishInterval` 分别设为 0.2 / 0.5 / 1.0 秒 | 只改变封批节奏；切片规则保持一致 |
| `flowFrameQuotaCapMs` 设为低/中/高三档 | 改变每帧追加的切片数量；积压跨帧继续 |
| 同一目标与边缘带两个测试体型 | 生成 2 张 Direct + 2 张 EdgeIngress；`moveBits` 变化只影响对应体型 |
| 一个边缘带服务多个目标 | 只生成一张 `(edgeBand,body)` EdgeIngress，各目标使用自己的 Direct 查询候选 |
| 目标移动 | 只更新对应 Direct；EdgeIngress 版本与路径不变 |
| 具体入口组合 | `TryGetEdgeEntry + CanReachTargetViaEdge` 与逐格 Direct 查询一致 |
| 新增边 / 新可站格 | 局部下降传播；与整图重算结果一致 |
| 删边 / 格变不可站 | 依赖子树正确失效；无非法 `next` |
| 失效集合 5% / 25% / 50% | 前检给出局部 / 局部 / 全量；不发生“做一半再换” |
| 大失效子树触发前检 cap | 在任何 Candidate 格被修改前锁定 Full |
| Local 实际队列略大于预估 | 继续分片完成，不中途改成 Full |
| 预检输入包含多个体型 | 每个 `FieldKey` 独立产生估算与方案 |
| 目标跨格移动 | 只更新直达场；源格集合不变时保留原源格场进度 |
| 动态目标重复提交同一格 | `targetVersion` 更新但零搜索 |
| 动态目标提交新格 | 旧目标种子失效、新种子插入；预检后锁定 Local / Full |
| 移动目标换根超过 8192 节点 | 分片 Full；旧目标持续可读，latest-wins 追赶新目标 |
| 静态目标 | 注册后不产生目标变化批次 |
| 动态目标跨区域移动 | 只更新直达场；Awake 固定源格与源格场成员不变 |
| 运行期高度反复变化 | 源格身份与边缘带成员不重扫，仅活动状态和权重变化 |
| 源格高度变化 | 主场只做源格+外一圈有界 Local；优先级与交接策略独立刷新 |
| 源格外普通高度变化 | 继续使用完整依赖森林 Local，不受源格窗口规则影响 |
| 构建中断 | 构建期间新增变化被追赶；未追平不提交 |
| 初始 Full 期间发生高度变化 | 初始快照发布后从 journal 追到当前 HeightRevision |
| 进入游戏加载屏障 | 所有场追平且无待处理目标/Source 配置后才开放导航 |
| 无拓扑变化的高度修改 | 所有场经过检查但零搜索完成 |
| 强制全量兜底 | 分片完成；到软预算后不追加切片 |

当前已完成的真实场景覆盖：

- Player 以半径 2 提交移动目标，连续跨越多次 Full；0.75ms 预算下平均发布延迟 0.556 秒，
  最大 0.619 秒，发布时最多落后 1 个目标版本。
- 恢复两层语义前的历史日志曾出现 `Full(Goals)`；当前实现不再使用该路径，历史数值不能作为
  当下性能结论。
- 高度发布窗口通常影响约 80～130 个格、遍历 8 张场，普通规划中位数约 0.095ms。
- 大型 `PlatformEdge` Source 局部更新曾处理约 3.6 万个失效节点，精确边界和失效准备明显
  高于普通窗口，但 PlayerLoop Profiler 未出现不可接受尖峰。
- Unity Profiler 未发现由流场造成的 2ms 级持续主线程压力；少量尖峰来自 URP 等其他模块。
- 目标移动 + 连续尸体组合压测中，初始 Full 完成后 Source 配置 Full 为 0；移动目标因
  8192 节点换根上限触发分片 Direct Full。启动 Source 追赶最多滞后 25 个版本，追平后
  稳态通常落后 0～2 个版本。启动延迟由后续进入时加载屏障隐藏。

当前不阻塞交付、但未在 GameScene 完整覆盖的路径：

- 非 0 体型与 `LandingMoveableOnly` 组合；
- 动态目标失效、恢复、跨槽层和同一格重复提交的完整运行时链路；
- 目标 Local 换根的正式运行时使用（当前 GameScene 测试均回退 Full）；
- 怪物 AI 实际逐帧消费、局部更新中的临时不可达处理和避障后处理。

### 9.3 正确性对拍

当前正式运行时不自动为每个批次额外构建一份全量场。已有验证包括：

- `Temp/flow_target_relocation_check.py` 对随机有向图验证目标子树复用、边界查找和回退条件；
- `Temp/flow_local_boundary_check.py` 验证精确边界集合，并保留“只扫失效根会漏边”的反例；
- 多轮 GameScene 压力测试检查 Local / Full 发布、高度版本追赶和目标版本追赶。

原先用于 GameScene 逐格路径观测的临时测试工具已移除；后续若修改 Local 或目标换根算法，
应重新建立同图全量对拍工具，而不是直接沿用历史结论。

后续若修改 Local 或目标换根算法，应重新启用同图全量对拍，比较每格可达性、
`RouteCost`、`NextCell` 合法性、Source 终止条件以及依赖森林一致性。

---

## 10. 计划文件

```text
Assets/Scripts/Scene/Navigation/
├── Runtime/
│   ├── FlowFieldService.cs
│   ├── FlowField.cs
│   ├── FlowFieldSourceBuilder.cs
│   ├── FlowFieldKernels.cs
│   ├── FlowFieldTypes.cs
│   ├── FlowFieldTargetProvider.cs
│   ├── FlowFieldMovingTarget.cs
│   ├── FlowTargetSO.cs
│   └── FlowLog.cs
└── FlowFieldDesign.md
```

`FlowFieldSourceBuilder` 已承接边缘带采样、扫圈、源格身份和两种优先级计算；抽取阶段使用的
临时测试工具已移除。

`ArenaHeightfield` 只新增变更通知与拓扑差异输出，不新增任何高度写入入口。

---

## 11. 实施顺序（已完成）

1. 抽出统一 Burst 转移内核与独立全量构建，并与临时测试工具对拍路径。
2. 建立 `(目标, 体型)` 场键、静止/动态目标输入、双缓冲、直达可达性与源格两种种子模式。
3. 接入 `ApplyDeltaY`、动态目标版本、高度 journal、发布窗口和分阶段自适应配额。
4. 落地字段间并行 Burst Jobs、局部边界并行识别和小批量单线程快速路径。
5. 落地依赖森林、精确失效子树、下降松弛、边界修复和整图快照。
6. 落地分片 Full、构建期间追赶、Local 失效规模上限和移动目标 Full 兜底。
7. 用 Unity Profiler 校准 `publishInterval / flowFrameQuotaCap / phase quotas /
   局部转全量阈值`。

怪物逐帧消费、贴地、避障和视觉追踪移出本文范围。

---

## 12. 当前定稿参数

| 参数 | 当前值 | 说明 |
| --- | --- | --- |
| `publishIntervalSeconds` | 0.5s | 高度/目标封批与发布窗口 |
| `flowFrameQuotaCapMs` | 0.75ms | 当前 PlayerLoop 可接受预算；允许单片少量超出 |
| `initialNodeQuota` | 2048 | Reset/BuildForest 初始配额 |
| `initialFrontierNodeQuota` | 256 | Dijkstra/Local 初始配额 |
| `maxFrontierNodeQuota` | 4096 | Dijkstra/Local 配额上限 |
| `maxNodeQuotaPerFrame` | 65536 | 线性阶段绝对上限 |
| `minParallelItems` | 256 | 小块直接 Burst 调用阈值 |
| `maxLocalAffectedCellRatio` | 0.5 | 超过半图受影响格直接 Full |
| `maxTargetRelocationNodes` | 8192 | 目标局部换根复用+失效上限；命中后 Full |
| `sampleIntervalSeconds` | 0.5s | 动态目标采样间隔 |
| `commitRingRadius` | 2 | 六边形格圈死区；离开半径 2 后提交 |
| `heightDeltaCommitMeters` | 0.5m | 同槽层高度突变提交阈值 |
| `invalidGraceSeconds` | 0.5s | 目标暂时无法解析的宽限 |

---

## 13. 流场外消费模块（已结项）

以下项目已经从流场核心移出，最终状态如下：

| 项 | 当前边界 |
| --- | --- |
| 动态目标移动阈值 / 区域 | 由目标 provider 决定；流场只接收最终 `targetCell` |
| AI 目标选择 | 完全在 AI 侧；流场不合并目标，也不比较多个目标 |
| 静止/动态目标的注册与注销时机 | 外部目标生命周期驱动 |
| 实际目标数量与冷热场策略 | 当前按每 `(目标, 体型)` 建场，不跨目标共享 |
| 怪物消费与 `desiredVelocity` 接线 | 流场输出 `nextCell`，贴地/避障/朝向归怪物侧 |
| 避障后处理 | ORCA / 分离避障把 `nextCell` 转为期望速度后处理；流场不返回路径对象 |
| AI 目标与任务选择 | 选择目标、体型、直达/造坡任务；流场只提供单目标场结果 |
| 尸体投放策略 | 决定谁造坡、投哪里、何时停止；流场只监听最终 `ApplyDeltaY` |

动态目标的 provider 提交策略见 §3.1.1；当前已正式采用“半径 2 锚点提交 + 大场分片 Full”。
精确局部换根实现保留，但不作为当前默认策略，详见 §6.8。后续视觉追踪、转向和避障直接
围绕已发布的 Direct/Source `NextCell` 工作。边缘带、源格集合和“走直达还是走源格”均已定稿。

---

## 14. 当前实现状态（已定稿）

当前代码：

| 文件 | 已实现 |
| --- | --- |
| `Runtime/FlowFieldTypes.cs` | Direct 目标注册、独立 EdgeBand 注册、信息结构、方向与源优先级配置 |
| `Runtime/FlowTargetSO.cs` | 英文、稳定的目标身份列表；provider 以 index 取身份 |
| `Runtime/FlowFieldTargetProvider.cs` | 抽象目标身份、最近面吸附与 `targetCatalog + index` |
| `Runtime/FlowFieldMovingTarget.cs` | 抽象移动目标锚点采样、阈值提交、失效宽限与提交格 Gizmo |
| `Runtime/FlowLog.cs` | 分类文件日志、警告/错误控制台输出与缓冲刷盘 |
| `PlayerEnemyTarget.cs` | 玩家落地目标；继承移动提交器并继续承担受击/反馈 |
| `FixedDefenseEnemyTarget.cs` | 固定防御落地目标；持有 work、转发受击并承担静态寻路身份 |
| `Runtime/FlowFieldSourceBuilder.cs` | Tester 同口径的边缘带采样、首圈/多圈扫描、方向扇区、最近边缘格、两种源优先级与边缘衔接格 |
| `Runtime/FlowField.cs` | 单场双缓冲、Published 查询、分片构建状态、单调下降局部更新、目标换根子树复用 |
| `Runtime/FlowFieldKernels.cs` | Burst 图转移、跨格落、反向 Dijkstra、局部松弛、依赖森林 |
| `Runtime/FlowFieldService.cs` | Direct/EdgeIngress 分离所有权、目标/边缘带列表、可达组合 API、高度更新与动态目标换根调度 |

核心实现：

- 全量构建按 `Reset → Seed → Dijkstra → BuildForest` 分帧执行；
- Direct 与 EdgeIngress 字段的同一阶段可并行 Job；
- Reset、Dijkstra、BuildForest、Local 使用四套独立自适应配额；不再固定 `×8`；
- 批次先通过依赖森林收集失效子树；未超过批预算时原地失效、更新边界并传播下降路线；
- 失效子树超过一半或跨格落依赖无法限定时，预检选择分片全量；
- 动态目标提交只推进 Desired 版本；高度图追平后执行直达场换根。新目标在旧场中可达时，
  复用其旧路线子树、归一化代价，再按预算修复其余区域；超出
  `maxTargetRelocationNodes` 或新目标不可达时转分片全量；
- 目标换根的可复用/待失效集合预检受节点总上限约束；恢复阶段复用已有 Burst 局部松弛 Job
  并跨帧推进，不触碰任何 EdgeIngress 场；
- 当前不继续优化移动目标局部换根；大场稳定回退分片 Full。0.75ms 预算、半径 2 下平均
  发布延迟约 0.556 秒，通常只落后 0～1 个目标版本，已满足大方向导航；
- 目标换根的树遍历与代价归一化保留主线程有界扫描（最多
  `maxTargetRelocationNodes`）；交付性能已通过，不再把该段搬入 Burst / Jobs；
- Source 主场始终以全部固定活动源格为根，普通格只走向最近活动源格；
- 源格优先级只在独立交接层参与，连续接力到严格更高优先级档位，最终得到终止源格；
- 终止源格到本边缘带入口使用有界 BFS，`ConnectionTargets` 不再作为 Source 主场根；
- 源格及外一圈高度变化使用有界 Local，禁止跨窗口递归失效整片吸附区；
- 源格窗口之外的地形变化继续使用普通依赖森林增量；
- 目标增删/移动不会更新任何 EdgeIngress 场；
- 默认 `BothEndsMoveable`；Direct 与 EdgeIngress 各自按体型切换 `LandingMoveableOnly`；
  合法离开方向；
- `transitionRule` 在创建场时读取；Play Mode 中修改后需重新进入 Play，才能应用到已有场；
- `flowFrameQuotaCapMs` 当前实现为软上限：循环尽量用满，单片完成后到线或预计下一片
  超线才停止追加；不按剩余帧数反推配额；
- 高度变化先由 `PlanHeightFieldChanges` 在发布窗口统一规划；高度 journal 积压时，
  `TryStartReadyHeightCatchUps` 每次最多启动一个字段准备；
- `PlanHeightFieldChanges` 的列表遍历本身很轻；主要成本来自命中 Local 后单场的图快照、
  失效收集、边界识别、清理和播种；
- `Flow.Pressure.BuildPhase` / `LocalPhase` / `Build` / `Slice` / `Height` 用于性能定位；
  逐切片明细默认关闭；
- 导航消费、Burst ORCA 与贴地已由怪物侧完成接入，并通过发布包验收。

### 14.1 日志分类与压力口径（2026-10-26）

逐场决策日志默认关闭，压力调试时只开启需要的一类。分类日志与压力日志全部写入
`Temp/FlowFieldDiagnostics.log`，Console 只保留一次文件路径提示、警告和错误。
所有前缀稳定、可按分类搜索；文件行首另带 `frame / t` 时间定位：

| 开关 | 前缀 | 内容 |
| --- | --- | --- |
| `logInitialization` | `[Flow.Init.*]` | 高度场、目标、边缘带注册 |
| `logTargetChanges` | `[Flow.Target]` | 动态目标换根 Local/Full、原因、节点统计 |
| `logHeightUpdates` | `[Flow.Height.*]` | 高度批次规划与逐场追赶决策 |
| `logBuildLifecycle` | `[Flow.Build]` | Full 构建排队/发布 |
| `logPublish` | `[Flow.Publish]` | 场版本原子发布 |
| `logBuildPressure` | `[Flow.Pressure.*]` | 聚合压力；建议默认开启 |
| `logSlicePressure` | `[Flow.Pressure.Slice]` | 单帧切片超过软预算时输出 |
| `FlowFieldMovingTarget.logSubmissions` | `[Flow.Target.Submit]` | 每次移动目标提交，默认关闭 |
| `ArenaHeightfield.logFlushPressure` | `[Flow.Pressure.Heightfield]` | 高度场帧末 Flush 单独计时；默认关闭，聚合压力已含该值 |

`[Flow.Pressure.*]` 的口径：

- `Height phase=publish`：发布窗口的批处理规划；通常只遍历 8 个场、约 100 个受影响格；
- `Height phase=catchup`：journal 积压时单场追赶准备，当前每次最多启动一个字段；
- 开启 `logHeightUpdates` 时，`catchup` 行还会拆出局部更新的
  `invalid / seedChecks / collectMs / copyMs / mutateMs / seedMs`，用于区分失效树遍历、
  整图快照复制、原地清空和边界播种哪一段超预算；
- `Target`：目标换根预检耗时、Local/Full 决策、reuse/invalid 节点数和 cap；
- `Build`：每次 Direct/Source Full 从排队到发布的墙钟延迟、跨帧数、切片数、处理工作项、
  按活跃场均摊的 CPU 近似耗时、最大切片近似耗时和当前节点配额；
- `BuildPhase`：字段阶段切换和超预算切片；逐切片日志默认关闭；
- `LocalPhase`：Local Relax 的真实节点数和剩余 pending；
- `Slice`：一次 `TickBuilds` 的真实切片耗时、含准备/日志/提交的整步耗时和轮数；
- `Heightfield`：高度场同帧邻接/moveBits 重算的独立耗时。

压力日志中的 `work` 是 BuildState 各阶段推进项的和，不是唯一 Cell 数；Reset 和
BuildForest 都是全格扫描，所以它通常明显大于可达节点数。`cpuApproxMs` 在多个字段并行
构建时按活跃字段数均摊，是定位方向用的近似值，不替代 Unity Profiler。

---

## 15. 场景接线

### 15.1 FlowFieldService

1. 在场景中新建一个常驻对象，添加 `FlowFieldService`。
2. `Heightfield` 指向场景里的 `ArenaHeightfield`；留空时会自动查找。
3. 在 `Targets` 列表添加流场条目：
   - `targetSource`：动态目标拖 `PlayerEnemyTarget`，固定防御拖
     `FixedDefenseEnemyTarget`；
   - provider 的 `targetCatalog` 指向
     [FlowTargets.asset](FlowTargets.asset)，`targetIndex` 选择英文身份；
   - 只有需要注册的实例才把 `targetIndex` 从默认 `-1` 改为有效非负下标；
     若 `targetIndex=-1` 的 provider 仍被加入该列表，初始化会报配置错误并跳过；
   - provider 的 `targetPoint` 可指向脚下落点；留空时使用 provider 自己所在 Transform；
   - `bodyType`：该场读取的 `moveBits` 段；
   - `transitionRule`：默认 `BothEndsMoveable`；需要允许无效来源格离开时改为
     `LandingMoveableOnly`；
   - 跨格落参数按 Direct 场需要配置：`fallHopMinDropHeight` 是最终落点相对起点的
     独立最小净落差（默认 1m），`fallHopMaxDistance` 是水平上限。

4. 在 `EdgeBands` 列表独立添加边缘带：
   - `edgeBandId`：稳定英文 id；
   - `bodyType`：该 EdgeIngress 场读取的 `moveBits` 段；
   - `transitionRule` 与独立跨格落参数（最小净落差、水平距离上限）；
   - `edgeFrom` / `edgeTo`、边缘采样与源格扫描参数。

目标 provider 不再提供 `SnapOnlyMove`。统一先吸附最近面；目标标记若落在崖边、墙根等
“几何面存在但该体型不可移动”的格，会再搜索附近最近可移动落点。
5. 同一 `(targetIndex, bodyType)`、`(edgeBandId, bodyType)` 分别只能注册一次。
6. 进入 Play Mode 后，服务在 Awake 初始化目标与边缘带，并分片构建所有 Direct/EdgeIngress。

动态目标由 `PlayerEnemyTarget` 继承的移动提交器自动调用：

```text
flowFields.SubmitTargetCell(this, committedCellId, targetVersion)
```

旧版 `target` Transform 和隐藏字段仍作兼容回退；新注册应只引用 `targetSource`，身份只认
`FlowTargetSO[targetIndex]`。流场不会主动轮询 Transform，也不会实现动态目标的区域阈值。

### 15.2 历史测试工具

流场开发阶段使用的路径可视化探测器和高度场路线测试器已移除。当前流场范围以运行时只读查询
API 为准；后续若需要再次做逐格可视化，可在独立调试分支中按当前 API 重建，不保留在正式工程。

