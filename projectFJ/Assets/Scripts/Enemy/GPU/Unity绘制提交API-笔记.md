# Unity 绘制提交 API 笔记

> **为什么写这份**：怪物 GPU 化方案（见 `怪物单位-GPU化改造方案.md`）的选型依据，
> 以及支撑这个依据的 API 知识。目标是**能独立读懂、也能直接拿去面试讲**。
>
> 结论先行：**我们的方案必须用 `Graphics.RenderMeshIndirect`，且视锥剔除必须自己做 —— 但它天生就是为这件事设计的。**
>
> 本文的 21.38 ms 等数据均为优化前或模块级历史测量；最终实机为 Ryzen 7 9700X + RTX 5070 Ti、2K 下 CPU 约 **5 ms**、GPU 约 **2.5 ms**。

---

## 0. 一句话抓住本质

任何一次"画 mesh"的调用，都在回答三个问题。搞清这三个，所有绘制 API 都能归位：

| 维度 | 可能取值 |
|---|---|
| ① **画几个** | 1 个 / N 个 |
| ② **"画几个"这个数字从哪来** | 代码写死 / CPU 传数组 / GPU 的 buffer |
| ③ **每个实例的"不同之处"怎么给** | 函数参数 / 预声明属性 / 自定义 buffer |

| API | ① 画几个 | ② 数字来源 | ③ 每实例数据 |
|---|---|---|---|
| `RenderMesh` | 1 | 写死 | 函数参数：**1 个矩阵** |
| `RenderMeshInstanced` | N | **CPU 数组长度** | **预声明的 instanced 属性**（固定格式） |
| `RenderMeshIndirect` | N | **GPU buffer（args）** | **自定义结构化 buffer**（任意布局） |

**核心差别不在快慢，而在表达能力**：
**`Instanced` 规定了你只能传"变换"，`Indirect` 让你自己定义"传什么"。**

---

## 1. `RenderMesh` 三兄弟

```csharp
// 画 1 个
Graphics.RenderMesh(in RenderParams rp, Mesh mesh, int submesh,
                    Matrix4x4 objectToWorld, Matrix4x4? prevObjectToWorld = null);

// 画 N 个 —— 矩阵数组，每个元素 = 一个实例的摆放
Graphics.RenderMeshInstanced(in RenderParams rp, Mesh mesh, int submesh,
                             List<Matrix4x4> matrices, int instanceCount = -1, int startInstance = 0);

// 画 N 个 —— 画几个由 args buffer 决定，每实例数据由 shader 自己去取
Graphics.RenderMeshIndirect(in RenderParams rp, Mesh mesh,
                            GraphicsBuffer commandBuffer, int commandCount = 1, int startCommand = 0);
```

`RenderParams` 是新家族能"参与 SRP 生命周期"的关键：

```csharp
new RenderParams(material) {
    worldBounds,          // ← 让 SRP 能做剔除
    shadowCastingMode,    // ← 让 SRP 能安排阴影 pass
    layer, camera,        // ← 让 SRP 能按相机 / 层处理
    matProps,             // ← per-draw 数据槽
}
```

**这一点有实测支撑**：本项目验证过，`RenderMesh` 与 `RenderMeshIndirect` 提交的绘制
**都会进入 URP 的阴影阶段**，自定义 shader 的 `ShadowCaster` pass 会被正常调用
（详见 `怪物单位-GPU化改造方案.md` §3.7 实测记录）。

---

## 2. Instanced vs Indirect —— 三条真正的区别

### 2.1 数据接口：**规定格式** vs **自定义结构**

**`RenderMeshInstanced`** 走 Unity 的 GPU Instancing 机制，接口是**预先声明**的：

```hlsl
// shader 侧必须预先声明"每个实例要哪些属性"
UNITY_INSTANCING_BUFFER_START(Props)
    UNITY_DEFINE_INSTANCED_PROP(float4,   _Color)
    UNITY_DEFINE_INSTANCED_PROP(float4x4, _SomeMatrix)
UNITY_INSTANCING_BUFFER_END(Props)
```

