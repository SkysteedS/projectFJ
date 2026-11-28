# RagDoll

> 模块定位与上下位关系见 [怪物层总纲](../README.md)：布娃娃组件是**档 A（近处实体）**的实现，
> 同时也是受击姿态表的录制来源（表本身见 `../Baked/物理侧烘焙-设计文档.md`）。

## 这里有什么

| 路径 | 性质 |
|---|---|
| **`Runtime/RagdollBlend.cs`** | **运行时组件（正式系统的一部分）**。混合、参与集合、复位、驱动目标、偏移滤波都在里面（窗口**形状**已搬家到 [`../CPU/Runtime/EnemyWindowCurve.cs`](../CPU/Runtime/EnemyWindowCurve.cs)，本组件只转发）。对外有两组入口：`Hit()` + **`TickSelfDriven()`**（自驱动）与 `BeginWindow` / `AdvanceWindowExternal` / `EndWindowExternal`（外部驱动）—— 见下方「两条驱动路径」。**本组件不注册任何 Unity 生命周期回调** |
| ~~`RagdollHitPreview.cs`~~ | **已移除**。烘焙工具 `../Baked/Runtime/HitBakePlay.cs` 只调 `Hit()`，不碰混合实现 |
| `Editor/BuildRagdollWindow.cs` | 构建工具：在选中的角色实例上建 **12 刚体 + 11 关节**（**骨骼零碰撞体**；模型根玩家阻挡胶囊另行保留） |
| `布娃娃参与动画-设计文档.md` | 设计 + 结论。**§8 是"核心问题与解法"**（rig 参数 / 驱动 / 复位 / 抖动），§8.5 是结项冻结与不做项 |

## 两条驱动路径（互斥，由"谁先开窗"决定）

| 路径 | 谁开窗 | 窗口时钟归谁 | 现在谁在用 |
|---|---|---|---|
| **自驱动** | `Hit()` 只**登记** → **持有方显式调用 `TickSelfDriven()`** 开窗（必须在动画求值之后） | **组件自己跑**：`windowSeconds` 到期即关；窗口内再受击 = **软重启**（这条分支只服务自驱动路径 —— 调用方都不在窗口内重触发，实际走不到；游戏侧的重触发由 CPU 侧代理统一处理） | 烘焙工具 `../Baked/Runtime/HitBakePlay.cs`、基准 `../benchmark/Runtime/MonsterBenchmark.cs` —— **它们各自在帧末显式推一步** |
| **外部驱动** | `BeginWindow()` 当场开窗（同样要求**动画求值之后**调用） | **CPU 侧代理**：逐帧 `AdvanceWindowExternal(τ, w, driveWeight)` 喂进来（**`driveWeight` = 0 就是"无驱动"**，连续受击的保持段用它把姿态保持住），到点 `EndWindowExternal()` | 怪物层**档 A**（[CPU 侧实现架构](../CPU/CPU侧-实现架构.md) §4.4、§5.2） |

两条路径共用同一个开窗内核（划参与集合 → 复位到**这一帧**动画姿态 → 脱开 → 冲量），顺序是硬要求；
差别只在"窗口时钟归谁"：

* **自驱动**：谁用谁每帧调一次 `TickSelfDriven()`（**组件不再有 Unity 回调** —— 调用方本来就要自己决定时机，
  而回调会让"窗口归外部驱动"的档 A 实体每帧白进一次、进去才发现该拒绝）。
* **外部驱动**：由代理逐帧喂 τ / w / `driveWeight`；喂进来的 `w` 用 [`EnemyWindowCurve`](../CPU/Runtime/EnemyWindowCurve.cs)
  算 —— **两条路径用的是同一份曲线实现**，所以档 A 的受击手感与烘焙口径 / GPU 消费端完全同式。
* **驱动权重**（外部驱动独有）：1 = 目标就是动画姿态（打完自己站回去，与烘焙口径一致）；
  **0 = 目标改成物理骨当前姿态**（关节误差 0 ⇒ 弹簧不出力）⇒ 物理不再把骨拉回动画、
  姿态被**保持住**，而参与骨仍是 dynamic、照旧自由演化（**不钉住**）；中间值用于回正段的平缓过渡。
  开新窗口一律复位为 1 ⇒ **单次受击与烘焙逐字一致**。

## 建布娃娃：`Editor/BuildRagdollWindow.cs`

菜单 **`RagDoll / Build Ragdoll`** 打开窗口：

1. 把角色实例从 Hierarchy **拖到窗口的目标字段**里（不依赖 Selection，点到别处不会打断）
2. 选层（内置 Layer 下拉）
3. 点 **Build**

窗口会自己先自检：目标有没有 Animator、Avatar 是不是 humanoid、12 个槽位映射全不全。**有问题会在窗口里直接写出来**，不用去翻 Console。点完 Build 的结果也留在窗口底部。

窗口里有个可展开的 **「看一下 Avatar 映射到了哪些骨」**，列的是 `槽位名 → 实际骨名` —— 用来核对 Avatar 到底把哪根骨配到了哪个槽位。

## 诊断脚本（已移除）

