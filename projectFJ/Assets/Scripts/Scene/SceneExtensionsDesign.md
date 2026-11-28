# 场景模块扩展边界

当前场景基线使用单张均匀分层高度场、邻接掩码、可移动位图、Direct / Source / EdgeIngress 流场、空间哈希与 Burst ORCA。

以下内容不在当前交付范围：

- 薄几何保守光栅化；
- 独立细静态距离场；
- 运行时障碍层；
- 多方案空间划分；
- NavMesh、A* Pathfinding Project、Detour tile cache 等对照实现。

当前设计以已交付场景、导航、尸体坡道和发布包验收结果为准。
