# 怪物层 · 总纲

> **状态（2026-11-28）：主体已完成；刷怪器已恢复为关卡流程驱动入口。**
> 旧文档中的待补项已按 [设计文档结项审计](../设计文档结项审计-2026-10-31.md)统一裁决；
> 当前只维护必要接线与阻塞性缺陷，不扩展新的战斗或表现功能。
>
> **最终实机性能口径**：Windows x64 发布包，AMD Ryzen 7 9700X + NVIDIA GeForce RTX 5070 Ti，2K 分辨率；
> 稳定运行时 CPU 帧时间约 **5 ms**，GPU 帧时间约 **2.5 ms**。
>
> **这一层唯一的总入口。** 本文只写两件事：**核心思想**（为什么长这样、边界在哪、跨模块不能变的约定），
> 以及**到各模块文档的引用**。实现细节一律不写在这里 —— 细节只有一份，在各模块文档里。

## 导览

| 想了解 | 去哪 |
|---|---|
| 单位怎么表示（去 GameObject）· 容量与复用 · 剔除 | [Unit/单位数据化-设计文档.md](Unit/单位数据化-设计文档.md) |
| **CPU 侧怎么落地**（代理 / 管理器 / 档位仲裁 / 帧时序 / 开销） | [CPU/CPU侧-实现架构.md](CPU/CPU侧-实现架构.md) |
| **怪物 AI 怎么决策**（普通格 / 源格 / 边缘带的 Utility 规则） | [CPU/怪物AI-Utility决策设计文档.md](CPU/怪物AI-Utility决策设计文档.md) |
| **刷怪器怎么接关卡流程**（固定批 / 持续刷新 / 容量阻塞 / Gizmo） | [CPU/刷怪器-设计文档.md](CPU/刷怪器-设计文档.md) |
| GPU 动画 · 实例化渲染 · 两档表现 · 距离交接 | [GPU/GPU绘制与动画-设计文档.md](GPU/GPU绘制与动画-设计文档.md) |
| **GPU 侧怎么落地**（三个 buffer / 管线 / 状态数组 / 核心问题） | [GPU/GPU绘制-实现架构.md](GPU/GPU绘制-实现架构.md) |
| 绘制提交 API 怎么选（`RenderMesh` 家族） | [GPU/Unity绘制提交API-笔记.md](GPU/Unity绘制提交API-笔记.md) |
| 移动动画表：怎么烘、怎么消费 | [Baked/动画侧烘焙-设计文档.md](Baked/动画侧烘焙-设计文档.md) |
| 受击姿态表：怎么烘、口径与踩过的坑 | [Baked/物理侧烘焙-设计文档.md](Baked/物理侧烘焙-设计文档.md) |
| 布娃娃组件：力学、参数、建骨架与诊断 | [RagDoll/README.md](RagDoll/README.md) |
| 实施顺序 · 预算 · 接口不破坏面 · 排期 | [怪物单位-GPU化改造方案.md](怪物单位-GPU化改造方案.md) |
| 性能基准（档位扫描 + 剥离实验，含 **GPU 池**档） | [benchmark/](benchmark/) |

---

## 1. 一句话

怪物层要在最终实机预算内稳定承载 **500 个单位**。

做法是**把"每单位一条 Animator 链路"整条拿掉**：

* **近处单位（档 A）**用真实 Animator + 真布娃娃物理 —— 现有资产原样复用；
* **其余单位（档 B）**不跑 Animator，只消费两张离线表（移动动画表 + 受击姿态表），姿态在 GPU 上合成、按实例化绘制；

---

## 2. 问题与目标（500 单位同屏实测）

