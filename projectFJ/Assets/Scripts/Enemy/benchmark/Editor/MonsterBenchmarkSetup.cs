using System;
using System.IO;
using System.Text;
using EnemyCorpse;
using RagDoll.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// 基准测试台的 Editor 辅助：布置场景、校验 prefab、打开结果目录。
/// 菜单：<c>CustomTool / Enemy / 基准测试 /</c> 下三条（① 布置 / ② 校验 prefab / ③ 打开结果目录）。
/// </summary>
public static class MonsterBenchmarkSetup
{
    #region 路径常量

    const string BenchmarkRootName = "~MonsterBenchmark";
    const string SettingsAssetPath = "Assets/Scripts/Enemy/benchmark/data/MonsterBenchmarkSettings.asset";
    const string DefaultPrefabPath = "Assets/prefabs/Monster/qiuqiu.prefab";
    const string DefaultControllerPath = "Assets/animate/used animation/MonsterAnima/Monster.controller";

    #endregion

    #region ① 布置基准测试台


    [MenuItem("CustomTool/Enemy/基准测试/① 布置基准测试台（当前场景）", priority = 100)]
    static void Setup()
    {
        var scene = EditorSceneManager.GetActiveScene();
        if (!scene.IsValid())
        {
            EditorUtility.DisplayDialog("布置失败", "没有打开任何场景。", "好");
            return;
        }

        var settings = LoadOrCreateSettings();

        var root = GameObject.Find(BenchmarkRootName);
        if (!root)
        {
            root = new GameObject(BenchmarkRootName);
            Undo.RegisterCreatedObjectUndo(root, "Create MonsterBenchmark");
        }

        var bench = root.GetComponent<MonsterBenchmark>();
        if (!bench) bench = Undo.AddComponent<MonsterBenchmark>(root);
        bench.enabled = true;
        bench.settings = settings;

        // 剥离实验第 5 档（GpuPool）要用场景里那一份静态表 / 提交器 —— 就地接线，不留手工步骤
        string gpuReport = WireGpuPool(bench);

        // 摆到地面中心：相机视锥撒点是从相机算的，这里只是给非视锥模式一个锚点
        var cam = Camera.main;
        if (cam)
        {
            var fwd = cam.transform.forward;
            float t = fwd.y < -0.01f ? -cam.transform.position.y / fwd.y : 30f;
            var look = cam.transform.position + fwd * Mathf.Clamp(t, 5f, 300f);
            root.transform.position = new Vector3(look.x, 0f, look.z);
        }
        else
        {
            if (settings.LogsEnabled)
                Debug.LogWarning("[MonsterBenchmarkSetup] 场景里没有 MainCamera，" +
                                 "撒点会退化成以测试台为中心的圆盘。");
        }

        EditorUtility.SetDirty(bench);
        EditorSceneManager.MarkSceneDirty(scene);
        Selection.activeGameObject = root;

        var sb = new StringBuilder();
        sb.AppendLine("基准测试台已就位。");
        sb.AppendLine();
        sb.AppendLine("  配置文件：" + SettingsAssetPath);
        sb.AppendLine("  被测 prefab：" + (settings.monsterPrefab ? settings.monsterPrefab.name : "（空！）"));
        sb.AppendLine("  兜底 Controller：" + (settings.fallbackController ? settings.fallbackController.name : "（空）"));
        sb.AppendLine();
        sb.Append(gpuReport);
        sb.AppendLine();
        sb.AppendLine("下一步：直接点 Play。跑完的结果会自动写到");
        sb.AppendLine("  " + ResultsDir());
        sb.AppendLine();
        sb.AppendLine("跑之前建议：");
        sb.AppendLine("  · 帧率上限 / vsync 由脚本强制关掉，不用手动改");
        sb.AppendLine("  · 把 Game View 调成和验收时一致的分辨率");
        sb.AppendLine("  · 关掉 Inspector 上别的实时预览窗口（会污染 Editor 下的 PlayerLoop）");

        if (settings.LogsEnabled)
            Debug.Log(sb.ToString());
        EditorUtility.DisplayDialog("Monster Benchmark", sb.ToString(), "好");
    }

