# 03 · 空间哈希与 Burst 避障

> 状态：**空间哈希圆形邻域、独立计时、边界半平面与 Burst ORCA 已落地，并完成 fall-hop
> 邻接优先、低频偏移换向失效和边界下落验收**（2026-10-30）。
>
> 本文定义动态单位避障。静态障碍继续由高度场和流场解决。目标不是移植完整 ORCA/RVO2，
> 而是在 500 单位预算内实现稳定、可调、分时的二维 ORCA 半平面求解。

## 0. 结论

避障不能每帧对每个单位执行完整邻居遍历和完整 ORCA 线性规划。采用四层降本：

1. **避障按时间片执行**，不是所有单位每帧求解；
2. **空间哈希先做邻域粗筛**；
3. **每只单位限制邻居数，只处理最近且有碰撞风险的候选**；
4. **Burst Job 内构造并求解 ORCA 半平面**，主线程只准备输入和消费结果。

单位未执行新避障解时，继续使用上一次有效避障结果。非追踪模式保存
`EnemyAvoidanceState.VelocityOffset`；追踪模式保存绝对 `SolvedPlanarVelocity`，避免旧偏移叠加
到已经变化的追踪方向。二者都不是直接覆盖 DesiredVelocity。

## 1. 动态与静态边界

| 问题 | 负责层 |
|---|---|
| 墙体、高台、空洞、不可跨越高差 | 高度场 / 流场 |
| 尸体坡道导致的连通性变化 | 流场增量更新 |
| 单位之间接近、拥堵、正面相遇 | 本文的动态避障 |
| 位置最终积分与朝向 | `EnemyProxy` |

导航层不额外做静态射线绕障，避免与流场重复。

## 2. 调度策略

### 2.1 正常节拍

每个代理在 `EnemyAvoidanceState` 中保存独立计时器：

```text
if currentTime >= Avoidance.NextSolveTime:
    solve
    NextSolveTime = currentTime +
        avoidanceSolveIntervalSeconds × stableUnitJitter
```

首次使用 `UnitId` 与求解序号生成相位，让不同单位的到期时间自然错开。每帧另设
`maxAvoidanceSolvesPerFrame` 上限；超出的到期单位保持到期状态，在后续帧优先补算。
扫描游标逐帧轮转，避免数组前部单位长期占满批次。

### 2.2 快速跳过

进入 Job 前即可跳过：

- `!CanMove`；
- 无有效 Path；
- 目标速度接近零；
- 当前空间哈希未就绪；
- 上一次邻域检查确认 `avoidanceRadius` 内没有其他单位。

### 2.3 紧急提前

当前版本通过重叠修正和默认独立刷新节拍处理紧急情况。发布包实机未复现持续穿透，
“短时间碰撞预测 → 提前到最近批次”的额外调度 **不做**。

### 2.4 结果有效期

每份避障结果保存：

```text
VelocityOffset              // 非追踪模式
SolvedPlanarVelocity        // 追踪模式：绝对水平解
PrimaryBoundaryNormal
PrimaryBoundaryMinDot
ValidUntil
ConflictLevel
NeighborCount
BoundaryCount
```

超过有效期后结果不再参与合成；Composer 自身的加速度 / 方向约束负责让速度连续回到上游速度。

## 3. 空间哈希读取

### 3.1 当前事实

- `UnitSpatialHash` 已存 `snapshots / cellStart / cellCounts / entryIndices`；
- 快照包含 `UnitId`、`ProxySlotIndex`、位置、速度、身高、半径；
- `SpatialHashManager` 在 `EnemyManager` 之后更新，因此导航读到上一帧邻居快照。

一帧延迟按 240 FPS 目标可接受；设计不得把读取到的槽位跨帧保存。需要代理时使用
`UnitId + ProxySlotIndex` 当帧校验。

### 3.2 Burst 专用只读视图

