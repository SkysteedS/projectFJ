# 骨骼命中体积 Profile

## 用途

为命中计算提供**骨骼局部空间**的触发体积。运行时只做解析几何测试，不使用 Collider。

模型可以使用非标准 FBX 骨骼；工具和运行时一律通过标准 `HumanBodyBones` 槽位映射：

```text
Animator.GetBoneTransform(HumanBodyBones.X)
```

不按 FBX 骨骼名字猜。

## 数据

`BoneHitProfileAsset` 按**完整标准 Avatar 骨骼结构**保存形状：

- `Capsule`：局部起点 → 局部终点 + 半径；
- `Sphere`：局部球心 + 半径；
- 一根骨可以挂多个形状，用于大头、毛绒圈、异形躯干等部位。

形状坐标是**骨骼局部空间**，因此 A 档真实 Animator 和 B 档移动表姿态都能复用同一份 profile。

## 工具

菜单：

```text
CustomTool / Enemy / 烘焙工具 / 骨骼命中体积 Profile
```

流程：

1. 指定模型 Prefab；
2. 创建或指定 `BoneHitProfileAsset`；
3. 工具用 `GetBoneTransform` 解出完整 Avatar 槽位；
4. 点“核心 12 骨恢复默认”给核心受力骨生成骨段胶囊起点；
5. 在 Scene 视图拖动端点/半径，给头部毛绒圈等部位追加 Sphere/Capsule；
6. 保存并通过校验。

默认半径只是起点，不是最终命中精度；异形部位必须手工修正。

动态预览：

- 在工具里指定 `预览 Controller`（例如 `Monster.controller`）；
- 选择状态、速度，打开“播放动画”；
- Gizmo 会跟随当前骨骼姿态实时更新，用来核对标准槽位与实际 FBX 骨的绑定是否正确。

工具列表和 Scene Gizmo 的主键是**标准 `HumanBodyBones` 槽位**；实际 FBX 骨名只作为内部
Avatar 绑定显示在“Avatar 标准槽位 → 实际骨骼（内部映射）”区域，不参与 profile 的身份定义。

当前 `Data/BoneHit_qiuqiu.asset` 已补齐完整 Avatar 槽位；现有形状集中在核心 12 骨，
其余槽位为空，打开工具后可按需给手指、脚、毛绒圈等追加形状。

## 运行时边界

Profile 覆盖完整 Avatar 骨结构；命中可以落在任意标准槽位，最终由已有的
[EnemyHitBoneMap](../CPU/Runtime/EnemyHitBoneMap.cs) 把标准槽位映射到 A/B 两档实际受力骨。

A 档预制体的整体 CapsuleCollider 只用于阻碍玩家移动，不进入命中 Profile；它的图层和碰撞矩阵已隔离，
枪弹与解析查询都不会读取该 Collider。

子弹侧通过 `EnemyManager.QueryHits` 传入空间哈希候选 `UnitId`、本帧线段与子弹半径。
怪物侧在 Burst Job 中并行测试候选单位：

- A 档读取当前 Animator 骨骼；
- B 档从 `LocomotionBakeAsset` 采样，不读取 GPU；
- 每个单位只返回最早命中的一根骨；
- 胶囊命中返回命中点沿胶囊轴的 `AlongBone`；
- 返回值按沿线 `T` 升序排列，由子弹侧裁决最终命中。

手雷爆炸另走 `EnemyManager.QueryExplosionHits`：空间哈希只做一次范围粗筛，之后每个候选单位的骨骼姿态
只准备一次，并做爆炸球与全部骨骼形状的范围求交。每个单位一次爆炸只返回距离中心最近的一条命中，
因此单位层不会对同一受击窗口重复施力。

当前子弹接线：

- `EnemyHitQueryService` 复用空间哈希筛选与 `QueryHits` 缓冲；
- 瞄准落点通过当前枪械 `BulletManager.TryQueryNearestEnemyHit` 做同一条线段查询，只读取最近骨骼命中点，
  不施力；场景 PhysX 与怪物命中取沿线最近者，墙体仍可遮挡；
- 步枪 / 手枪弹比较物理扫掠和解析怪物命中的最早距离，怪物更近时停位、扣伤害并施加骨骼冲量；
- 手雷飞行阶段的怪物解析查询当前临时关闭（原代码保留）；引信到点后走 `QueryExplosionHits`，按距离衰减施加伤害、冲量与脚本击飞；
- 触发半径与基础伤害来自 `BulletData.sweepRadius` / `damage`；实际扣血再乘
  `EnemyHitBoneMap.damageMultiplier`。冲量由 `bulletWeight × 当前速度大小` 计算，速度已包含重力累积。

接口与返回字段见
[单位解析命中接口-设计文档](../ExternalInterface/单位解析命中接口-设计文档.md) §5.0。
