using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

/// <summary>
/// 高度场的**几何上下文**：一次加载后不变的一组标量与维度，让内核与 Job 不用背一长串参数。
/// 全部是 blittable 字段，可以进 Burst。
///
/// 索引约定（与设计文档 §3 / §14.2 一致，**代码约定，不由资产自描述**）：
/// - <c>col</c> 就是载荷里的记录下标（含 halo）：<c>col = (r + 1) * columnsPerRow + (c + 1)</c>，r/c 是可玩区 0 基行列；
/// - <c>cellId = col * slotCapacity + slot</c>；
/// - 可玩行 r 为奇数 ⇒ 该行整体右移半格（d/2）；换到数组行号上即"数组行偶 ⇒ 右移"。
/// </summary>
public struct HeightfieldGeometry
{
    /// <summary>每列槽上限 K（载荷布局依赖它）。</summary>
    public int slotCapacity;

    /// <summary>单条列头记录的字节数 align4(2 + 5K)。</summary>
    public int columnStride;

    /// <summary>每行几列，**含 halo**（W'）。</summary>
    public int columnsPerRow;

    /// <summary>列总数（含 halo）= W' × H'。</summary>
    public int columnCount;

    /// <summary>可玩区列数（W' − 2）。</summary>
    public int playableColumns;

    /// <summary>可玩区行数（H' − 2）。</summary>
    public int playableRows;

    /// <summary>台阶高度（**定点单位**，掩码谓词上界）：加载时由世界值换算一次，热路径全程整数比较。</summary>
    public int climbFixed;

    /// <summary>下落阈值（**定点单位**，掩码谓词下界）。</summary>
    public int dropFixed;
}

/// <summary>
/// 高度场的内核（全部 <c>[BurstCompile]</c> 静态函数）：
/// - **寻路侧**（流场 job）与**主线程侧**共用同一套索引换算与谓词（设计文档 §3.6 末）；
/// - 掩码与位图的**唯一写者**是这些函数，<c>slotY</c> 的写只在主线程（见 <see cref="ArenaHeightfield"/>）。
///
/// 三个谓词（设计文档 §0.5 / §3.5，三条正交判据）：
/// <code>
/// 几何可达 A→B  ⇔  B 存在 ∧ −drop ≤ slotY[B] − slotY[A] ≤ climb          // 进 adjMask，非对称
/// 可移动(格,体型) ⇔  足迹窗口全部通过 ∧ ceilY − slotY ≥ 体高              // 进 moveBits
/// 足迹窗口通过   ⇔  半径 R 圈内每一列都「存在 ∧ 与本格高差 ≤ climb」       // 对称
/// </code>
/// </summary>
public static class HeightfieldKernels
{
    #region 布局常量与记录读取

    /// <summary>掩码按 8 槽定宽（位布局不随 K 变，设计文档 §0.2）。</summary>
    public const int MaxSlots = 8;

    /// <summary>6 个方向各占一段位（每段 8 位）。</summary>
    public const int SlotsPerDirection = 8;

    /// <summary>方向数（六边形 6 邻域）。</summary>
    public const int DirectionCount = 6;

    /// <summary>记录内 <c>count</c> 的偏移。</summary>
    public const int OffsetCount = 0;

    /// <summary>记录内 <c>slotY[]</c> 的偏移。</summary>
    public const int OffsetSlotY = 2;

    /// <summary>无天花板哨兵（int16 最大值）。</summary>
    public const short CeilSentinel = short.MaxValue;

    /// <summary>记录内 <c>ceilY[]</c> 的偏移。</summary>
    public static int OffsetCeilY(int slotCapacity) { return 2 + 2 * slotCapacity; }

    /// <summary>单条记录字节数 = align4(2 + 5K)。</summary>
    public static int Stride(int slotCapacity) { return (2 + 5 * slotCapacity + 3) & ~3; }

    /// <summary>格索引 = 列索引 × K + 槽号。</summary>
    public static int CellId(int col, int slot, int slotCapacity) { return col * slotCapacity + slot; }

    /// <summary>格索引 → 列索引。</summary>
    public static int ColOf(int cellId, int slotCapacity) { return cellId / slotCapacity; }

    /// <summary>格索引 → 槽号。</summary>
    public static int SlotOf(int cellId, int slotCapacity) { return cellId - (cellId / slotCapacity) * slotCapacity; }

