# 怪物导航后处理 · 设计总览

> 状态：**导航后处理主体已落地**（2026-10-30）：流场消费、垂直守卫、末端追踪、
> 世界方向漏斗、追踪 FacingIntent、空间哈希 + Burst ORCA 避障均已接入；进入性能与场景验收阶段。
> ORCA 已增加同路进度优先、连续阻塞最佳努力恢复与同向 1.3× 物理速度余量；动画速度保持基础口径。
> 未接通的 SourceCell 采用等待优先，暂停避障恢复与超速，确保尸体坡道持续形成。
>
> 本文是导航后处理目录的总入口。目标不是重新实现 AI 或流场，而是消费 Utility AI 已选好的
> `EnemyAIPath`，把流场单步方向加工成稳定、可避障、可追踪目标末端的最终期望速度。

## 0. 一句话

```text
CurrentPath（AI 唯一输出）
  → 按 Path 读取对应流场
  → 短窗口漏斗拉直 / 末端追踪
  → 空间哈希 + Burst 的分时 ORCA 半平面避障
  → 速度、加速度与转向后处理
  → DesiredVelocity
  → EnemyProxy 积分
```

## 1. 不可破坏的边界

| # | 契约 |
|---|---|
| 1 | **`CurrentPath` 是导航后处理的唯一高层输入。** 后处理不比较目标、不比较 Edge、不改写 Path，也不因为 Direct 场恰好可达就擅自换路。 |
| 2 | **`TargetIndex` 始终是读取流场的目标身份。** AI 在 Source 格虽然暂停目标评分，但仍保留 Target；导航只消费它，不重新评分。 |
| 3 | **Edge 交接由 AI 完成。** AI 在边缘带格只生成 Direct 候选并写回无 Edge 的 Path；普通格和 Source 格的 Path 形制也由 AI 决定。导航不自行搜索 Edge 或重建交接链。 |
| 4 | `CurrentPath.HasEdge=true` 时读 EdgeIngress 场；`HasEdge=false` 时读该 Target 的 Direct 场。 |
| 5 | 流场消费 / 追踪每帧产出 `SteeringVelocity`；避障低频保存普通模式偏移或追踪模式绝对水平解；只有 `EnemyVelocityComposer` 能合成并写 `DesiredVelocity`。三者都不写 `CurrentPath`、位置、状态机、受击或攻击状态。 |
| 6 | 最终位置积分、`AnimSpeed`、`Velocity` 与 yaw 仍由 `EnemyProxy` 统一完成。A/B 档和 GPU 绘制继续消费现有字段，不增加新的 GPU 布局。 |
| 7 | 静态绕障由高度场上的流场负责；局部避障只处理动态单位。 |
| 8 | “视觉追踪”专指**寻路末端对最终目标的视线追踪**，不是骨骼或头部 LookAt。 |

## 2. 当前下游事实

- `EnemyManager.Update` 当前顺序为
  `ProcessPendingKills → TickAI → TickNavigation → ScanAndDecide → 档位切换 → 攻击距离消费 → 驱动档 A`；
  `EnemyNavigationController` 位于 AI 与代理积分之间，攻击消费者位于积分与档位切换之后。
- `EnemyUtilityAI.DecideForProxy` 已按“边缘带 > Source > 普通格”分流：
  - 边缘带格：`ChooseTargetAndPath(directOnly: true)`，Path 无 Edge；
  - Source 格：保留固定 Edge 与 Target；
  - 普通格：选择 Target 后再选择 Direct / Edge Path。
- `EnemyProxy` 当前把 `DesiredVelocity` 直接作为本帧速度并积分位置，yaw 已按
  `MoveTowardsAngle` 平滑。导航层应先完成速度大小与速度方向的约束，避免代理重复滤波。
- `FlowFieldService` 提供 `TryGetDirectNext`、`TryGetEdgeIngressNext`、目标信息与场版本；
  正式逐单位消费应反复读取单步 `NextCell`，不能对每只怪每帧调用完整路径构建接口。
- `SpatialHashManager` 在 `EnemyManager` 之后按 order 1100 重建。导航避障读取空间哈希时，
  邻居位置是上一帧快照；在 240 FPS 目标下先接受这一帧延迟。

当前代码：