`UnitSpatialHash.QueryCircle` 使用共享 `lastQueryId` 去重，适合单线程查询，不适合并行 Job
直接调用。当前实现保留主线程串行收集候选；把邻域扫描移入并行 Job 的只读结构扩展 **不做**。
以下结构仅保留为设计备选：

```text
SpatialHashReadView
├─ NativeArray<UnitSpatialSnapshot> Snapshots
├─ NativeArray<int> CellStart
├─ NativeArray<int> CellCounts
├─ NativeArray<int> EntryIndices
├─ originX / originZ / cellSize
├─ cellCountX / cellCountZ
└─ SnapshotCount
```

Job 内部需要使用每执行单位独立去重，不使用共享 query stamp。该视图只在哈希重建完成后有效，
不得跨帧保存。当前实现不依赖该视图。

## 4. Burst 避障输入

只为本帧调度且满足快速条件的单位构建紧凑输入：

```text
EnemyAvoidanceInput
├─ Position
├─ Velocity
├─ PreferredVelocity
├─ Radius
├─ Height
├─ MaxSpeed
├─ TimeHorizon
├─ TargetDistance / InTrackingRange
├─ PathProgress / PathRouteKey / HasPathPriority
├─ SameDirectionSpeedMultiplier
├─ UseBestEffortRecovery / RecoverySide
├─ UsePreferredCloseness
├─ NeighborStart / NeighborCount
└─ BoundaryStart / BoundaryCount
```

`PreferredVelocity` 来自流场消费、末端追踪或漏斗拉直。主线程低频准备同路进度与 PreferredVelocity；
Burst Job 仍不读取 `CurrentPath`，避免接触托管对象和字符串。

## 5. Job 内算法

### 5.1 邻域粗筛

首版 `avoidanceNeighborRadius=3m`。主线程直接调用
`UnitSpatialHash.QueryCircle(center, 3f, results)`，查询结果本身是 AABB 粗筛，因此调用方
还要做精确圆心距离过滤。每个候选再检查：

1. `UnitId == Self` 跳过；
2. XZ 精确圆形距离检查；
3. Y 高度区间重叠检查；
4. 保存邻居目标距离、追踪范围、PreferredVelocity 与局部路径进度，供责任分配。

不能仅因 XZ 相邻就让上下层单位互避。

### 5.2 邻居上限

主线程在固定容量小数组中维护最近的 `MaxNeighbors` 个邻居。默认上限 8。
当前主线程排序键：

```text
XZ distance
UnitId
```

超过上限的邻居直接忽略，并计入诊断计数。这样单单位成本有硬上界。

### 5.3 ORCA 半平面

每个参与求解的邻居生成一条二维约束：

```text
n · v >= b
```

其中 `v` 是被求解单位的水平速度，`n` 是单位二维法线，`b` 由双方位置、相对速度、
合并半径和时间窗计算。上下层单位不生成约束。

几何半平面仍使用标准 ORCA 构造，但标准固定的 `0.5u / 0.5u` 互惠份额改为非对称责任。
同一条 `Target + Edge + Direct/Source` 路线且 PreferredVelocity 同向时，优先比较当前格到路线
终点的剩余成本；前车责任为 0，后车为 1。完全并列时用 `UnitId` 稳定决定队首。

| 双方状态 | 当前单位责任 |
|---|---:|
| 当前单位在追踪范围、邻居不在 | 0 |
| 当前单位不在、邻居在 | 1 |
| 同路且同向，当前单位更接近路线终点 | 0 |
| 同路且同向，当前单位更远离路线终点 | 1 |
| 其他情况 | `dSelf / (dSelf + dNeighbor)` |

`d` 是单位到当前 Path 最终目标的水平距离，因此越接近目标的单位让行责任越小。追踪范围使用与
末端追踪相同的进入/退出距离迟滞，避免边界反复跳变。