    #endregion

    #region ③ 的接线（静态表 / 提交器 / 管理器，从场景里就地找）


    /// <summary>
    /// 给 <c>GpuPool</c> 档接线：静态表 / 提交器 / 场景管理器都**从场景里找**。
    /// 只补空位（手工指定过的引用不动）；场景里没有就把那根留空并写进报告 ——
    /// 该档会打 <c>[Benchmark·GPU 池]</c> 的报错并退化成空场景，其余四档不受影响。
    /// <para><b>材质故意不自动填</b>：留空时运行时会从被测实例的共享材质克隆一份 ⇒ 外观一定与档 A 一致。</para>
    /// </summary>
    static string WireGpuPool(MonsterBenchmark bench)
    {
        if (!bench.gpuStatic) bench.gpuStatic = FindAny<MonsterGpuStatic>();
        if (!bench.gpuRenderer) bench.gpuRenderer = FindAny<MonsterGpuRenderer>();
        if (!bench.manager) bench.manager = FindAny<EnemyManager>();
        if (!bench.corpseManager) bench.corpseManager = FindAny<CorpseManager>();
        if (!bench.spatialHash) bench.spatialHash = FindAny<SpatialHashManager>();

        var sb = new StringBuilder();
        sb.AppendLine("GPU 池档（Ablation.GpuPool）接线：");
        sb.AppendLine("  静态表      : " + Ref(bench.gpuStatic));
        sb.AppendLine("  每帧提交器  : " + Ref(bench.gpuRenderer));
        sb.AppendLine("  场景管理器  : " + Ref(bench.manager) + "（该档会临时停掉它的 GPU 提交，避免互相覆盖）");
        sb.AppendLine("  尸体管理器  : " + Ref(bench.corpseManager));
        sb.AppendLine("  空间哈希    : " + Ref(bench.spatialHash) + "（只读重建耗时，不参与生成 / 绘制）");
        sb.AppendLine("  材质        : " + (bench.gpuMaterial
            ? bench.gpuMaterial.name
            : "（留空 = 运行时从被测实例的共享材质克隆，外观与档 A 一致）"));

        if (bench.gpuStatic)
        {
            var so = new SerializedObject(bench.gpuStatic);
            sb.AppendLine("  静态表自身的接线：");
            sb.AppendLine("    sourcePrefab : " + ObjectRef(so, "sourcePrefab"));
            sb.AppendLine("    locomotion   : " + ObjectRef(so, "locomotion"));
            sb.AppendLine("    hitAsset     : " + ObjectRef(so, "hitAsset"));
            sb.AppendLine("    hitBoneMap   : " + ObjectRef(so, "hitBoneMap") + "（留空 = 内置默认规则）");
        }

        if (bench.gpuRenderer)
        {
            var so = new SerializedObject(bench.gpuRenderer);
            int rendererCapacity = IntValue(so, "capacity", -1);
            sb.AppendLine("  提交器自身的接线：");
            sb.AppendLine("    staticTables : " + ObjectRef(so, "staticTables"));
            sb.AppendLine("    animCompute  : " + ObjectRef(so, "animCompute"));
            sb.AppendLine("    targetCamera : " + ObjectRef(so, "targetCamera") + "（留空 = Camera.main）");

            int settingsCapacity = ResolveCapacity(bench.manager);
            string capNote = rendererCapacity < 0
                ? "（读不到该字段）"
                : settingsCapacity > 0 && settingsCapacity != rendererCapacity
                    ? $"  ← ⚠ 与 EnemySettings.capacity（{settingsCapacity}）不一致：超过的那部分不会被提交"
                    : "  ✓";
            sb.AppendLine($"    capacity     : {rendererCapacity}{capNote}");
        }

        if (!bench.gpuStatic || !bench.gpuRenderer)
            sb.AppendLine("  ⚠ 缺静态表或提交器 ⇒ 这一档只会打印报错、不画东西；其余四档正常。");

        sb.AppendLine("  （未接的话：把场景里那份 MonsterGpuStatic / MonsterGpuRenderer / EnemyManager 拖到本组件的" +
                      "「GPU 池」分组里，或在同一个 GameObject 上挂着它们再点一次本菜单）");
        return sb.ToString();
    }

