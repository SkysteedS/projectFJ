using UnityEngine;

/// <summary>
/// 水位线：每池一份的独立估计器（见 [PoolDesign.md](PoolDesign.md) §5.8～§5.12）。
///
/// 它只看两条流量序列——每个采样周期"借出了几次 / 归还了几次"——拟合各自的水平与趋势，预测
/// "x 个采样间隔之后"的流量水平，据此给出目标容量诉求与急迫度。它是纯 C# 类：不持有实例引用、
/// 不认识 GameObject，运行时状态全部定长预分配，估计过程本身不产生堆分配。
///
/// 使用方式：
/// - 借出成功（Rent 交付给业务）→ OnRent()
/// - 实例真正回收到池 → OnRelease()
/// - 管理器每帧 → Tick(deltaTime, usingCount, currentTarget)；返回 true 表示这一帧结算出了新目标
/// - 池读容量快照时 → ComputeUrgency(inactiveCount)
/// - 清池 → Reset()
/// </summary>
public sealed class PoolWatermark
{
    #region 参数与常量

    private const float Epsilon = 1e-4f;    // 防除零

    /// <summary>
    /// 比例常备线的分母下限：ratioFloor = max(MinRatioFloor, 1 − ReserveRatio)。
    /// PoolSettings.ReserveRatio 已夹取到 [0, 0.9]，所以 1 − ReserveRatio 最小也是 0.1——这个下限
    /// 实际不可达，保留为防御（万一上游夹取被改坏，也不会除到 0）。
    /// </summary>
    private const float MinRatioFloor = 0.01f;

    /// <summary>参数资产：结算时实时读取，所以 Play Mode 下改资产立即生效（改 K 除外，见下）。</summary>
    private readonly PoolSettings settings;

    private readonly int windowLength;      // K：回归窗口长度——决定缓冲区大小，构造后不可变

    // 由 K 推出的常量（构造时算一次；结算路径上只有乘加，没有除法）
    private readonly float invD;            // 1 / D，D = K²(K²−1)/12 = Σ(i − ī)²
    private readonly float invK;            // 1 / K
    private readonly float halfWindow;      // (K−1)/2：把拟合值从均值推到最新样本处的步长
    private readonly long sumX;             // Sx = Σi = K(K−1)/2

    #endregion

    #region 采样状态

    // 两条定长环形缓冲：存的是"每周期次数"；窗口滑动与累加器维护都是 O(1)
    private readonly int[] outSamples;      // 借出次数
    private readonly int[] inSamples;       // 归还次数
    private int head;                       // 下一个写入位置，同时也是最旧样本的位置
    private long sumOut, indexedSumOut;     // Σy 与 Σi·y（i = 0 是最旧样本）
    private long sumIn, indexedSumIn;

    private float pendingTime;              // 采样时钟
    private int pendingOut, pendingIn;      // 本周期累计的借出 / 归还次数
    private int peakOut;                    // 窗口内借出峰值（预测夹取用）

    #endregion

    #region 对外只读属性

    /// <summary>最近一次结算出的借出水平（滤掉噪声后的当前流量水平）。</summary>
    public float LevelOut { get; private set; }

    /// <summary>借出序列的趋势。</summary>
    public float SlopeOut { get; private set; }

    /// <summary>最近一次结算出的归还水平。</summary>
    public float LevelIn { get; private set; }

    /// <summary>归还序列的趋势。</summary>
    public float SlopeIn { get; private set; }

    /// <summary>预测的 x 个间隔之后的借出水平（单位：次 / 采样间隔）。</summary>
    public float PredictedOut { get; private set; }

    /// <summary>预测的 x 个间隔之后的归还水平（单位：次 / 采样间隔）。</summary>
    public float PredictedIn { get; private set; }

    /// <summary>预测净流出（次 / 采样间隔）= max(0, 预测借出 − 预测归还)；急迫度的输入。</summary>
    public float NetOutflow { get; private set; }

    /// <summary>最近一次结算出的目标容量；尚未结算过时为 0。</summary>
    public int Target { get; private set; }

    /// <summary>本水位线使用的参数资产（供池检查资产是否被换掉）。</summary>
    public PoolSettings Settings => settings;

