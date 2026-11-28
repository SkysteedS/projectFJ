# GameFlow 与 LevelFlow 设计文档

> 更新日期：2026-11-23
>
> 状态：当前单局启动、暂停、失败、胜利与关卡事件分发链路已实现；下一个 Scene 使用
> `LoadSceneMode.Single` 加载，目标 Scene 必须自带完整 GameFlow 结构。

关联代码：

- [GameFlowController.cs](GameFlowController.cs)
- [LevelFlowController.cs](LevelFlowController.cs)
- [EnemySpawner.cs](../Enemy/CPU/Runtime/EnemySpawner.cs)
- [EnemySpawner 刷怪器设计文档](../Enemy/CPU/刷怪器-设计文档.md)

---

## 1. 职责边界

两层流程的职责不同：

```text
GameFlowController
└─ 一局游戏从加载到胜利/失败/退出的会话生命周期

LevelFlowController
└─ 一局游戏内部，把唯一字符串事件 ID 分发给 Inspector 配置的 UnityEvent
```

### 1.1 GameFlowController

负责：

- 等待高度场、流场、对象池、怪物 GPU、尸体系统、空间哈希等启动依赖就绪；
- 加载期间锁住玩家输入、刷怪、AI 与导航；
- 控制开始页、暂停页、失败页和胜利页；
- 切换俯瞰相机与玩家相机；
- 在玩家点击开始后恢复游戏系统；
- 激活 `LevelFlowController`；
- 接收 `PlayerDeath` 关卡事件后停用关卡流程并进入失败页；
- 胜利时停用关卡流程并显示胜利页；
- 按下一关 Scene 配置选择进入下一关或退出。

不负责：

- 单个中继器的本地状态；
- 每一段尸潮的具体编排；
- 关卡事件 ID 与 UnityEvent 的映射；
- 选择下一关内容；GameFlow 只负责加载已配置的 Scene。

### 1.2 LevelFlowController

负责：

- 在 `GameFlowController` 开始游戏后才允许外部发起流程请求；
- 对外只暴露一个字符串参数 C# 事件；
- 把固定字符串 ID 转成稳定哈希；
- 按哈希查找 Inspector 中配置的事件槽位；
- 调用该槽位中的单个无参数 `UnityEvent`。

不负责：

- 判断当前游戏是否加载完毕；
- 直接控制玩家、中继器或刷怪器；
- 决定哪个 ID 应该在什么时候触发；
- 跨 Scene 保存关卡进度。

---

## 2. 运行时入口

`GameFlowController` 使用 `DefaultExecutionOrder(-500)`，优先完成引用缓存与启动门禁。

启动顺序：

```text
Scene 加载
  → GameFlowController.Awake()
     ├─ 解析场景依赖
     ├─ 构建开始/暂停/失败/胜利 UI
     ├─ 禁用玩家输入、刷怪器、怪物 AI 与导航
     └─ 显示开始页

  → 等各系统完成初始化
  → GameFlowController 每帧检查启动依赖
  → 全部 ready 后，PLAY 按钮从 Loading 变为可点击

  → 玩家点击 PLAY
  → GameFlowController.BeginGame()
     ├─ 恢复玩家输入与相机
     ├─ 启用刷怪器、怪物 AI 与导航
     ├─ 显示状态 HUD
     ├─ LevelFlowController.Activate()
     └─ 下一帧 Invoke(gameStartEventID)
```

`LevelFlowController.Activate()` 之前：

- `IsActive == false`；
- 所有 `Invoke(id)` 请求被直接忽略；
- 外部系统可以保留引用，但不能真正触发关卡流程。

---

## 3. 单局生命周期

### 3.1 加载阶段

GameFlowController 检查以下依赖：

- `ArenaHeightfield.IsReady`
- `FlowFieldService.IsReady`
- `PoolManager.IsPrewarmed`
- `MonsterGpuStatic.Ready`
- `MonsterGpuRenderer.Ready`
- `CorpseStaticAssets.Ready`
- `CorpseRenderer.Ready`
- `CorpseManager.Ready`
- `EnemyManager.IsReady`
- `SpatialHashManager.IsReady`
- `PlayerData` 存在

任一依赖未就绪时：

- PLAY 按钮保持不可用；
- 缺失项只在内容变化时告警；
- 玩家输入、刷怪与 AI 继续停用。

### 3.2 开始游戏