- `IEnemyNavigationController` / `IEnemySourceStallSink` 契约；
- `EnemyNavigationController` 每帧消费 Path，产出 `SteeringVelocity`；
- `EnemyTargetTracker` 在 Direct Path 末端提供第二种 SteeringVelocity 来源和独立 FacingIntent；
- `EnemyFunnelProcessor` 为流场路径低频生成并保存世界空间水平前视方向；
- `EnemyVelocityComposer` 合成持久避障结果并成为唯一速度写入点；
- `EnemyNavigationSettings` ScriptableObject；
- `EnemyNavigationState` / `EnemyAvoidanceState` 保存在定长 `EnemyProxy` 上；
- `EnemyNavigationController` 已挂到 `EnemyManager.prefab`，并由管理器显式调用；
- `EnemySourceStallKillSink` 作为默认外部接收方，收到信号后调用现有 `Kill`。

## 3. 目标流水线

每一帧对每个可移动代理执行以下逻辑；内部用缓存和分时调度跳过不必要工作：

```text
1. 消费 CurrentPath
   ├─ 无 Path：目标速度归零
   ├─ Direct Path：只读 Direct，按普通格处理
   └─ Edge Path：按普通段 / Source 段 / 边缘完成态读取
2. Direct 末端追踪命中：先验证完整 Direct 格链逐段可通行，再做物理视线 Raycast；
   通过后输出水平追踪方向 + 地面坡度前馈与支撑面高度闭合
3. 未追踪：流场下一格方向 + 下一格目标 Y，得到三维 SteeringVelocity
4. 流场路径低频更新 Funnel 世界前视方向；每帧只按配置角速度追随并应用
5. 到期单位通过空间哈希收邻居，Burst ORCA 求解水平避障结果
6. Composer 合成流场/追踪、Funnel 与 Avoidance，做速度大小与加速度约束
7. Direct 追踪命中时独立输出 FacingIntent，EnemyProxy 只负责最终 Yaw 平滑
8. 唯一写点写 DesiredVelocity；EnemyProxy 用速度积分位置
```

**频率边界**：

- 流场消费、追踪选点、SteeringVelocity 与最终合成每帧执行；
- 避障结果按 [03-空间哈希与Burst避障.md](03-空间哈希与Burst避障.md) 的独立计时规则低频更新；
- 避障结果保存在代理导航状态中，未求解帧由 Composer 继续使用有效快照；
- 漏斗只在未追踪的流场路径上刷新；追踪时立即失效。
- 流场水平速度只读下一格方向；垂直速度以下一格世界 Y 为目标独立收敛。
  漏斗只修正水平方向，不处理垂直速度；它保存世界空间前视方向，不保存相对流场单步方向的
  固定夹角，避免跨格后把旧夹角叠加到新的流场基准。
- 当前已实现流场 SteeringVelocity、Direct 末端追踪、短漏斗，以及空间哈希圆形邻域 +
  高度场边界半平面的 Burst ORCA 水平避障。
- 流场与追踪已加入垂直守卫：地面查询从代理根向上抬高 `flowGroundSearchHeight` 后向下采样，
  允许轻微穿过面的根高度向上恢复；吸附结果必须带回实际面高度才建立支撑。水平避障使代理
  真正离开支撑域后才进入下坠状态，直到重新采样到落面。
- `flowRootHeightOffset` 是有符号根高度校准值：正值抬高、负值下沉，供统一修正模型脚底
  锚点偏差；它属于逻辑代理根，会同时影响 A/B 绘制、追踪高度与尸体 Hips，不能当作纯视觉偏移。
- 追踪目标方向作为独立 `FacingIntent` 交给代理；追踪期间根 Yaw 与避障移动方向分离，
  进入/退出均渐变，非追踪时仍由实际速度方向控制。本阶段不做头部 Aim Constraint。

**边缘格双保险**：

- AI 每帧观测格号变化，首次从非边缘格进入边缘格时立即请求重决策，不等普通冷却；
- 若消费端仍看到旧 Edge Path，但当前格已满足 `IsSourceEdgeCell`，则直接用 Path 中的
  `TargetIndex` 读取 Direct 场，不重新选目标或 Edge；
