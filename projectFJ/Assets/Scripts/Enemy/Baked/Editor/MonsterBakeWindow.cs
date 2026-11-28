using System;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

/// <summary>
/// <b>怪物烘焙工具（动画侧）</b>：把 AnimatorController 里 <b>Tag 为 "Locomotion"</b> 的状态（及其混合树）的输出，
/// 在若干 <b>velocity 档位</b>下逐帧录成骨骼 TRS 序列，存成 <see cref="LocomotionBakeAsset"/> + 配套的 <c>.bytes</c>。
/// 核心实现在本文件的 <c>RunLocomotion()</c>。
///
/// <para><b>物理受击（档 B）不在本窗口</b>：统一用 <b>Play 模式烘焙组件</b>
/// （<c>Assets/Scripts/Enemy/Baked/Runtime/HitBakePlay.cs</c>：<c>smokeSubset</c> 冒烟对比 / 全量烘焙），
/// 走真实 <c>RagdollBlend</c> 流程录“物理骨相对模型根的位姿”。</para>
///
/// <para><b>★ 周期怎么定（一次实测纠正）</b>：
/// 最初按"子 clip 长度的 LCM"算周期，烘出来的中间档位周期误差高达 500–700 mm / 100°+。
/// 原因：Unity 的混合树按<b>归一化时间</b>对齐子 clip（不是各自按绝对时间循环），
/// state 的 length = Σ(权重 × 子clip长度)，<b>随 velocity 变化</b>。
/// ⇒ 正确做法是每档直接读 <c>animator.GetCurrentAnimatorStateInfo(layer).length</c>，
/// <b>每条轨道各录各的周期</b>。周期<b>不做数值扫描</b>——实测 32 档里扫描选出的最佳帧数
/// 与 <c>round(length×fps)</c> 全部一致，那一遍纯属白跑；猜错的话「逐档周期验证」会把误差报出来。</para>
///
/// <para>菜单：<c>CustomTool / Enemy / 烘焙工具 / Monster 烘焙</c></para>
/// </summary>
public class MonsterBakeWindow : EditorWindow
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本窗口的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    #region 配置与窗口状态

    GameObject prefab;
    RuntimeAnimatorController controller;

    string stateTag = "Locomotion";
    int velocitySteps = 32;
    float velocityMin = 0f;
    float velocityMax = 2f;
    float fps = 120f;

    [Tooltip(">0 时强制所有轨道用这个帧数（调试用）；0 = 每档按 stateInfo.length 自动算")]
    int frameCountOverride = 0;

    string outputFolder = "Assets/Scripts/Enemy/Baked/data";

    bool bakeLocomotion = true;

    string report = "";
    Vector2 settingsScroll;
    Vector2 reportScroll;
    string failMessage = "";

    #endregion

    #region 菜单入口

    [MenuItem("CustomTool/Enemy/烘焙工具/Monster 烘焙", priority = 110)]
    public static void Open()
    {
        var w = GetWindow<MonsterBakeWindow>("Monster 烘焙");
        w.minSize = new Vector2(620f, 520f);
    }

    #endregion

    #region GUI

    void OnGUI()
    {
        // ── 设置区：内容比窗口高，整块可滚 ──
        settingsScroll = EditorGUILayout.BeginScrollView(settingsScroll, GUILayout.ExpandHeight(true));

        EditorGUILayout.LabelField("移动动画烘焙（Locomotion 混合树）", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "录 Animator 在 Tag 为 \"" + stateTag + "\" 的状态下的输出。\n" +
            "为什么录输出而不是 clip：混合树内部的相位/权重映射是引擎实现细节，\n" +
            "直接录输出就不必知道它，也绕开了「局部空间 vs 模型空间混合」的分歧。\n\n" +
            "★ 每条轨道的周期 = round(该档 stateInfo.length × fps)，随 velocity 变化，不是统一值。\n" +
            "  不做数值扫描 —— 实测 32 档里扫描选出的帧数与 round(...) 全部一致。",
            MessageType.Info);

        EditorGUILayout.Space();
        prefab = (GameObject)EditorGUILayout.ObjectField("模型 Prefab", prefab, typeof(GameObject), false);
        controller = (RuntimeAnimatorController)EditorGUILayout.ObjectField(
            "AnimatorController", controller, typeof(RuntimeAnimatorController), false);

        var auto = prefab ? prefab.GetComponentInChildren<Animator>(true) : null;
        string ctrlName = auto && auto.runtimeAnimatorController ? auto.runtimeAnimatorController.name : "（prefab 上没有）";
        using (new EditorGUI.DisabledScope(true))
            EditorGUILayout.TextField("prefab 自带的 controller", ctrlName);
        EditorGUILayout.HelpBox(
            "qiuqiu.prefab 的 Animator 的 controller 是显式置空的 —— 必须手动指定 Monster.controller。",
            MessageType.None);

        EditorGUILayout.Space();
        stateTag = EditorGUILayout.TextField("状态 Tag", stateTag);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("velocity 档位", EditorStyles.boldLabel);
        velocitySteps = Mathf.Max(1, EditorGUILayout.IntField("档位数", velocitySteps));
        velocityMin = EditorGUILayout.FloatField("最小 velocity", velocityMin);
        velocityMax = EditorGUILayout.FloatField("最大 velocity", velocityMax);

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("采样", EditorStyles.boldLabel);
        fps = Mathf.Max(1f, EditorGUILayout.FloatField("帧率 (fps)", fps));
        frameCountOverride = EditorGUILayout.IntField("强制帧数 (0=自动)", frameCountOverride);

        EditorGUILayout.Space();
        outputFolder = EditorGUILayout.TextField("输出目录", outputFolder);

        EditorGUILayout.Space();
        EditorGUILayout.HelpBox(
            "物理受击烘焙（档 B）已迁至 Play 模式：用场景中的 HitBakePlay 组件\n" +
            "（smokeSubset 冒烟对比 / 全量烘焙；走真实 RagdollBlend 流程）。",
            MessageType.Info);

        EditorGUILayout.EndScrollView();

        // ── 按钮固定在底部，不跟着设置滚走 ──
        EditorGUILayout.Space(4f);
        using (new EditorGUILayout.HorizontalScope())
        {
            bakeLocomotion = GUILayout.Toggle(bakeLocomotion, " 烘焙移动动画", GUILayout.Width(110f));
            if (GUILayout.Button("烘焙", GUILayout.Height(22f)))
                RunAll();
        }

        if (!string.IsNullOrEmpty(report))
        {
            EditorGUILayout.LabelField("结果", EditorStyles.boldLabel);
            reportScroll = EditorGUILayout.BeginScrollView(reportScroll, GUILayout.Height(220f));
            EditorGUILayout.TextArea(report, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }
    }

    #endregion

    #region 烘焙：执行与判定（RunAll / RunLocomotion / 周期与帧间判定 / 测量）


    void RunAll()
    {
        failMessage = "";
        var sb = new StringBuilder();

        if (bakeLocomotion)
        {
            sb.Append(RunLocomotion());
            report = sb.ToString();
            if (failMessage.Length > 0) return;
        }

        report = sb.ToString();
        if (enableLogs) Debug.Log("[MonsterBakeWindow]\n" + report);
    }

    string RunLocomotion()
    {
        var log = new StringBuilder();
        GameObject inst = null;
        try
        {
            if (!prefab) { Fail("没有指定模型 Prefab"); return failMessage; }

            inst = UnityEngine.Object.Instantiate(prefab);
            inst.name = "~BakeInstance";
            inst.hideFlags = HideFlags.HideAndDontSave;

            var animator = inst.GetComponentInChildren<Animator>(true);
            if (!animator) { Fail("预制体里没有 Animator"); return failMessage; }
            if (controller) animator.runtimeAnimatorController = controller;
            if (!animator.runtimeAnimatorController) { Fail("Animator 没有 controller，请在上方指定"); return failMessage; }
            if (!animator.avatar || !animator.isHuman) { Fail("Avatar 不是 humanoid"); return failMessage; }

            animator.enabled = true;
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.updateMode = AnimatorUpdateMode.Normal;

            var smr = inst.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (!smr || smr.bones == null || smr.bones.Length == 0) { Fail("找不到 SkinnedMeshRenderer.bones"); return failMessage; }
            var bones = smr.bones;
            int boneCount = bones.Length;

            var ctrl = animator.runtimeAnimatorController as AnimatorController;
            if (!ctrl) { Fail("controller 不是 AnimatorController（OverrideController 暂不支持）"); return failMessage; }

            var found = FindStateByTag(ctrl, stateTag);
            if (found == null) { Fail($"在 controller 里找不到 Tag 为 \"{stateTag}\" 的状态"); return failMessage; }
            var pair = found.Value;
            var state = pair.state;
            int layerIndex = pair.layerIndex;

            var blendTree = state.motion as BlendTree;
            if (!blendTree) { Fail($"状态 \"{state.name}\" 的 motion 不是 BlendTree"); return failMessage; }

            string paramName = string.IsNullOrEmpty(blendTree.blendParameter) ? "velocity" : blendTree.blendParameter;

            log.AppendLine($"模型      : {prefab.name}");
            log.AppendLine($"Controller: {ctrl.name}");
            log.AppendLine($"状态      : {state.name}  (tag={stateTag}, layer={layerIndex})");
            log.AppendLine($"混合树    : {blendTree.name}  type={blendTree.blendType}  参数=\"{paramName}\"");
            log.AppendLine($"骨骼      : {boneCount} 根   fps={fps}");
            log.AppendLine();

            int steps = Mathf.Max(1, velocitySteps);
            var velocities = new float[steps];
            for (int i = 0; i < steps; i++)
                velocities[i] = steps == 1 ? velocityMin : Mathf.Lerp(velocityMin, velocityMax, i / (float)(steps - 1));

            var stateHash = Animator.StringToHash(state.name);
            float dt = 1f / fps;

            // ── 周期 = round(stateInfo.length × fps)，不做数值扫描 ──
            //    实测 32 档里「扫描选出的最佳帧数」与 round(len×fps) 全部一致，
            //    而扫描要额外录 2×周期 + 半径余量并逐骨读位置矩阵 ⇒ 纯属白跑，去掉。
            //    万一日后某档周期真的猜错，「逐档周期验证」（前后半段比对）会把误差显式报出来。
            var framesPerTrack = new int[steps];
            var offsets = new int[steps];
            var lengths = new float[steps];
            int total = 0;

            log.AppendLine("── 逐档周期（round(stateInfo.length × fps)）──");
            for (int t = 0; t < steps; t++)
            {
                animator.SetFloat(paramName, velocities[t]);
                animator.Play(stateHash, layerIndex, 0f);
                animator.Update(0f);

                float len = animator.GetCurrentAnimatorStateInfo(layerIndex).length;
                if (len <= 0f) { Fail($"track {t} 读到的 state length 为 {len}，无法烘焙"); return failMessage; }
                lengths[t] = len;

                int frames = frameCountOverride > 0 ? frameCountOverride
                                                    : Mathf.Max(2, Mathf.RoundToInt(len * fps));
                framesPerTrack[t] = frames;
                offsets[t] = total;
                total += frames;

                log.AppendLine($"  track {t,2}  v={velocities[t],5:F2}  " +
                               $"len={len,7:F3}s → {frames,4} 帧 ({frames / fps:F4}s)");
            }

            log.AppendLine();
            log.AppendLine($"总姿态点 : {steps} 档（周期 {framesPerTrack[0]}~{framesPerTrack[steps - 1]} 帧，共 {total:N0} 帧）" +
                           $" × {boneCount} 骨 = {(long)total * boneCount:N0}");
            log.AppendLine();

            log.AppendLine("── 逐档周期验证（前后半段比对）──");

            // ── 录制：每档多录一个周期，前半段与后半段比对即是周期自洽性 ──
            var positions = new Vector3[(long)total * boneCount];
            var rotations = new Quaternion[(long)total * boneCount];

            var errMm = new float[steps];
            var errDeg = new float[steps];
            float worstMm = 0f, worstDeg = 0f;

            var sw = System.Diagnostics.Stopwatch.StartNew();

            for (int t = 0; t < steps; t++)
            {
                float v = velocities[t];
                int frames = framesPerTrack[t];
                int doubleFrames = frames * 2;

                animator.SetFloat(paramName, v);
                animator.Play(stateHash, layerIndex, 0f);
                animator.Update(0f);

                var tmpPos = new Vector3[(long)doubleFrames * boneCount];
                var tmpRot = new Quaternion[(long)doubleFrames * boneCount];

                for (int f = 0; f < doubleFrames; f++)
                {
                    var rootInv = animator.transform.worldToLocalMatrix;
                    int fb = f * boneCount;
                    for (int b = 0; b < boneCount; b++)
                    {
                        var m = rootInv * bones[b].localToWorldMatrix;
                        tmpPos[fb + b] = new Vector3(m.m03, m.m13, m.m23);
                        tmpRot[fb + b] = m.rotation;
                    }
                    animator.Update(dt);
                }

                // 前后半段比对（此时 frames 已是扫描出的最佳 T）
                float maxPos = 0f, maxAng = 0f;
                for (int f = 0; f < frames; f++)
                {
                    int a = f * boneCount, c = (f + frames) * boneCount;
                    for (int b = 0; b < boneCount; b++)
                    {
                        maxPos = Mathf.Max(maxPos, Vector3.Distance(tmpPos[a + b], tmpPos[c + b]));
                        maxAng = Mathf.Max(maxAng, Quaternion.Angle(tmpRot[a + b], tmpRot[c + b]));
                    }
                }

                float mm = maxPos * 1000f;
                errMm[t] = mm; errDeg[t] = maxAng;
                if (mm > worstMm) { worstMm = mm; worstDeg = maxAng; }

                log.AppendLine($"  track {t,2}  位置 {mm,8:F3} mm / 角度 {maxAng,7:F3}°");

                Array.Copy(tmpPos, 0, positions, (long)offsets[t] * boneCount, (long)frames * boneCount);
                Array.Copy(tmpRot, 0, rotations, (long)offsets[t] * boneCount, (long)frames * boneCount);
            }

            sw.Stop();

            // ── ★ 姿态抽查：换一条完全不同的驱动路径复现同一时刻，与烘焙数据比对 ──
            //    烘焙时是「从 0 开始 Update(dt) 推 N 次逐帧读」，
            //    抽查是「Play(state, 0, frame/N) + Update(0) 读一次」。
            //    两条路径独立 ⇒ 吻合才能说明【采样忠实于 Animator】，而不只是"数据自洽"。
            //    顺带回答后面档 A/B 交接最关心的问题：直接设 normalizedTime 等价于连续跑吗？
            log.AppendLine();
            log.AppendLine("── 姿态抽查（Play+Update(0) 复现 vs 烘焙数据）──");

            //  ★ 分两类抽检，回答两个不同的问题：
            //    [A] 帧上（frac=0）—— 验证 Play(normalizedTime) 的映射对不对。本来就该≈0。
            //    [B] 帧间（frac≈0.5）—— ★ 真正的插值误差：用我们的 Lerp 复现 Animator 在
            //        两帧之间的姿态，差多少。运行时 GPU 侧跑的就是这条路径。
            var rnd = new System.Random(20261010);
            float worstOnFrameMm = 0f, worstBetweenMm = 0f, worstAdvanceMm = 0f;
            int wofTrack = -1, wofFrame = -1, wbTrack = -1, waTrack = -1, waFrame = -1;
            float wbFrac = 0f;

            for (int k = 0; k < 6; k++)
            {
                int tk = rnd.Next(steps);
                int frames = framesPerTrack[tk];
                int fr = rnd.Next(frames);

                // [A] 落在帧上
                float mmA = MeasureAt(tk, fr, 0f, animator, paramName, stateHash, layerIndex,
                                      boneCount, bones, positions, offsets, framesPerTrack, velocities, fps, lengths);
                if (mmA > worstOnFrameMm) { worstOnFrameMm = mmA; wofTrack = tk; wofFrame = fr; }
                log.AppendLine($"  [A] 帧上   track {tk,2}  frame {fr,4}          (t={fr / fps:F4}s)   差 {mmA,8:F3} mm");

                // [B] 落在两帧之间
                float frac = 0.35f + (float)rnd.NextDouble() * 0.30f;      // 0.35 ~ 0.65
                float mmB = MeasureAt(tk, fr, frac, animator, paramName, stateHash, layerIndex,
                                      boneCount, bones, positions, offsets, framesPerTrack, velocities, fps, lengths);
                if (mmB > worstBetweenMm) { worstBetweenMm = mmB; wbTrack = tk; wbFrac = frac; }
                log.AppendLine($"  [B] 帧间   track {tk,2}  frame {fr,4}+{frac:F2}   (t={(fr + frac) / fps:F4}s)   差 {mmB,8:F3} mm");

                // [C] 连续推进复现 —— 与烘焙【完全相同】的路径（Play(0) 后逐帧 Update）
                //     预期 ≈0。若 [C]≈0 而 [A] 明显大 ⇒ 误差来自 Play(normalizedTime) 定位，烘焙无罪。
                float mmC = MeasureByAdvancing(tk, fr, animator, paramName, stateHash, layerIndex,
                                               boneCount, bones, positions, offsets, framesPerTrack, velocities, dt);
                if (mmC > worstAdvanceMm) { worstAdvanceMm = mmC; waTrack = tk; waFrame = fr; }
                log.AppendLine($"  [C] 连推   track {tk,2}  frame {fr,4}          (从0推{fr}帧)      差 {mmC,8:F3} mm");
            }

            // ── 写二进制 + SO ──
            if (!AssetDatabase.IsValidFolder(outputFolder))
            {
                System.IO.Directory.CreateDirectory(outputFolder);
                AssetDatabase.Refresh();
            }

            string baseName = $"Locomotion_{prefab.name}";
            string bytesPath = $"{outputFolder}/{baseName}.bytes";
            string assetPath = $"{outputFolder}/{baseName}.asset";

            var boneNames = new string[boneCount];
            for (int b = 0; b < boneCount; b++) boneNames[b] = bones[b] ? bones[b].name : "?";

            LocomotionBakeAsset.WriteBinary(bytesPath, boneCount, steps, fps, total * boneCount,
                framesPerTrack, offsets, velocities, boneNames, positions, rotations);
            AssetDatabase.ImportAsset(bytesPath, ImportAssetOptions.ForceUpdate);
            var ta = AssetDatabase.LoadAssetAtPath<TextAsset>(bytesPath);
            if (!ta) { Fail($"写出的 .bytes 没有被导入为 TextAsset：{bytesPath}"); return failMessage; }

            // ★ 复用已有资产，不要 Delete+Create —— 那会换掉 .meta 的 GUID，
            //   把场景 / prefab 上已经拖好的引用全打断。
            var asset = AssetDatabase.LoadAssetAtPath<LocomotionBakeAsset>(assetPath);
            if (!asset)
            {
                asset = ScriptableObject.CreateInstance<LocomotionBakeAsset>();
                AssetDatabase.CreateAsset(asset, assetPath);
            }
            asset.sourcePrefab = prefab.name;
            asset.sourceController = ctrl.name;
            asset.stateName = state.name;
            asset.stateTag = stateTag;
            asset.blendParameter = paramName;
            asset.boneCount = boneCount;
            asset.fps = fps;
            asset.trackCount = steps;
            asset.totalElements = total * boneCount;   // ★ 元素数，不是帧数
            asset.velocities = velocities;
            asset.trackFrameCount = framesPerTrack;
            asset.trackOffset = offsets;
            asset.trackPeriodErrorMm = errMm;
            asset.trackPeriodErrorDeg = errDeg;
            asset.periodMaxPosErrorMm = worstMm;
            asset.periodMaxAngleErrorDeg = worstDeg;
            asset.boneNames = boneNames;
            asset.dataFile = ta;
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssets();

            log.AppendLine();
            log.AppendLine("── 汇总 ──");
            log.AppendLine($"轨道数         = {steps}（各档周期 {framesPerTrack[0]} ~ {framesPerTrack[steps - 1]} 帧）");
            log.AppendLine($"总姿态点       = {total:N0} 帧 × {boneCount} 骨 = {(long)total * boneCount:N0}");
            log.AppendLine($"姿态数据       = {asset.ByteSize / 1048576.0:F2} MB（二进制 .bytes）");
            log.AppendLine($"烘焙耗时       = {sw.Elapsed.TotalSeconds:F1} s");
            log.AppendLine($"最差周期误差   = 位置 {worstMm:F3} mm / 角度 {worstDeg:F3}°   （数据自洽性）");
            log.AppendLine($"  [A] 帧上最差   = {worstOnFrameMm:F3} mm" +
                           (wofTrack >= 0 ? $"（track {wofTrack}, frame {wofFrame}）" : "") +
                           "   ← 应≈0；若明显>0 说明 Play(normalizedTime) 映射有问题");
            log.AppendLine($"  [B] 帧间最差   = {worstBetweenMm:F3} mm" +
                           (wbTrack >= 0 ? $"（track {wbTrack}, frame+{wbFrac:F2}）" : "") +
                           "   ★★ 运行时真正吃的插值误差");
            log.AppendLine($"  [C] 连推最差   = {worstAdvanceMm:F3} mm" +
                           (waTrack >= 0 ? $"（track {waTrack}, frame {waFrame}）" : "") +
                           "   ← 与烘焙同路径；若≈0 而 [A] 大 ⇒ 问题在 Play 定位，不在烘焙");
            log.AppendLine();
            log.AppendLine(PeriodVerdict(worstMm, worstDeg));
            log.AppendLine(ProbeVerdict(worstOnFrameMm, worstBetweenMm, worstAdvanceMm));
            log.AppendLine();
            log.AppendLine($"资产：{assetPath}");
            log.AppendLine($"数据：{bytesPath}");

            var result = log.ToString();
            if (enableLogs) Debug.Log("[MonsterBakeWindow · Locomotion]\n" + result);
            EditorGUIUtility.PingObject(asset);
            return result;
        }
        catch (Exception e)
        {
            Fail("烘焙抛异常：" + e);
        }
        finally
        {
            if (inst) UnityEngine.Object.DestroyImmediate(inst);
        }
        return failMessage;
    }

    static string PeriodVerdict(float posMm, float angDeg)
    {
        if (posMm <= 1f && angDeg <= 0.5f)
            return "★ 周期判定：精确。可以长期循环播放，不需要重同步。";
        if (posMm <= 10f && angDeg <= 3f)
            return "★ 周期判定：可接受。单圈误差很小；怪物频繁切换状态，每次切换都是重同步时机。";
        return "★ 周期判定：偏差偏大 —— 检查该档 stateInfo.length 是否被过渡或多状态污染，" +
               "或改用「强制帧数」手动指定该档的真实周期。";
    }

    /// <summary>
    /// [C] 用【与烘焙完全相同】的路径复现：Play(state,0,0) 后逐帧 Update(dt) 推进 f0 次。
    /// <para>预期 ≈0。它把「烘焙实现是否有问题」与「Play(normalizedTime) 是否精确定位」彻底分开。</para>
    /// </summary>
    float MeasureByAdvancing(int track, int f0, Animator animator, string paramName, int stateHash,
                             int layerIndex, int boneCount, Transform[] bones,
                             Vector3[] positions, int[] offsets, int[] framesPerTrack, float[] velocities, float dt)
    {
        animator.SetFloat(paramName, velocities[track]);
        animator.Play(stateHash, layerIndex, 0f);
        animator.Update(0f);
        for (int i = 0; i < f0; i++) animator.Update(dt);

        var ri = animator.transform.worldToLocalMatrix;
        float maxd = 0f;
        for (int b = 0; b < boneCount; b++)
        {
            var m = ri * bones[b].localToWorldMatrix;
            var actual = new Vector3(m.m03, m.m13, m.m23);
            int idx = (offsets[track] + f0) * boneCount + b;
            maxd = Mathf.Max(maxd, Vector3.Distance(positions[idx], actual));
        }
        return maxd * 1000f;
    }

    /// <summary>
    /// 在 track 的 <paramref name="f0"/> + <paramref name="frac"/> 帧处测一次：
    /// 用【烘焙数据的线性插值】复现姿态，与【Animator 直接设 normalizedTime 后的实际姿态】比对。
    /// <para>frac=0 ⇒ 帧上（验证映射）；frac≈0.5 ⇒ 帧间（★ 验证插值质量）。</para>
    /// </summary>
    float MeasureAt(int track, int f0, float frac, Animator animator, string paramName, int stateHash,
                    int layerIndex, int boneCount, Transform[] bones,
                    Vector3[] positions, int[] offsets, int[] framesPerTrack, float[] velocities,
                    float fps, float[] lengths)
    {
        int frames = framesPerTrack[track];
        float frameF = f0 + frac;

        // ★ 用【真实时间】换算 nt，不能用 frameF / frames ——
        //   frames = round(len × fps) 是取整过的，拿它当分母会引入
        //   frameF × (len/frames − 1/fps) 的累积偏移（实测这就是帧上误差的来源）。
        float nt = (frameF / fps) / lengths[track];

        animator.SetFloat(paramName, velocities[track]);
        animator.Play(stateHash, layerIndex, nt);
        animator.Update(0f);

        var ri = animator.transform.worldToLocalMatrix;
        int f1 = (f0 + 1) % frames;
        float maxd = 0f;

        for (int b = 0; b < boneCount; b++)
        {
            var m = ri * bones[b].localToWorldMatrix;
            var actual = new Vector3(m.m03, m.m13, m.m23);

            int i0 = (offsets[track] + f0) * boneCount + b;
            int i1 = (offsets[track] + f1) * boneCount + b;
            var baked = Vector3.Lerp(positions[i0], positions[i1], frac);

            maxd = Mathf.Max(maxd, Vector3.Distance(baked, actual));
        }
        return maxd * 1000f;
    }

    /// <summary>姿态抽查结论：它检验的是"采样是否忠实于 Animator"，与周期误差是两件事。</summary>
    static string ProbeVerdict(float onFrameMm, float betweenMm, float advanceMm)
    {
        var sb = new StringBuilder();
        sb.Append(advanceMm <= 0.2f
            ? $"★ [C] 连推：优秀（{advanceMm:F3} mm）—— 烘焙数据与「逐帧推进」完全一致，【烘焙实现无罪】。"
            : $"⚠ [C] 连推：偏大（{advanceMm:F3} mm）—— 烘焙数据与同路径复现都对不上，这是【烘焙实现的问题】，要查骨骼顺序/读取时机。");
        sb.Append('\n');
        sb.Append(onFrameMm <= 0.5f
            ? "★ [A] 帧上：优秀 —— Play(normalizedTime) 能精确落到烘焙帧，档 A/B 交接可直接摆相位。"
            : $"△ [A] 帧上：{onFrameMm:F3} mm —— Play(normalizedTime) 与连续推进有微小定位差" +
              "（[C] 已证烘焙无罪）。量级在毫米级，交接用 Play 摆相位仍可行，配 CrossFade 更稳。");
        sb.Append('\n');
        sb.Append(betweenMm <= 1f
            ? $"★ [B] 帧间：优秀（{betweenMm:F3} mm）—— 线性插值足以复现动画，当前帧率够用。"
            : betweenMm <= 5f
                ? $"★ [B] 帧间：可接受（{betweenMm:F3} mm）—— 插值误差在毫米级，肉眼基本无感。"
                : $"⚠ [B] 帧间：偏大（{betweenMm:F3} mm）—— ★ 提高采样帧率（fps）可线性减小它；" +
                  "若提高后仍大，说明 Animator 在帧间的插值不是线性的（用了贝塞尔切线）。");
        return sb.ToString();
    }

    #endregion

    #region 报错

    void Fail(string msg)
    {
        failMessage = "✗ " + msg;
        report = failMessage;
        if (enableLogs) Debug.LogError("[MonsterBakeWindow] " + msg);
    }

    #endregion

    #region 工具（按 Tag 定位状态）


    struct StateRef { public AnimatorState state; public int layerIndex; }

    static StateRef? FindStateByTag(AnimatorController ctrl, string tag)
    {
        for (int i = 0; i < ctrl.layers.Length; i++)
        {
            var s = FindStateByTag(ctrl.layers[i].stateMachine, tag);
            if (s != null) return new StateRef { state = s, layerIndex = i };
        }
        return null;
    }

    static AnimatorState FindStateByTag(AnimatorStateMachine sm, string tag)
    {
        if (sm == null) return null;
        foreach (var child in sm.states)
            if (child.state && child.state.tag == tag) return child.state;
        foreach (var sub in sm.stateMachines)
        {
            var s = FindStateByTag(sub.stateMachine, tag);
            if (s != null) return s;
        }
        return null;
    }

    #endregion
}
