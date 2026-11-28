# 场景模块 · 目录导览

> **结项状态（2026-10-31）：已完成。** 高度场、流场、尸体坡道与空间哈希均已接入发布包；
> 剩余扩展项按 [设计文档结项审计](../设计文档结项审计-2026-10-31.md)标为不做。
>
> 本目录按**领域子树**组织：每个领域内部再按 `Runtime` / `Data` / `Editor` / `Debug` 分层；
> 设计文档直接放在对应子树顶层，不另建 `Docs/` 目录。

## 目录结构

```text
Scene/
├── README.md
├── SceneDesign.md                      场景模块总纲
├── SceneExtensionsDesign.md            推迟项 / 扩展专题
├── SceneCorpseRollDesign.md            场景侧尸体滚落设计
│
├── Heightfield/                        高度场
│   ├── SceneLayeredHeightfieldDesign.md
│   ├── Runtime/
│   │   ├── ArenaHeightfield.cs
│   │   └── HeightfieldAdjacency.cs
│   ├── Data/
│   │   └── SceneNavData.cs
│   ├── Editor/
│   │   └── ArenaHeightfieldBakerWindow.cs
│
├── Navigation/                         导航与流场
│   ├── FlowFieldDesign.md              每目标×体型一对场、局部增减量与时间切片设计
│   ├── Runtime/
│   │   ├── FlowFieldService.cs         目标注册、ApplyDelta 批次与调度
│   │   ├── FlowField.cs                单场双缓冲、查询与局部下降更新
│   │   ├── FlowFieldSourceBuilder.cs   Tester 同口径源带初始化
│   │   ├── FlowFieldKernels.cs         Burst 图转移与分片构建内核
│   │   └── FlowFieldTypes.cs           目标、源方向与优先级配置
│
├── SpatialHash/                        动态单位空间哈希
│   ├── README.md
│   ├── 空间哈希-设计文档.md
│   ├── Runtime/
│   │   ├── UnitSpatialSnapshot.cs
│   │   ├── UnitSpatialHash.cs
│   │   └── SpatialHashManager.cs
│
├── Lighting/
│   └── Editor/
│       └── LightProbeGridGenerator.cs
│
└── Shared/
    └── Data/
        ├── HeightfieldBodyTypesSO.cs
        └── HeightfieldBodyTypes.asset
```

## 归位规则

| 内容 | 放置位置 |
|---|---|
| 运行时组件、纯 C# 服务、Job / Burst 内核 | `<领域>/Runtime/` |
| ScriptableObject 类型与随代码走的配置资产 | `<领域>/Data/` 或共享领域的 `Shared/Data/` |
| EditorWindow / 烘焙 / 生成工具 | `<领域>/Editor/`（Unity 识别的 Editor 目录） |
| 手工 Play Mode 验证 / 可视化工具 | `<领域>/Debug/` |
| 领域设计文档 | 对应领域子树顶层 |
| 跨领域总纲 / 推迟项 / 跨模块专题 | `Scene/` 顶层 |

## 说明

* `SceneNavData.asset` 是场景实例产物，按场景放在 `Assets/Scenes/<场景名>/`，不放进本目录。
  高度场烘焙窗口会自动绑定当前活动场景的同名目录资产，不会回落到其它场景。
* `HeightfieldBodyTypesSO` 同时被高度场、怪物侧、尸体侧和空间哈希引用，因此放在 `Shared/Data/`。
* `SpatialHash/` 是避障与命中查询共用的动态单位空间服务，不塞进 `Heightfield/` 或未来的 `Navigation/`；首版代码与文档均已落地。
* `Navigation/` 负责消费高度场的邻接表与位图，维护每个 `(目标, 体型)` 的一对直达/源格流场；更新调度以
  `FlowFieldDesign.md` 为准，不允许把一次全量建场压进单帧。
* 当前不引入 `asmdef`；文件移动保持 `.meta` 与 GUID 不变，避免破坏场景 / Prefab / 资产引用。