> ⚠ **最终实机口径**：Ryzen 7 9700X + RTX 5070 Ti、2K、Windows x64 发布包；CPU 约 **5 ms**、GPU 约 **2.5 ms**。
>
> 下面是模块级历史基线，**不要与最终实机整帧口径混用**（口径 = 档 A 路径：真 Animator + SkinnedMeshRenderer，同屏 500 单位）：
> * **2026-10-09 首测（历史基线）**：帧时间 **21.38 ms**（≈47 fps），PlayerLoop 17.91 ms —— 下表的来源。
> * **2026-10-14 复测（模块级历史对照）**：帧时间 **13.76 / 13.88 / 13.92 ms**（三跑差 ≤1.2%），PlayerLoop ≈10.7 ms，
>   边际 ≈23–28 µs/单位；同轮剥离实验：动画侧 **−6.4 ms**、渲染侧 **−6.4 ms**、底座 **1.16 ms**。
> ⇒ 最终产品性能使用最上方的发布包实机口径；两组模块级数据只用于解释优化收益与成本归因。

剥离实验（**2026-10-09**，固定在 500 单位，依次关掉系统）：

| 成本块 | 关掉后省下 | 占比 |
|---|---|---|
| **动画侧**（关全部 Animator） | **14.13 ms** | 66% |
| **渲染侧**（关全部 SkinnedMeshRenderer） | **5.75 ms** | 27% |
| 底座（单位容器 / Transform / 物理） | 1.23 ms | 6% |
| 主线程外（渲染线程等待 / Present） | ~3.5 ms | 16% |

**目标**：怪物单位（计算 + 渲染 + 管理）≤ **1–3 ms** ⇒ 需砍掉约 20 ms。
**可消除总量 ≈ 20.2 ms，余 1.2–2.5 ms** —— 目标可达，但没有富余，所以每一档都要有依据。

**本层的实测（2026-10-14，500 个单位走 GPU 池；口径与推导见 [GPU 实现架构](GPU/GPU绘制-实现架构.md) §13）**：

* **本层内部开销**：CPU **≈0.6–0.8 ms/帧**（提交器 0.05 + 管理器的单位逻辑 ≈0.58）；GPU **≥1.75 ms/帧**
  （姿态合成 + 一次间接绘制含阴影）。
* **优化前后（同一批 500 个单位、本层口径）**：模块 CPU **≈12.7 ms → ≈0.6–0.8 ms（≈16×）**；
  draw call 从"每单位 ~4.35 条"降到"491 个单位共 6 条"；代价是把 **≥1.75 ms 的账挪到 GPU**。
* （整帧 13.8 → 2.67 ms 是这份场景含编辑器在内的观感数字，**不是本层的账**。）
* CPU 侧另有 ≈1 ms/帧的空闲（等 GPU）—— 这一帧的 CPU 还有余量；详见 [benchmark](benchmark/README.md) 的"怎么读"。

---

## 3. 核心判断

### 3.1 钱不在"求值"上，在"求值之后的写入与传播"上

| 项 | 数值 | 来源 |
|---|---|---|
| 关掉全部 Animator 省下（首测） | **14.13 ms** | 【实测】剥离实验 |
| 其中 `Animators.Update` marker 报告的 | **仅 2.95 ms** | 【实测】 |
| ⇒ marker 低估（首测） | **4.8 倍** | 【推算】 |
| **同上（2026-10-14 模块级历史复测）**：动画侧 **−6.4 ms**、`Animators.Update` 仅 **2.84 ms** | ⇒ 低估 **2.3 倍** | 【实测】剥离实验 |
| **渲染侧同轮对照**：渲染侧 **−6.4 ms**、`MeshSkinning.Update` 仅 **1.12 ms** | ⇒ 低估 **5.7 倍** | 【实测】剥离实验 |

这条差异本身就是关键证据：**如果贵在"求值"，marker 会抓住它**。marker 抓不住，说明钱花在
**写 100 根骨骼的 Transform + 触发层级传播 + 连带 SMR 失效**上（500 单位 ⇒ 每帧 5 万次写入与传播）。

⇒ **优化求值算法没有意义，必须让这条链路整个消失。** 常规手段为什么救不了：

