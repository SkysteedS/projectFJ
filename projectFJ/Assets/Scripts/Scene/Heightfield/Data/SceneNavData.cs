using System;
using UnityEngine;

/// <summary>
/// 分层高度场烘焙产物（ScriptableObject 资产）。
///
/// 口径：
/// - 本资产是**只读基线**：运行时必须先把 <see cref="Payload"/> 拷进自己的 NativeArray 再改，
///   绝不直接写本资产（编辑器里写资产会被标脏并落盘）。列头里的 slotY 是运行时会变的量。
/// - 资产内容 = 「列头的字节流」 + 「解释这份字节流所需的最少元数据」：
///   元数据只回答三件事——怎么索引（格心间距/原点/行列数）、怎么读高度（定点步长/基准Y）、
///   怎么建邻接掩码（台阶高度/下落阈值）。其余一切（halo 圈数、尖顶朝向、行移位）都是代码约定，
///   改了约定就必须重烘，因此不写进文件。
/// - 不进本资产的东西：邻接掩码、可移动位图、体型表（都是几何的纯函数或运行时参数）。
///
/// 列头记录布局（stride = align4(2 + 5K)）：
/// <code>
///   偏移 0        count         uint8       面数（0 = 空洞）
///   偏移 1        (pad)         uint8       对齐填充，恒 0
///   偏移 2        slotY[K]      int16 × K   面高度（定点值，按高度升序）
///   偏移 2 + 2K   ceilY[K]      int16 × K   天花板（定点值；32767 = 无天花板）
///   偏移 2 + 4K   slotFlags[K]  uint8 × K   逐槽标志（位分配待定，当前恒 0）
/// </code>
///
/// 数值约定：高度一律以 <see cref="HeightOriginY"/> 为基准、按 <see cref="HeightStep"/> 定点量化；
/// 世界高度 = HeightOriginY + 定点值 × HeightStep。写入见烘焙工具 ArenaHeightfieldBakerWindow。
/// </summary>
[CreateAssetMenu(fileName = "SceneNavData", menuName = "场景/高度场烘焙产物", order = 10)]
public class SceneNavData : ScriptableObject
{
    #region 布局常量

    /// <summary>halo 圈数（代码约定，不是数据）：阵列下标 = (r + 1) * W' + (c + 1)。</summary>
    public const int HaloWidth = 1;

    /// <summary>记录内 count 字段的偏移。</summary>
    public const int OffsetCount = 0;

    /// <summary>记录内 slotY 数组的偏移。</summary>
    public const int OffsetSlotY = 2;

    /// <summary>记录内 ceilY 数组的偏移。</summary>
    public static int OffsetCeilY(int slotCapacity) { return 2 + 2 * slotCapacity; }

    /// <summary>记录内 slotFlags 数组的偏移。</summary>
    public static int OffsetSlotFlags(int slotCapacity) { return 2 + 4 * slotCapacity; }

    /// <summary>无天花板哨兵值（int16 最大值）。</summary>
    public const short CeilSentinel = short.MaxValue;

    /// <summary>定点高度的最大可存值（比哨兵小 1，避免与哨兵撞车）。</summary>
    public const int MaxFixedHeight = CeilSentinel - 1;

    /// <summary>每条列头记录的字节数：align4(2 + 5K)。</summary>
    public static int HeaderStride(int slotCapacity) { return Align4(2 + 5 * slotCapacity); }

    /// <summary>载荷总字节数（含 halo 列）。</summary>
    public static int PayloadLength(int columnsPerRow, int rowCount, int slotCapacity)
    {
        return columnsPerRow * rowCount * HeaderStride(slotCapacity);
    }

    /// <summary>向上对齐到 4 字节。</summary>
    public static int Align4(int value) { return (value + 3) & ~3; }

    #endregion

    #region 序列化字段（全部私有，只读暴露；烘焙工具经 EditorAssign 写入）

    [Tooltip("列头记录流，长度 = columnsPerRow × rowCount × HeaderStride(slotCapacity)")]
    [SerializeField] private byte[] payload = Array.Empty<byte>();