    static T FindAny<T>() where T : UnityEngine.Object
        => UnityEngine.Object.FindObjectOfType<T>(true);

    static string Ref(UnityEngine.Object o)
        => o ? $"✓ {o.name}" : "✗ 场景里没找到";

    static string ObjectRef(SerializedObject so, string field)
    {
        var p = so.FindProperty(field);
        if (p == null) return "（字段名变了？）";
        var v = p.objectReferenceValue;
        return v ? "✓ " + v.name : "✗ 空";
    }

    static int IntValue(SerializedObject so, string field, int fallback)
    {
        var p = so.FindProperty(field);
        return p != null && p.propertyType == SerializedPropertyType.Integer ? p.intValue : fallback;
    }

    /// <summary>顺着管理器 → EnemySettings 取出容量（报告用；拿不到就返回 0）。</summary>
    static int ResolveCapacity(EnemyManager manager)
    {
        if (!manager) return 0;
        var settingsRef = new SerializedObject(manager).FindProperty("settings");
        var settings = settingsRef?.objectReferenceValue;
        return settings ? IntValue(new SerializedObject(settings), "capacity", 0) : 0;
    }

    #endregion

    #region ② 校验 prefab


    [MenuItem("CustomTool/Enemy/基准测试/② 校验怪物 Prefab", priority = 101)]
    static void Validate()
    {
        var settings = AssetDatabase.LoadAssetAtPath<MonsterBenchmarkSettings>(SettingsAssetPath);
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(DefaultPrefabPath);
        if (!prefab)
        {
            if (settings != null && settings.LogsEnabled)
                Debug.LogError($"[MonsterBenchmarkSetup] 找不到 {DefaultPrefabPath}");
            return;
        }

        // 必须实例化才能看到嵌套 FBX 里的组件（Animator / SkinnedMeshRenderer 都在 PrefabInstance 内）。
        // 用 Object.Instantiate 而不是 PrefabUtility.InstantiatePrefab —— 后者在 Prefab Mode 下会报错。
        var go = UnityEngine.Object.Instantiate(prefab);
        var sb = new StringBuilder();
        try
        {
            sb.AppendLine("怪物 Prefab 校验：" + DefaultPrefabPath);
            sb.AppendLine();

            var animator = go.GetComponentInChildren<Animator>(true);
            if (!animator)
            {
                sb.AppendLine("  ✗ 找不到 Animator —— RagdollBlend 会在 Start 里把自己关掉");
            }
            else
            {
                sb.AppendLine($"  Animator        : ✓  isHuman={animator.isHuman}");
                sb.AppendLine($"  Avatar          : {(animator.avatar ? "✓ " + animator.avatar.name : "✗ 空（humanoid 映射失效）")}");
                // ⚠ C# 9 不允许非 verbatim 插值字符串里换行 —— 长表达式先取出来再插
                string ctrl = animator.runtimeAnimatorController
                    ? "✓ " + animator.runtimeAnimatorController.name
                    : "△ 空 —— 基准脚本会用兜底 Controller 补上，正式 prefab 建议手工挂好";
                sb.AppendLine($"  Controller      : {ctrl}");
                sb.AppendLine($"  cullingMode     : {animator.cullingMode}");
            }

            var smr = go.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (smr && smr.sharedMesh)
            {
                // ⚠ mesh 是 isReadable:0 时不能碰 triangles（会报错并返回空），走 GetIndexCount
                int tris = -1;
                try { tris = (int)(smr.sharedMesh.GetIndexCount(0) / 3); } catch (Exception) { }

                sb.AppendLine($"  SkinnedMesh     : ✓ {smr.sharedMesh.name}  " +
                              $"verts={smr.sharedMesh.vertexCount}  tris={(tris >= 0 ? tris.ToString() : "不可读")}");
                sb.AppendLine($"  bones           : {smr.bones.Length}    " +
                              $"quality={smr.quality}    updateWhenOffscreen={smr.updateWhenOffscreen}");
                sb.AppendLine($"  materials       : {smr.sharedMaterials.Length}" +
                              (smr.sharedMaterials.Length > 0 && smr.sharedMaterials[0]
                                  ? $"  [{smr.sharedMaterials[0].name}  instancing={smr.sharedMaterials[0].enableInstancing}]"
                                  : ""));
                sb.AppendLine($"  meshReadable    : {smr.sharedMesh.isReadable}" +
                              (smr.sharedMesh.isReadable ? "" : "   ← 烘焙动画/裁骨前需要打开"));
            }
            else
            {
                sb.AppendLine("  ✗ 找不到 SkinnedMeshRenderer");
            }

            var ragdoll = go.GetComponent<RagdollBlend>();
            var muscles = go.transform.Find("Muscles");
            int bodies = muscles ? muscles.GetComponentsInChildren<Rigidbody>(true).Length : 0;
            var joints = muscles ? muscles.GetComponentsInChildren<ConfigurableJoint>(true) : Array.Empty<ConfigurableJoint>();
            sb.AppendLine($"  RagdollBlend    : {(ragdoll ? "✓" : "✗ 缺失")}");
            sb.AppendLine($"  Muscles         : {(muscles ? $"✓ {bodies} 刚体 / {joints.Length} 关节" : "✗ 缺失（RagdollBlend 会关掉自己）")}");

            var colliders = go.GetComponentsInChildren<Collider>(true);
            sb.AppendLine($"  Colliders       : {colliders.Length} 个（其中布娃娃自带 {(muscles ? muscles.GetComponentsInChildren<Collider>(true).Length : 0)} 个）");

            sb.AppendLine();
            sb.AppendLine("  性能提示：");
            sb.AppendLine("    · 这个 rig 有 ~100 根骨但只有 692 顶点 —— 瓶颈在骨骼求值，不在几何量");
            sb.AppendLine("    · 材质没开 GPU Instancing 的话，实例化渲染路线要先打开它");
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(go);
        }

        if (settings != null && settings.LogsEnabled)
            Debug.Log(sb.ToString());
    }