非同路单位如果已经重叠，则紧急情况下把责任限制在
`[avoidancePriorityMinimumShare, 1 - avoidancePriorityMinimumShare]`。正常接近时内圈对圈外
仍可完全不承担避障责任，但极端重叠仍保留少量侧移，避免死锁和穿透。同路前后优先关系不受
该最小份额限制，否则队首仍会被迫为后方让行。

重叠时标准 ORCA 的 `1 / overlapTimeStep` 修正可能远大于最大速度，产生不可满足的半平面。
求解前把该分离修正钳制到 `maxSpeed`，再交给正常半平面与速度圆求解，避免已重叠单位直接
落入 `Blocked` 并永久输出零速度。

### 5.4 边界半平面

高度场边界必须参与同一个速度可行域，不能只依赖事后位置钳制。只对当前**实际格**
在该体型下**没有任何可通行落点**的方向生成向内约束。复用
`FlowFieldKernels.HasReachableDirectionForBody`：同时读取 `AdjacencyMask`，
并用 `FlowFieldKernels.TryDirectTransition` 校验两端 `MoveBits` 与 footprint：

- 有台阶但边可达：不能挖掉；
- 有允许下落高度差但边可达：不能挖掉；
- 几何边存在但目标槽对该体型不可移动：必须挖掉；
- 空洞、相邻层不存在、超过 climb/drop、跨格天花板阻塞：才视为不可达方向。

边界基准格必须来自未吸附的实际位置。实际格失效或不可移动时，退回上一有效导航格建立约束；
不能先 `TrySnapNearest` 到附近合法格再建边界，否则真实穿透位置会被掩盖。

若当前 Path 的目标定义允许 fall-hop，则先读取本帧真实 `NextCellId`，再用
`FlowFieldKernels.TryGetLogicalTransitionDirection` 解析这条实际转移的方向。只有**当前路线
确实使用 fall-hop 或向下落差**的那个方向才改用最低速度半平面：

统一转移内核的优先规则是：同方向只要存在普通邻接可达落点，就不生成 fall-hop。这样先走邻接、
邻接确实断掉后才跨格下落，避免已经可以逐格前进时跳过中间地形。

多格 fall-hop 若逐格落点复核失败，再用 `FlowFieldKernels.TryGetCellRayDirection` 从当前格与
`NextCellId` 的轴向坐标解析唯一的射线方向。这里仍然只消费流场已经给出的真实 Next，不枚举
理论旁路；这样可以避免跨两格以上的合法下落被误判成“没有前向”。

最低速度方向获得许可后，若相邻不可达方向的 inward plane 与该方向点积为负，则该 inward
plane 不得再加入本次可行域。六边形格上的合法下落方向位于两条邻边之间，两侧同时 inward 会
把这条唯一合法射线夹成零速；保留它们只适用于没有路线许可的普通边界收缩。

```text
dot(directionToLanding, velocity) >= avoidanceFallHopMinimumSpeed
```

速度不足时宁可等待，也不能以过低水平速度走出边沿落进不可达区域。
不能遍历六个方向并为所有“理论上可落”的旁路都添加最低速度约束，否则多个半平面会互相
压缩可行域，表现为高台边缘直接 `Held` 为零速。

```text
distanceToBoundary = 当前支持域边界到代理中心的距离
safeMargin = radius + avoidanceBoundaryMargin
checkHorizon = max(
    avoidanceBoundaryHorizonSeconds,
    avoidanceResultValiditySeconds)

n · v >= (safeMargin - n · (position - boundaryPoint)) / checkHorizon
```

`n` 指向当前支持域内部。最多保留固定数量（建议 6）的边界半平面，只对靠近边界的单位进入
该分支。边界约束与动态邻居约束一起交给 Burst Job；Job 不解码格字符串，也不做托管查询。

无法满足边界半平面时，不从该候选速度中选解，优先减速或选择完全朝支持域内部的速度。
避障结果不得把代理中心的未来位置推出当前支撑域。