    [Tooltip("每列槽上限 K（载荷布局依赖它）")]
    [SerializeField] private int slotCapacity = 4;

    [Tooltip("格心间距 d（m）")]
    [SerializeField] private float cellSpacing = 0.5f;

    [Tooltip("可玩区 (c=0, r=0) 格中心的世界 XZ")]
    [SerializeField] private Vector2 playableOriginXZ = Vector2.zero;

    [Tooltip("每行几列，含 halo")]
    [SerializeField] private int columnsPerRow;

    [Tooltip("几行，含 halo")]
    [SerializeField] private int rowCount;

    [Tooltip("高度定点步长（米/单位）")]
    [SerializeField] private float heightStep = 1f / 256f;

    [Tooltip("定点 0 对应的世界 Y")]
    [SerializeField] private float heightOriginY;

    [Tooltip("台阶高度（邻接掩码谓词上界，m）")]
    [SerializeField] private float climbHeight = 0.5f;

    [Tooltip("下落阈值（邻接掩码谓词下界，m）")]
    [SerializeField] private float dropHeight = 0.5f;

    // ── 以下为诊断字段：运行时不用，可整组删 ——

    [Tooltip("无天花板的面数（等于总槽数 ⇒ 关卡没有悬挑结构）")]
    [SerializeField] private int ceilSentinelSlots;

    [Tooltip("每列 1/2/3/… 个面的列数分布，下标 = 面数")]
    [SerializeField] private int[] slotHistogram = Array.Empty<int>();

    [Tooltip("烘焙时间（UTC）")]
    [SerializeField] private string bakedAtUtc = string.Empty;

    #endregion

    #region 只读访问器

    /// <summary>列头记录流（只读视图，禁止写入）。</summary>
    public ReadOnlySpan<byte> Payload { get { return payload; } }

    /// <summary>每列槽上限 K。</summary>
    public int SlotCapacity { get { return slotCapacity; } }

    /// <summary>格心间距 d（m）。</summary>
    public float CellSpacing { get { return cellSpacing; } }

    /// <summary>可玩区 (c=0, r=0) 格中心的世界 XZ。</summary>
    public Vector2 PlayableOriginXZ { get { return playableOriginXZ; } }

    /// <summary>每行几列（含 halo）。</summary>
    public int ColumnsPerRow { get { return columnsPerRow; } }

    /// <summary>几行（含 halo）。</summary>
    public int RowCount { get { return rowCount; } }

    /// <summary>可玩区列数（不含 halo）。</summary>
    public int PlayableColumns { get { return Mathf.Max(0, columnsPerRow - 2 * HaloWidth); } }

    /// <summary>可玩区行数（不含 halo）。</summary>
    public int PlayableRows { get { return Mathf.Max(0, rowCount - 2 * HaloWidth); } }

    /// <summary>高度定点步长（米/单位）。</summary>
    public float HeightStep { get { return heightStep; } }

    /// <summary>定点 0 对应的世界 Y。</summary>
    public float HeightOriginY { get { return heightOriginY; } }

    /// <summary>台阶高度（邻接掩码谓词上界，m）。</summary>
    public float ClimbHeight { get { return climbHeight; } }

    /// <summary>下落阈值（邻接掩码谓词下界，m）。</summary>
    public float DropHeight { get { return dropHeight; } }

    /// <summary>无天花板的面数（诊断）。</summary>
    public int CeilSentinelSlots { get { return ceilSentinelSlots; } }

    /// <summary>每列面数分布（诊断）。</summary>
    public int[] SlotHistogram { get { return slotHistogram; } }

    /// <summary>烘焙时间（UTC，诊断）。</summary>
    public string BakedAtUtc { get { return bakedAtUtc; } }

    /// <summary>格子的外接圆半径 s = d/√3（m）；六边形边长与外接圆半径同值。</summary>
    public float CellCircumRadius { get { return cellSpacing / Mathf.Sqrt(3f); } }

    /// <summary>行间距 1.5s（m）。</summary>
    public float RowPitch { get { return 1.5f * CellCircumRadius; } }

    #endregion

    #region 索引换算