    #endregion

    #region ③ 结果目录


    [MenuItem("CustomTool/Enemy/基准测试/③ 打开基准测试结果目录", priority = 102)]
    static void OpenResults()
    {
        var dir = ResultsDir();
        Directory.CreateDirectory(dir);
        EditorUtility.RevealInFinder(dir);
    }

    static string ResultsDir()
    {
        var settings = AssetDatabase.LoadAssetAtPath<MonsterBenchmarkSettings>(SettingsAssetPath);
        string name = settings ? settings.outputFolderName : "Temp/BenchmarkResults";
        return Path.Combine(Path.GetDirectoryName(Application.dataPath), name);
    }

    // ══════════════════════════════════════════════════════════

    #endregion

    #region 配置资产（装载 / 新建 / 补默认引用）

    static MonsterBenchmarkSettings LoadOrCreateSettings()
    {
        var s = AssetDatabase.LoadAssetAtPath<MonsterBenchmarkSettings>(SettingsAssetPath);
        if (!s)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsAssetPath));
            s = ScriptableObject.CreateInstance<MonsterBenchmarkSettings>();
            AssetDatabase.CreateAsset(s, SettingsAssetPath);
            if (s.LogsEnabled)
                Debug.Log("[MonsterBenchmarkSetup] 新建配置资产：" + SettingsAssetPath);
        }

        bool dirty = false;

        if (!s.monsterPrefab)
        {
            s.monsterPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(DefaultPrefabPath);
            if (!s.monsterPrefab && s.LogsEnabled)
                Debug.LogWarning($"[MonsterBenchmarkSetup] 找不到 {DefaultPrefabPath}");
            dirty = true;
        }

        if (!s.fallbackController)
        {
            s.fallbackController = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(DefaultControllerPath);
            if (!s.fallbackController && s.LogsEnabled)
                Debug.LogWarning($"[MonsterBenchmarkSetup] 找不到 {DefaultControllerPath}");
            dirty = true;
        }

        if (dirty) EditorUtility.SetDirty(s);
        AssetDatabase.SaveAssets();
        return s;
    }

    #endregion
}
