using UnityEngine;

/// <summary>
/// 怪物单位基准测试的配置。
///
/// <para>按 AGENTS.md 的约定，数值一律走 ScriptableObject：一处修改全局生效，
/// Play Mode 中可直接在 Inspector 里调档位 / 时长并立即生效。</para>
/// </summary>
[CreateAssetMenu(fileName = "MonsterBenchmarkSettings", menuName = "Monster/基准测试配置")]
public class MonsterBenchmarkSettings : ScriptableObject
{
    [Header("日志")]
    [SerializeField, Tooltip("启用基准测试 Editor 辅助工具的全部日志；默认关闭。")]
    private bool enableLogs = false;

    /// <summary>仅供同模块 Editor 辅助工具读取。</summary>
    public bool LogsEnabled => enableLogs;

    #region 被测对象

    [Header("被测对象")]

    [Tooltip("一只完整的怪物单位。默认 Assets/prefabs/Monster/qiuqiu.prefab")]
    public GameObject monsterPrefab;

    [Tooltip("prefab 上的 Animator 若没有 Controller 就用这个兜底。\n" +
             "不兜底的话动画根本不跑，测出来的 Animator 成本会严重偏低。")]
    public RuntimeAnimatorController fallbackController;

    #endregion

    #region 档位与时长（① 档位扫描）

    [Header("档位（累加式投放）")]

    [Tooltip("逐档投放的单位数。第 i 档的场景里共有 unitCounts[i] 个，\n" +
             "相邻档位的差分 = 这一批新增单位的边际成本。")]
    public int[] unitCounts = { 1, 10, 25, 50, 100, 200, 350, 500 };

    [Tooltip("每档开始前的预热时长（秒）。让 Animator 初始化 / shader 编译 / JIT 先烧掉")]
    [Min(0.1f)] public float warmupSeconds = 2f;

    [Tooltip("每档的采样时长（秒）。采样窗口内的帧才计入统计")]
    [Min(0.5f)] public float sampleSeconds = 5f;

    #endregion

    #region 投放布局

    [Header("投放布局")]

    [Tooltip("勾上 = 候选覆盖整个高度场，并优先把主相机视锥内的可移动面填满；\n" +
             "视野内不足时才使用视野外候选。取消 = 用 spawnRadius 的圆盘。")]
    public bool fitToCameraView = true;

    [Tooltip("fitToCameraView 关闭时的圆盘半径")]
    [Min(1f)] public float spawnRadius = 40f;

    [Tooltip("单位之间的最小间距。真实尸潮不会完全重叠")]
    [Min(0.1f)] public float unitSpacing = 1.5f;

    [Tooltip("最终出生点从候选 XZ 吸附到高度场可移动面的最大半径（米）。")]
    [Min(0.1f)] public float navigationSpawnSnapRadius = 3f;

    [Tooltip("随机朝向。全朝一个方向会让 GPU 的顶点缓存命中率虚高")]
    public bool randomizeFacing = true;

    #endregion

    #region 动画驱动

    [Header("动画驱动")]

    [Tooltip("让每个单位以随机相位在 idle ↔ run 之间循环。\n" +
             "★ 必须开：否则全员播 idle 且相位一致，Animator 与蒙皮成本会被严重低估。")]
    public bool driveLocomotion = true;

    [Tooltip("Monster.controller 里的 float 混合参数名")]
    public string velocityParameter = "velocity";

    [Tooltip("velocity 参数的取值范围（x=最小 y=最大），每个单位在区间内往返")]
    public Vector2 velocityRange = new Vector2(0f, 2f);

    #endregion

    #region 布娃娃压力（可选）

    [Header("布娃娃压力（可选）")]

    [Tooltip("每秒触发多少次受击。0 = 只测纯动画/渲染基线。\n" +
             "窗口 0.4s ⇒ 平均并发布娃娃数 ≈ 该值 × 0.4")]
    [Min(0f)] public float hitsPerSecond = 0f;

    [Tooltip("同时处于布娃娃窗口内的单位数上限。0 = 不限（用于测出真实拐点）")]
    [Min(0)] public int maxRagdollUnits = 0;

    [Tooltip("每次受击的冲量大小（N·s）。太小打不出转动，看不出发散")]
    [Min(0f)] public float hitImpulse = 15f;

    [Tooltip("受击打在哪些骨位上（会在其中随机挑）")]
    public HumanBodyBones[] hitBones =
    {
        HumanBodyBones.Head, HumanBodyBones.Chest,
        HumanBodyBones.RightUpperArm, HumanBodyBones.LeftUpperArm,
        HumanBodyBones.Hips,
    };

    #endregion

    #region 剥离实验（② 定位成本归属）

    [Header("剥离实验（定位成本归属）")]

    [Tooltip("档位扫描跑完后，固定在 ablationUnits 档位做 A/B：\n" +
             "依次「全开 → 关 SkinnedMeshRenderer → 关 Animator → 都关」。\n" +
             "★ 这是把「未归因的那一大块」拆到具体系统头上的唯一办法 —— 光看 marker 名字会猜错。")]
    public bool runAblation = true;

