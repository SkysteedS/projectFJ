# 空间哈希

> **状态：设计定稿，首版已实现。**
> 完整设计见 [空间哈希-设计文档.md](空间哈希-设计文档.md)。

## 职责

为动态单位提供空间粗筛，服务：

* 单位间避障 / 邻域查询（避障算法已由怪物侧 Burst ORCA 实现）；
* 子弹线段命中查询的候选单位收集。

## 边界

* 只返回候选 `UnitId`，不判断命中骨；
* 第一版哈希覆盖半径 = 代理给出的半径 × `coverageScale`（当前 1.5）；
* 空间哈希不读取 `BodyType` / `HeightfieldBodyTypesSO`；代理直接提供身高和半径；
* 快照带当前帧 `ProxySlotIndex` 与 `Velocity`；反查用槽位数组 + `UnitId` 校验，速度供 ORCA 使用；
* 单位快照与网格数组永久复用，每帧只刷新前 N 条内容和桶内容；
* 避障半径暂不进入哈希覆盖，避障开始实现后再使用自己的精确半径；
* 空间哈希范围独立于高度场，由传入的中心 `Transform`、长宽和 `cellSize` 决定；
* 骨骼精确判定、受击表现和伤害结算不属于本目录。

## 目录

```text
SpatialHash/
├── README.md
├── 空间哈希-设计文档.md
├── Runtime/
│   ├── UnitSpatialSnapshot.cs
│   ├── UnitSpatialHash.cs
│   └── SpatialHashManager.cs
└── Data/             # 参数资产（如需要）
```

首版 `Runtime/` 已包含：

* 空间哈希本体与更新；
* 线段 / 范围查询；
* 与怪物侧单位数据的适配；
* 空间哈希范围 gizmo。

`EnemyManager` 提供 `TryGetUnitById` / `TryGetUnitTestInfo` / `GetUnitTestInfoString` /
`LogUnitTestInfo` / `CopyActiveUnitIds` 作为诊断入口。

场景装配时挂 `SpatialHashManager`，指定 `EnemyManager` 和 `rangeCenter`，再设置长宽、`cellSize`、
覆盖比例与 Gizmo 开关。固定顺序为 `EnemyManager(1000) → SpatialHashManager(1100) → BulletManager(1200)`；
不读取高度场边界。

命中接口的已定稿方案见
[../../Enemy/ExternalInterface/单位解析命中接口-设计文档.md](../../Enemy/ExternalInterface/单位解析命中接口-设计文档.md)。