时间窗必须覆盖避障结果的有效期，保证两次低频求解之间，即使继续使用旧偏移也不会越过边界。
结果额外保存最紧的一条主边界半平面；Composer 应用旧偏移时只做一次点积复核和必要钳制，
不需要重新扫描高度场。

普通模式的偏移还必须保存求解时的 `PreferredVelocity`。下一次消费的期望方向与求解方向余弦
低于 `avoidanceOffsetDirectionThreshold` 时，旧偏移立即失效，等待下一轮低频求解；合成后的
水平速度也不得被偏移整体反推（允许比例由 `avoidanceBackwardTolerance` 控制）。否则一次
`Held` 产生的 `-vPref` 会在流场换向后变成实际反向速度，表现为高台边缘“想下去又转回来”。

### 5.5 速度目标

设上游 `PreferredVelocity` 的水平分量为 `vPref`，其目标速度为：

```text
targetSpeed = min(|vPref|, maxSpeed)
```

`vPref` 接近零时直接跳过避障，避免追踪停止阶段被避障重新推走。

避障求解结果还会经过 `avoidanceMinimumSolvedSpeed` 死区：水平速度低于该值时直接归零并视为
等待，默认 `0.2 m/s`。该阈值只作用于避障输出，不修改垂直速度。

可行域包含：

- 所有 ORCA 邻居半平面；
- 所有高度场边界半平面；
- 速度圆 `|v| <= maxSpeed`。

求解目标按模式区分：

**非追踪模式**：

1. 先剔除相对 `vPref` 明显倒退的候选；允许比例由 `avoidanceBackwardTolerance` 控制；
2. 在剩余可行候选内优先选择更大的速度，但绝不超过 `maxSpeed`；
3. 速度大小相同时，使 `v` 与 `vPref` 的夹角最小；
4. 若期望速度被高度场边界挡住，且最佳非零候选的前向分量低于
   `avoidanceBoundaryHoldForwardRatio`，直接选择零速度等待，禁止沿边界左右绕圈；
5. 仍按稳定 `UnitId` 打破平局。

**追踪模式**：

```text
cost(v) = |v - vPref|²
```

直接选择与完整期望速度向量差异最小的可行速度。这样零速度的代价明显低于反向速度，也低于
大角度侧移；目标附近无法安全前进时允许静止等待，不会为了维持速度主动倒退绕行。

追踪模式下求解的是绝对水平速度，并保存为 `EnemyAvoidanceState.SolvedPlanarVelocity`。
有效期内的 Composer 不再把旧偏移叠加到已经变化的追踪方向上。

二维半平面与速度圆构成的可行域是凸集。求解器枚举约束线交点、约束线与速度圆交点，以及
沿原方向达到目标速度的点，逐点做可行性校验后按上述目标选择；这样无需通用 LP 库，也满足
Burst 可移植性。

### 5.6 无可行解

若半平面交点为空或没有有限可行速度：

- 首次阻塞输出零水平避障速度并标记 `Blocked`；
- 连续 `Blocked / Held` 超过 `avoidanceBlockedRecoverySeconds` 后，启用最佳努力恢复：
  静态边界仍是硬约束，动态邻居改为“违反量越小越好”，并在前方左右扇形中选分最高速度；
- 左右侧按 `UnitId` 确定性选择，恢复后保持 `avoidanceRecoveryHoldSeconds`，避免刚脱困又归零；
- 不写出高度场；
- 不修改路径或垂直速度；
- 正常 ORCA 只允许沿 PreferredVelocity 方向将物理速度放大到
  `avoidanceSameDirectionSpeedMultiplier`，默认 `1.3`；横向速度仍受基础 `maxSpeed` 限制。

### 5.7 Source 格等待优先

当单位位于某条 Edge 的 SourceCell，且该具体 SourceCell 尚未接通边缘带时：