    /// <summary>小端 int16 读取（Unity 各平台均为小端，与烘焙工具的写入一致）。</summary>
    [BurstCompile]
    public static int ReadI16(NativeArray<byte> payload, int offset)
    {
        return (short)(payload[offset] | (payload[offset + 1] << 8));
    }

    /// <summary>小端 int16 写入。</summary>
    [BurstCompile]
    public static void WriteI16(NativeArray<byte> payload, int offset, int value)
    {
        payload[offset] = (byte)(value & 0xFF);
        payload[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    /// <summary>该列有几个面（0 = 空洞）。占用判定一律用它，不用掩码（设计文档 §0.4）。</summary>
    [BurstCompile]
    public static int CountAt(NativeArray<byte> payload, int col, int stride)
    {
        return payload[col * stride + OffsetCount];
    }

    /// <summary>第 slot 个面的定点高度。</summary>
    [BurstCompile]
    public static int SlotYAt(NativeArray<byte> payload, int col, int slot, int stride)
    {
        return ReadI16(payload, col * stride + OffsetSlotY + 2 * slot);
    }

    /// <summary>第 slot 个面的天花板定点高度（<see cref="CeilSentinel"/> = 无天花板）。</summary>
    [BurstCompile]
    public static int CeilYAt(NativeArray<byte> payload, int col, int slot, int stride, int slotCapacity)
    {
        return ReadI16(payload, col * stride + OffsetCeilY(slotCapacity) + 2 * slot);
    }

    #endregion

    #region 行列与轴向换算

    /// <summary>数组行号（含 halo 偏移）是否属于"右移半格"的那些行：数组行偶 ⇔ 可玩行奇。</summary>
    [BurstCompile]
    public static bool RowShifted(int arrayRow) { return (arrayRow & 1) == 0; }

    /// <summary>列索引 → 可玩行（可为 −1，即顶部 halo 行）。</summary>
    [BurstCompile]
    public static int PlayableRowOf(int col, int columnsPerRow) { return col / columnsPerRow - 1; }

    /// <summary>列索引 → 可玩列（可为 −1，即左侧 halo 列）。</summary>
    [BurstCompile]
    public static int PlayableColOf(int col, int columnsPerRow) { return col - (col / columnsPerRow) * columnsPerRow - 1; }

    /// <summary>可玩 (行, 列) → 列索引。</summary>
    [BurstCompile]
    public static int ColumnOf(int row, int column, int columnsPerRow) { return (row + 1) * columnsPerRow + (column + 1); }

    /// <summary>odd-r 偏移坐标 → 轴向 q（负行同样自洽，halo 行也走这条）。</summary>
    [BurstCompile]
    public static int AxialQ(int row, int column) { return column - ((row - (row & 1)) >> 1); }

    /// <summary>轴向 q → 偏移列号。</summary>
    [BurstCompile]
    public static int OffsetColumn(int row, int q) { return q + ((row - (row & 1)) >> 1); }

    /// <summary>轴向偏移的六边形距离（球半径用）。</summary>
    [BurstCompile]
    public static int HexDistance(int2 axialOffset)
    {
        int a = math.abs(axialOffset.x);
        int b = math.abs(axialOffset.y);
        int c = math.abs(axialOffset.x + axialOffset.y);
        return (a + b + c) >> 1;
    }

    /// <summary>
    /// 6 个方向的**列索引偏移**（设计文档 §3.2 的表）。<paramref name="shifted"/> 取本行的右移属性
    /// （见 <see cref="RowShifted"/>）：0=E、1=W、2=NE、3=NW、4=SE、5=SW。
    /// </summary>
    [BurstCompile]
    public static int DirectionColumnOffset(bool shifted, int direction, int columnsPerRow)
    {
        if (direction == 0) return 1;                 // E
        if (direction == 1) return -1;                // W
        if (direction == 2) return shifted ? -columnsPerRow + 1 : -columnsPerRow;      // NE
        if (direction == 3) return shifted ? -columnsPerRow : -columnsPerRow - 1;      // NW
        if (direction == 4) return shifted ? columnsPerRow + 1 : columnsPerRow;        // SE
        return shifted ? columnsPerRow : columnsPerRow - 1;                            // SW
    }

    /// <summary>该方向占用的掩码段起点（bit = direction * 8 + slot）。</summary>
    [BurstCompile]
    public static int DirectionBitBase(int direction) { return direction * SlotsPerDirection; }

    /// <summary>该方向的邻接段是否至少有一个可达落点；只读高度场预计算边，不叠加体型足迹。</summary>
    [BurstCompile]
    public static bool HasReachableDirection(ulong mask, int direction)
    {
        ulong directionMask =
            ((1UL << SlotsPerDirection) - 1UL) <<
            DirectionBitBase(direction);
        return (mask & directionMask) != 0UL;
    }

    /// <summary>
    /// 6 个方向的**格索引偏移**（= 列偏移 × K），对应设计文档 §7.1 里的 `dirCellOffset`。
    ///
    /// ⚠ **别用错**：掩码存的是"往哪个方向、哪个槽"，而搜索里的下标是**格索引**（`cellId = col*K + slot`）。
    /// "邻居列的槽基址" = 本格所在列的槽基址 + **本函数**（格单位），
    /// **不是** <see cref="DirectionColumnOffset"/>（那是列单位、只对列索引有效）—— 两者差一个 ×K。
    /// </summary>
    [BurstCompile]
    public static int DirectionCellOffset(bool shifted, int direction, int columnsPerRow, int slotCapacity)
    {
        return DirectionColumnOffset(shifted, direction, columnsPerRow) * slotCapacity;
    }

    #endregion

    #region 世界坐标 ↔ 列

    /// <summary>
    /// **增量重算掩码（清单版）**：一次调用把整张"本帧待重算列"清单走完。
    /// 小清单走这条路（不开 Job），大清单走 <see cref="RebuildAdjacencyJob"/> —— 两边跑的是同一个
    /// <see cref="BuildColumnMask"/>，结果逐格相同（设计文档 §6.2 的"一条管线"）。
    ///
    /// 存在的理由就是**别逐列一次托管→Burst 往返**：7 列就是 7 次带安全检查的跨界调用，
    /// 而一次 chunky 调用的固定开销只有一份。
    /// </summary>
    [BurstCompile]
    public static void RebuildAdjacencyForColumns(NativeArray<byte> payload, NativeArray<ulong> adjacencyMask,
                                                  HeightfieldGeometry geo, NativeArray<int> dirtyColumns, int dirtyCount)
    {
        for (int i = 0; i < dirtyCount; i++)
        {
            BuildColumnMask(payload, adjacencyMask, geo, dirtyColumns[i]);
        }
    }

    /// <summary>
    /// 列内取"**≤ <paramref name="queryFixed"/> 的最高面**"（"我下面最高的面"）。
    /// 与 <see cref="ResolveSlot"/> 的分工：那个是"我在哪一格"（带 ±容差窗口），这个是"我下面有什么面"（无窗口）。
    /// </summary>
    /// <returns>整列都比 `queryFixed` 高（或空列）返回 false。</returns>
    [BurstCompile]
    public static bool HighestSlotAtOrBelow(NativeArray<byte> payload, int col, int queryFixed, int stride,
                                            out int fixedY)
    {
        fixedY = 0;
        int count = CountAt(payload, col, stride);
        int best = int.MinValue;
        for (int s = 0; s < count; s++)
        {
            int y = SlotYAt(payload, col, s, stride);
            if (y <= queryFixed && y > best) best = y;
        }
        if (best == int.MinValue) return false;
        fixedY = best;
        return true;
    }

    /// <summary>
    /// **找最近的可落面**（给 transform 用）：从 <c>(x,z)</c> 所在列起**一圈圈向外扫**，跳过空列，
    /// 在扫描范围内取**三维距离最近**的那个面。
    ///
    /// 为什么不能建立在"本列查询"之上：要找的点**自己就可能落在空列上**（或场地外），
    /// 那时"本列有没有面"无从谈起 —— 必须先把 XZ 向外扫到高度场覆盖范围内。
    ///
    /// 参数：<paramref name="bodyType"/> ≥ 0 时只认该体型可移动的格（读 <c>moveBits</c>），−1 不筛体型；
    /// <paramref name="maxRadius"/> 是**平面**搜索半径（米），垂直距离不截断、只参与"最近"的比较。
    /// 零物理查询、零分配。
    /// </summary>
    [BurstCompile]
    public static bool TrySnapNearest(NativeArray<byte> payload, NativeArray<byte> moveBits, HeightfieldGeometry geo,
                                      float x, float y, float z, float originX, float originZ, float spacing,
                                      float rowPitch, float heightOriginY, float heightStep,
                                      float maxRadius, int bodyType, int bytesPerType,
                                      out int cellId, out float2 snappedXZ, out int snappedFixedY)
    {
        cellId = -1;
        snappedXZ = new float2(x, z);
        snappedFixedY = 0;

        int centerCol = WorldToColumn(x, z, originX, originZ, spacing, rowPitch, geo);
        if (centerCol < 0) return false;

        int row = PlayableRowOf(centerCol, geo.columnsPerRow);
        int q = AxialQ(row, PlayableColOf(centerCol, geo.columnsPerRow));

        // 六边形圈 k 里**最近**的列心距离 ≈ k·(√3/2)·d，据此把"平面半径"换成圈数上限
        int maxRings = (int)math.floor(maxRadius / (0.8660254f * spacing));
        int bitOffset = bodyType >= 0 ? bodyType * bytesPerType : 0;

        float bestSq = float.MaxValue;
        for (int ring = 0; ring <= maxRings; ring++)
        {
            for (int dq = -ring; dq <= ring; dq++)
            {
                for (int dr = -ring; dr <= ring; dr++)
                {
                    if (HexDistance(new int2(dq, dr)) != ring) continue;

                    int r = row + dr;
                    if (r < -1 || r > geo.playableRows) continue;
                    int c = OffsetColumn(r, q + dq);
                    if (c < -1 || c > geo.playableColumns) continue;

                    int col = ColumnOf(r, c, geo.columnsPerRow);
                    int count = CountAt(payload, col, geo.columnStride);
                    if (count == 0) continue;                       // 空列：没有面，跳过（不能靠"本列查询"）

                    float2 center = ColumnCenterXZ(r, c, originX, originZ, spacing, rowPitch);
                    float dx = center.x - x, dz = center.y - z;

                    for (int s = 0; s < count; s++)
                    {
                        if (bodyType >= 0 && !MoveableBit(moveBits, bitOffset, CellId(col, s, geo.slotCapacity)))
                        {
                            continue;                               // 该体型站不住 ⇒ 不是"可落点"
                        }

                        float sy = heightOriginY + SlotYAt(payload, col, s, geo.columnStride) * heightStep;
                        float dy = sy - y;
                        float sq = dx * dx + dy * dy + dz * dz;
                        if (sq < bestSq)
                        {
                            bestSq = sq;
                            cellId = CellId(col, s, geo.slotCapacity);
                            snappedXZ = center;
                            snappedFixedY = SlotYAt(payload, col, s, geo.columnStride);
                        }
                    }
                }
            }
        }

        return cellId >= 0;
    }

    /// <summary>
    /// 世界 XZ → 列索引：**取最近格心**（六边形是格心点阵的 Voronoi 胞，最近格心即所属格）。
    /// 只在估算值 ±1 行 / ±1 列里比距离，并把候选夹进 [−1, 可玩范围]，越界查询因此落到 halo 列
    /// （halo 恒为空列 ⇒ 后续一律"没有面"）。
    /// </summary>
    [BurstCompile]
    public static int WorldToColumn(float x, float z, float originX, float originZ, float spacing,
                                    float rowPitch, HeightfieldGeometry geo)
    {
        int row = (int)math.round((z - originZ) / rowPitch);
        row = math.clamp(row, -1, geo.playableRows);

        int bestCol = -1;
        float bestSq = float.MaxValue;

        for (int dr = -1; dr <= 1; dr++)
        {
            int r = row + dr;
            if (r < -1 || r > geo.playableRows) continue;

            bool shifted = (r & 1) != 0;
            float shift = shifted ? spacing * 0.5f : 0f;
            int column = (int)math.round((x - originX - shift) / spacing);
            column = math.clamp(column, -1, geo.playableColumns);

            for (int dc = -1; dc <= 1; dc++)
            {
                int c = column + dc;
                if (c < -1 || c > geo.playableColumns) continue;

                float wx = originX + c * spacing + shift;
                float wz = originZ + r * rowPitch;
                float dx = x - wx, dz = z - wz;
                float sq = dx * dx + dz * dz;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    bestCol = ColumnOf(r, c, geo.columnsPerRow);
                }
            }
        }

        return bestCol;
    }

    /// <summary>可玩 (行, 列) 的格心世界 XZ。</summary>
    [BurstCompile]
    public static float2 ColumnCenterXZ(int row, int column, float originX, float originZ, float spacing, float rowPitch)
    {
        float shift = (row & 1) != 0 ? spacing * 0.5f : 0f;
        return new float2(originX + column * spacing + shift, originZ + row * rowPitch);
    }

    #endregion

    #region 列内选面与改高度

    /// <summary>
    /// 列内选面：**与查询高度 <paramref name="queryFixed"/> 相差 ≤ <paramref name="toleranceFixed"/> 的面里取最高的那个**；
    /// 一个都没有返回 −1。查询入口与修改入口共用这一条规则（设计文档 §0.5 + 组件的容差参数）。
    /// </summary>
    [BurstCompile]
    public static int ResolveSlot(NativeArray<byte> payload, int col, int queryFixed, int toleranceFixed,
                                  int slotCapacity, int stride)
    {
        int count = CountAt(payload, col, stride);
        int best = -1;
        int bestY = int.MinValue;

        for (int s = 0; s < count; s++)
        {
            int y = SlotYAt(payload, col, s, stride);
            int diff = y - queryFixed;
            if (diff < 0) diff = -diff;
            if (diff <= toleranceFixed && y > bestY)
            {
                bestY = y;
                best = s;
            }
        }

        return best;
    }

    /// <summary>
    /// 把 <paramref name="deltaFixed"/> 加到第 <paramref name="slot"/> 个面的高度上（**唯一改 <c>slotY</c> 的地方**，
    /// 只从主线程调用）。写回的值夹在 [0, MaxFixedHeight]，返回是否真的变了。
    /// <c>ceilY</c> 不动：盖印不改结构，也不改天花板（设计文档 §0.8 步骤 2）。
    /// </summary>
    [BurstCompile]
    public static bool ApplyDeltaY(NativeArray<byte> payload, int col, int slot, int deltaFixed, int stride)
    {
        int offset = col * stride + OffsetSlotY + 2 * slot;
        int current = ReadI16(payload, offset);
        int next = current + deltaFixed;
        if (next < 0) next = 0;
        if (next > CeilSentinel - 1) next = CeilSentinel - 1;
        if (next == current) return false;
        WriteI16(payload, offset, next);
        return true;
    }

    #endregion

    #region 邻接掩码（几何的纯函数）

    /// <summary>
    /// 重算**一列**所有格的邻接掩码（设计文档 §5.2）。纯函数：只读"本列 + 6 邻列"的几何，
    /// 写自己的掩码，**没有反向边簿记** —— 因此 <c>A→B</c> 与 <c>B→A</c> 在同一批里各算一次、
    /// 读同一份几何，结果必然一致。
    ///
    /// 未占用的槽（<c>slot ≥ count</c>）写 0，保证重建后不留旧位。
    /// </summary>
    [BurstCompile]
    public static void BuildColumnMask(NativeArray<byte> payload, NativeArray<ulong> adjacencyMask,
                                       HeightfieldGeometry geo, int col)
    {
        int stride = geo.columnStride;
        int k = geo.slotCapacity;
        int count = CountAt(payload, col, stride);
        bool shifted = RowShifted(col / geo.columnsPerRow);

        for (int s = 0; s < k; s++)
        {
            ulong mask = 0UL;

            if (s < count)
            {
                int baseY = SlotYAt(payload, col, s, stride);
                int baseCeil = CeilYAt(payload, col, s, stride, k);

                for (int d = 0; d < DirectionCount; d++)
                {
                    int neighbour = col + DirectionColumnOffset(shifted, d, geo.columnsPerRow);
                    if (neighbour < 0 || neighbour >= geo.columnCount) continue;

                    int neighbourCount = CountAt(payload, neighbour, stride);
                    int bitBase = DirectionBitBase(d);
                    for (int t = 0; t < neighbourCount; t++)
                    {
                        int neighbourY = SlotYAt(payload, neighbour, t, stride);
                        int dy = neighbourY - baseY;
                        if (dy < -geo.dropFixed || dy > geo.climbFixed) continue;

                        // **跨格天花板**（与体型无关的几何事实）：垂直行程不得穿过"较低那一格"的天花板。
                        // 挡的是"桥面 ↔ 被尸堆垫高的桥下地面"这类必须穿过桥板才能走的边 —— 只看高差的谓词看不见它。
                        // 同高（dy == 0）没有垂直行程，不受影响；哨兵（无天花板）恒真。
                        if (dy != 0)
                        {
                            int lowerCeil = dy < 0 ? CeilYAt(payload, neighbour, t, stride, k) : baseCeil;
                            int travelTop = dy < 0 ? baseY : neighbourY;
                            if (lowerCeil != CeilSentinel && travelTop > lowerCeil) continue;
                        }

                        mask |= 1UL << (bitBase + t);
                    }
                }
            }

            adjacencyMask[col * k + s] = mask;
        }
    }

    #endregion

    #region 可移动位图（按体型）

    /// <summary>
    /// 可移动判据（三条，全过才算可移动）：
    /// 1. **自身净空**：<c>ceilY[本格] − slotY[本格] ≥ 体高</c>；
    /// 2. **足迹窗口**（身宽、**只被"更高"的面阻挡**）：半径 <paramref name="windowRadius"/> 圈内的每一列都"存在 ∧
    ///    **不是每一面都比本格高出一个台阶以上**" —— 纯局部窗口检查，**不使用距离场**（设计文档 §6.1）；
    /// 3. **跨格净空**（体高，建立在几何掩码的合法入边之上）：
    ///    只处理 <c>AdjacencyMask</c> 中真实存在的"邻格 → 本格"转移，并要求
    ///    <c>ceilY[较低那一格] − max(slotY[本格], slotY[邻格]) ≥ 体高</c>。
    ///
    /// 第 3 条就是"把天花板的约束算到体高里"：单位跨格时身体横跨两列，抬到较高的那一层时头顶
    /// 不能顶穿**较低那一格**的天花板 —— 否则会出现"从只有一点点高的夹缝里钻过去"。掩码里那条
    /// 只判"行程有没有穿过板"（与体型无关），这条判"穿过时头上还剩多少"（按体型）。
    ///
    /// ⚠ **命名**：加上第 3 条之后它已经带上"格与格之间"的语义，不再只是"这一格能不能站"，
    /// 因此函数叫 <c>IsMoveableAt</c>、位图叫 <c>moveBits</c>（设计文档里仍写作"可驻足位图 / standBits"）。
    ///
    /// ⚠ **足迹窗口是"不对称"的（2026-10 定，设计文档 §0.5 / §3.5）**：
    /// 它只问"**横向有没有被更高的面挡住**"（窄缝、墙脚、身体卡死），
    /// **邻列比本格低完全不阻碍** —— 站在崖边是合法的；"低"这件事归**边连通**那条
    /// （<c>−下落阈值 ≤ Δ ≤ 台阶</c>，非对称）管。曾经写成"|高差| ≤ 台阶"的对称版，
    /// 副作用是"站在崖边 / 墙脚"一并被禁掉，连"从平台走下来"都做不到（2026-10 实测）。
    /// </summary>
    [BurstCompile]
    public static bool IsMoveableAt(
        NativeArray<byte> payload,
        NativeArray<ulong> adjacencyMask,
        HeightfieldGeometry geo,
        NativeArray<int2> ball,
        int windowRadius,
        int climbFixed,
        int bodyHeightFixed,
        int col,
        int slot)
    {
        int stride = geo.columnStride;
        int k = geo.slotCapacity;
        int count = CountAt(payload, col, stride);
        if (slot < 0 || slot >= count) return false;

        int slotY = SlotYAt(payload, col, slot, stride);

        int ceilY = CeilYAt(payload, col, slot, stride, geo.slotCapacity);
        if (ceilY != CeilSentinel && ceilY - slotY < bodyHeightFixed) return false;

        // ③ 跨格净空：先由几何掩码确认邻格 → 本格是真实转移，再叠加体高。
        // 不能只按高度差猜测转移；桥面与桥下地面可能落在 dropFixed 内，
        // 但两者之间隔着天花板，几何掩码已经正确拒绝了那条边。
        bool shifted = RowShifted(col / geo.columnsPerRow);
        for (int d = 0; d < DirectionCount; d++)
        {
            int neighbour = col + DirectionColumnOffset(shifted, d, geo.columnsPerRow);
            if (neighbour < 0 || neighbour >= geo.columnCount) continue;

            bool neighbourShifted = RowShifted(neighbour / geo.columnsPerRow);
            int reverseDirection = -1;
            for (int reverse = 0; reverse < DirectionCount; reverse++)
            {
                if (neighbour + DirectionColumnOffset(
                        neighbourShifted, reverse, geo.columnsPerRow) == col)
                {
                    reverseDirection = reverse;
                    break;
                }
            }
            if (reverseDirection < 0) continue;

            int neighbourCount = CountAt(payload, neighbour, stride);
            for (int t = 0; t < neighbourCount; t++)
            {
                ulong incomingMask = adjacencyMask[neighbour * k + t];
                if ((incomingMask &
                     (1UL << (DirectionBitBase(reverseDirection) + slot))) == 0UL)
                    continue;

                int neighbourY = SlotYAt(payload, neighbour, t, stride);
                if (neighbourY < slotY)
                {
                    int lowerCeil = CeilYAt(payload, neighbour, t, stride, k);
                    if (lowerCeil != CeilSentinel && lowerCeil - slotY < bodyHeightFixed) return false;
                }
                else if (neighbourY > slotY)
                {
                    if (ceilY != CeilSentinel && ceilY - neighbourY < bodyHeightFixed) return false;
                }
            }
        }

        int row = PlayableRowOf(col, geo.columnsPerRow);
        int q = AxialQ(row, PlayableColOf(col, geo.columnsPerRow));

        for (int i = 0; i < ball.Length; i++)
        {
            int2 offset = ball[i];
            if (HexDistance(offset) > windowRadius) continue;

            int r = row + offset.y;
            int c = OffsetColumn(r, q + offset.x);
            if (r < -1 || r > geo.playableRows || c < -1 || c > geo.playableColumns) return false;  // 场地外 = 空洞

            int neighbour = ColumnOf(r, c, geo.columnsPerRow);
            int neighbourCount = CountAt(payload, neighbour, stride);
            if (neighbourCount == 0) return false;

            // **只被"更高"的面阻挡**：邻列存在，且存在一面不高于本格 + 台阶 ⇒ 横向放得下。
            // 邻列比本格低（崖、沟、台阶下）**不阻碍** —— 站在崖边合法；"低"归边连通那条非对称谓词管。
            bool blocked = true;
            for (int t = 0; t < neighbourCount; t++)
            {
                if (SlotYAt(payload, neighbour, t, stride) - slotY <= climbFixed) { blocked = false; break; }
            }
            if (blocked) return false;
        }

        return true;
    }

    /// <summary>
    /// 读可移动位图的一位 —— **寻路侧（流场 job）用的内联入口**，不是消费侧 API。
    /// <paramref name="byteOffset"/> 是该体型的位图起点（见 <c>ArenaHeightfield.MoveBitsByteOffset</c>）。
    /// </summary>
    [BurstCompile]
    public static bool MoveableBit(NativeArray<byte> moveBits, int byteOffset, int cellId)
    {
        return (moveBits[byteOffset + (cellId >> 3)] & (1 << (cellId & 7))) != 0;
    }

    /// <summary>把某一位写进位图（供单线程/串行路径使用；并行路径必须整字节一次写，避免读改写竞争）。</summary>
    [BurstCompile]
    public static void SetMoveableBit(NativeArray<byte> moveBits, int byteOffset, int cellId, bool value)
    {
        int index = byteOffset + (cellId >> 3);
        byte bit = (byte)(1 << (cellId & 7));
        if (value) moveBits[index] |= bit;
        else moveBits[index] &= (byte)~bit;
    }

    /// <summary>
    /// **增量路径**：只重算 <paramref name="dirtyColumns"/> 里那些列的格位（每格读改写自己的那一位）。
    /// <c>cellId</c> 按 K=4 时**一字节装两列**，两个列的格会落在同一字节上，所以这条路径**串行执行**
    /// （Burst 直接调用，不开 Job）——并行版见 <see cref="BuildMoveBitsJob"/>（按字节并行、整字节一次写）。
    /// </summary>
    [BurstCompile]
    public static void RebuildMoveBitsForColumns(NativeArray<byte> payload,
                                                  NativeArray<ulong> adjacencyMask,
                                                  NativeArray<byte> moveBits,
                                                  NativeArray<int> dirtyColumns, int dirtyCount,
                                                  HeightfieldGeometry geo, NativeArray<int2> ball,
                                                  NativeArray<int> typeWindowRadius, NativeArray<int> typeHeightFixed,
                                                  int typeCount, int bytesPerType, int climbFixed)
    {
        for (int i = 0; i < dirtyCount; i++)
        {
            int col = dirtyColumns[i];
            int count = CountAt(payload, col, geo.columnStride);

            for (int s = 0; s < count; s++)
            {
                int cellId = CellId(col, s, geo.slotCapacity);
                for (int t = 0; t < typeCount; t++)
                {
                    bool standable = IsMoveableAt(
                        payload, adjacencyMask, geo, ball,
                        typeWindowRadius[t], climbFixed,
                        typeHeightFixed[t], col, s);
                    SetMoveableBit(moveBits, t * bytesPerType, cellId, standable);
                }
            }
        }
    }

    #endregion
}

/// <summary>
/// **全量**构建邻接掩码：一列一个迭代，写自己的 K 个格、读本列 + 6 邻列的几何。
///
/// 并行安全：每个迭代只写自己那 K 个格，写集合两两不交；读的 payload 全程只读。
/// 因为索引由列号算出（落在批次范围之外），两个容器都关掉"批次范围"检查 —— 正确性由
/// "写不相交 + 只读输入"这两条保证，不是靠安全系统。
/// </summary>
[BurstCompile]
public struct BuildAdjacencyJob : IJobParallelFor
{
    [ReadOnly, NativeDisableParallelForRestriction] public NativeArray<byte> Payload;
    [NativeDisableParallelForRestriction] public NativeArray<ulong> AdjacencyMask;
    public HeightfieldGeometry Geometry;