- Edge 交接即使存在一帧 Path 滞后，也不会在边缘入口停一整个决策周期。

## 3.1 Source 格停驻信号

当单位满足以下条件持续超过配置时长：

- 当前 `CurrentPath.HasEdge=true`；
- 当前格属于该 EdgeIngress 的 Source 格；
- 相对停驻锚点的水平位移未达到最小值；

导航层会通过 `IEnemySourceStallSink.OnEnemySourceStall` 向外部发送一次信号。每个停驻周期
最多发送一次；离开 Source 或 Path 改变后重新武装。

导航层不直接调用死亡。外部接收方负责调用现有 `EnemyManager.Kill`。尸体交割包会携带
`SourceCellId` 与 `SourceEdgeBandId`，`CorpseManager` 将 Edge 提示传给坡道规划器。

## 4. 文档索引

| 步骤 | 文档 | 解决的问题 |
|---|---|---|
| 1 | [01-流场任务消费.md](01-流场任务消费.md) | 如何严格按 `CurrentPath` 读取 Direct / Edge 场，并定义失败状态 |
| 2 | [02-末端追踪与漏斗拉直.md](02-末端追踪与漏斗拉直.md) | 末端目标追踪与仅依赖流场走廊的水平方向平滑 |
| 3 | [03-空间哈希与Burst避障.md](03-空间哈希与Burst避障.md) | 避障何时做、如何读空间哈希、如何用 Burst 限邻居与分时求解 |
| 4 | [04-速度与转向平滑.md](04-速度与转向平滑.md) | 加速度、减速度、到达减速、转向与状态门控 |
| 5 | [05-分阶段实施与验收.md](05-分阶段实施与验收.md) | 实施顺序、文件拆分、性能观测与验收场景 |

## 5. 建议代码布局

```text
Enemy/
  NavigationPostProcess/
    README.md
    Runtime/
      IEnemyNavigationController.cs
      EnemyNavigationController.cs
      EnemyNavigationSettings.cs
      EnemyNavigationState.cs
      EnemyVelocityComposer.cs
      EnemyFlowFieldPathReader.cs
      EnemyFunnelProcessor.cs
      EnemyNavigationGeometry.cs
      EnemyNavigationLog.cs
      EnemyTargetTracker.cs
      EnemySourceStallKillSink.cs
      EnemyAvoidanceSolver.cs           // 半平面数据与 Burst ORCA Job
      EnemyNavigationDebug.cs            // 可后置，仅开发期
    data/
      EnemyNavigationSettings.asset     // 已落地
```

`EnemyNavigationSettings` 使用 ScriptableObject，承载所有可调运动与避障参数，支持 Play Mode
实时调参。`EnemyManager` 只新增一个 `MonoBehaviour navSource` 引用和一次 `TickNavigation()`，
不把导航算法塞回管理器。

## 6. 测试开关与文件日志

### 6.1 总开关

`EnemyManager.navigationPipelineEnabled` 是导航接线总开关：

- 关闭时调用 `IEnemyNavigationController.Reset` 清空所有代理导航缓存；
- 当前帧 `DesiredVelocity` 归零，避免禁用后残留运动；
- 重新开启时再次清空缓存，然后从当前 Path 重新接线；
- 与基准用途的 `IgnoreAIInputs` / `IgnoreNavigationInputs` 分开。

### 6.2 分功能开关

`EnemyNavigationController` Inspector：

| 字段 | 作用 |
|---|---|
| `enableFlowConsumption` | 是否读取流场并生成流场 SteeringVelocity |
| `enableTargetTracking` | 是否尝试进入 Direct 末端追踪 |
| `enableFunnelStraightening` | 是否刷新并应用流场漏斗方向修正 |
| `enableAvoidance` | 是否建立并应用动态 ORCA 与边界半平面避障 |
| `enableSourceStallSignal` | 是否上报 Source 停驻牺牲信号 |
| `enableFileLogging` | 是否启用文件日志 |
| `logUnitEvents` | 是否写追踪、漏斗、Source 等状态变化事件 |
| `logUnitDetails` | 是否按间隔写每个存活单位的快照 |

### 6.3 日志位置

文件日志直接写到：

```text
<UnityProject>/Temp/EnemyNavigationDiagnostics.log
```