`BeginGame()` 只在以下条件满足时执行：

```text
loadingReady
且尚未 started
且尚未 lost
且尚未 won
```

成功后：

- `Time.timeScale = 1`；
- 俯瞰相机关闭，玩家相机开启；
- `PlayerInput` 恢复；
- 所有 `EnemySpawner` 恢复；
- `EnemyManager.IgnoreAIInputs = false`；
- `EnemyManager.IgnoreNavigationInputs = false`；
- 状态 HUD 显示；
- `LevelFlowController.Activate()`；
- 关卡流程激活后延迟一帧调用 `gameStartEventID`；
- 开始页淡出。

`LevelFlowController.Activate()` 是同步生效的，因此同一帧调用事件并非不可用。延迟一帧是为了让
`BeginGame()` 同调用栈内启用的输入、刷怪和其他玩法组件先完成 `OnEnable` 与首帧初始化，
保证 `gameStartEventID` 的监听方进入稳定状态。

如果场景没有 `LevelFlowController`：

- 只告警一次；
- 不阻塞游戏启动；
- 本局内不会产生关卡事件分发。

### 3.3 暂停与恢复

暂停：

- `Time.timeScale = 0`；
- 恢复鼠标；
- 禁用玩家输入、刷怪、怪物 AI 与导航；
- 隐藏状态 HUD；
- 显示暂停页。

当前暂停**不会**停用 `LevelFlowController`。暂停期间正常不应有玩法系统发起流程请求；恢复游戏后流程控制器仍保持原激活状态。

恢复：

- `Time.timeScale = 1`；
- 重新锁鼠标；
- 恢复玩家输入、刷怪、AI 与导航；
- 显示状态 HUD；
- 隐藏暂停页。

### 3.4 失败

玩家生命首次从正数降到 0 时，`PlayerData` 分发固定事件 `PlayerDeath`，
再由场景内 `LevelFlowController` 的 UnityEvent 调用公开的
`GameFlowController.ShowLoss()`：

```text
伤害来源
  → PlayerData.ApplyDamage()
  → 生命首次归零
  → LevelFlowController.Invoke("PlayerDeath")
  → GameFlowController.ShowLoss()
```

`ShowLoss()` 是公开无参数方法，可直接配置到 Inspector。GameFlow 仍保留
`Health <= 0` 的每帧兜底检查，仅用于事件漏配或 `LevelFlowController`
未激活时避免游戏卡住；正常死亡主路径统一经过 LevelFlow。

进入失败页后：

- `Time.timeScale = 0`；
- 恢复鼠标；
- 禁用玩家输入、刷怪、怪物 AI 与导航；
- 隐藏状态 HUD；
- `LevelFlowController.Deactivate()`；
- 显示失败页。

失败后不再接受新的关卡流程请求。

### 3.5 胜利与下一关

`GameFlowController.ShowWin()` 是公开无参数方法，可直接挂到 `LevelFlowController`
对应 UnityEvent 的监听列表中。

进入胜利页后：

- `won = true`；
- `Time.timeScale = 0`；
- 恢复鼠标；
- 禁用玩家输入、刷怪、怪物 AI 与导航；
- 隐藏状态 HUD；
- `LevelFlowController.Deactivate()`；
- 显示胜利页。

胜利页按钮规则：

```text
nextLevelSceneAsset 非空且已加入 Build Settings
├─ NEXT LEVEL：加载配置 Scene
└─ EXIT：位于双按钮布局的下方

nextLevelSceneAsset 为空或目标未加入 Build Settings
└─ EXIT：隐藏 Next Level，并移动到单按钮居中位置
```

点击 Next Level：

```csharp
int buildIndex = SceneUtility.GetBuildIndexByScenePath(nextLevelScenePath);
SceneManager.LoadScene(buildIndex, LoadSceneMode.Single);
```

编辑器中的 `nextLevelSceneAsset` 用于拖入 `SceneAsset`，并自动写入运行时
`nextLevelScenePath`。运行时不会按裸 Scene 名查找，而是先校验目标路径确实存在于 Build Settings，
再按 Build Index 加载。

目标 Scene 必须自行包含完整的 GameFlow 结构：

- `GameFlowController`
- `LevelFlowController`
- 玩家、相机、场景依赖和 UI 初始化配置

当前设计不跨 Scene 携带玩家、中继器或关卡运行状态。

