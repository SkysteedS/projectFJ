# benchmark · 怪物单位性能基准

> **最终实机性能口径（2026-11-28）**：Windows x64 发布包，AMD Ryzen 7 9700X + NVIDIA GeForce RTX 5070 Ti，2K 分辨率；稳定运行时 CPU 帧时间约 **5 ms**，GPU 帧时间约 **2.5 ms**。
>
> 本目录其余数据是用于拆成本和验证绘制链路的模块级历史基准，不与最终整帧口径混用。

## 这里有什么

| 路径 | 性质 |
|---|---|
| `Runtime/MonsterBenchmark.cs` | 基准驱动器：**① 档位扫描**（档 A 的每单位边际成本）+ **② 剥离实验**（`Full` / `NoSkinnedMesh` / `NoAnimator` / `Neither` 四档，拆档 A 的成本归属）+ **③ GPU 绘制（走管理器）** |
| `Runtime/MonsterBenchmarkSettings.cs` / `data/MonsterBenchmarkSettings.asset` | 参数资产（ScriptableObject）：档位、预热 / 采样时长、投放布局、布娃娃压力、③ 的档位与对比开关 |
| `Editor/MonsterBenchmarkSetup.cs` | 菜单 **`CustomTool / Enemy / 基准测试 / ① 布置基准测试台（当前场景）`**：把驱动器摆进场景，并自动接线 `MonsterGpuStatic` / `MonsterGpuRenderer` / `EnemyManager` |

结果落盘到工程根 `Temp/BenchmarkResults/`（CSV，含 pivot 宽表），同时打一份汇总到 Console。
**这是临时产物**：按 AGENTS.md 的约定一律进 `Temp/`（`projectFJ/Temp/` 不进版本库；⚠ Unity 打开工程时可能清空它，
要留档就自己拷走）。目录名可在 `MonsterBenchmarkSettings.outputFolderName` 改。

## ① / ② 是什么

* **① 档位扫描**：逐档实例化 prefab、测"每单位边际成本"（档 A 路径：真 Animator + SMR）。
* **② 剥离实验**：固定档位，依次关掉 SMR / Animator：

  | 档 | 单位上还开着什么 | 用来回答 |
  |---|---|---|
  | `Full` | Animator + SMR（基线） | 参照 |
  | `NoSkinnedMesh` | Animator，不蒙皮不画 | 渲染侧（蒙皮矩阵 + draw call 提交）值多少 |
  | `NoAnimator` | SMR 在画但没人写骨骼 | 动画侧（求值 + 骨骼写入及其连带）值多少 |
  | `Neither` | 都不开 | 底座值多少 |

## ③ GPU 绘制 · 走管理器（唯一允许的 GPU 口径）

**生成、档位仲裁、写提交缓冲、派发、间接绘制全部由 `EnemyManager` 做；基准只记录读数。**
基准里**没有**任何"建记录 / 调提交器 / 改渲染器开关"的代码 —— 这是刻意的：绘制的口径只能有一条。

* **`onlyGpuPath`**（默认勾上）= 跳过 ① / ② 与 prefab 实例化，直接跑 ③；
* **`managerGpuCounts`**（默认 `{500}`）= 要跑的档位；**`compareWithFloor`**（默认关）= 先额外跑一遍
  **0 档底座**（一个单位都不生成），汇总里自动打出两者之差 = **怪物模块自身的净成本**；
* **尸体压力档**：额外跑 `500` 具尸体（`runCorpseOnlyScenario`）和 `500` 活体 + `500` 尸体
  （`runMixedCorpseScenario`）；尸体通过真实的 `EnemyManager.Spawn → Kill → CorpseManager.TakeCorpse`
  产生，不伪造 Dying/Pool 数据；
* 每档流程：拍「生成前」截图 → `manager.Spawn(N)` → 预热 + 采样 → 拍「生成后」截图 → `manager.Kill(...)`；
* 判"画没画"：**渲染器回读的可见数**（= compute 写出的 `instanceCount`）+ **两张截图的像素差**（零开关、纯观察）。
* **空间哈希重建耗时**：若场景接了 `SpatialHashManager`，基准会额外读取它每帧
  `RebuildNow()` 的自计时（快照刷新 + Burst 重建 + 主线程完成等待），在 CSV 与 Console 中记为
  `SpatialHash`，单位为 ms/帧。该指标由管理器自报，基准不会再额外调用一次重建。