```csharp
// C# 侧一个一个填，第 i 个元素 → 实例 i
mpb.SetVectorArray("_Color", colors);
Graphics.RenderMeshInstanced(rp, mesh, 0, mpb, matrices);
```

**`RenderMeshIndirect`** 不管这些。它只照 args buffer 里的数字发起 N 次绘制，
每个实例长什么样，**shader 自己去某个 buffer 取**：

```hlsl
StructuredBuffer<float4x4> _SkinMatrices;   // 想怎么排就怎么排
StructuredBuffer<uint>      _InstanceBucket;
```

| | Instanced | Indirect |
|---|---|---|
| 数据接口 | 规定格式（instanced property） | **自定义结构**（StructuredBuffer） |
| 想加一种数据 | 改 shader 声明 + C# 侧多填一个数组 | 改 buffer 布局即可 |
| 单实例数据量上限 | 受 per-instance 常量缓冲大小限制 | 基本无（就是显存） |
| 实例数上限 | **老 API `DrawMeshInstanced` 硬上限 1023** | 无 |

> **一句话**：
> **Instanced = "我按你的格式把数据排好喂给你"**
> **Indirect = "我告诉你画几个、数据在哪，你自己去取"**

**"装不下 100 个骨骼矩阵"的真实含义**：不是绝对不行（理论上可以用 100 个 instanced 属性
各传一个数组），而是**极其笨拙、受 per-instance 常量缓冲大小限制、且 CPU 侧要为每个属性
数组逐个填 500 个元素** —— CPU 成本线性爆炸。这才是选 Indirect 的实际理由。

### 2.2 谁掌握"画几个"的决定权

这是 `Indirect` 名字的由来，也是面试最容易加分的点。

**"Indirect"（间接）是图形学专门术语**，来自 D3D 的 `DrawIndexedInstancedIndirect`：
**绘制参数不是 CPU 直接给的，而是从一个 buffer 里读的。**

为什么要有它？因为 **buffer 可以被 GPU 写**：

```
传统路径：
  CPU 剔除 → CPU 知道剩几个 → CPU 提交 → GPU 画        （CPU 全程参与）

Indirect 路径：
  GPU compute 做剔除 → 算出可见数 → 直接写进 args buffer
                                        ↓
  CPU 完全不知道剩几个，直接提交 → GPU 画
```

这叫 **GPU-driven rendering** —— 剔除、LOD 选择、绘制决策全部在 GPU 侧闭环，
CPU 一个字节都不回读。

### 2.3 数据准备的时机

| | Instanced | Indirect |
|---|---|---|
| 提交前 CPU 要做什么 | **逐个填属性数组**（N 个矩阵 + N 个颜色…） | **写一次 args**（5 个 uint） |
| N 变大时 CPU 成本 | 线性增长 | **恒定** |

---

## 3. 视锥剔除：`RenderMeshIndirect` 管不管？

### 3.1 它只管"整批"，不管"每个实例"

`RenderParams.worldBounds` 是**整批**的包围盒 —— 一次提交只能给**一个**。
只要这个 bounds 与相机视锥有交集，**这一批全部会被画**。

```
一次提交 500 个实例
  ├─ worldBounds = 覆盖 500 个的大盒子
  └─ 相机能看到盒子的任何一角  →  500 个全部提交给 GPU
```

所以：

| 剔除粒度 | `worldBounds` 能做吗 |
|---|---|
| 整批粗剔除（整批都在相机后面 → 全剔） | ✅ |
| **per-instance 剔除（把 500 个里不可见的挑掉）** | ❌ **必须自己做** |

### 3.2 但 Indirect 天生就是为这件事设计的

钥匙在 **args buffer 的 `instanceCount` 字段可以被随时改写**：