### 3.6 退出

编辑器内停止 Play Mode；构建中调用 `Application.Quit()`。

---

## 4. LevelFlow 事件分发

### 4.1 唯一外部事件

`LevelFlowController` 只暴露一个 C# 事件：

```csharp
public event Action<string> FlowRequested;
```

外部流程输入也必须通过唯一入口：

```csharp
public void Invoke(string id);
```

内部在 `Awake()` 中订阅 `FlowRequested`，因此调用链是：

```text
other systems
  → LevelFlowController.Invoke(id)
  → FlowRequested.Invoke(id)
  → LevelFlowController.DispatchRequestedEvent(id)
  → Inspector 中对应 UnityEvent.Invoke()
```

### 4.2 固定字符串 ID

ID 不能只表达时机，还必须表达对象。例如：

```text
relay_01.energy_taken
relay_01.energy_deposited
relay_02.energy_taken
relay_02.energy_deposited
```

不能把所有中继器的“存能完成”都映射到同一个 `energy_deposited`。

推荐命名：

```text
<对象类型>_<实例编号>.<时机>
```

例如：

```text
relay_01.energy_deposited
relay_01.charge_completed
relay_01.destroyed
```

### 4.3 Inspector 配置

每个 `LevelFlowEventBinding` 包含：

```text
string eventId
UnityEvent unityEvent
```

配置形式：

```text
eventBindings
├─ Element 0
│  ├─ Event Id: relay_01.energy_deposited
│  └─ Unity Event
│     ├─ Inspector 监听 A
│     ├─ Inspector 监听 B
│     └─ Inspector 监听 C
└─ Element 1
   ├─ Event Id: relay_01.charge_completed
   └─ Unity Event
```

一个 ID 只对应一个 `UnityEvent`。该 UnityEvent 内部可以配置多个目标方法和固定参数。

### 4.4 哈希映射

启动与 Inspector 校验时，把字符串 ID 转成 32 位 FNV-1a 哈希：

```text
Dictionary<int hash, LevelFlowEventBinding>
```

不使用 `string.GetHashCode()`，因为它不保证跨进程、平台或运行会话稳定。

构建映射时：

- 空字符串跳过；
- 重复字符串 ID 报错并忽略后一个；
- 不同字符串产生相同哈希时报碰撞并忽略后一个。

运行时：

- 重新计算传入 ID 的哈希；
- 用哈希取槽位；
- 再用完整字符串做 `Ordinal` 比较；
- 只有完整字符串一致才调用 UnityEvent。

因此哈希负责快速定位，完整字符串负责最终正确性。

### 4.5 未配置 ID

已激活时调用不存在的 ID：

- 不执行任何 UnityEvent；
- 打印一次 `未配置固定 ID` 告警；
- 不会回退到其他 ID。

### 4.6 刷怪事件接线

刷怪器不使用单一模式参数，而是由两套 Inspector 列表和不同公开入口组成：

```csharp
public void TriggerFixedBatch(int eventIndex);
public void TriggerContinuousSpawn(int eventIndex);
public void StopContinuousSpawn(int eventIndex);
public void StopAllContinuousSpawns();
```

示例：

```text
wave_01.start
  → EnemySpawner.TriggerFixedBatch(0)
  → EnemySpawner.TriggerContinuousSpawn(1)

wave_01.stop
  → EnemySpawner.StopContinuousSpawn(1)
```

一个流程事件可以在同一个 UnityEvent 中挂多个刷怪入口，用于多个位置同时开始刷新。
刷怪配置、持续批数、容量阻塞和 Gizmo 口径见
[刷怪器设计文档](../Enemy/CPU/刷怪器-设计文档.md)。

---

## 5. 调用规则

- 玩法对象只提交事实，例如 `relay_01.energy_deposited`；
- 玩法对象不直接寻找关卡控制器、机枪塔或 HUD；
- `LevelFlowController` 只负责按 ID 分发，不判断流程是否正确；
- Inspector 中的 UnityEvent 可以组合门、刷怪、灯光、HUD、防御塔等反应；
- 核心权威状态仍由发起事件的对象或后续关卡控制器持有，不能依赖 Inspector 监听顺序保存状态。

---

## 6. Scene 与关卡的关系

### 6.1 概念不等价

- **Scene** 是 Unity 的资源单位，包含一组 GameObject、组件、光照和场景设置。
- **关卡** 是玩法设计概念。