    public void Execute(int col)
    {
        HeightfieldKernels.BuildColumnMask(Payload, AdjacencyMask, Geometry, col);
    }
}

/// <summary>
/// **全量**构建可移动位图：一个迭代 = **一个字节**（8 个格），算出 8 位后**整字节一次写**。
///
/// 为什么按字节而不是按列：<c>bit = cellId</c>，K=4 时一字节装两列 —— 按列并行会让两个线程对
/// 同一字节读改写。按字节并行时每个迭代独占一个字节，天然无竞争。
/// 迭代下标 = 体型下标 × bytesPerType + 字节下标。
/// </summary>
[BurstCompile]
public struct BuildMoveBitsJob : IJobParallelFor
{
    [ReadOnly, NativeDisableParallelForRestriction] public NativeArray<byte> Payload;
    [ReadOnly, NativeDisableParallelForRestriction] public NativeArray<ulong> AdjacencyMask;
    [WriteOnly] public NativeArray<byte> MoveBits;

    public HeightfieldGeometry Geometry;
    [ReadOnly] public NativeArray<int2> Ball;
    [ReadOnly] public NativeArray<int> TypeWindowRadius;
    [ReadOnly] public NativeArray<int> TypeHeightFixed;

    public int BytesPerType;
    public int CellCount;
    public int ClimbFixed;