    /// <summary>本水位线的回归窗口长度 K（缓冲大小）；资产里改 K 后由池重建水位线。</summary>
    public int WindowLength => windowLength;

    #endregion

    /// <summary>
    /// 用参数资产构造。只有 K 与由它推出的常量在这里固定下来（缓冲区大小、分母等）；其余参数
    /// （T、x、φ、常备线、夹取倍数）在每次结算时从资产实时读取，这样 Play Mode 调参立即生效。
    /// </summary>
    public PoolWatermark(PoolSettings settings)
    {
        this.settings = settings;
        windowLength = settings.WindowLength;

        // D = K²(K²−1)/12 是 x 取 0..K−1 时的 Σ(xᵢ − x̄)²；预存 1/D 后斜率计算不含除法
        long k = windowLength;
        long d = k * k * (k * k - 1) / 12;
        invD = 1f / d;
        invK = 1f / windowLength;
        halfWindow = (windowLength - 1) * 0.5f;
        sumX = k * (k - 1) / 2;

        outSamples = new int[windowLength];   // 初始全 0 = "没有历史流量"，见 §5.8 冷启动
        inSamples = new int[windowLength];
    }

    #region 数据入口（由池驱动）

    /// <summary>借出成功时调用（Rent 把实例交付给业务）：本周期借出计数 +1。</summary>
    public void OnRent()
    {
        pendingOut++;
    }

    /// <summary>实例真正回收到池里时调用（Release 的正常回收路径）：本周期归还计数 +1。</summary>
    public void OnRelease()
    {
        pendingIn++;
    }

    /// <summary>
    /// 推进采样时钟（由管理器每帧调用，见 §5.4 第 0 步）。跨过一个采样周期就结算一次，
    /// 结算的那一帧返回 true，此时 <see cref="Target"/> 与各预测中间量是刚算出来的值。
    /// 每帧至多结算一个周期，余数丢弃、时钟归零——长卡顿后不该一口气补算出几十个周期。
    /// </summary>
    /// <param name="deltaTime">本帧时长。</param>
    /// <param name="usingCount">当前在外实例数（目标算式里的 using）。</param>
    /// <param name="currentTarget">池当前的目标容量，作为棘轮的起点（目标只升不降）。</param>
    public bool Tick(float deltaTime, int usingCount, int currentTarget)
    {
        // 参数实时读取：Play Mode 下改资产立即生效（K 除外——它决定缓冲大小，由池负责重建本对象）
        float sampleInterval = settings.SampleInterval;
        pendingTime += deltaTime;
        if (pendingTime < sampleInterval) return false;
        pendingTime = 0f;

        // 本周期结算：两个计数入队，然后清零重新开始数
        PushSample(pendingOut, pendingIn);
        pendingOut = 0;
        pendingIn = 0;
        peakOut = Peak(outSamples);

        Fit(outSamples, sumOut, indexedSumOut, out float levelOut, out float slopeOut);
        Fit(inSamples, sumIn, indexedSumIn, out float levelIn, out float slopeIn);
        LevelOut = levelOut;
        SlopeOut = slopeOut;
        LevelIn = levelIn;
        SlopeIn = slopeIn;

        // 预测"x 个间隔之后"的水平：水平 + 斜率累计到第 x 步（φ 决定斜率能带多远）
        int horizon = settings.HorizonIntervals;
        float capMultiple = settings.PredictionCapMultiple;
        PredictedOut = Mathf.Clamp(
            levelOut + slopeOut * SlopeWindow(settings.PhiOut, horizon), 0f, peakOut * capMultiple);
        PredictedIn = Mathf.Max(0f,
            levelIn + slopeIn * SlopeWindow(settings.PhiIn, horizon));
        NetOutflow = Mathf.Max(0f, PredictedOut - PredictedIn);

        // 目标 = max(现状 + 预测净流出 + 绝对常备, 比例常备线)，再与当前目标取 max（棘轮：只升）
        int needLine = usingCount + Mathf.CeilToInt(NetOutflow) + settings.MinReserve;
        float ratioFloor = Mathf.Max(MinRatioFloor, 1f - settings.ReserveRatio);
        int ratioLine = Mathf.CeilToInt(usingCount / ratioFloor);
        Target = Mathf.Max(currentTarget, Mathf.Max(needLine, ratioLine));
        return true;
    }