```
间接绘制参数（GraphicsBuffer.Target.IndirectArguments，5 个 uint）
  [0] indexCountPerInstance
  [1] instanceCount          ← ★ 改这个就等于"只画前 N 个"
  [2] startIndex
  [3] baseVertexIndex
  [4] startInstance
```

只要把**可见实例紧凑排列在 buffer 前部**，再写 `instanceCount = 可见数`，
就实现了一次提交内的 per-instance 剔除。

**这是 `RenderMeshInstanced` 做不到的** —— 它的数组长度在 CPU 侧就定死了，
剔掉的实例会留下空洞，没有"只画前 N 个"这种语义。

### 3.3 三种做法

| 方案 | 做法 | 成本（500 单位） | 适用 |
|---|---|---|---|
| **A. 不剔除** | 500 个全提交 | GPU 顶点处理 34.6 万顶点（实测 GPU 非瓶颈），但**给看不见的单位白算骨骼矩阵** | 兜底 |
| **B. CPU 剔除 + compact** | CPU 侧做视锥测试 → 可见索引紧凑到 buffer 前部 → 改写 `instanceCount` | ~0.02–0.05 ms | 曾考虑：CPU 每帧要自己扫一遍并维护紧凑列表 |
| **C. GPU 剔除** ★ | ComputeShader 测试 + 原子计数 → 直接写 args | GPU 侧几微秒，CPU **零参与** | **本项目采用**（见 [GPU绘制-实现架构.md](GPU绘制-实现架构.md) §5 趟 1） |

**本项目的取舍**：把剔除与紧凑放进 GPU 的 compute 趟（方案 C 的形态）—— CPU 侧只写全局参数与发命令，
剔除结果只服务绘制、**不回读**。它同时也让 §3.5 的"不给看不见的单位算骨骼矩阵"自然成立：
紧凑列表就是姿态趟的工作清单。

> 早先"500 个单位没必要上 GPU 剔除"的判断**已作废**：决定它的不是单位数，而是"GPU 侧本来就要跑一趟 compute" ——
> 那之后把剔除留在 CPU，反而多出一份要在 CPU 侧维护的紧凑列表。

### 3.4 一个实践细节

`worldBounds` 设得太小 → 会被错误剔除（整批消失）；设得太大 → 粗剔除失效。

> **常见做法：给一个覆盖全部实例的足够大的 bounds，per-instance 剔除完全靠 `instanceCount` 控制。**

### 3.5 剔除的真正收益在哪

对 GPU 来说，500 个实例全画也就 34.6 万顶点 —— **实测里 GPU 从来不是瓶颈**。

**剔除的主要收益是"不给看不见的单位算骨骼矩阵"**：
如果骨骼矩阵插值（500 × 100 次）只对可见单位做，那部分计算直接按可见比例下降。
所以剔除应该发生在 **ComputeShader 算骨骼矩阵之前**，而不只是"画之前"。

---

## 4. 新老家族对照

| 老（`DrawMesh*`，内置管线时代） | 新（`RenderMesh*`，SRP 时代） |
|---|---|
| `Graphics.DrawMesh` | `Graphics.RenderMesh` |
| `Graphics.DrawMeshInstanced` | `Graphics.RenderMeshInstanced` |
| `Graphics.DrawMeshInstancedIndirect` | `Graphics.RenderMeshIndirect` |

**为什么要出新家族**：老的 `DrawMesh*` 是"立即把绘制塞进当前 CommandBuffer"，
在 SRP（URP/HDRP）下时机不受控，阴影、剔除等行为没有保证。
新家族带 `RenderParams`，会被 SRP 当作**正规绘制请求**处理。

**例外**：`CommandBuffer.DrawMeshInstancedIndirect` 放进 CommandBuffer / 自定义 RenderFeature 里
是正规用法，也是需要精确控制渲染时机时的退路。

---

## 5. 本项目的选型依据

需求：**500 个单位，每个单位每帧的顶点位置都不同**（100 根骨骼、各自独立的动画姿态）。