- 不进入 ORCA Job，并清除旧避障偏移与恢复状态；
- 导航水平 SteeringVelocity 归零，只保留接地垂直速度；
- 不启用同向超速或最佳努力侧移；
- 继续执行 Source 停驻计时，接通后进入显式释放过渡。

该判断按 `0.2s / HeightRevision` 低频刷新，并可通过
`avoidancePreferSourceWaiting` 关闭。

Source 格属于高密度坡道形成区，不适合作为动态避障工作区：

- 所有 Source 格内都不提交 ORCA 求解，`AvoidanceStrength = 0`；
- Source 未接通时继续由 `SourceNeedsRampContribution` 冻结水平移动；
- Source 已接通时正常执行流场消费，但直接使用流场 / Funnel 结果离开，不叠加避障；
- 如果实体图已连通但正式 Source 场还未发布 `next`，连通探测会缓存通往边缘带的第一步；
  消费端在 `next=-1` 时临时使用该格，正式场发布后立即丢弃临时结果；
- 离开 Source 格时启动 `sourceExitAvoidanceRampSeconds`（默认 `1s`）渐变；
- 渐变期间完整 ORCA 解仍低频计算，但按 `SmoothStep(0, 1)` 权重混入最终速度；
- 渐变结束后 `AvoidanceStrength = 1`，恢复默认 ORCA 行为。

避障强度只混合水平速度；垂直接地与流场路径不受影响。这样既不会在 Source 拥挤区制造
零速死锁，也不会让单位刚离开 Source 就立即被密集队列重新压停。

普通格也可能形成 ORCA 无法处理的死角落。该情况使用强度衰减状态机，而不是继续加码最佳努力解：

```text
连续 Blocked/Held > avoidanceBlockedRecoverySeconds
  → Decaying：ORCA 强度从当前值平滑衰减到 0
  → 混合后速度首次达到 avoidanceMinimumSolvedSpeed
  → Holding：锁定找到速度时的强度，默认保持 1s
  → Restoring：默认再用 1s 从锁定强度恢复到 1
  → Normal
```

- 衰减、保持、恢复都只改变 `AvoidanceStrength`，不修改流场、Funnel 或垂直速度；
- `Decaying` 期间每帧用 `Lerp(vPreferred, vOrca, strength)` 判断是否已经能找到非零速度；
- `Holding` 期间保持同一强度，让单位先离开原始拥挤位置；
- `Restoring` 结束后恢复完整 ORCA；
- Source 格仍强制 `AvoidanceStrength=0`，不会进入该普通格状态机。

## 6. 结果应用

Job 完成后，导航层把结果按 `ProxySlotIndex + UnitId` 校验后写回对应代理的导航状态。

应用顺序：

```text
Flow / Tracking SteeringVelocity（每帧）
  + Funnel.AppliedWorldDirection（低频目标、每帧追随、仅修正水平方向）
  + Avoidance（普通模式 VelocityOffset；追踪模式 SolvedPlanarVelocity）
  → EnemyVelocityComposer
  → 基础 MaxSpeed / 同向 1.3× 上限 / Acceleration / Direction 限制
  → 唯一写点 DesiredVelocity

Tracking FacingIntent（独立）
  → EnemyProxy 最终 Yaw
```

漏斗只写 `EnemyFunnelState.TargetWorldDirection / AppliedWorldDirection`；避障 Job 只写
`EnemyAvoidanceState` 的水平结果，垂直分量恒为零。导航朝向只写 FacingIntent，最终 Yaw 仍由
`EnemyProxy` 统一平滑。三者都不得直接写代理运动状态。
不得跳过 Composer 的速度约束，
否则会出现相邻帧速度跳变。

### 6.1 垂直隔离与坠落守卫

垂直速度始终来自流场消费或末端追踪，不由 ORCA 求解。避障帧必须保留原
`SteeringVelocity.y`。水平避障把单位带离当前支撑面时：