    /// <summary>可玩区 (r, c) 对应的载荷记录下标；越界返回 -1。</summary>
    public int RecordIndexOf(int row, int column)
    {
        if (row < 0 || column < 0 || row >= PlayableRows || column >= PlayableColumns) return -1;
        return (row + HaloWidth) * columnsPerRow + (column + HaloWidth);
    }

    /// <summary>可玩区 (r, c) 格中心的世界 XZ。</summary>
    public Vector2 CellCenterXZ(int row, int column)
    {
        float x = playableOriginXZ.x + column * cellSpacing + ((row & 1) != 0 ? cellSpacing * 0.5f : 0f);
        float z = playableOriginXZ.y + row * RowPitch;
        return new Vector2(x, z);
    }

    /// <summary>定点高度值 → 世界 Y（m）。</summary>
    public float FixedToWorldY(int fixedValue) { return heightOriginY + fixedValue * heightStep; }

    /// <summary>世界 Y（m）→ 定点高度值（带钳位）。</summary>
    public int WorldYToFixed(float worldY)
    {
        int v = Mathf.RoundToInt((worldY - heightOriginY) / heightStep);
        return Mathf.Clamp(v, 0, MaxFixedHeight);
    }

    #endregion

    #region 记录读取

    /// <summary>读取可玩区 (r, c) 的面数；越界返回 0。</summary>
    public int GetCount(int row, int column)
    {
        int index = RecordIndexOf(row, column);
        if (index < 0) return 0;
        int offset = index * HeaderStride(slotCapacity) + OffsetCount;
        return (offset >= 0 && offset < payload.Length) ? payload[offset] : 0;
    }

    /// <summary>读取可玩区 (r, c) 第 slot 个面的定点高度；越界或无效返回 0。</summary>
    public int GetSlotYFixed(int row, int column, int slot)
    {
        if (slot < 0 || slot >= slotCapacity) return 0;
        int baseOffset = TryGetRecordOffset(row, column);
        if (baseOffset < 0) return 0;
        int offset = baseOffset + OffsetSlotY + slot * 2;
        return ReadInt16(payload, offset);
    }

    /// <summary>读取可玩区 (r, c) 第 slot 个面的天花板定点高度；越界或无效返回哨兵。</summary>
    public int GetCeilYFixed(int row, int column, int slot)
    {
        if (slot < 0 || slot >= slotCapacity) return CeilSentinel;
        int baseOffset = TryGetRecordOffset(row, column);
        if (baseOffset < 0) return CeilSentinel;
        int offset = baseOffset + OffsetCeilY(slotCapacity) + slot * 2;
        return ReadInt16(payload, offset);
    }

    /// <summary>读取可玩区 (r, c) 第 slot 个面的逐槽标志；越界或无效返回 0。</summary>
    public byte GetSlotFlags(int row, int column, int slot)
    {
        if (slot < 0 || slot >= slotCapacity) return 0;
        int baseOffset = TryGetRecordOffset(row, column);
        if (baseOffset < 0) return 0;
        return payload[baseOffset + OffsetSlotFlags(slotCapacity) + slot];
    }

    /// <summary>读取可玩区 (r, c) 第 slot 个面的世界高度（m）；越界返回 0。</summary>
    public float GetSlotWorldY(int row, int column, int slot)
    {
        return FixedToWorldY(GetSlotYFixed(row, column, slot));
    }

    /// <summary>该列最高面的世界高度（m）；空洞返回 0。</summary>
    public float GetTopWorldY(int row, int column)
    {
        int count = GetCount(row, column);
        return count > 0 ? GetSlotWorldY(row, column, count - 1) : 0f;
    }

    int TryGetRecordOffset(int row, int column)
    {
        int index = RecordIndexOf(row, column);
        if (index < 0) return -1;
        int offset = index * HeaderStride(slotCapacity);
        return (offset >= 0 && offset + HeaderStride(slotCapacity) <= payload.Length) ? offset : -1;
    }

    /// <summary>小端 int16 读取（Unity 各平台均为小端）。</summary>
    static short ReadInt16(byte[] buffer, int offset)
    {
        return (short)(buffer[offset] | (buffer[offset + 1] << 8));
    }

    #endregion

    #region 校验