| 常规手段 | 为什么救不了 |
|---|---|
| `cullingMode` / 视锥剔除 | 500 个**全部可见**时无效；本测就是按最坏情况量的 |
| 简化 Avatar（裁骨） | **实测不可行**：99 根骨全部有非零蒙皮权重（手指/裙骨/毛耳都真参与），一根都裁不掉 |
| `Optimize Game Objects` | 只去掉层级的一部分，肌肉解算与写入仍在 |
| 多线程 / Job 化 Animation | humanoid 的肌肉解算与 Transform 写入无法完全 Job 化 |

### 3.2 为什么"勾上 GPU Instancing"也没用

Instancing 的表达能力是「**同一份几何、多次摆放**」；蒙皮是「**每次摆放的几何都不一样**」。
Unity 的 SMR 骨骼矩阵走的是每个渲染器**各自绑定**的 bone matrix buffer，从未进入 per-instance 数据。
⇒ **要让 GPU 批起来，必须把"姿态"本身变成 per-instance 数据。**（推导见 GPU 文档 §3）

### 3.3 结论：姿态是 per-instance 数据

CPU 只出**原信息**（位置 / 朝向 / 速度值 / 相位 / 受击骨与方位 / 窗口 `τ` 与 `w`），
轴映射与插值全由 GPU 做：采样表 → 混合 → 蒙皮 → 一次 indirect 提交。
**受击也一样**：受击姿态表存的就是"物理骨在世界系里的绝对姿态"，运行时空档位插值，再按 `w` 混到动画上。

---

## 4. 分层与依赖

```
   流场 / 空间查询 / 目标注册
        │ 只读查询
        ▼
   Utility AI
        │ EnemyAIPath（Target + 可选 Edge）
        ▼
   A 单位与代理   纯 C# 代理数组（管理器直线扫描）· 无 GameObject · 无 MonoBehaviour
        │  位置 / 朝向 / clipIndex · clipTime / 权重
        ▼
   B 运行时合成    CPU 出权重 → GPU 出姿态 → 实例化提交
        ├── 姿态来源①  移动动画表      （Baked/动画侧，常态参与，永不变）
        └── 姿态来源②  受击姿态表      （Baked/物理侧，只有窗口内 w>0 参与）
        │
        └── 最后一层合成：Slerp(动画姿态, 物理姿态, w)   ← 两侧唯一的交汇点

   档 A 近处实体（距离 < 阈值）：真 Animator + 真布娃娃（RagDoll 组件 + 现有 prefab：
       力学与曲线口径未改，只多了一条"外部驱动"入口 —— 窗口时钟归代理，组件只做物理执行）
```

依赖方向是单向的：**场景侧只向 AI 提供流场、空间查询和目标注册信息，不依赖 `EnemyProxy`**；
AI 直接接收当前代理视图并只写终端状态，代理不保存 Utility 候选或分数；
**两张表不知道彼此的存在**（各自独立烘焙，只在运行时合成）；
**布娃娃组件不知道表的存在**（它是档 A 的实现，也是表的录制来源）。

---

## 5. 跨模块契约（改动要同步的地方）

这些是**两侧/多份文档共同遵守**的硬约定。**定义只在权威出处那一处维护**，
其他地方只允许引用、不允许重述 —— 重述就是下一次分叉的起点。