1. 流场格吸附仍可用于恢复寻路格，但不能作为垂直支撑高度；
2. 垂直守卫每帧只认真实 XZ 列 `SampleHeight` 得到的直接支撑面；
3. 没有直接支撑时置 `HasVerticalSupport=false`、`VerticalFallActive=true`，
   期望垂直速度切换为 `-fallTerminalSpeed`，由 Composer 受 `verticalAcceleration` 约束；
4. 下一帧从新的 XZ 位置重新采样；找到更低落面后按该面高度继续向下收敛；
5. 末端追踪没有直接支撑时立即回退流场，不允许在停止距离内把单位悬空冻结；
6. 重新获得直接支撑后清除坠落标记，恢复正常的下一格/坡度高度控制。

## 7. Job 结构建议

```text
BuildAvoidanceInputs（主线程，小集合）
  ├─ UnitSpatialHash.QueryCircle + 精确圆/高度过滤
  ├─ 固定容量最近邻筛选与目标距离优先级
  └─ 当前支撑格六方向边界半平面
  → Schedule IJobParallelFor
       ├─ ORCA 半平面构造
       ├─ 半平面 + 速度圆可行域求解
       └─ 写 AvoidanceResult
  → Complete（同帧使用）
  → ApplyAvoidanceResults
```

如果没有需要求解的单位，不 Schedule、不 Complete。

是否进一步拆成“轻量冲突预筛 Job + 重避障 Job”由实测决定。第一版先保证单个 Burst Job
内完成粗筛和有限候选求解，减少调度次数。

## 8. 性能闸门

当前汇总额外记录：

- `avoidanceBatchMax`：汇总窗口内单帧最大提交单位数；
- `avoidanceAvgMs / avoidanceMaxMs`：避障准备、查询、Burst 调度与结果应用耗时。

避障 NativeArray 按 `maxAvoidanceSolvesPerFrame` 固定预分配，不在批次从 1、2、3……增长时逐次
重建。空间哈希查询缓冲同样预留容量。首轮 Burst 编译和日志初始化属于 warm-up，需要与稳态
尖峰分开判断；控制器在 `Awake` 中执行一次无约束的空 Job，把首轮 Burst 执行成本提前到加载阶段。

稳态不创建新的托管 List / Dictionary / HashSet 条目容器：候选索引、邻单位 scratch、目标位置
缓存都复用；目标缓存容量按少量 Target × BodyType 预留。只有 Play Mode 提高配置上限时才允许
一次性扩容。

必须在 500 单位尸潮场景下测量：

- 每帧参与避障的单位数；
- 平均 / P95 邻居候选数；
- Burst Job 主线程调度与完成等待；
- 避障前后位置重叠数；
- 因超过邻居上限而截断的数量；
- 最大单帧耗时与持续负载。

若超预算，优化顺序为：

1. 降低单帧固定求解预算或延长独立刷新间隔；
2. 降低 `MaxNeighbors`；
3. 缩小预测半径与时间窗；
4. 让冲突预筛先淘汰无风险单位；
5. 最后才考虑更多 Job 拆分。

不能通过关闭高度过滤来换性能，否则上下层单位会互相避让。

## 9. 验收

| 场景 | 期望 |
|---|---|
| 500 单位空旷移动 | 多数单位无近邻时快速跳过，不发生 Job 空转 |
| 两队迎面相遇 | 左右分流稳定，不整队同步摆向同一侧 |
| 密集聚团 | 邻居截断但仍有速度上界，不出现逐帧剧烈反转 |
| 上下两层重叠 XZ | 高度不重叠的单位互不避让 |
| 边缘单位被推向空洞 | 边界半平面限制解，代理中心不越出支撑域 |
| 避障使单位离开高台 | 下一帧真实支撑检测失败，垂直速度转为下坠；落面后继续收敛 |
| 攻击/击飞 | 不写入避障速度，不破坏现有运动控制权 |
| 空间哈希未就绪 | 仅使用原始期望方向和速度约束，不报错 |