    public void Execute(int index)
    {
        int type = index / BytesPerType;
        int byteIndex = index - type * BytesPerType;
        int cellIdBase = byteIndex * 8;

        int windowRadius = TypeWindowRadius[type];
        int heightFixed = TypeHeightFixed[type];
        int k = Geometry.slotCapacity;

        byte packed = 0;
        for (int j = 0; j < 8; j++)
        {
            int cellId = cellIdBase + j;
            if (cellId >= CellCount) break;
            int col = HeightfieldKernels.ColOf(cellId, k);
            int slot = HeightfieldKernels.SlotOf(cellId, k);
            if (HeightfieldKernels.IsMoveableAt(
                    Payload, AdjacencyMask, Geometry, Ball,
                    windowRadius, ClimbFixed, heightFixed, col, slot))
            {
                packed |= (byte)(1 << j);
            }
        }

        MoveBits[index] = packed;
    }
}

/// <summary>
/// **增量**重算邻接掩码：迭代下标是"本帧待重算列"清单的下标，列号从清单里取。
/// 清单已由记录方补成闭包（改动列 + 6 邻列），所以每个受影响格的掩码都被重算到；
/// 写集合仍然两两不交（每列只写自己的格）。
/// </summary>
[BurstCompile]
public struct RebuildAdjacencyJob : IJobParallelFor
{
    [ReadOnly, NativeDisableParallelForRestriction] public NativeArray<byte> Payload;
    [NativeDisableParallelForRestriction] public NativeArray<ulong> AdjacencyMask;
    [ReadOnly] public NativeArray<int> DirtyColumns;
    public HeightfieldGeometry Geometry;

    public void Execute(int index)
    {
        HeightfieldKernels.BuildColumnMask(Payload, AdjacencyMask, Geometry, DirtyColumns[index]);
    }
}