| # | 契约 | 权威出处 |
|---|---|---|
| 1 | **表达窗口 `w(τ)`**：形状由 `windowSeconds` / `peakW` / `riseFraction` 定义；**窗口内再次受击 = 只续期**（保持段），停手后再按 `hitHoldSeconds` / `hitReleaseSeconds` 回正 ⇒ 窗口分**首击 / 保持 / 回正**三段；`w = 0` 时天然无接缝。**曲线公式只有一份实现**（`Shape` / `ShapeInverse`），两端只转发；**三段的时钟与权重也只在代理一处生成** | 布娃娃文档 §2、§5.4（**实现：`CPU/Runtime/EnemyWindowCurve.cs`** + `CPU/Runtime/EnemyProxy.cs` §5.2）；调用方只有三个：`RagdollBlend`（档 A 混合）、代理（档 B 的记录）、烘焙工具（`HitBakeAsset.WindowShape` 转发） |
| 2 | **参与集合**：受击骨子树 ∪ 受击骨→锚点链；**其余骨一律保持动画姿态，不写回、不混合** | 布娃娃文档 §6.2（`RagdollBlend.MarkActive`；**GPU 侧同规则在启动期派生**：`GPU/Runtime/MonsterGpuStatic.cs` 的参与掩码，趟②按它决定哪几根骨被物理姿态接走） |
| 3 | **姿态口径**：表存**相对模型根的绝对 TRS**；记录与消费都取实例 `Transform`（两端各只插值一次）。blend 里的 offset 是运行时处理，与烘焙口径无关 | 物理侧烘焙文档 §0.1-#5、§6.2 |
| 4 | **三条不变量**：Hips 固定(pin) 是设计 · 只有参与链是物理 · 物理归物理、移动归移动 | 物理侧烘焙文档 §2 |
| 5 | **发车时序（两段式）**：帧① 只摆 animator 姿态 → 帧② 抄快照 + 施力。目的是压低「animator 解算」与「直接设置姿态」之间的误差 | 物理侧烘焙文档 §3 |
| 6 | **合成只在最后一层**：`Slerp(动画姿态, 物理姿态, w)`；动画表与受击表各自插值一次，不做二次插值 | 物理侧烘焙文档 §7 + 动画侧烘焙文档 §7；**GPU 实现**：`GPU/EnemyGpuAnim.compute` 趟②（`PoseSkin`），顶点阶段 `GPU/GpuSkinVertex.hlsl` 只做 LBS 蒙皮 |
| 7 | **受击骨映射与伤害倍率**：源命中骨经映射表解析成 A/B 实际受力骨：自己有就用自己，否则沿层级往上找最近；A 档 ⊆ 布娃娃 12 根，B 档 ⊆ 受击表 4 根，下半身对 B 只扣伤害、不产生形变。A 档同骨用真实沿骨值、上级→下级 0、下级→上级 1，B 档固定 1；每条映射的 `damageMultiplier` 在扣血前生效 | **实现：`CPU/Runtime/EnemyHitBoneMap.cs`** + `CPU/data/EnemyHitBoneMap.asset` |
| 8 | **命中查询与受击分离**：空间哈希只给候选 `UnitId`；`EnemyManager.QueryHits` 并行做骨骼解析，返回命中单位 / 标准骨 / 点 / 法线 / 首次接触 `T` / 沿骨 `AlongBone`；子弹侧按返回顺序裁决并回传 `AlongBone`，查询本身不产生受击副作用。BulletManager 继续在 Update，约定 order 1200，晚于 EnemyManager(1000) 与 SpatialHashManager(1100)；A 档一帧 Animator 姿态差已接受 | [ExternalInterface/单位解析命中接口-设计文档.md](ExternalInterface/单位解析命中接口-设计文档.md) §5.0、§6 |

---

## 6. 模块索引与状态