* 怪物绘制组件（`MonsterGpuStatic` / `MonsterGpuRenderer`）的正常信息日志默认关闭，
  需要时在各自 Inspector 打开 `Verbose Log`；告警和错误仍始终输出。
* 怪物绘制组件（`MonsterGpuStatic` / `MonsterGpuRenderer`）的正常信息日志默认关闭，
  需要时在各自 Inspector 打开 `Verbose Log`；告警和错误仍始终输出。

### ③ 的模块级历史读数（2026-10-14，Editor / 1920×1080 / 5070 Ti / 500 个单位）

| | 0 档底座（`compareWithFloor`） | 500 档 | 差值 |
|---|---|---|---|
| 帧时间 | 0.92 ms（1083 fps） | 2.67 ms（374 fps） | +1.75 ms |
| `PlayerLoop` | 0.57 | 2.18 | +1.62 |
| **CPU 等 GPU（`GfxWait`）** | 0.00 | 0.99 | +0.99 |
| `DrawCalls` | 15 | 66 | +51（= 档 A 9×5 + 档 B 间接 6） |
| 上屏自证（像素差） | 0.00%（⇒ 自证本身有效） | 22.9% | — |

**怎么从这些读数拆出模块自身两项**（模块的口径与结论见
[../GPU/GPU绘制-实现架构.md](../GPU/GPU绘制-实现架构.md) §13）：

* **CPU 侧 = 帧时间 − `GfxWait`** ⇒ 500 档 **1.72 ms**、底座 0.92 ⇒ 本模块 CPU ≈**0.6–0.8 ms**
  （提交器内 0.05 + 管理器的单位逻辑 ≈0.58）。
* **GPU 侧**：0 档 `GfxWait`=0 ⇒ GPU(底座) ≤ 0.92；500 档 `GfxWait`=0.99 ⇒ GPU(500) ≈ 帧时间 2.67
  ⇒ 本模块 GPU **≥1.75 ms**（下界）。
* ⚠ **`GfxWait` 是"CPU 等 GPU 的时间"**，属于 **CPU 的余量**这一侧，**不是** GPU 的开销；两者别混。

### ③ 三档压力对比（2026-10-19 实测，`cullFrustumMargin = 0`）

> 下面这组数据是 `cullFrustumMargin = 5m` 之前的模块级历史基线，用于对比三档压力与成本归因。

| 场景 | 帧时间 | `GfxWait` | CPU≈帧时间−`GfxWait` | DrawCalls | 相对 0 档 GPU 增量下界 | 像素差 |
|---|---:|---:|---:|---:|---:|---:|
| 0 档底座 | 0.93 ms | 0.00 ms | 0.93 ms | 15 | — | 0% |
| 500 单位 | 2.71 ms | 0.96 ms | 1.74 ms | 76 | +1.78 ms | 22.64% |
| 500 尸体 | 2.46 ms | 1.16 ms | 1.30 ms | 63 | +1.53 ms | 20.75% |
| 500 单位 + 500 尸体 | 4.49 ms | 2.35 ms | 2.14 ms | 114 | +3.56 ms | 36.52% |

结论：

- 最高压约 **4.49 ms/帧（223 fps，Editor）**，怪物/尸体增量约 **3.56 ms**；
- 500 单位和 500 尸体的增量相加约 3.31 ms，混合档基本是线性叠加；
- 混合档 `GfxWait` 2.35 ms、CPU 侧约 2.14 ms ⇒ **GPU 是墙，CPU 有剩余**；
- DrawCalls 114，说明当前不是 CPU 提交 / draw call 瓶颈；
- 单体成本约 **3.5 µs/实体**，尸体略低于一般单位。

## 怎么读