| 候选 | 能否满足 | 原因 |
|---|---|---|
| `SkinnedMeshRenderer` × 500 | ❌ | 实测 500 单位共 **21.38 ms**（动画 14.13 + 渲染 5.75 + 底座 1.23）；且每单位一次 draw call（实测 1512 次 ≈ 3.84 µs/次） |
| `RenderMeshInstanced` + instanced property 传骨骼 | ⚠️ | 理论可行，但每实例 100 个矩阵 → 100 个属性数组 × 500 元素，笨拙且受 per-instance 缓冲上限约束 |
| **`RenderMeshIndirect` + StructuredBuffer 传骨骼** | ✅ | 数据结构自由、无实例数上限、CPU 提交恒定成本、可直接对接 GPU 剔除 |
| `RenderMeshInstanced` + **动画相位池** | ✅（备选） | 同相位单位共享同一套 100 骨矩阵，绕开"每实例 100 矩阵"的限制；代价是**同相位动作完全同步**（500 单位分 16 组，可能看出克隆感），且 draw call 变成 16 次 |

**主方案**：`RenderMeshIndirect`，每实例带"变换 + 100 骨矩阵"，1 次提交画完 500 个。

---

## 6. 面试话术

被问"为什么用 `RenderMeshIndirect` 而不是 `DrawMeshInstanced`"，分三层讲：

> **第一层：数据接口**
> `DrawMeshInstanced` / `RenderMeshInstanced` 走 GPU Instancing 机制，per-instance 数据的接口是
> **预声明**的 —— 每个实例能带的是有限的几个属性。它解决的是"**同一个 mesh 画很多次，每次位置不同**"。
> 而我们的单位每帧**顶点位置都不一样**（100 根骨骼、每实例独立姿态），需要每实例 100 个矩阵，
> 用 instanced property 传既笨拙又受上限约束。
> `RenderMeshIndirect` 把数据接口**交给 shader 自己定义**，用 `StructuredBuffer` 想怎么排就怎么排。
>
> **第二层：性能账**
> 实测 500 个单位、1512 次 draw call 的提交成本是 5.75 ms，约 **3.84 µs/次**。
> 合并成 1 次 Indirect 提交后，这部分降到 0.1 ms 量级。
>
> **第三层：可扩展性**
> Indirect 的 args buffer 可以被 compute shader 写 —— 将来规模再涨，
> 剔除和 LOD 可以从 CPU 搬到 GPU，**绘制决策权完全交给 GPU（GPU-driven rendering）**，
> 而渲染架构不用改。它和 `RenderMeshInstanced` 的根本区别不是快慢，
> 而是"**绘制参数与每实例数据的控制权在谁手里**"。

---

## 7. 实测数据支撑（本项目）

> ⚠ 下表是 **2026-10-09 首测**（档 A 路径 / 500 单位）。**2026-10-14 复测**：渲染侧 **−6.4 ms**
> （DrawCalls 1492 → 15 ⇒ 约 **4.3 µs/次**）、动画侧 −6.4 ms、底座 1.16 ms —— **结论不变**
> （提交次数才是那笔钱）。完整的现行口径见 [总纲 §2](../README.md) 与 [实现架构 §13](GPU绘制-实现架构.md)。

| 项 | 数值 | 来源 |
|---|---|---|
| 500 单位基线帧时间 | **21.38 ms** | 实测 |
| 其中 draw call 提交 | 5.75 ms / 1512 次 = **3.84 µs/次** | 实测（剥离实验） |
| 手动提交是否投阴影 | ✅ **会**（`RenderMesh` 与 `RenderMeshIndirect` 均验证通过） | 实测 |
| `StructuredBuffer` + `SV_InstanceID` per-instance 通道 | ✅ 通 | 实测 |
| PhysX 布娃娃常态斜率 | 0.62 µs/单位 | 实测 |

详见 `progress-abstract/仍然需要留意的推进/2026-10-09-怪物单位-500单位性能基线与成本归因.md`。