排查期用过两个诊断脚本，**现已按约定清理**（只保留结论，需要时按记录重建）：

| 脚本 | 回答的问题 | 结论记在哪 |
|---|---|---|
| `RagdollBlendProbe` / `RagdollJitterProbe` | 混合输出的微幅高频抖动 | 设计文档 §8.4（原因与偏移滤波） |

> 那两个脚本是**只读诊断**（退出 Play 后场景恢复原样）；现在承担施力的两个入口
> （`../Baked/Runtime/HitBakePlay.cs`）同样是**只调 `Hit()`**
> （走自驱动路径，**并且各自每帧显式调 `TickSelfDriven()`**）；
> 档 A 走外部驱动路径，入口在代理侧（`../CPU/Runtime/EnemyBody.cs` 转发）。

## 骨骼定位走 Avatar，不猜名字

```csharp
animator.GetBoneTransform(HumanBodyBones.LeftLowerArm)
```

FBX 里骨骼的**真实名字**和 Unity 的 humanoid **槽位名**通常不是一回事（这个模型里是 `Left arm` / `Left elbow` / `Left leg` 之类）。名字解析一定会错，而 Avatar 已经做过映射了，直接用它。

骨表里写的全是 `HumanBodyBones` 槽位（`LeftUpperArm`、`LeftLowerLeg`…），不是字符串。

它会在选中物体下面建一个 **`Muscles`** 层级：

```
qiuqiu
├─ CapsuleCollider      (模型根；只阻碍玩家移动)
└─ Muscles
   ├─ Hips              (Rigidbody + 无关节)
   │  ├─ Spine          (Rigidbody + ConfigurableJoint → Hips)
   │  │  └─ Chest       (... → Spine)
   │  │     ├─ Head     (... → Chest)
   │  │     ├─ LeftUpperArm  → Chest
   │  │     │  └─ LeftLowerArm → LeftUpperArm
   │  │     └─ RightUpperArm → Chest
   │  │        └─ RightLowerArm → RightUpperArm
   │  ├─ LeftUpperLeg   → Hips
   │  │  └─ LeftLowerLeg → LeftUpperLeg
   │  └─ RightUpperLeg  → Hips
   │     └─ RightLowerLeg → RightUpperLeg
```

12 刚体 / 0 骨骼碰撞体 / 11 关节；模型根另有 1 个玩家阻挡胶囊。**建完之后直接改组件** ——
半径、质量、关节参数都在 Inspector 里，不要回头改工具里的数字。

再点一次 Build 会先删掉旧的（可 Ctrl+Z）。

## 两个刻意的默认值

| | 现状（2026-10-14） |
|---|---|
| 刚体 `isKinematic = true` | **常态就该收着** —— 怎么激活已经定了：受击时组件按参与集合解开（`ReleaseActive`）、窗口结束收回（`PinInternal`），开启 / 复位 / 收回全在 `RagdollBlend` 内部（设计文档 §6） |
| 关节驱动 `spring = damper = maxForce = 0`（**建骨架时的初值**） | 建完就由 `Editor/BuildRagdollWindow.cs` **按 `I_eff` 反算并写死在 prefab 上**（f = 0.5 / 0.4 / 0.8 Hz，ζ = 0.7）；组件**不写**这些参数。最终值见 [参数手册 §5](布娃娃参数手册.md) |

## 已经排除的

- **受击参数资产**（原来的 HitProfile）—— 删了
- **运行时的控制组件**（原来的 RagdollController）—— 删了
- 层与碰撞矩阵的自动配置 —— 你自己配

## 结项后的不做项

**权威裁决见 [设计文档结项审计](../../设计文档结项审计-2026-10-31.md)。**
设计文档 §8.5 的穿模精修、手感细调、额外物理参数验证等均标为不做；跨模块命中链路已完成。

| 项 | 在哪 |
|---|---|
| 命中点 → 骨（解析几何） | **不在本层但已落地**：`Enemy/Hit` 用完整 Avatar Profile 做 Capsule / Sphere 查询；本层只接收标准 `HumanBodyBones`，再由 [`../CPU/Runtime/EnemyHitBoneMap.cs`](../CPU/Runtime/EnemyHitBoneMap.cs) 映射到 A/B 受力骨 |

> A 档预制体根部另有 1 个整体 CapsuleCollider，只用于阻碍玩家移动；它不属于布娃娃骨碰撞，
> 不参与枪弹、解析命中或空间哈希。
| 角限位防穿模精修 | **不做** |
| `maxAngularVelocity` 专项调整 | **不做**，保持当前 PhysX 默认值 |
| `HitProfile` 历史设计稿 | 已删除，不属于当前实现 |
| 额外死亡表现 | **不做**；死亡已接入尸体 Dying/Pool 与滚落链路 |

> 早期这份清单里的几项已经落地：作用范围 = 表达窗口（设计文档 §2）、传播 = 参与集合（§6.2）、
> 最终参数（质量 / 惯量 / 限位 / `axis` / 驱动）= §8.1、**受击骨映射 = [总纲 §5 契约 7](../README.md)**。