    [Tooltip("剥离实验固定在哪个档位（会被夹到最大档位以内）")]
    [Min(1)] public int ablationUnits = 500;

    [Tooltip("剥离实验每轮的预热时长")]
    [Min(0.1f)] public float ablationWarmupSeconds = 1f;

    [Tooltip("剥离实验每轮的采样时长")]
    [Min(0.5f)] public float ablationSampleSeconds = 3f;

    #endregion

    #region ③ GPU 绘制（走 EnemyManager 的实际路径）

    [Header("③ GPU 绘制（走 EnemyManager 的实际路径）")]

    [Tooltip("★ 勾上 = **跳过①档位扫描、②剥离实验，连 prefab 实例化都不做**，直接跑③：\n" +
             "  管理器 Spawn N 个（档 B）→ 采样 → 收回去；基准只记录读数。用来看 GPU 流程本身。")]
    public bool onlyGpuPath = true;

    [Tooltip("只跑正式 EnemyManager 路径下的 500 单位导航 CPU 专项。\n" +
             "启用后跳过尸体、混合、像素验证和剥离实验；仍由 GPU 路径绘制，但基准重点是 AI+导航 CPU。")]
    public bool runNavigationCpuTest = true;

    [Tooltip("导航 CPU 专项生成并保持存活的单位数。")]
    [Min(1)] public int navigationUnitCount = 500;

    [Tooltip("导航 CPU 专项预热时长。")]
    [Min(0.1f)] public float navigationWarmupSeconds = 3f;

    [Tooltip("导航 CPU 专项采样时长。")]
    [Min(0.5f)] public float navigationSampleSeconds = 10f;

    [Tooltip("跑完①②之后再跑这一档：**由 EnemyManager 生成单位、由它提交绘制** —— 基准不建记录、不调提交器、不改渲染器开关，只记录读数。\n" +
             "位置仍按相机视锥撒点（保证都在画面里），档 A / 档 B 的个数会写进日志与汇总。")]
    public bool runManagerGpuTest = true;

    [Tooltip("这一档生成多少个单位（夹到 0…500）。默认只跑 500 这一档；\n" +
             "想拆「底座 + 每单位」可以填多档（例如 0 / 250 / 500），相邻差分就是每单位成本。")]
    public int[] managerGpuCounts = { 500 };

    [Tooltip("★ 对比项（默认关）：勾上 = 先跑一遍 **0 档底座**（一个单位都不生成，只含场景 / 相机 / URP / 编辑器开销），\n" +
             "再跑 managerGpuCounts 里配置的档位；汇总里会直接打出两者的差 = **怪物模块自身的净成本**。\n" +
             "不勾时行为完全不变（只跑配置的档位）。")]
    public bool compareWithFloor = false;

    [Tooltip("这一档的预热时长")] [Min(0.1f)] public float managerGpuWarmupSeconds = 2f;

    [Tooltip("这一档的采样时长")] [Min(0.5f)] public float managerGpuSampleSeconds = 5f;

    [Header("③ 尸体压力档")]

    [Tooltip("额外跑一档：只生成尸体，不保留活体单位")]
    public bool runCorpseOnlyScenario = true;

    [Tooltip("只生成尸体档的尸体数")]
    [Min(0)] public int corpseOnlyCount = 500;

    [Tooltip("额外跑一档：活体单位 + 已成型尸体同时存在")]
    public bool runMixedCorpseScenario = true;

    [Tooltip("混合档保留的活体单位数（上限受 EnemySettings.capacity 限制）")]
    [Min(0)] public int mixedUnitCount = 500;

    [Tooltip("混合档预生成的尸体数")]
    [Min(0)] public int mixedCorpseCount = 500;

    #endregion

    #region 像素读数（只拍不改）

    [Header("像素读数（只拍不改）")]

    [Tooltip("截图抽样对比：②每档一张（Full 与 NoSkinnedMesh 互为对照，用来证明抓拍本身是好的）；③那一档拍一张，与②的 Neither 比。\n" +
             "关掉 = 不看像素（仍然会读渲染器的可见数回读）")]
    public bool pixelChecks = true;

    [Tooltip("回读/截图的打印只在每档头 N 帧做（其余帧静默，避免刷屏）")] [Min(0)] public int pixelDiagFrames = 3;

    #endregion

    #region 环境与输出

    [Header("环境")]

    [Tooltip("测试期间强制关闭垂直同步与帧率上限。不关的话测不到真实耗时，只测到 vsync 的墙")]
    public bool forceUncappedFramerate = true;

    [Header("输出")]

    [Tooltip("结果目录名，**相对 Unity 工程根**（Assets 之外，不会被导入）。\n" +
             "默认写进 `Temp/`：按 AGENTS.md 的约定，临时检查产物一律进 Temp（`projectFJ/Temp/` 不进版本库）。\n" +
             "⚠ Unity 打开工程时可能清空 Temp ⇒ 需要留档的结果自己拷走")]
    public string outputFolderName = "Temp/BenchmarkResults";

    #endregion
}
