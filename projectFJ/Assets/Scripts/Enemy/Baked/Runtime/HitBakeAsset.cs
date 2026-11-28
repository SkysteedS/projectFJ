using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// <b>受击（布娃娃）烘焙产物</b>：把真布娃娃在
/// <c>固定冲量 × 平面若干方位 × 若干速度档 × 若干受击相位</c> 下，
/// <b>受击窗口内</b> 12 根物理骨骼的位姿录成表，供运行时（档 B）查表 + 混合播放。
///
/// <para><b>★ 存的是物理骨骼位姿（旋转），不是“相对动画的偏移”</b>：每一项是
/// <c>pose(τ) = Inverse(rootWorld(τ)) ⊗ muscleWorld(τ)</c>（物理骨相对模型根的旋转）。
/// 运行时：<b>先在“方位 × 速度 × 相位 × τ”空间把物理姿态混合出结果</b>，再
/// <c>最终 = Slerp(当前动画世界姿态, rootWorld × 物理姿态, w)</c> 叠加到动画上 ——
/// 与档 A（真布娃娃）的 <c>RagdollBlend.BlendToTarget()</c> 混合对象逐字一致。</para>
///
/// <para><b>物理归物理、移动归移动</b>：表里的量只描述物理侧结果（不含动画基准）；
/// 动画侧（移动烘焙数据）独立播放；两侧只在最后一层按 <c>w</c> 混合。</para>
///
/// <para><b>骨只存 12 根</b>：<c>BlendToTarget()</c> 只写 <c>Muscles</c> 表里的骨，
/// 其余 87 根（手指 / 裙 / 耳）受击时姿态 100% 来自动画，不需要存。</para>
///
/// <para><b>为什么只存旋转</b>：<c>b.target.rotation = MixBone(...)</c> 只写旋转，
/// 位置永远由动画/层级给出（锚点 Hips 也是 kinematic 跟着动画走）⇒ 每骨 16 B。</para>
///
/// <para><b>数据布局</b>：<c>[dir][hitBone][track][phase][tau][rigidBone]</c> 一维展开。
/// 所有读取都走 <see cref="Index"/> / <see cref="SampleLerp"/>，别在别处手写展开式。</para>
///
/// <para><b>存储</b>：元数据在本 SO，姿态数组在二进制 <c>.bytes</c>（<see cref="dataFile"/>）。</para>
/// </summary>
public class HitBakeAsset : ScriptableObject
{
    #region 文件格式常量

    /// <summary>二进制文件头魔数（小端 "HBA1"）。</summary>
    public const int Magic = 0x31414248;
    /// <summary>v2 起头部多了一个 <see cref="dirElevationDeg"/>。</summary>
    public const int Version = 2;

    #endregion

    #region 来源与规格（Inspector）

    [Header("来源（诊断用）")]
    public string sourcePrefab;
    public string sourceController;
    public string stateName;
    public string blendParameter;

    [Header("记录口径（历史诊断用）")]
    [Tooltip("烘这版表时记录的姿态口径。**现在只有一种**：\n" +
             "Transform = 物理骨（实例）的 Transform.rotation —— 与运行端 RagdollBlend（档 A）/ GPU 消费端（档 B）\n" +
             "读的是同一份，两端各只插值一次。\n" +
             "（旧资产可能标着 Rigidbody = 物理骨的 Rigidbody.rotation：两者的差只是插值滞后 |T−R| ≈ ω·dt，\n" +
             "幅度不会更强 —— 那个开关已经去掉，见《物理侧烘焙-设计文档》§6.2。）")]
    public string recordedPose;

    [Header("控制帧率口径（★ 决定这份表对哪个「帧/步比」成立）")]
    [Tooltip("烘焙那一遍把每帧的游戏时间钉成了多少（= 当时的 Time.captureFramerate）。\n" +
             "0 = 没钉：那时「每物理步被刷新几次控制」由编辑器当时的帧率决定（实测会跑到 4–24 帧/步）。\n" +
             "\n" +
             "⚠ 为什么必须记：帧率是通过「锚点 FollowPinnedBone（kinematic，约束端）\n" +
             "+ 驱动目标 FeedJointTargets（弹簧）」的**姿态**参与物理的 —— 同一个姿态、同一个冲量，\n" +
             "帧/步比 = 1.00 时整窗峰值 163.1°，= 4.85 时只有 7.5°（「帧/步比是一等输入」的结论见\n" +
             "《物理侧烘焙-设计文档》§0.1-#2，钉帧率的做法与该口径的写法见 §6.2）。\n" +
             "⇒ **跨口径比对（烘焙 vs 冒烟 vs 游戏）没有意义**，必须同口径才可比。")]
    public int controlFps;