| 模块 | 设计文档 | 代码 / 资产 | 状态 |
|---|---|---|---|
| **A 单位数据化 + CPU 侧** | [Unit/单位数据化-设计文档.md](Unit/单位数据化-设计文档.md) · [CPU/CPU侧-实现架构.md](CPU/CPU侧-实现架构.md) | `CPU/Runtime/`：`EnemyManager` · `EnemyProxy` · `EnemyBody` · `EnemyPool` · `EnemyWindowCurve` · `EnemySettings` · `EnemyHitBoneMap`（+ `data/` 两份资产） | **已落地**（架构定稿） |
| **B1 动画侧烘焙** | [Baked/动画侧烘焙-设计文档.md](Baked/动画侧烘焙-设计文档.md) | `Baked/Runtime/LocomotionBakeAsset.cs` · `Baked/data/Locomotion_qiuqiu.asset/.bytes` | **定稿**（三重验证通过） |
| **B2 物理侧烘焙** | [Baked/物理侧烘焙-设计文档.md](Baked/物理侧烘焙-设计文档.md) | `Baked/Runtime/HitBakeAsset.cs` · `Baked/data/Hit_qiuqiu.asset/.bytes`（60 MB，走 LFS） · `Baked/Runtime/HitBakePlay.cs` · `Baked/Editor/MonsterBakeWindow.cs` | **定稿** |
| **B3 运行时合成（GPU）** | [GPU/GPU绘制与动画-设计文档.md](GPU/GPU绘制与动画-设计文档.md) · [GPU/GPU绘制-实现架构.md](GPU/GPU绘制-实现架构.md) | `GPU/Runtime/MonsterGpuStatic.cs` · `GPU/Runtime/MonsterGpuRenderer.cs` · `GPU/EnemyGpuAnim.compute` | **已落地**（P3）：静态表启动期一次派生+上传、两趟 compute（剔除 + 姿态/蒙皮） |
| **B4 绘制提交** | [GPU/Unity绘制提交API-笔记.md](GPU/Unity绘制提交API-笔记.md) · [GPU/GPU绘制-实现架构.md](GPU/GPU绘制-实现架构.md) §8/§8.1 | `GPU/ToonGpuSkin.shader`（原版副本 + 只换顶点）· `GPU/GpuSkinVertex.hlsl` · `MonsterGpuStatic.RepackedMesh` | **已落地**（P4）：`RenderMeshIndirect` 一次提交、阴影继承主渲染集；两档外观一致（材质属性整份抄自档 A 材质） |
| **C 布娃娃（档 A）** | [RagDoll/README.md](RagDoll/README.md) | `RagDoll/Runtime/RagdollBlend.cs` · `RagDoll/Editor/BuildRagdollWindow.cs` · 挂在 `prefabs/Monster/qiuqiu.prefab` | **定稿**（力学与曲线口径未改；给档 A 加了"外部驱动 + **驱动权重**（保持段无驱动）"；自驱动路径**改成持有方显式调 `TickSelfDriven()`**，组件不再有 Unity 生命周期回调） |
| **C2 A 档近战攻击** | [CPU/CPU侧-实现架构.md](CPU/CPU侧-实现架构.md) §4.4 | `CPU/Runtime/MonsterAttack.cs` · `ITarget.cs` · 挂在 `prefabs/Monster/qiuqiu.prefab` | **已落地**：AnimationEvent 直接控制右手 / 右脚扫掠；只由 `EnemyBody` 的 A 档 LateUpdate 主链 Tick；同一事件区间按目标组件去重；玩家与防御设施独立实现最小目标接口 |
| **H 骨骼命中体积 + 命中查询** | [Hit/README.md](Hit/README.md) · [ExternalInterface/单位解析命中接口-设计文档.md](ExternalInterface/单位解析命中接口-设计文档.md) | `Hit/Runtime/BoneHitProfileAsset.cs` · `CPU/Runtime/EnemyManager.QueryHits` / `QueryExplosionHits` · `BulletWork/EnemyHitQueryService.cs` | **已落地**：A/B 姿态解析、枪弹单线段命中、手雷单次范围粗筛 + 批量弹片精测、单位级唯一命中、伤害/冲量与脚本击飞 |
| **I 怪物 AI + 导航后处理** | [CPU/怪物AI-Utility决策设计文档.md](CPU/怪物AI-Utility决策设计文档.md) · [NavigationPostProcess/README.md](NavigationPostProcess/README.md) | `CPU/Runtime/EnemyUtilityAI.cs` · `NavigationPostProcess/Runtime/` · 两份 SO 参数资产 | **已完成**：目标 / Direct / Edge 选择、最低分阈值分流、流场消费、末端追踪、漏斗、贴地、Composer 与 Burst ORCA 全部接入发布包 |
| **J 关卡流程刷怪器** | [CPU/刷怪器-设计文档.md](CPU/刷怪器-设计文档.md) | `CPU/Runtime/EnemySpawner.cs` | **已改造**：固定批与持续刷新双列表、流程事件入口、全局容量阻塞、完成批数与生成范围 Gizmo；无 HUD、无按键、无 SO |
| **E 性能基准** | [benchmark/README.md](benchmark/README.md) | `benchmark/Runtime/MonsterBenchmark.cs` + 参数资产 | 可用：① 档 A 基线 · ② 剥离实验 · ③ **单位 / 尸体 / 单位+尸体三档 GPU 压力**；结果与口径统一见 benchmark README |