    /// <summary>
    /// 两条零成本算术检查 + 基本合理性。通过返回 true；否则 error 给出原因。
    /// 注意：本设计不做版本字段（不涉及同步通信），因此这里只检查"形状是否自洽"。
    /// </summary>
    public bool Validate(out string error)
    {
        if (slotCapacity < 1 || slotCapacity > 8)
        {
            error = string.Format("slotCapacity={0} 超出 [1, 8]。", slotCapacity);
            return false;
        }
        if (cellSpacing <= 0f) { error = "cellSpacing 必须为正。"; return false; }
        if (heightStep <= 0f) { error = "heightStep 必须为正。"; return false; }
        if (columnsPerRow <= 2 * HaloWidth || rowCount <= 2 * HaloWidth)
        {
            error = string.Format("网格尺寸非法：columnsPerRow={0}，rowCount={1}。", columnsPerRow, rowCount);
            return false;
        }

        int expected = PayloadLength(columnsPerRow, rowCount, slotCapacity);
        if (payload == null || payload.Length != expected)
        {
            error = string.Format("载荷长度不符：实际 {0}，应为 columnsPerRow({1}) × rowCount({2}) × stride({3}) = {4}。",
                payload == null ? 0 : payload.Length, columnsPerRow, rowCount, HeaderStride(slotCapacity), expected);
            return false;
        }

        error = null;
        return true;
    }

    #endregion

    #region 烘焙工具写入接口（仅编辑器）

#if UNITY_EDITOR
    /// <summary>
    /// 供烘焙工具一次性写入全部字段。**运行时禁止调用**（设计文档 §12.3：资产是只读基线）。
    /// 用 #if UNITY_EDITOR 包住，使打包后该方法不存在。
    /// </summary>
    public void EditorAssign(byte[] newPayload, int newSlotCapacity, float newCellSpacing,
                             Vector2 newPlayableOriginXZ, int newColumnsPerRow, int newRowCount,
                             float newHeightStep, float newHeightOriginY,
                             float newClimbHeight, float newDropHeight,
                             int newCeilSentinelSlots, int[] newSlotHistogram, string newBakedAtUtc)
    {
        payload = newPayload;
        slotCapacity = newSlotCapacity;
        cellSpacing = newCellSpacing;
        playableOriginXZ = newPlayableOriginXZ;
        columnsPerRow = newColumnsPerRow;
        rowCount = newRowCount;
        heightStep = newHeightStep;
        heightOriginY = newHeightOriginY;
        climbHeight = newClimbHeight;
        dropHeight = newDropHeight;
        ceilSentinelSlots = newCeilSentinelSlots;
        slotHistogram = newSlotHistogram;
        bakedAtUtc = newBakedAtUtc;
    }

    /// <summary>把一条列头记录写进载荷缓冲（供烘焙工具使用；K 槽全部写入，无效槽填 0）。</summary>
    public static void WriteRecord(byte[] buffer, int recordIndex, int slotCapacity, int count,
                                   short[] slotY, short[] ceilY, byte[] slotFlags)
    {
        int stride = HeaderStride(slotCapacity);
        int offset = recordIndex * stride;
        buffer[offset + OffsetCount] = (byte)count;
        buffer[offset + 1] = 0; // 对齐填充

        int slotYOffset = offset + OffsetSlotY;
        int ceilYOffset = offset + OffsetCeilY(slotCapacity);
        int flagsOffset = offset + OffsetSlotFlags(slotCapacity);

        for (int s = 0; s < slotCapacity; s++)
        {
            bool valid = s < count;
            WriteInt16(buffer, slotYOffset + s * 2, (valid && slotY != null) ? slotY[s] : (short)0);
            WriteInt16(buffer, ceilYOffset + s * 2, (valid && ceilY != null) ? ceilY[s] : (short)0);
            buffer[flagsOffset + s] = (valid && slotFlags != null) ? slotFlags[s] : (byte)0;
        }
    }

    /// <summary>小端 int16 写入（Unity 各平台均为小端）。</summary>
    public static void WriteInt16(byte[] buffer, int offset, short value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
    }
#endif

    #endregion
}