    /// <summary>帧/步比 = 捕获帧率 / 物理步率（未钉帧率时为 0，表示未知）。</summary>
    public float FramesPerStep => (controlFps > 0 && fps > 0f) ? controlFps / fps : 0f;

    [Header("规格")]
    [Tooltip("τ（窗口内时间）的采样帧率")]
    public float fps;
    [Tooltip("受击窗口总时长（秒），取自 prefab 上的 RagdollBlend")]
    public float windowSeconds;
    [Tooltip("窗口上升段占比（仅记录，运行时以 RagdollBlend 的值为准）")]
    public float riseFraction;
    [Tooltip("窗口尖峰混合值（仅记录）")]
    public float peakW;
    [Tooltip("固定冲量 = 速度 × 参考质量")]
    public float impulseSpeed;
    public float impulseMass;
    [Tooltip("施力点在骨段上的位置（0=关节 1=末端）")]
    public float alongBone;
    [Tooltip("冲量的仰角（度）。0 = 纯水平，正值 = 往上抬。八个方位共用同一个仰角")]
    public float dirElevationDeg;
    public int pinnedBoneSlot;
    public string pinnedBoneName;

    public int dirCount;
    public int hitBoneCount;
    public int trackCount;
    public int phaseCount;
    [Tooltip("τ 采样点数。**表里没有 τ=0 点**：点 k ≈ 第 (k+1) 个物理步之后，\n" +
             "采样时 `tauF = τ × fps − 1`（见物理侧烘焙文档 §3、§7）")]
    public int tauCount;
    public int rigidBoneCount;
    public long totalElements;

    [Header("每档（长度 = trackCount）")]
    public float[] velocities;
    [Tooltip("该档一个完整周期的秒数（诊断用）")]
    public float[] trackLength;

    [Header("方位（长度 = dirCount，角度制；0°=模型正前方，90°=正右方）")]
    public float[] directionsDeg;

    [Header("受击骨（长度 = hitBoneCount）")]
    public string[] hitBoneNames;
    public int[] hitBoneSlots;

    [Header("参与物理的骨（长度 = rigidBoneCount，顺序 = 数据里的 bone 轴）")]
    public string[] rigidBoneNames;
    public int[] rigidBoneSlots;

    [Header("数据文件（二进制偏移数据）")]
    public TextAsset dataFile;

    public long ByteSize => dataFile ? dataFile.bytes.Length : 0;
    public float Impulse => impulseSpeed * impulseMass;
    public float TauDt => fps > 0f ? 1f / fps : 0f;
    /// <summary>窗口最后一点的时间（= (tauCount-1)/fps）。</summary>
    public float TauMax => TauDt * Mathf.Max(0, tauCount - 1);

    public bool IsValid =>
        rigidBoneCount > 0 && dirCount > 0 && hitBoneCount > 0 &&
        trackCount > 0 && phaseCount > 0 && tauCount > 1 &&
        dataFile != null && velocities != null && velocities.Length == trackCount &&
        directionsDeg != null && directionsDeg.Length == dirCount &&
        rigidBoneSlots != null && rigidBoneSlots.Length == rigidBoneCount &&
        hitBoneSlots != null && hitBoneSlots.Length == hitBoneCount;

    #endregion

    #region 索引（数据展开式的唯一实现）

    int _strideTau, _stridePhase, _strideTrack, _strideHit, _strideDir;

    void RebuildStrides()
    {
        _strideTau = Mathf.Max(1, rigidBoneCount);
        _stridePhase = Mathf.Max(1, tauCount) * _strideTau;
        _strideTrack = Mathf.Max(1, phaseCount) * _stridePhase;
        _strideHit = Mathf.Max(1, trackCount) * _strideTrack;
        _strideDir = Mathf.Max(1, hitBoneCount) * _strideHit;
    }

    void OnEnable() => RebuildStrides();

    /// <summary>一维元素下标。<b>所有读取都必须走这里</b>。</summary>
    public int Index(int d, int h, int t, int p, int k, int b)
    {
        if (_strideDir == 0) RebuildStrides();
        return d * _strideDir + h * _strideHit + t * _strideTrack
             + p * _stridePhase + k * _strideTau + b;
    }

    #endregion