    #endregion

    #region 急迫度与重置

    /// <summary>
    /// 急迫度：按预测的净流出来算"闲置还能撑几个采样间隔"，再映射到 (0,1]（见 §5.11）。
    /// 每次读快照时算一次（一次除法），所以它跟着 CountInactive 实时变化，不会停在结算那一刻。
    /// </summary>
    /// <param name="inactiveCount">当前闲置实例数。</param>
    public float ComputeUrgency(int inactiveCount)
    {
        if (NetOutflow <= Epsilon) return 0f;                 // 没有净流出：不急

        int horizon = settings.HorizonIntervals;               // 实时读：改 x 立即反映到急迫度
        float intervalsToEmpty = inactiveCount / NetOutflow;  // 还能撑几个采样间隔
        return horizon / (horizon + intervalsToEmpty);
    }

    /// <summary>清池后重置（见 §5.8 冷启动）：队列填 0，累加器与全部预测状态归零。</summary>
    public void Reset()
    {
        System.Array.Clear(outSamples, 0, outSamples.Length);
        System.Array.Clear(inSamples, 0, inSamples.Length);
        head = 0;
        sumOut = indexedSumOut = 0;
        sumIn = indexedSumIn = 0;
        pendingTime = 0f;
        pendingOut = pendingIn = 0;
        peakOut = 0;
        LevelOut = SlopeOut = LevelIn = SlopeIn = 0f;
        PredictedOut = PredictedIn = NetOutflow = 0f;
        Target = 0;
    }

    #endregion

    #region 内部计算

    /// <summary>
    /// d(x) = Σ(j=1..x) φ^j：斜率累计到第 x 步的权重。
    /// φ = 1 时等于 x（纯线性外推）；φ = 0 时等于 0（只取水平，不外推）。
    /// </summary>
    private static float SlopeWindow(float phi, int horizon)
    {
        float sum = 0f;
        float power = 1f;
        for (int j = 1; j <= horizon; j++)
        {
            power *= phi;
            sum += power;
        }
        return sum;
    }

    /// <summary>
    /// 环形缓冲左移一位（丢最旧、写最新），并 O(1) 维护两个累加器。设 yOld 为被丢弃的最旧值、
    /// yNew 为新入队值（推导见 §5.9）：
    /// <code>
    /// S' = S − yOld + yNew
    /// T' = T − S + yOld + (K−1)·yNew      // 这里的 S 必须是更新前的值
    /// </code>
    /// 队列里存的是次数，所以累加器用整数即可，不会有浮点漂移。
    /// </summary>
    private void PushSample(int outCount, int inCount)
    {
        int oldOut = outSamples[head];
        int oldIn = inSamples[head];
        outSamples[head] = outCount;
        inSamples[head] = inCount;
        head = head + 1 == windowLength ? 0 : head + 1;

        long sumBefore = sumOut;
        sumOut += outCount - oldOut;
        indexedSumOut += (windowLength - 1) * (long)outCount + oldOut - sumBefore;

        sumBefore = sumIn;
        sumIn += inCount - oldIn;
        indexedSumIn += (windowLength - 1) * (long)inCount + oldIn - sumBefore;
    }

    /// <summary>
    /// 滑窗最小二乘（见 §5.9）：x 取固定的 0..K−1，分母是常量，于是
    /// <code>
    /// slope = (K·Σiy − Sx·Σy) / D
    /// mean  = Σy / K
    /// level = mean + slope·(K−1)/2        // 拟合线在最新样本处的高度
    /// </code>
    /// </summary>
    private void Fit(int[] samples, long sum, long indexedSum, out float level, out float slope)
    {
        long numerator = windowLength * indexedSum - sumX * sum;
        slope = numerator * invD;
        level = sum * invK + slope * halfWindow;
    }

    /// <summary>窗口内峰值（预测夹取用）。窗口最多几十个样本，且只在结算时调用一次。</summary>
    private static int Peak(int[] samples)
    {
        int max = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            if (samples[i] > max) max = samples[i];
        }
        return max;
    }

    #endregion
}