Player 构建走 `Application.persistentDataPath/Logs/EnemyNavigationDiagnostics.log`。
Console 只输出一次文件路径和警告，不需要手工复制日志。

日志包含：

- `[Nav.Init]`：功能开关与数据资产初始化；
- `[Nav.Switch]`：总开关或分功能开关变化；
- `[Nav.Summary]`：单位数、追踪数、有效漏斗数、Source 数、避障解数 / Blocked 数、
  单帧避障批量、避障耗时、漏斗刷新数、导航 Tick 平均 / 最大耗时；
- `[Nav.Route]`：CurrentPath 的 Target / Direct / Edge 形制切换；
- `[Nav.Tracking]`：追踪进入 / 退出；
- `[Nav.Funnel]`：低频刷新结果与方向角；
- `[Nav.SourceStall]`：源格牺牲信号；
- `[Nav.Unit]`：可选逐单位路径 / 格 / 追踪与朝向混合 / 避障 / 速度快照。
- `[Nav.AI]`：`EnemyUtilityAI.logDecisionDetails` 开启时，
  同步写入完整的评分与路线决策明细。

日志关闭时不会主动格式化消息或打开文件。性能测量时应关闭 `logUnitEvents`、
`logUnitDetails` 和 `enableFileLogging`；开启日志后的 `tickAvgMs` 包含日志格式化开销。

### 6.4 Edge 源格 / 边缘格 Gizmos

`FlowFieldService` Inspector 的“调试 Gizmos”组默认在 Play Mode 的 Scene 视图画出所有已注册
Edge：紫色六边形 = Rim/边缘格，橙色六边形 = Source/源格；并标注 EdgeBandId、体型、rim 数与
source 数。该可视化与单位当前 Path 无关，用于判断单位是否真的站在导航定义的 SourceCell 上，
而不是只看物理位置猜。

`MonsterBenchmark` 的导航 CPU 专项走正式 `EnemyManager.Spawn → AI → Navigation → GPU 提交`
链路，但采样期不写任何导航文件日志。控制器和 AI 通过 `PerformanceProfilingEnabled` 暴露
本帧纳秒计时，benchmark 只在内存中采样，结束后再统一写 CSV。专项的 XZ 候选覆盖整个
高度场并优先筛选相机视锥内位置，最终出生 cell / 可移动性 / 世界 Y 全部来自
`ArenaHeightfield` 与 `MoveBits`，
不得退回物理地面或固定 `Y=0`。CSV 同时记录高度场出生点统计，以及低于面恢复、吸附支撑、
无支撑下落的进入次数，用于区分“测试投放错误”和导航垂直状态机故障。

**稳态分配约束**：

- 每代理状态全部保存在值类型 `EnemyNavigationState`，不创建逐单位对象；
- Funnel 格/点列表按 `funnelSourceSafetyCells + 1` 预留，避障候选列表、邻单位 scratch、
  目标位置缓存均复用；
- ORCA 的 Inputs / Neighbors / Boundaries / Results 按单帧最大求解数 Persistent 预分配；
- 空间哈希查询 NativeList 预留 512 项，覆盖当前 500 单位容量；
- 关闭文件日志时，热路径不构造日志字符串；
- 只允许在容量扩大、Play Mode 参数提高上限或首轮 Burst warm-up 时发生一次性分配。

**不能把当前工作量视为“几乎为零”**：500 个单位每秒执行 12 万次左右单位导航，每单位每帧
至少包含当前格解析、下一格流场查询、目标 Y 垂直计算和 Composer 计算；追踪与漏斗再按各自频率
叠加。它们都是轻量操作，但总量是 O(活跃单位数 × 帧率)，必须用 `tickAvgMs` / `tickMaxMs`
和 Profiler 确认，不能只凭“都是简单计算”下结论。

## 7. 明确不做

- 不在导航层重新选目标或 Edge。
- 不做完整持久化 A* 路径对象。
- 不复制整套 ORCA / RVO2 第三方实现。
- 不为每个单位每帧做完整邻居遍历和完整线性规划。
- 不把静态墙交给局部避障重复处理。
- 不做头部 LookAt、上半身瞄准或额外骨骼混合。
- 不在本阶段修改 GPU 状态数组与绘制提交布局。