* **Editor 下只看斜率与差分，不看绝对值** —— PlayerLoop 含编辑器自身开销；最终 Player 验收结果以上方实机口径为准。
* 渲染计数走 `UnityEditor.UnityStats`（ProfilerRecorder 在 URP 下拿不到 Batches / SetPass Calls）。
* ⚠ **`UnityStats` 只数 DrawCalls，不数 Triangles / Vertices**（间接绘制）。所以判"③ 画没画"看
  **可见数回读 + 像素自证**，不要看 Triangles；要数 draw call 用 Frame Debugger / Profiler 的 Rendering 模块。
* ⚠ **`FrameTimingManager.gpuFrameTime` 在本机不可信**（出现过 0、甚至 −42 亿 ms）⇒ GPU 侧用**档位差**
  （500 档 − 0 档底座）给下界，要准确值用 Profiler 的 GPU 模块 / Nsight；基准会在读数矛盾时自动标注。
* **`GfxWait` 怎么会是"余量"**：CPU/GPU 是**跨帧流水线** —— GPU 在跑帧 N−1 的命令时，CPU 已经在编帧 N；
  本帧 `LateUpdate` 提交的是 GPU(N) 的工作，而它开始执行时 CPU 已进入 N+1。所以 `Present` 处的等待
  （= `GfxWait`）就是"CPU 提前干完、等 GPU 追上来"的那一段：**新增 CPU 活只要不超过它、且放在 `Present` 之前，
  帧时间不变**；放在 `Present` 之后（帧末回调）就会推下一帧。

## 三个踩过的坑（改这个目录时别重犯）

1. **抓图必须发生在"仍在本帧提交"的帧上**：`Graphics.RenderMesh*` 是**每帧提交**的命令，不是常驻状态。
   把抓图放在"采样循环退出之后"，拍到的是"没人提交"的空画面（而 SMR 那几档是常驻开关，怎么拍都有 ⇒
   对照通过、被检档恒空，看起来就像"没上屏"）。
2. **抓图要屏蔽 HUD**：HUD 上的档位文字每档不同，本身就会贡献 0.0x% 的假差异。
3. **未初始化显存不是 0**：渲染器还没提交过时，`_visibleCount` 读出来是 `0xCDCDCDCD`（= −842150451）这类垃圾。
   判据要用"**渲染器自己上次提交了几条**"（`LastSubmittedCount`），不能用"管理器本帧的记录数"——
   管理器在自己的 `Update` 里就把记录好了，而**提交发生在更晚的 `LateUpdate`**，协程正好夹在两者之间。

## 复现

```
1. 打开 Assets/Scenes/HTJ_testScene.unity
2. 菜单 CustomTool / Enemy / 基准测试 / ① 布置基准测试台（当前场景）
3. Play（onlyGpuPath 打开时：0 档 2s+5s → 500 档 2s+5s ≈ 15 秒）
4. 结果：projectFJ/Temp/BenchmarkResults/monster_bench_<时间戳>.csv（临时产物，别当存档）
```

## 参数怎么调

| 字段 | 作用 |
|---|---|
| `onlyGpuPath` | 勾上 = 跳过 ① / ② 与 prefab 实例化，只跑 ③（看 GPU 流程本身） |
| `compareWithFloor` | 勾上 = 先跑一遍 0 档底座，汇总里打出"净成本"（模块自身的账） |
| `managerGpuCounts` | ③ 的档位；默认 `{500}`，想拆"底座 + 每单位"可填多档（如 `0 / 250 / 500`） |
| `runCorpseOnlyScenario` / `corpseOnlyCount` | 额外跑纯尸体档（默认 500） |
| `runMixedCorpseScenario` / `mixedUnitCount` / `mixedCorpseCount` | 额外跑活体+尸体混合档（默认 500+500） |
| `managerGpuWarmupSeconds` / `managerGpuSampleSeconds` | ③ 的预热 / 采样时长 |
| `pixelChecks` | 截图 + 像素自证（判"画没画"）；关掉只保留可见数回读 |
| `ablationUnits` / `unitCounts` | ① / ② 的档位（只在 `onlyGpuPath` 取消时生效） |