> 实施顺序、预算分配、接口不破坏面、阶段排期：见 [怪物单位-GPU化改造方案.md](怪物单位-GPU化改造方案.md)。

---

## 7. 明确不做 / 已取消

| 项 | 处置 |
|---|---|
| 中/远细分三档 LOD | **已取消**：实测下中远两档在 CPU 侧没有区别（都是写 40 B instance），属于注水 |
| 网格面数 LOD | **不做**：88 万面对目标显卡无压力（实测里 GPU 从未进瓶颈清单） |
| 远景冻结骨骼 / 动画更新降频 | **不做**：省的是 GPU 侧插值量与上传量，而 GPU 不是瓶颈 |
| 裁骨 / 裁 Avatar 槽位 | **不做**：99 根骨全部有非零权重（实测） |
| 受击 / 死亡动画 clip | **不存在**：`Monster.controller` 里只有 idle / run / 两种**攻击**动作 ⇒ 受击表现完全依赖布娃娃 |
| 把状态机过渡烘成新 clip | **不做**：过渡不可能穷举；Animator 的混合本身是线性的，GPU 做同样的加权即数学等价 |
| 跨帧率适用性 | **已决策：不再追求**。以物理表现为优先钉住烘焙帧率，表与**实际运行帧率**解耦（见物理侧烘焙文档 §0.1-#6） |
| 流场 / 局部避让 / 空间哈希 | 场景与运动后处理负责；Utility AI 只写 `CurrentPath`，流场消费产出 SteeringVelocity，避障低频保存偏移，Composer 唯一写 `DesiredVelocity`（见 [CPU 侧实现架构](CPU/CPU侧-实现架构.md) §8） |

---

## 8. 术语

| 词 | 含义 |
|---|---|
| **档 A** | 近处实体化单位：真 Animator + 真布娃娃物理，现有 prefab/组件一行不改 |
| **档 B** | GPU 池里的单位：不跑 Animator，姿态来自两张表，实例化绘制 |
| **表达窗口 / `w`** | 受击后的一段时间里"物理占几成"的权重曲线；`w=0` 即纯动画。窗口分**首击**（曲线上升 → 衰减）、**保持**（窗口内再次受击 ⇒ 只续期，形变保持住，不回正也不加深）、**回正**（停手满 `hitHoldSeconds` 后按 `hitReleaseSeconds` 衰减到 0）三段 |
| **保持段 / 只续期** | 窗口内再次受击的语义：不重置 τ / w、不换格、不重新施力，只刷新末击时刻 ⇒ "身体仰着就一直仰着" |
| **驱动权重** | 档 A 关节目标里"动画姿态占多少"（0…1）：1 = 满驱动（打完自己站回去）；**0 = 无驱动**（目标 = 物理骨当前姿态 ⇒ 弹簧不出力、姿态被保持住）。保持段 = 0，回正段 0 → 1 渐变 |
| **参与集合** | 一次受击中真正被物理接管的那几根骨（受击骨子树 ∪ 受击骨→锚点链） |
| **锚点 / pin** | `Hips`：受击只改姿态、不改位移，所以它始终被钉在动画姿态上 |
| **发车时序** | 烘焙/回放时"摆姿态 → 抄快照 → 施力"的两段式顺序（见契约 5） |
| **`τ`** | 受击窗口内的采样时间轴（0 → 窗口长度） |
| **距离交接** | 档 A ↔ 档 B 的切换**只看两条距离阈值**（带迟滞）；**受击窗口内与攻击期门控：不换档**（窗口内切换会丢受击 / 重放，见 [CPU 文档](CPU/CPU侧-实现架构.md) §5） |