一个关卡可以：

- 对应一个 Scene；
- 由主 Scene 加多个 Additive Scene 组成；
- 与多个关卡共用一个 Scene；
- 在一个 Scene 内通过区域、门和状态切换完成多段关卡。

当前 ProjectFJ 的主玩法全部位于 `GameScene`，因此当前实现更接近“一个 Scene 内的一位/一局流程”，而不是跨 Scene 关卡系统。

### 6.2 切换 Scene 不会启动新进程

常规切关使用：

```csharp
SceneManager.LoadScene("Level02", LoadSceneMode.Single);
```

或异步版本：

```csharp
SceneManager.LoadSceneAsync("Level02", LoadSceneMode.Single);
```

这仍然运行在**同一个 Unity 应用进程**中：

- 旧 Scene 的 GameObject 被卸载/销毁；
- 新 Scene 被加载并实例化；
- C# 程序集不会被重新编译；
- `static` 字段和进程级资源状态通常继续存在；
- `DontDestroyOnLoad` 对象可以跨 Scene 保留；
- 应用进程只在退出游戏时结束。

`LoadSceneMode.Single` 会卸载当前 Scene 集；`LoadSceneMode.Additive` 会把新 Scene 叠加在现有 Scene 上。

### 6.3 当前跨关限制

当前代码有三个限制：

1. `GameFlowController` 通过 `RuntimeInitializeOnLoadMethod(AfterSceneLoad)` 中的
   `EnsureInGameScene()` 自动创建。这是应用启动期钩子，不是每次 `LoadScene` 都会重新执行的
   通用 Scene 回调；并且它还要求当前场景名必须为 `GameScene`。
2. `GameFlowController` 没有 `DontDestroyOnLoad`，加载新 Scene 时会随旧 Scene 销毁。
3. `GameFlowController` 在 `Awake()` 中缓存大量场景对象引用；即使直接设为跨 Scene 持久，也不能继续复用旧 Scene 的相机、玩家、池和敌人管理器引用。

当前胜利页会通过 `nextLevelScenePath` 校验 Build Settings 索引，并使用
`LoadSceneMode.Single` 加载下一关。因此下一关
不能假定旧 GameFlow 会自动续接，目标 Scene 必须自带完整流程结构；当前不使用跨 Scene 运行数据。

### 6.4 后续可选结构

#### 方案 A：每个关卡 Scene 都自带 GameFlowController

```text
Level01.unity → GameFlowController + LevelFlowController
Level02.unity → GameFlowController + LevelFlowController
```

优点：

- 改动小；
- 每关生命周期独立；
- 不担心旧引用失效。

缺点：

- 公共 UI、启动检查和配置需要复制；
- 跨关数据必须放进独立持久对象或存档层。

#### 方案 B：持久 Bootstrap + Additive 关卡 Scene

```text
Bootstrap Scene
├─ GameFlowController（持久）
└─ 全局服务

Level01 / Level02 Scene
└─ 关卡内容 + LevelFlowController
```

优点：

- 会话级 UI 与服务只存在一份；
- 适合后续多关连续游玩。

缺点：

- `GameFlowController` 必须在每次加载关卡后重新解析场景引用；
- 需要处理 Additive Scene 加载、卸载和 `LevelFlowController` 重新绑定；
- 首版改动更大。

当前采用方案 A 的基础版本：胜利页加载下一关 Scene，每个关卡 Scene 自行搭建完整结构。
方案 B 的持久 Bootstrap 和跨关数据仍未实现。

---

## 7. 当前状态与待办

| 项目 | 状态 |
|---|---|
| 启动依赖门禁 | 已实现 |
| 开始/暂停/失败/胜利生命周期 | 已实现 |
| 玩家死亡经 LevelFlow 进入失败页 | 已实现 |
| LevelFlow 激活/停用门禁 | 已实现 |
| 唯一字符串事件入口 | 已实现 |
| 字符串稳定哈希与碰撞检查 | 已实现 |
| 固定 ID → 单个 UnityEvent | 已实现 |
| 下一关按钮与 Single Scene 加载 | 已实现 |
| 下一关 Scene 自带完整流程 | 由关卡 Scene 装配负责 |
| 跨 Scene 流程续接 | 未实现，当前不使用 |
| 跨关持久数据 | 未实现 |