    #region 二进制读写（格式定义只此一处，Baker 复用 WriteBinary）


    /// <summary>
    /// 写二进制偏移数据。布局：
    /// <code>
    ///  int    magic / version
    ///  float  fps / windowSeconds / riseFraction / peakW
    ///  float  impulseSpeed / impulseMass / alongBone / dirElevationDeg
    ///  int    trackCount / dirCount / hitBoneCount / phaseCount / tauCount / rigidBoneCount
    ///  long   totalElements
    ///  int    pinnedBoneSlot
    ///  float[trackCount]      velocities
    ///  float[trackCount]      trackLength
    ///  float[dirCount]        directionsDeg
    ///  int[hitBoneCount]      hitBoneSlots
    ///  int[rigidBoneCount]    rigidBoneSlots
    ///  int nameCount; (int len + utf8)[nameCount]   hitBoneNames
    ///  int nameCount; (int len + utf8)[nameCount]   rigidBoneNames
    ///  ---- 数据区 ----
    ///  float4[totalElements]  物理骨姿态四元数（xyzw，相对模型根）
    /// </code>
    /// </summary>
    public static void WriteBinary(
        string path,
        float fps, float windowSeconds, float riseFraction, float peakW,
        float impulseSpeed, float impulseMass, float alongBone, float dirElevationDeg, int pinnedBoneSlot,
        int trackCount, int dirCount, int hitBoneCount, int phaseCount, int tauCount, int rigidBoneCount,
        long totalElements,
        float[] velocities, float[] trackLength, float[] directionsDeg,
        int[] hitBoneSlots, int[] rigidBoneSlots,
        string[] hitBoneNames, string[] rigidBoneNames,
        Quaternion[] data)
    {
        // ⚠ 先校验再落盘：data 为空时绝不能建文件（否则留下半截 .bytes，还会盖掉旧资产）
        if (data == null)
            throw new System.ArgumentNullException(nameof(data),
                "WriteBinary: data 为空 —— 冒烟模式（smokeSubset）没有网格数据，本不该写资产");
        Directory.CreateDirectory(Path.GetDirectoryName(path));

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(Magic);
            bw.Write(Version);
            bw.Write(fps);
            bw.Write(windowSeconds);
            bw.Write(riseFraction);
            bw.Write(peakW);
            bw.Write(impulseSpeed);
            bw.Write(impulseMass);
            bw.Write(alongBone);
            bw.Write(dirElevationDeg);
            bw.Write(trackCount);
            bw.Write(dirCount);
            bw.Write(hitBoneCount);
            bw.Write(phaseCount);
            bw.Write(tauCount);
            bw.Write(rigidBoneCount);
            bw.Write(totalElements);
            bw.Write(pinnedBoneSlot);

            for (int i = 0; i < trackCount; i++) bw.Write(velocities[i]);
            for (int i = 0; i < trackCount; i++) bw.Write(trackLength[i]);
            for (int i = 0; i < dirCount; i++) bw.Write(directionsDeg[i]);
            for (int i = 0; i < hitBoneCount; i++) bw.Write(hitBoneSlots[i]);
            for (int i = 0; i < rigidBoneCount; i++) bw.Write(rigidBoneSlots[i]);

            WriteNames(bw, hitBoneNames);
            WriteNames(bw, rigidBoneNames);

            for (long i = 0; i < totalElements; i++)
            {
                var q = data[i];
                bw.Write(q.x); bw.Write(q.y); bw.Write(q.z); bw.Write(q.w);
            }
        }
    }

    static void WriteNames(BinaryWriter bw, string[] names)
    {
        int n = names?.Length ?? 0;
        bw.Write(n);
        for (int i = 0; i < n; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(names[i] ?? "");
            bw.Write(bytes.Length);
            bw.Write(bytes);
        }
    }

    #endregion

    #region 运行时加载（按需解，不展开成数组）

    // ── 运行时缓存（不序列化；域重载后按需重载） ──
    /// <summary>原始字节（= <c>TextAsset.bytes</c> 的引用，不复制）。</summary>
    [NonSerialized] byte[] _raw;
    /// <summary>数据区在 <see cref="_raw"/> 里的起点。</summary>
    [NonSerialized] int _dataOffset;
    [NonSerialized] Quaternion[] _scratch;

    /// <summary>数据是否已经就绪。</summary>
    public bool IsLoaded => _raw != null;
    /// <summary>已载入的字节数（诊断用）。</summary>
    public int LoadedBytes => _raw != null ? _raw.Length : 0;

    /// <summary>
    /// <b>GPU 侧上传用</b>：把原始姿态数据（<c>float4[totalElements]</c> 的四元数块）原地交出去 ——
    /// **不展开成 <c>Quaternion[]</c>**（那张表 60 MB，展开会多占一份托管内存，见 <see cref="EnsureLoaded"/> 的说明）。
    /// 调用方按 <paramref name="elementCount"/> × 16 B 从这里读。
    /// </summary>
    /// <param name="bytes">原始文件字节（= <c>TextAsset.bytes</c> 的引用，只读）。</param>
    /// <param name="dataOffset">数据区在 <paramref name="bytes"/> 里的起点。</param>
    /// <param name="elementCount">四元数元素数（= <see cref="totalElements"/>）。</param>
    /// <returns>数据可用返回 true。</returns>
    public bool TryGetRawPoseBytes(out byte[] bytes, out int dataOffset, out long elementCount)
    {
        EnsureLoaded();
        bytes = _raw;
        dataOffset = _dataOffset;
        elementCount = totalElements;
        return _raw != null;
    }

    /// <summary>
    /// 解析文件头，并把数据区<b>留在原地</b>（不展开成 <c>Quaternion[]</c>）。重复调用只做一次。
    ///
    /// <para><b>★ 为什么按需解而不是展开成数组</b>（一次实测纠正）：
    /// 现行这版表（<see cref="totalElements"/> = 3,932,160 ⇒ **约 1570 万次** <c>BinaryReader.ReadSingle</c>，
    /// 换句话说首次施力要现读几十 MB ~ 60 MB；早期那版更夸张：**220 MB / 14.45M 元素 ⇒ 5780 万次**，
    /// 第一次施力实测卡 1.5~2.6 秒）。
    /// 而且展开会**再吃一份同尺寸的托管内存**（现行 ≈60 MB）。
    /// 现在只保留原始 <c>byte[]</c>，取样时用 <c>BitConverter</c> 现解 4 个 float ——
    /// 每帧最多也就几百次（12 骨 × 16 个角），可忽略。</para>
    /// </summary>
    public void EnsureLoaded()
    {
        RebuildStrides();
        if (_raw != null) return;
        if (!dataFile) throw new InvalidOperationException("HitBakeAsset: dataFile 为空");

        var bytes = dataFile.bytes;          // ★ 只取一次，之后一直用这个引用
        using (var ms = new MemoryStream(bytes, false))
        using (var br = new BinaryReader(ms))
        {
            int magic = br.ReadInt32();
            if (magic != Magic) throw new InvalidDataException($"魔数不符: 0x{magic:X8}");
            int ver = br.ReadInt32();
            if (ver != Version)
                throw new InvalidDataException(
                    $"版本不符：文件是 v{ver}，当前需要 v{Version} —— 请用烘焙工具重新烘一次");

            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); br.ReadSingle();   // fps/window/rise/peakW
            br.ReadSingle(); br.ReadSingle(); br.ReadSingle(); br.ReadSingle();   // 冲量三件套 + 仰角
            int tc = br.ReadInt32();
            int dc = br.ReadInt32();
            int hc = br.ReadInt32();
            int pc = br.ReadInt32();
            int kc = br.ReadInt32();
            int rc = br.ReadInt32();
            long total = br.ReadInt64();
            br.ReadInt32();                                                        // pinnedBoneSlot

            br.BaseStream.Position += (tc + tc + dc + hc + rc) * 4L;                // 六张小表直接跳过
            SkipNames(br);                                                        // 受击骨名
            SkipNames(br);                                                        // 物理骨名

            // 与元数据交叉校验，防止 .bytes 与 SO 不配套
            if (tc != trackCount || dc != dirCount || hc != hitBoneCount ||
                pc != phaseCount || kc != tauCount || rc != rigidBoneCount || total != totalElements)
                throw new InvalidDataException(
                    $"元数据不匹配：文件(tracks={tc}, dirs={dc}, hitBones={hc}, phases={pc}, tau={kc}, " +
                    $"bones={rc}, total={total}) vs SO(tracks={trackCount}, dirs={dirCount}, " +
                    $"hitBones={hitBoneCount}, phases={phaseCount}, tau={tauCount}, " +
                    $"bones={rigidBoneCount}, total={totalElements})");

            // ★ 自查元素数（踩过一次"把格数当元素数"）
            long expect = (long)dc * hc * tc * pc * kc * rc;
            if (expect != total)
                throw new InvalidDataException(
                    $"元素数不自洽：dir×hit×track×phase×tau×bone = {expect}，文件里写的是 {total}");

            _dataOffset = (int)ms.Position;
            long need = total * 16L;
            if (need > int.MaxValue - _dataOffset)
                throw new InvalidDataException($"数据区超过 2GB，索引会溢出：{need} 字节");
            if (ms.Length - ms.Position < need)
                throw new InvalidDataException(
                    $"数据区长度不足：需要 {need} 字节，文件里只剩 {ms.Length - ms.Position}");
        }

        _raw = bytes;
        if (_scratch == null) _scratch = new Quaternion[8];
    }

    static void SkipNames(BinaryReader br)
    {
        int n = br.ReadInt32();
        for (int i = 0; i < n; i++)
        {
            // ⚠ 不能写成 `Position += br.ReadInt32()`：
            //   复合赋值的语义是「先读旧 Position → 再算右边 → 最后写回」，
            //   于是 ReadInt32 推进的那 4 字节被覆盖掉，每轮只跳 len、不跳 4+len，
            //   位置会慢慢漂进名字字节里，读到垃圾长度后一步跳过头 ⇒ EndOfStreamException。
            int len = br.ReadInt32();
            br.BaseStream.Position += len;
        }
    }

    /// <summary>按需解出一个四元数（x,y,z,w 四个 float，小端）。</summary>
    Quaternion ReadQuat(long element)
    {
        int off = _dataOffset + (int)(element * 16L);
        return new Quaternion(
            BitConverter.ToSingle(_raw, off),
            BitConverter.ToSingle(_raw, off + 4),
            BitConverter.ToSingle(_raw, off + 8),
            BitConverter.ToSingle(_raw, off + 12));
    }

    #endregion

    #region 采样（四轴插值）

    /// <summary>取原始值（不做插值；工具 / 调试用）。下标越界会被夹住。</summary>
    public Quaternion Raw(int d, int h, int t, int p, int k, int b)
    {
        EnsureLoaded();
        d = Mathf.Clamp(d, 0, dirCount - 1);
        h = Mathf.Clamp(h, 0, hitBoneCount - 1);
        t = Mathf.Clamp(t, 0, trackCount - 1);
        p = Mathf.Clamp(p, 0, phaseCount - 1);
        k = Mathf.Clamp(k, 0, tauCount - 1);
        b = Mathf.Clamp(b, 0, rigidBoneCount - 1);
        return ReadQuat(Index(d, h, t, p, k, b));
    }

    /// <summary>
    /// 四轴插值取样。方位与相位是<b>环形</b>（首尾相接），速度档与 τ 是<b>钳制</b>的。
    /// <para>实现是嵌套 slerp：τ（最细）→ 相位 → 速度档 → 方位。</para>
    /// <para>⚠ 相邻相位的物理结果可能发散（布娃娃对初值敏感），插出来的是"幻影轨迹"。
    /// 先用这个方案，观感不达标时再退回"受击瞬间选最近相位、整窗播那一条"。</para>
    /// </summary>
    public Quaternion SampleLerp(float dirF, int hitBone, float trackF, float phaseF, float tauF, int bone)
    {
        EnsureLoaded();
        if (_scratch == null) _scratch = new Quaternion[8];

        SplitCyclic(dirF, dirCount, out int d0, out int d1, out float wd);
        SplitClamped(trackF, trackCount, out int t0, out int t1, out float wt);
        SplitCyclic(phaseF, phaseCount, out int p0, out int p1, out float wp);
        SplitClamped(tauF, tauCount, out int k0, out int k1, out float wk);

        int h = Mathf.Clamp(hitBone, 0, hitBoneCount - 1);
        int b = Mathf.Clamp(bone, 0, rigidBoneCount - 1);

        // τ 折叠：8 个角
        var s = _scratch;
        s[0] = SlerpSafe(Raw(d0, h, t0, p0, k0, b), Raw(d0, h, t0, p0, k1, b), wk);
        s[1] = SlerpSafe(Raw(d0, h, t0, p1, k0, b), Raw(d0, h, t0, p1, k1, b), wk);
        s[2] = SlerpSafe(Raw(d0, h, t1, p0, k0, b), Raw(d0, h, t1, p0, k1, b), wk);
        s[3] = SlerpSafe(Raw(d0, h, t1, p1, k0, b), Raw(d0, h, t1, p1, k1, b), wk);
        s[4] = SlerpSafe(Raw(d1, h, t0, p0, k0, b), Raw(d1, h, t0, p0, k1, b), wk);
        s[5] = SlerpSafe(Raw(d1, h, t0, p1, k0, b), Raw(d1, h, t0, p1, k1, b), wk);
        s[6] = SlerpSafe(Raw(d1, h, t1, p0, k0, b), Raw(d1, h, t1, p0, k1, b), wk);
        s[7] = SlerpSafe(Raw(d1, h, t1, p1, k0, b), Raw(d1, h, t1, p1, k1, b), wk);

        // 相位折叠
        s[0] = SlerpSafe(s[0], s[1], wp);
        s[2] = SlerpSafe(s[2], s[3], wp);
        s[4] = SlerpSafe(s[4], s[5], wp);
        s[6] = SlerpSafe(s[6], s[7], wp);

        // 速度档折叠
        s[0] = SlerpSafe(s[0], s[2], wt);
        s[4] = SlerpSafe(s[4], s[6], wt);

        // 方位折叠
        return SlerpSafe(s[0], s[4], wd);
    }

    static Quaternion SlerpSafe(Quaternion a, Quaternion b, float t) => Quaternion.Slerp(a, b, t);

    static void SplitCyclic(float f, int n, out int i0, out int i1, out float w)
    {
        if (n <= 1) { i0 = i1 = 0; w = 0f; return; }
        float ff = Mathf.Floor(f);
        w = f - ff;
        int idx = (int)ff % n;
        if (idx < 0) idx += n;
        i0 = idx;
        i1 = (i0 + 1) % n;
    }

    static void SplitClamped(float f, int n, out int i0, out int i1, out float w)
    {
        if (n <= 1) { i0 = i1 = 0; w = 0f; return; }
        f = Mathf.Clamp(f, 0f, n - 1f);
        int fi = Mathf.FloorToInt(f);
        i0 = fi;
        i1 = Mathf.Min(fi + 1, n - 1);
        w = f - fi;
    }

    #endregion

    #region 合成辅助（开发期诊断保留，⚠ 当前无调用者）

    // ══════════════════════════════════════════════════════════
    //  · 窗口形状的**权威实现**已收归 [EnemyWindowCurve]：本类的 WindowShape 只转发（不要在这里改公式）
    //  · PowOffset / ApplyOffset 与 RagdollBlend 的对应实现同式，但**不可作用于表里的值**
    //    （表里存的是绝对姿态；offset 是运行时口径，见物理侧烘焙文档 §7）
    // ══════════════════════════════════════════════════════════

    /// <summary>
    /// 窗口形状：**委托给 CPU 侧的唯一实现** [EnemyWindowCurve]（A 档布娃娃、B 档记录、表回放同式）。
    /// 保留这个入口只为不动既有调用点（烘焙 / 回归工具）。
    /// </summary>
    /// <param name="t">归一化时间 0…1。</param>
    /// <param name="riseFraction">上升段占窗口的比例。</param>
    /// <returns>归一化权重（还要乘 peakW）。</returns>
    public static float WindowShape(float t, float riseFraction)
        => EnemyWindowCurve.Shape(t, riseFraction);

    /// <summary>
    /// 四元数的实数次幂 <c>q^t</c>：绕同一轴把转角缩放 t 倍。
    /// 与 <c>RagdollBlend.Pow()</c> 同一实现（两处必须一致）。
    /// </summary>
    public static Quaternion PowOffset(Quaternion q, float t)
    {
        if (q.w < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);

        float s = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z);
        if (s < 1e-9f)
            return q.w >= 0f ? Quaternion.identity : new Quaternion(1f, 0f, 0f, 0f);

        float inv = 1f / s;
        float h2 = Mathf.Acos(Mathf.Clamp(q.w, -1f, 1f)) * t;
        float sn = Mathf.Sin(h2);
        return new Quaternion(q.x * inv * sn, q.y * inv * sn, q.z * inv * sn, Mathf.Cos(h2));
    }

    /// <summary>
    /// <c>animWorld ⊗ raw^w</c> —— 与 <c>RagdollBlend.MixBone()</c> 的滤波分支同一式。
    /// <c>w=0</c> 时恒等于纯动画，末端精确性不破。
    /// </summary>
    public static Quaternion ApplyOffset(Quaternion animWorld, Quaternion raw, float w)
    {
        if (w <= 0f) return animWorld;
        if (w >= 1f) return animWorld * raw;
        return animWorld * PowOffset(raw, w);
    }

    #endregion
}
