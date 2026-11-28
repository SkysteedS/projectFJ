using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using EnemyCorpse;

namespace EnemyCorpse.EditorTools
{
    /// <summary>
    /// 尸体姿态工作室（第一版）：
    /// <list type="bullet">
    /// <item>程序化生成 8 个主体姿态起点；</item>
    /// <item>在 Scene 里逐骨选择、旋转，或直接输入 local Euler；</item>
    /// <item>保存 Editor-only draft；</item>
    /// <item>只把最终 draft 烘成 99 骨 <see cref="CorpsePoseAsset"/>。</item>
    /// </list>
    ///
    /// <para><b>权限边界</b>：不修改 prefab、不保存场景；预览实例是 <c>HideFlags.DontSave</c>。
    /// 生成参数只写 generated 快照；手工编辑后的 edited 快照才是烘焙输入。</para>
    /// </summary>
    public class CorpsePoseStudioWindow : EditorWindow
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本窗口的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 常量

        const int SlotCount = 8;
        const string DefaultPrefabPath = "Assets/prefabs/Monster/qiuqiu.prefab";
        const string DraftPath = "Assets/Scripts/Enemy/Corpse/Editor/Drafts/CorpsePoseDraft_qiuqiu.asset";
        const string OutputFolder = "Assets/Scripts/Enemy/Corpse/data";

        enum BasePoseMode
        {
            Native,
            HumanoidNeutral,
            BindPose,
        }

        static readonly string[] ArchetypeNames =
        {
            "前屈抱膝（紧）",
            "前屈抱膝（松/交叉手）",
            "左侧折",
            "右侧折",
            "后折 C 形",
            "扭转折叠",
            "侧卧单腿收",
            "俯卧收拢",
        };

        static readonly string[] ArmStyleNames =
        {
            "抱膝", "交叉手", "一侧压身下", "手臂向后", "一上一下", "胸前交叉", "压胸下",
        };

        static readonly string[] LegStyleNames =
        {
            "双膝收胸", "交叉腿", "一腿半伸", "膝盖垫腹下", "一收一伸", "双膝收腹",
        };

        #endregion

        #region 窗口状态

        [SerializeField] GameObject prefab;
        [SerializeField] SceneNavData navData;
        [SerializeField] CorpsePoseDraft draft;
        [SerializeField] int selectedSlot;
        [SerializeField] int selectedBone = -1;
        [SerializeField] string boneSearch = "";
        [SerializeField] bool showSkeleton = true;
        [SerializeField] bool showMesh = true;
        [Tooltip("生成前的基准：BindPose = 网格 bind pose（通常最接近 A-pose）；HumanoidNeutral = 肌肉清零；Native = prefab 原生 rest pose")]
        [SerializeField] BasePoseMode basePoseMode = BasePoseMode.BindPose;
        [SerializeField] bool lieDownPreview;
        [SerializeField] float lieDownPitch = 90f;
        [SerializeField] float lieDownYaw = 0f;
        [SerializeField] float lieDownRoll = 0f;
        [SerializeField] bool showSlotParams = true;
        [SerializeField] bool showDifference;
        [SerializeField] int baseSeed = 20261018;
        [SerializeField] string status = "";
        [SerializeField] MessageType statusType = MessageType.Info;

        [SerializeField] Vector2 mainScroll;
        [SerializeField] Vector2 slotScroll;
        [SerializeField] Vector2 boneScroll;
        [SerializeField] float cellSize = 0.8f;
        [Tooltip("预览实例的固定世界锚点。不要再依赖 SceneView.pivot，否则场景焦点很远时预览会跑到远处")]
        [SerializeField] Vector3 previewAnchor = Vector3.zero;
        [SerializeField] bool framePreviewOnCreate = true;

        [SerializeField] bool hasCopiedRotation;
        [SerializeField] Quaternion copiedRotation;

        float[,] differenceMatrix;
        bool metricsDirty;

        // 预览实例（DontSave，不序列化）
        GameObject previewHipsPivot;
        GameObject preview;
        Animator previewAnimator;
        SkinnedMeshRenderer previewSmr;
        Transform modelRoot;
        Transform[] bones;
        string[] boneNames;
        CorpseBoneTRS[] basePose;
        Mesh bakedMesh;
        Vector3 previewBasePosition;
        Quaternion previewBaseRotation = Quaternion.identity;
        Vector3 previewBaseModelPosition;
        Vector3 previewHipsBasePosition;
        string previewHipsName;
        bool previewReady;

        readonly Dictionary<HumanBodyBones, Transform> humanoid = new Dictionary<HumanBodyBones, Transform>();
        readonly Dictionary<Transform, HumanBodyBones> reverseHumanoid = new Dictionary<Transform, HumanBodyBones>();
        readonly Dictionary<Transform, int> boneIndex = new Dictionary<Transform, int>();

        #endregion

        #region 菜单与生命周期

        [MenuItem("CustomTool/Enemy/尸体/姿态生成与烘焙", priority = 120)]
        static void Open()
        {
            var w = GetWindow<CorpsePoseStudioWindow>("尸体姿态工作室");
            w.minSize = new Vector2(960f, 720f);
            w.Show();
        }

        void OnEnable()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;

            CleanupOrphanPreviews();

            // 域重载后旧预览可能已被销毁，但 Selection 还指着它；先清掉，避免 Inspector 抛空对象异常。
            if (Selection.activeGameObject &&
                Selection.activeGameObject.transform.root.name.StartsWith("~CorpsePosePreview"))
            {
                Selection.activeObject = null;
            }

            if (!prefab)
                prefab = AssetDatabase.LoadAssetAtPath<GameObject>(DefaultPrefabPath);
            if (!navData)
                navData = AssetDatabase.LoadAssetAtPath<SceneNavData>("Assets/Scenes/GameScene/SceneNavData.asset");
        }

        /// <summary>清掉上一次域重载/窗口异常退出可能留下的 DontSave 预览根。</summary>
        static void CleanupOrphanPreviews()
        {
            var objects = Resources.FindObjectsOfTypeAll<GameObject>();
            for (int i = 0; i < objects.Length; i++)
            {
                var go = objects[i];
                if (!go || !go.scene.IsValid()) continue;
                if (!go.name.StartsWith("~CorpsePosePreview")) continue;
                if (go.transform.parent != null) continue;

                if (Selection.activeGameObject &&
                    Selection.activeGameObject.transform.IsChildOf(go.transform))
                {
                    Selection.activeObject = null;
                }
                DestroyImmediate(go);
            }
        }

        void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            Undo.undoRedoPerformed -= OnUndoRedo;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;

            if (draft != null && draft.slots != null)
            {
                EditorUtility.SetDirty(draft);
                AssetDatabase.SaveAssets();
            }

            DestroyPreview();
        }

        void OnPlayModeChanged(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.EnteredPlayMode ||
                change == PlayModeStateChange.ExitingEditMode)
            {
                DestroyPreview();
            }
            Repaint();
        }

        void OnUndoRedo()
        {
            if (draft != null && previewReady)
            {
                ApplySlot(selectedSlot);
                metricsDirty = true;
            }
            Repaint();
        }

        #endregion

        #region GUI

        void OnGUI()
        {
            if (Event.current.type == EventType.Layout &&
                prefab != null && draft != null && !previewReady &&
                !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EnsurePreview();
            }

            if (metricsDirty && Event.current.type == EventType.Repaint &&
                draft != null && previewReady)
            {
                metricsDirty = false;
                RecalculateMetrics(selectedSlot);
            }

            mainScroll = EditorGUILayout.BeginScrollView(mainScroll);

            EditorGUILayout.LabelField("尸体姿态工作室", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "1) 生成 8 个主体起点；\n" +
                "2) 在左侧骨骼列表或 Scene 里选骨，用旋转 gizmo / Euler 滑杆手工修；\n" +
                "3) 单骨/整体重置、镜像、复制粘贴都可用；\n" +
                "4) 只把最终 edited draft 烘成 99 骨姿态资产。\n\n" +
                "原生 rest pose 有倾斜时，保持“归一化基准”开启；整体强度先从 0.6–0.9 试。\n" +
                "预览实例是 HideFlags.DontSave：不会改 prefab、不会保存进场景。",
                MessageType.Info);

            EditorGUI.BeginChangeCheck();
            prefab = (GameObject)EditorGUILayout.ObjectField("模型 Prefab", prefab, typeof(GameObject), false);
            if (EditorGUI.EndChangeCheck())
            {
                DestroyPreview();
                differenceMatrix = null;
                SetStatus("Prefab 已更换；请重新加载草稿或生成。", MessageType.Warning);
            }

            EditorGUI.BeginChangeCheck();
            navData = (SceneNavData)EditorGUILayout.ObjectField(
                "高度场数据（六边形格）", navData, typeof(SceneNavData), false);
            if (EditorGUI.EndChangeCheck())
            {
                DestroyPreview();
                SetStatus("高度场数据已更换；预览会按新的格距/原点吸附。", MessageType.Info);
            }

            EditorGUI.BeginChangeCheck();
            draft = (CorpsePoseDraft)EditorGUILayout.ObjectField("姿态草稿（Editor-only）", draft, typeof(CorpsePoseDraft), false);
            if (EditorGUI.EndChangeCheck())
            {
                selectedSlot = 0;
                selectedBone = -1;
                differenceMatrix = null;
                EnsurePreview();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("加载 / 新建草稿", GUILayout.Height(28f)))
                    CreateOrLoadDraft();
                if (GUILayout.Button("保存草稿", GUILayout.Height(28f)))
                    SaveDraft();
                if (GUILayout.Button("生成 8 个起点", GUILayout.Height(28f)))
                    GenerateAll();
                if (GUILayout.Button("烘焙保留姿态", GUILayout.Height(28f)))
                    BakeKeptPoses();
            }

            EditorGUILayout.Space(4f);
            DrawPreviewOptions();
            EditorGUILayout.Space(4f);

            if (draft == null)
            {
                EditorGUILayout.HelpBox("还没有草稿。点“加载 / 新建草稿”开始。", MessageType.Info);
                DrawStatus();
                EditorGUILayout.EndScrollView();
                return;
            }

            if (!previewReady)
            {
                if (!EnsurePreview())
                {
                    DrawStatus();
                    EditorGUILayout.EndScrollView();
                    return;
                }
            }

            if (!EnsureDraft())
            {
                DrawStatus();
                EditorGUILayout.EndScrollView();
                return;
            }

            DrawSlotList();
            EditorGUILayout.Space(4f);
            DrawSelectedSlot();
            EditorGUILayout.Space(4f);
            DrawBoneEditor();
            EditorGUILayout.Space(4f);
            DrawDifferenceMatrix();
            DrawStatus();

            EditorGUILayout.EndScrollView();
        }

        void DrawPreviewOptions()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                bool newShowMesh = EditorGUILayout.ToggleLeft("显示网格", showMesh, GUILayout.Width(82f));
                if (newShowMesh != showMesh)
                {
                    showMesh = newShowMesh;
                    if (previewSmr) previewSmr.enabled = showMesh;
                    SceneView.RepaintAll();
                }

                showSkeleton = EditorGUILayout.ToggleLeft("显示骨架", showSkeleton, GUILayout.Width(82f));

                EditorGUI.BeginChangeCheck();
                basePoseMode = (BasePoseMode)EditorGUILayout.EnumPopup(
                    "基准姿态", basePoseMode, GUILayout.Width(190f));
                if (EditorGUI.EndChangeCheck())
                {
                    DestroyPreview();
                    SetStatus(
                        "基准姿态已改；下一帧会重建预览，点“生成 8 个起点”按新基准重新生成。",
                        MessageType.Info);
                }
            }

            EditorGUILayout.HelpBox(
                "基准姿态优先用 BindPose（网格导入时的 bind pose，通常是 A/T pose）；" +
                "若模型 bind 本身仍屈腿/抱手，切到 Native / HumanoidNeutral 对比后再生成。",
                MessageType.None);

            using (new EditorGUILayout.HorizontalScope())
            {
                bool newLie = EditorGUILayout.ToggleLeft("躺倒预览", lieDownPreview, GUILayout.Width(82f));
                if (newLie != lieDownPreview)
                {
                    lieDownPreview = newLie;
                    ApplyPreviewRoot();
                    SceneView.RepaintAll();
                }

                using (new EditorGUI.DisabledScope(!lieDownPreview))
                {
                    EditorGUI.BeginChangeCheck();
                    EditorGUILayout.LabelField("俯仰", GUILayout.Width(34f));
                    lieDownPitch = EditorGUILayout.FloatField(lieDownPitch, GUILayout.Width(64f));
                    EditorGUILayout.LabelField("偏航", GUILayout.Width(34f));
                    lieDownYaw = EditorGUILayout.FloatField(lieDownYaw, GUILayout.Width(64f));
                    EditorGUILayout.LabelField("滚转", GUILayout.Width(34f));
                    lieDownRoll = EditorGUILayout.FloatField(lieDownRoll, GUILayout.Width(64f));
                    if (EditorGUI.EndChangeCheck())
                        ApplyPreviewRoot();
                }

                if (navData)
                {
                    EditorGUILayout.LabelField(
                        $"格距 {navData.CellSpacing:F3} / 外接 {navData.CellCircumRadius:F3}",
                        EditorStyles.miniLabel, GUILayout.Width(190f));
                }
                else
                {
                    EditorGUILayout.LabelField("格距", GUILayout.Width(34f));
                    cellSize = Mathf.Max(0.1f, EditorGUILayout.FloatField(cellSize, GUILayout.Width(64f)));
                }
            }

            if (lieDownPreview)
                EditorGUILayout.HelpBox("躺倒的 pitch / yaw / roll 只影响预览，不写进姿态资产。", MessageType.None);

            EditorGUI.BeginChangeCheck();
            previewAnchor = EditorGUILayout.Vector3Field("预览地面锚点", previewAnchor);
            if (EditorGUI.EndChangeCheck())
            {
                DestroyPreview();
                SetStatus("预览锚点已改；下一帧会重建预览。", MessageType.Info);
            }

            if (navData)
            {
                EditorGUILayout.LabelField(
                    "预览位置：吸附到最近格心 + 该格最高面高度（与高度场烘焙结果同源）",
                    EditorStyles.miniLabel);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("对准预览", GUILayout.Width(78f)))
                    FramePreview();

                if (GUILayout.Button("锚点归零", GUILayout.Width(80f)))
                {
                    previewAnchor = Vector3.zero;
                    DestroyPreview();
                }

                if (GUILayout.Button("取 Scene 视图中心", GUILayout.Width(130f)))
                {
                    var sv = SceneView.lastActiveSceneView;
                    if (sv)
                    {
                        previewAnchor = new Vector3(sv.pivot.x, 0f, sv.pivot.z);
                        DestroyPreview();
                    }
                }

                framePreviewOnCreate = EditorGUILayout.ToggleLeft(
                    "创建后对准", framePreviewOnCreate, GUILayout.Width(92f));
            }

            if (modelRoot)
            {
                EditorGUILayout.LabelField(
                    $"HipsPivot [{previewHipsName}] {previewHipsBasePosition}  |  SMR {previewSmr.bounds.center}  |  PreviewRoot {preview.transform.position}",
                    EditorStyles.miniLabel);
            }
        }

        void DrawSlotList()
        {
            EditorGUILayout.LabelField("8 个主体姿态", EditorStyles.boldLabel);
            slotScroll = EditorGUILayout.BeginScrollView(slotScroll, GUILayout.Height(178f));

            for (int i = 0; i < draft.slots.Length; i++)
            {
                var slot = draft.slots[i];
                if (slot == null) continue;

                using (new EditorGUILayout.HorizontalScope())
                {
                    bool kept = EditorGUILayout.ToggleLeft("保留", slot.kept, GUILayout.Width(46f));
                    if (kept != slot.kept)
                    {
                        slot.kept = kept;
                        MarkDraftDirty();
                    }

                    string label = (i == selectedSlot ? "▶ " : "   ") + i + ": " + slot.name;
                    if (GUILayout.Button(label, GUILayout.Width(210f)))
                    {
                        selectedSlot = i;
                        selectedBone = -1;
                        ApplySlot(selectedSlot);
                    }

                    GUILayout.Label(
                        $"尺寸 {slot.boundsSize.x:F2}×{slot.boundsSize.y:F2}×{slot.boundsSize.z:F2}  r={slot.rollRadius:F2}" +
                        (slot.editedManually ? "   [手工]" : ""),
                        EditorStyles.miniLabel);
                }
            }

            EditorGUILayout.EndScrollView();
        }

        void DrawSelectedSlot()
        {
            var slot = draft.slots[selectedSlot];
            if (slot == null) return;

            EditorGUILayout.LabelField($"当前槽 {selectedSlot}：{slot.name}", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            slot.name = EditorGUILayout.TextField("名称", slot.name);
            if (EditorGUI.EndChangeCheck())
                MarkDraftDirty();

            int newArchetype = EditorGUILayout.Popup("主体类型", slot.archetype, ArchetypeNames);
            if (newArchetype != slot.archetype)
            {
                slot.archetype = newArchetype;
                ApplyArchetypePreset(slot, newArchetype);
                MarkDraftDirty();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("重新生成当前槽"))
                    GenerateSlot(selectedSlot, false);
                if (GUILayout.Button("捕获当前预览"))
                    CaptureFromPreview();
                if (GUILayout.Button("重置到生成姿态"))
                    ResetSlotToGenerated();
                if (GUILayout.Button("重置到基准姿态"))
                    ResetSlotToBase();
                if (GUILayout.Button("左右镜像"))
                    MirrorSlot();
            }

            showSlotParams = EditorGUILayout.Foldout(showSlotParams, "生成参数（只影响下次生成）");
            if (showSlotParams)
            {
                var p = slot.gen ?? (slot.gen = new CorpsePoseGenParams());
                EditorGUI.BeginChangeCheck();
                p.spineCurl = EditorGUILayout.Slider("脊柱前屈/后伸", p.spineCurl, -60f, 80f);
                p.headTuck = EditorGUILayout.Slider("头收/后仰", p.headTuck, -40f, 50f);
                p.hipFlex = EditorGUILayout.Slider("髋屈", p.hipFlex, 0f, 130f);
                p.kneeFlex = EditorGUILayout.Slider("膝屈", p.kneeFlex, 0f, 140f);
                p.shoulderAdduct = EditorGUILayout.Slider("肩内收", p.shoulderAdduct, 0f, 80f);
                p.shoulderCurl = EditorGUILayout.Slider("肩前屈", p.shoulderCurl, -60f, 90f);
                p.elbowCurl = EditorGUILayout.Slider("肘屈", p.elbowCurl, 0f, 130f);
                p.sideBend = EditorGUILayout.Slider("侧弯（+左/-右）", p.sideBend, -70f, 70f);
                p.twist = EditorGUILayout.Slider("扭转", p.twist, -80f, 80f);
                p.headTurn = EditorGUILayout.Slider("转头", p.headTurn, -60f, 60f);
                p.asymmetry = EditorGUILayout.Slider("左右不对称", p.asymmetry, 0f, 0.4f);
                p.legSpread = EditorGUILayout.Slider("腿侧展", p.legSpread, 0f, 40f);
                p.footPitch = EditorGUILayout.Slider("脚掌俯仰", p.footPitch, -60f, 60f);
                p.footYaw = EditorGUILayout.Slider("脚尖外摆/内扣", p.footYaw, -60f, 60f);
                p.footTwist = EditorGUILayout.Slider("脚掌扭转", p.footTwist, -45f, 45f);
                p.intensity = EditorGUILayout.Slider("整体强度", p.intensity, 0.2f, 1.5f);
                p.armStyle = EditorGUILayout.Popup("手臂型", p.armStyle, ArmStyleNames);
                p.legStyle = EditorGUILayout.Popup("腿型", p.legStyle, LegStyleNames);
                if (EditorGUI.EndChangeCheck())
                {
                    MarkDraftDirty();
                }

                EditorGUILayout.HelpBox(
                    "参数只作用于 generated 快照；手工编辑后改参数不会自动覆盖当前姿态。\n" +
                    "想用新参数重来：点“重新生成当前槽”。",
                    MessageType.None);
            }

            EditorGUILayout.LabelField(
                $"指标：包围盒 {slot.boundsSize.x:F3} × {slot.boundsSize.y:F3} × {slot.boundsSize.z:F3} m，" +
                $"滚动半径 {slot.rollRadius:F3} m，最低点 {slot.lowestY:F3} m",
                EditorStyles.miniLabel);
        }

        void DrawBoneEditor()
        {
            EditorGUILayout.LabelField("骨骼编辑（99 根全部可选）", EditorStyles.boldLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                boneSearch = EditorGUILayout.TextField("搜索", boneSearch);
                if (GUILayout.Button("清除", GUILayout.Width(52f)))
                    boneSearch = "";
            }

            boneScroll = EditorGUILayout.BeginScrollView(boneScroll, GUILayout.Height(230f));
            var groups = BuildBoneGroups();
            string filter = string.IsNullOrEmpty(boneSearch) ? null : boneSearch.ToLowerInvariant();

            foreach (var group in groups)
            {
                bool wroteHeader = false;
                foreach (int bi in group.indices)
                {
                    string slotName = reverseHumanoid.TryGetValue(bones[bi], out var hb) ? hb.ToString() : "Other";
                    string label = $"{bi}: {boneNames[bi]}  [{slotName}]";
                    if (filter != null && !label.ToLowerInvariant().Contains(filter)) continue;

                    if (!wroteHeader)
                    {
                        EditorGUILayout.LabelField(group.name, EditorStyles.boldLabel);
                        wroteHeader = true;
                    }

                    if (GUILayout.Button((bi == selectedBone ? "▶ " : "   ") + label))
                    {
                        selectedBone = bi;
                    }
                }
            }
            EditorGUILayout.EndScrollView();

            if (selectedBone < 0 || selectedBone >= bones.Length)
            {
                EditorGUILayout.HelpBox("在上面的列表或 Scene 里选一根骨。", MessageType.None);
                return;
            }

            var slot = draft.slots[selectedSlot];
            if (slot == null || slot.edited == null || selectedBone >= slot.edited.Length)
                return;
            var trs = slot.edited[selectedBone];

            EditorGUILayout.LabelField(
                $"当前骨：{selectedBone} · {boneNames[selectedBone]}" +
                (reverseHumanoid.TryGetValue(bones[selectedBone], out var hs) ? $"  ({hs})" : ""),
                EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            Vector3 euler = trs.rotation.eulerAngles;
            euler = EditorGUILayout.Vector3Field("Local Euler", euler);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(draft, "Edit Corpse Bone Rotation");
                trs.rotation = Quaternion.Euler(euler);
                slot.edited[selectedBone] = trs;
                slot.editedManually = true;
                MarkDraftDirty();
                ApplySlot(selectedSlot);
                metricsDirty = true;
            }

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.Vector3Field("Local Position", trs.position);
                EditorGUILayout.Vector3Field("Local Scale", trs.scale);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("重置此骨"))
                {
                    Undo.RecordObject(draft, "Reset Corpse Bone");
                    slot.edited[selectedBone] = slot.generated[selectedBone];
                    slot.editedManually = true;
                    MarkDraftDirty();
                    ApplySlot(selectedSlot);
                    metricsDirty = true;
                }

                if (GUILayout.Button("复制旋转"))
                {
                    copiedRotation = slot.edited[selectedBone].rotation;
                    hasCopiedRotation = true;
                }

                using (new EditorGUI.DisabledScope(!hasCopiedRotation))
                {
                    if (GUILayout.Button("粘贴旋转"))
                    {
                        Undo.RecordObject(draft, "Paste Corpse Bone Rotation");
                        var t = slot.edited[selectedBone];
                        t.rotation = copiedRotation;
                        slot.edited[selectedBone] = t;
                        slot.editedManually = true;
                        MarkDraftDirty();
                        ApplySlot(selectedSlot);
                        metricsDirty = true;
                    }
                }
            }
        }

        void DrawDifferenceMatrix()
        {
            showDifference = EditorGUILayout.Foldout(showDifference, "8×8 姿态差异（主体轮廓是否太像）");
            if (!showDifference) return;

            if (GUILayout.Button("计算差异矩阵"))
            {
                differenceMatrix = ComputeDifferenceMatrix();
            }

            if (differenceMatrix == null)
            {
                EditorGUILayout.HelpBox("点上面的按钮计算；0 附近表示两个槽太像。", MessageType.None);
                return;
            }

            Color old = GUI.contentColor;
            for (int i = 0; i < differenceMatrix.GetLength(0); i++)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(i.ToString(), GUILayout.Width(22f));
                    for (int j = 0; j < differenceMatrix.GetLength(1); j++)
                    {
                        float v = differenceMatrix[i, j];
                        GUI.contentColor = (i != j && v < 0.08f) ? Color.yellow : old;
                        GUILayout.Label(v.ToString("F2"), GUILayout.Width(38f));
                    }
                }
            }
            GUI.contentColor = old;
        }

        void DrawStatus()
        {
            if (!string.IsNullOrEmpty(status))
                EditorGUILayout.HelpBox(status, statusType);
        }

        #endregion

        #region 预览实例与草稿

        bool EnsurePreview()
        {
            if (previewReady && preview != null) return true;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                SetStatus("Play 模式下不创建姿态预览。请先停止 Play。", MessageType.Warning);
                return false;
            }
            if (!prefab)
            {
                SetStatus("没有指定模型 Prefab。", MessageType.Error);
                return false;
            }

            DestroyPreview();
            CleanupOrphanPreviews();

            previewBasePosition = GetPreviewPosition();
            previewBaseRotation = Quaternion.identity;

            preview = Instantiate(prefab);
            preview.name = "~CorpsePosePreviewModel";
            preview.hideFlags = HideFlags.DontSave;
            preview.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

            Transform muscles = FindDeep(preview.transform, "Muscles");
            if (muscles) muscles.gameObject.SetActive(false);

            previewAnimator = preview.GetComponentInChildren<Animator>(true);
            previewSmr = preview.GetComponentInChildren<SkinnedMeshRenderer>(true);

            if (!previewSmr || !previewSmr.sharedMesh ||
                previewSmr.bones == null || previewSmr.bones.Length == 0)
            {
                SetStatus("Prefab 上找不到 SkinnedMeshRenderer / sharedMesh / bones。", MessageType.Error);
                DestroyPreview();
                return false;
            }

            if (previewAnimator)
            {
                previewAnimator.enabled = true;
                previewAnimator.applyRootMotion = false;
                previewAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                previewAnimator.Update(0f);      // 初始化 Avatar 槽位映射
                if (basePoseMode == BasePoseMode.HumanoidNeutral)
                    NormalizeBaseHumanoidPose();
            }

            bones = previewSmr.bones;
            boneNames = new string[bones.Length];
            boneIndex.Clear();
            humanoid.Clear();
            reverseHumanoid.Clear();

            for (int i = 0; i < bones.Length; i++)
            {
                boneNames[i] = bones[i] ? bones[i].name : "?";
                boneIndex[bones[i]] = i;
            }

            if (previewAnimator && previewAnimator.avatar && previewAnimator.avatar.isHuman)
            {
                for (int s = 0; s < (int)HumanBodyBones.LastBone; s++)
                {
                    var slot = (HumanBodyBones)s;
                    Transform t = previewAnimator.GetBoneTransform(slot);
                    if (!t) continue;
                    humanoid[slot] = t;
                    reverseHumanoid[t] = slot;
                }
            }

            if (previewAnimator) previewAnimator.enabled = false;

            if (basePoseMode == BasePoseMode.BindPose)
                ApplyBindPose();

            modelRoot = previewAnimator ? previewAnimator.transform : preview.transform;
            bakedMesh = new Mesh { name = "~CorpsePoseBakedMesh" };
            previewSmr.updateWhenOffscreen = true;
            previewSmr.enabled = showMesh;

            basePose = new CorpseBoneTRS[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                basePose[i] = new CorpseBoneTRS
                {
                    position = bones[i].localPosition,
                    rotation = bones[i].localRotation,
                    scale = bones[i].localScale,
                };
            }

            // 直接用 prefab 实例自己的模型根作为原生锚点：
            // 位置 = 预览地面锚点；局部旋转 = 躺倒预览；不再套 pivot/rotator。
            previewBasePosition = GetPreviewPosition();
            previewBaseRotation = modelRoot.rotation;
            modelRoot.SetPositionAndRotation(previewBasePosition, previewBaseRotation);
            previewBaseModelPosition = modelRoot.position;

            // 预览专用 Hips pivot（不进资产）：模型作为子物体，绕这个 pivot 旋转。
            previewHipsBasePosition = ChoosePreviewPivot(out previewHipsName);
            previewHipsPivot = new GameObject("~CorpsePosePreviewHipsPivot");
            previewHipsPivot.hideFlags = HideFlags.DontSave;
            previewHipsPivot.transform.SetPositionAndRotation(previewHipsBasePosition, Quaternion.identity);
            preview.transform.SetParent(previewHipsPivot.transform, true);

            previewReady = true;

            if (!EnsureDraft())
            {
                previewReady = false;
                return false;
            }

            ApplySlot(selectedSlot);
            SceneView.RepaintAll();
            if (framePreviewOnCreate)
                EditorApplication.delayCall += FramePreview;
            return true;
        }

        /// <summary>
        /// 把当前 humanoid 基准姿态的肌肉值清零，得到 Avatar 的中立姿态。
        /// 目的：原生 rest pose 本身带前倾/弯曲时，不要在这些弯曲上再叠一层折叠。
        /// </summary>
        void NormalizeBaseHumanoidPose()
        {
            if (!previewAnimator || !previewAnimator.avatar || !previewAnimator.avatar.isHuman) return;

            try
            {
                var pose = new HumanPose { muscles = new float[HumanTrait.MuscleCount] };
                var handler = new HumanPoseHandler(previewAnimator.avatar, previewAnimator.transform);
                handler.GetHumanPose(ref pose);
                for (int i = 0; i < pose.muscles.Length; i++)
                    pose.muscles[i] = 0f;
                handler.SetHumanPose(ref pose);
                if (handler is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception e)
            {
                if (enableLogs) Debug.LogWarning("[CorpsePoseStudio] 基准归一化失败，继续使用原生 rest pose：" + e.Message);
                return;
            }
        }

        /// <summary>
        /// 用 SkinnedMeshRenderer 的 bind pose 重建基准。
        /// 这通常是模型导入时的 A/T pose，不是 prefab 当前 rest pose（后者可能已经屈腿/抱手）。
        /// </summary>
        void ApplyBindPose()
        {
            if (!previewSmr || !previewSmr.sharedMesh || bones == null || boneIndex.Count != bones.Length)
                return;

            Matrix4x4[] bindposes = previewSmr.sharedMesh.bindposes;
            if (bindposes == null || bindposes.Length != bones.Length)
            {
                SetStatus(
                    $"bindposes 数量（{(bindposes == null ? 0 : bindposes.Length)}）与骨数（{bones.Length}）不符，" +
                    "已保留当前基准。",
                    MessageType.Warning);
                return;
            }

            for (int i = 0; i < bones.Length; i++)
            {
                int parent = -1;
                Transform p = bones[i] ? bones[i].parent : null;
                while (p)
                {
                    if (boneIndex.TryGetValue(p, out int pi))
                    {
                        parent = pi;
                        break;
                    }
                    p = p.parent;
                }

                Matrix4x4 bindWorld = bindposes[i].inverse;
                Matrix4x4 parentBind = parent >= 0 ? bindposes[parent].inverse : Matrix4x4.identity;
                Matrix4x4 local = parentBind.inverse * bindWorld;

                Vector4 col = local.GetColumn(3);
                bones[i].localPosition = new Vector3(col.x, col.y, col.z);
                bones[i].localRotation = local.rotation;
                bones[i].localScale = local.lossyScale;
            }
        }

        void DestroyPreview()
        {
            if (previewHipsPivot && Selection.activeGameObject &&
                Selection.activeGameObject.transform.IsChildOf(previewHipsPivot.transform))
            {
                Selection.activeObject = null;
            }

            if (previewHipsPivot) DestroyImmediate(previewHipsPivot);
            else if (preview) DestroyImmediate(preview);
            if (bakedMesh) DestroyImmediate(bakedMesh);

            previewHipsPivot = null;
            preview = null;
            previewAnimator = null;
            previewSmr = null;
            modelRoot = null;
            bones = null;
            boneNames = null;
            basePose = null;
            bakedMesh = null;
            previewReady = false;
            humanoid.Clear();
            reverseHumanoid.Clear();
            boneIndex.Clear();
        }

        Vector3 GetPreviewPosition()
        {
            if (navData && navData.CellSpacing > 0.0001f)
            {
                float d = navData.CellSpacing;
                float rowPitch = navData.RowPitch;
                Vector2 origin = navData.PlayableOriginXZ;
                int rows = Mathf.Max(1, navData.PlayableRows);
                int cols = Mathf.Max(1, navData.PlayableColumns);

                int row = Mathf.RoundToInt((previewAnchor.z - origin.y) / rowPitch);
                row = Mathf.Clamp(row, 0, rows - 1);
                float rowShift = (row & 1) != 0 ? d * 0.5f : 0f;
                int col = Mathf.RoundToInt((previewAnchor.x - origin.x - rowShift) / d);
                col = Mathf.Clamp(col, 0, cols - 1);

                Vector2 center = navData.CellCenterXZ(row, col);
                float groundY = navData.GetCount(row, col) > 0
                    ? navData.GetTopWorldY(row, col)
                    : previewAnchor.y;
                return new Vector3(center.x, groundY, center.y);
            }
            return previewAnchor;
        }

        void FramePreview()
        {
            if (!this) return;
            if (!preview)
            {
                if (!EnsurePreview()) return;
            }
            if (!preview) return;

            var sv = SceneView.lastActiveSceneView;
            if (sv)
            {
                if (previewSmr)
                {
                    Bounds b = previewSmr.bounds;
                    b.Expand(0.5f);
                    sv.Frame(b, false);
                }
                else
                {
                    Selection.activeGameObject = preview;
                    sv.FrameSelected();
                    Selection.activeObject = null;
                }
                sv.Repaint();
            }
            SceneView.RepaintAll();
        }

        bool EnsureDraft()
        {
            if (draft == null)
                draft = AssetDatabase.LoadAssetAtPath<CorpsePoseDraft>(DraftPath);

            if (draft == null)
            {
                EnsureFolder(Path.GetDirectoryName(DraftPath).Replace('\\', '/'));
                draft = CreateInstance<CorpsePoseDraft>();
                AssetDatabase.CreateAsset(draft, DraftPath);
            }

            if (draft.boneNames == null || draft.boneNames.Length == 0)
            {
                draft.boneNames = boneNames;
            }
            else if (draft.boneNames.Length != boneNames.Length)
            {
                SetStatus(
                    $"草稿骨数 {draft.boneNames.Length} 与 prefab 骨数 {boneNames.Length} 不一致。\n" +
                    "请换一份匹配的草稿，或删除旧草稿后重新创建。",
                    MessageType.Error);
                return false;
            }
            else
            {
                for (int i = 0; i < boneNames.Length; i++)
                {
                    if (draft.boneNames[i] != boneNames[i])
                    {
                        SetStatus(
                            $"草稿第 {i} 根骨是 “{draft.boneNames[i]}”，prefab 是 “{boneNames[i]}”。\n" +
                            "草稿与 prefab 不匹配。",
                            MessageType.Error);
                        return false;
                    }
                }
            }

            draft.sourcePrefab = prefab;
            draft.sourcePrefabName = prefab ? prefab.name : "";
            EnsureSlots();
            return true;
        }

        void EnsureSlots()
        {
            if (draft.slots == null || draft.slots.Length != SlotCount)
                draft.slots = new CorpsePoseSlot[SlotCount];

            for (int i = 0; i < SlotCount; i++)
            {
                var slot = draft.slots[i];
                if (slot == null)
                {
                    slot = new CorpsePoseSlot();
                    draft.slots[i] = slot;
                }

                if (slot.generated == null || slot.generated.Length != bones.Length)
                    slot.generated = CopyBasePose();
                if (slot.edited == null || slot.edited.Length != bones.Length)
                {
                    slot.edited = new CorpseBoneTRS[bones.Length];
                    Array.Copy(slot.generated, slot.edited, bones.Length);
                }
                if (slot.gen == null) slot.gen = new CorpsePoseGenParams();
                slot.archetype = Mathf.Clamp(slot.archetype, 0, SlotCount - 1);
                slot.gen.armStyle = Mathf.Clamp(slot.gen.armStyle, 0, ArmStyleNames.Length - 1);
                slot.gen.legStyle = Mathf.Clamp(slot.gen.legStyle, 0, LegStyleNames.Length - 1);
                if (string.IsNullOrEmpty(slot.name)) slot.name = ArchetypeNames[Mathf.Clamp(slot.archetype, 0, SlotCount - 1)];
                slot.seed = slot.seed == 0 ? baseSeed + i : slot.seed;
            }
        }

        void CreateOrLoadDraft()
        {
            if (!EnsurePreview()) return;
            draft = AssetDatabase.LoadAssetAtPath<CorpsePoseDraft>(DraftPath);
            if (draft == null)
            {
                EnsureFolder(Path.GetDirectoryName(DraftPath).Replace('\\', '/'));
                draft = CreateInstance<CorpsePoseDraft>();
                AssetDatabase.CreateAsset(draft, DraftPath);
            }

            if (!EnsureDraft()) return;
            selectedSlot = 0;
            selectedBone = -1;
            ApplySlot(selectedSlot);
            SaveDraft();
            SetStatus("草稿已加载/创建。", MessageType.Info);
        }

        void SaveDraft()
        {
            if (!draft) return;
            EditorUtility.SetDirty(draft);
            AssetDatabase.SaveAssets();
        }

        CorpseBoneTRS[] CopyBasePose()
        {
            var copy = new CorpseBoneTRS[basePose.Length];
            Array.Copy(basePose, copy, basePose.Length);
            return copy;
        }

        void MarkDraftDirty()
        {
            if (draft) EditorUtility.SetDirty(draft);
            differenceMatrix = null;
        }

        void SetStatus(string msg, MessageType type = MessageType.Info)
        {
            status = msg;
            statusType = type;
            if (type == MessageType.Error) if (enableLogs) Debug.LogError("[CorpsePoseStudio] " + msg);
            Repaint();
        }

        #endregion

        #region 生成

        void GenerateAll()
        {
            if (!EnsurePreview() || !EnsureDraft()) return;

            bool anyEdited = false;
            for (int i = 0; i < draft.slots.Length; i++)
                if (draft.slots[i] != null && draft.slots[i].editedManually)
                    anyEdited = true;
            if (anyEdited && !EditorUtility.DisplayDialog(
                "生成 8 个起点会覆盖手工修改",
                "至少一个槽已有手工编辑。继续会把这些槽重置为生成姿态。",
                "继续", "取消"))
                return;

            for (int i = 0; i < SlotCount; i++)
            {
                ApplyArchetypePreset(draft.slots[i], i);
                GenerateSlot(i, true);
            }

            selectedSlot = 0;
            selectedBone = -1;
            ApplySlot(0);
            RecalculateMetrics(0);
            SaveDraft();
            SetStatus("已生成 8 个主体起点。现在可以逐骨手工调整；改完点“烘焙保留姿态”。", MessageType.Info);
        }

        void ApplyArchetypePreset(CorpsePoseSlot slot, int archetype)
        {
            slot.archetype = Mathf.Clamp(archetype, 0, SlotCount - 1);
            slot.name = ArchetypeNames[slot.archetype];
            slot.gen = MakePreset(slot.archetype);
        }

        CorpsePoseGenParams MakePreset(int archetype)
        {
            var p = new CorpsePoseGenParams();
            switch (archetype)
            {
                case 0:
                    p.spineCurl = 42f; p.headTuck = 18f; p.hipFlex = 78f; p.kneeFlex = 98f;
                    p.shoulderAdduct = 32f; p.shoulderCurl = 45f; p.elbowCurl = 88f;
                    p.footPitch = 8f; p.footYaw = 8f; p.footTwist = 4f;
                    p.asymmetry = 0.05f; p.intensity = 0.85f; p.armStyle = 0; p.legStyle = 0;
                    break;
                case 1:
                    p.spineCurl = 30f; p.headTuck = 14f; p.hipFlex = 60f; p.kneeFlex = 82f;
                    p.shoulderAdduct = 42f; p.shoulderCurl = 40f; p.elbowCurl = 80f;
                    p.footPitch = 4f; p.footYaw = -6f; p.footTwist = -3f;
                    p.headTurn = -10f; p.asymmetry = 0.14f; p.intensity = 0.8f;
                    p.armStyle = 1; p.legStyle = 1;
                    break;
                case 2:
                    p.spineCurl = 20f; p.headTuck = 10f; p.hipFlex = 52f; p.kneeFlex = 74f;
                    p.shoulderAdduct = 18f; p.shoulderCurl = 26f; p.elbowCurl = 62f;
                    p.footPitch = 10f; p.footYaw = 16f; p.footTwist = 8f;
                    p.sideBend = 34f; p.headTurn = -14f; p.asymmetry = 0.08f; p.intensity = 0.8f;
                    p.armStyle = 2; p.legStyle = 2;
                    break;
                case 3:
                    p.spineCurl = 20f; p.headTuck = 10f; p.hipFlex = 52f; p.kneeFlex = 74f;
                    p.shoulderAdduct = 18f; p.shoulderCurl = 26f; p.elbowCurl = 62f;
                    p.footPitch = 10f; p.footYaw = -16f; p.footTwist = -8f;
                    p.sideBend = -34f; p.headTurn = 14f; p.asymmetry = 0.08f; p.intensity = 0.8f;
                    p.armStyle = 2; p.legStyle = 2;
                    break;
                case 4:
                    p.spineCurl = -20f; p.headTuck = -16f; p.hipFlex = 64f; p.kneeFlex = 84f;
                    p.shoulderAdduct = 16f; p.shoulderCurl = -10f; p.elbowCurl = 56f;
                    p.footPitch = -6f; p.footYaw = 10f; p.footTwist = 6f;
                    p.asymmetry = 0.08f; p.intensity = 0.8f; p.armStyle = 3; p.legStyle = 0;
                    break;
                case 5:
                    p.spineCurl = 26f; p.headTuck = 10f; p.hipFlex = 58f; p.kneeFlex = 80f;
                    p.shoulderAdduct = 36f; p.shoulderCurl = 40f; p.elbowCurl = 82f;
                    p.footPitch = 6f; p.footYaw = 12f; p.footTwist = 8f;
                    p.sideBend = 12f; p.twist = 42f; p.headTurn = 18f;
                    p.asymmetry = 0.08f; p.intensity = 0.8f; p.armStyle = 4; p.legStyle = 3;
                    break;
                case 6:
                    p.spineCurl = 16f; p.headTuck = 6f; p.hipFlex = 46f; p.kneeFlex = 68f;
                    p.shoulderAdduct = 14f; p.shoulderCurl = 22f; p.elbowCurl = 58f;
                    p.footPitch = 5f; p.footYaw = 18f; p.footTwist = 10f;
                    p.sideBend = 24f; p.headTurn = -10f; p.asymmetry = 0.18f; p.intensity = 0.8f;
                    p.armStyle = 5; p.legStyle = 4;
                    break;
                default:
                    p.spineCurl = 18f; p.headTuck = 12f; p.hipFlex = 46f; p.kneeFlex = 82f;
                    p.shoulderAdduct = 22f; p.shoulderCurl = 18f; p.elbowCurl = 68f;
                    p.footPitch = 0f; p.footYaw = 8f; p.footTwist = 4f;
                    p.asymmetry = 0.05f; p.intensity = 0.8f; p.armStyle = 6; p.legStyle = 5;
                    break;
            }
            return p;
        }

        void GenerateSlot(int slotIndex, bool force)
        {
            if (!EnsurePreview() || !EnsureDraft()) return;
            if (slotIndex < 0 || slotIndex >= draft.slots.Length) return;

            var slot = draft.slots[slotIndex];
            if (slot == null) return;

            if (slot.editedManually && !force)
            {
                if (!EditorUtility.DisplayDialog(
                    "重新生成会覆盖手工修改",
                    $"槽 {slotIndex} 已有手工编辑。确定用生成参数覆盖吗？",
                    "覆盖", "取消"))
                    return;
            }

            Quaternion oldRootRot = previewHipsPivot.transform.rotation;
            previewHipsPivot.transform.rotation = Quaternion.identity;
            ResetPreviewToBase();
            if (!ApplyParams(slot.gen))
            {
                previewHipsPivot.transform.rotation = oldRootRot;
                return;
            }

            CapturePose(slot.edited);
            slot.generated = new CorpseBoneTRS[bones.Length];
            Array.Copy(slot.edited, slot.generated, bones.Length);
            slot.editedManually = false;

            previewHipsPivot.transform.rotation = oldRootRot;
            ApplySlot(slotIndex);
            RecalculateMetrics(slotIndex);
            MarkDraftDirty();
        }

        bool ApplyParams(CorpsePoseGenParams p)
        {
            if (p == null) return false;

            Vector3 right = modelRoot.right.normalized;
            Vector3 up = modelRoot.up.normalized;
            Vector3 forward = modelRoot.forward.normalized;
            float k = Mathf.Clamp(p.intensity, 0.2f, 1.5f);

            Transform spine = GetBone(HumanBodyBones.Spine);
            Transform chest = GetBone(HumanBodyBones.Chest);
            Transform neck = GetBone(HumanBodyBones.Neck);
            Transform head = GetBone(HumanBodyBones.Head);
            if (!spine || !chest || !head)
            {
                SetStatus("Avatar 缺少 Spine/Chest/Head 映射，无法生成躯干。", MessageType.Error);
                return false;
            }

            // 躯干：前屈/后伸 + 侧弯 + 扭转
            RotateWorld(spine, right, p.spineCurl * k * 0.4f);
            RotateWorld(chest, right, p.spineCurl * k * 0.6f);
            if (neck) RotateWorld(neck, right, p.headTuck * k * 0.4f);
            RotateWorld(head, right, p.headTuck * k * 0.6f);

            if (Mathf.Abs(p.sideBend) > 0.01f)
            {
                RotateWorld(spine, forward, p.sideBend * k * 0.4f);
                RotateWorld(chest, forward, p.sideBend * k * 0.6f);
                RotateWorld(head, forward, -p.sideBend * k * 0.25f);
            }

            if (Mathf.Abs(p.twist) > 0.01f)
            {
                RotateWorld(spine, up, p.twist * k * 0.3f);
                RotateWorld(chest, up, p.twist * k * 0.7f);
            }

            if (Mathf.Abs(p.headTurn) > 0.01f)
                RotateWorld(head, up, p.headTurn * k);

            ApplyArm(true, p, right, forward);
            ApplyArm(false, p, right, forward);
            ApplyLeg(true, p, right, up, forward);
            ApplyLeg(false, p, right, up, forward);
            return true;
        }

        void ApplyArm(bool left, CorpsePoseGenParams p, Vector3 right, Vector3 forward)
        {
            Transform upper = GetBone(left ? HumanBodyBones.LeftUpperArm : HumanBodyBones.RightUpperArm);
            Transform lower = GetBone(left ? HumanBodyBones.LeftLowerArm : HumanBodyBones.RightLowerArm);
            Transform hand = GetBone(left ? HumanBodyBones.LeftHand : HumanBodyBones.RightHand);
            if (!upper || !lower) return;

            float asym = left ? 1f - p.asymmetry : 1f + p.asymmetry;
            float side = left ? 1f : -1f;
            float k = Mathf.Clamp(p.intensity, 0.2f, 1.5f);
            float adduct = p.shoulderAdduct;
            float curl = p.shoulderCurl;
            float elbow = p.elbowCurl;

            switch (p.armStyle)
            {
                case 1: adduct += 14f; elbow += 10f; break;
                case 2:
                    if (left) { curl = -12f; adduct = 10f; }
                    else { curl = 62f; adduct = 38f; }
                    break;
                case 3: curl = -Mathf.Abs(curl); elbow *= 0.7f; break;
                case 4:
                    if (left) { curl += 18f; adduct += 10f; }
                    else { curl -= 18f; adduct -= 6f; }
                    break;
                case 5:
                    if (left) { curl += 30f; elbow = 78f; }
                    else { curl -= 10f; elbow = 112f; }
                    break;
                case 6: adduct = 10f; curl = -10f; elbow = 112f; break;
            }

            RotateWorld(upper, forward, side * adduct * k);
            RotateWorld(upper, right, -curl * asym * k);
            RotateWorld(lower, right, elbow * asym * k);
            if (hand) RotateWorld(hand, right, p.elbowCurl * k * 0.08f);
        }

        void ApplyLeg(bool left, CorpsePoseGenParams p, Vector3 right, Vector3 up, Vector3 forward)
        {
            Transform upper = GetBone(left ? HumanBodyBones.LeftUpperLeg : HumanBodyBones.RightUpperLeg);
            Transform lower = GetBone(left ? HumanBodyBones.LeftLowerLeg : HumanBodyBones.RightLowerLeg);
            Transform foot = GetBone(left ? HumanBodyBones.LeftFoot : HumanBodyBones.RightFoot);
            if (!upper || !lower) return;

            float asym = left ? 1f - p.asymmetry : 1f + p.asymmetry;
            float side = left ? 1f : -1f;
            float k = Mathf.Clamp(p.intensity, 0.2f, 1.5f);
            float hip = p.hipFlex;
            float knee = p.kneeFlex;
            float spread = p.legSpread;

            switch (p.legStyle)
            {
                case 1: spread += 12f; hip *= 0.9f; break;
                case 2:
                    if (left) { hip *= 0.7f; knee *= 0.5f; }
                    else { hip *= 1.05f; }
                    break;
                case 3: hip = 75f; knee = 130f; break;
                case 4:
                    if (left) { hip = 60f; knee = 70f; }
                    else { hip = 105f; knee = 120f; }
                    break;
                case 5: hip = 70f; knee = 120f; spread = Mathf.Max(spread, 6f); break;
            }

            RotateWorld(upper, right, -hip * asym * k);
            RotateWorld(lower, right, knee * asym * k);
            if (Mathf.Abs(spread) > 0.01f)
                RotateWorld(upper, forward, side * spread * k);
            if (foot)
            {
                float footAsym = left ? 1f - p.asymmetry : 1f + p.asymmetry;
                float outwardSign = left ? -1f : 1f;
                RotateWorld(foot, right, p.footPitch * k * footAsym);
                RotateWorld(foot, up, outwardSign * p.footYaw * k * footAsym);
                RotateWorld(foot, forward, outwardSign * p.footTwist * k * footAsym);
            }
        }

        static void RotateWorld(Transform bone, Vector3 axis, float degrees)
        {
            if (!bone || Mathf.Abs(degrees) < 0.001f) return;
            if (axis.sqrMagnitude < 1e-8f) return;
            bone.rotation = Quaternion.AngleAxis(degrees, axis.normalized) * bone.rotation;
        }

        Transform GetBone(HumanBodyBones slot)
        {
            if (humanoid.TryGetValue(slot, out var t) && t) return t;
            if (previewAnimator)
            {
                t = previewAnimator.GetBoneTransform(slot);
                if (t)
                {
                    humanoid[slot] = t;
                    return t;
                }
            }
            return null;
        }

        /// <summary>
        /// 预览/导出都以实际驱动 SMR 的 Hips 骨为准。
        /// 优先 Humanoid 映射且必须在 SMR.bones 里；否则找 bones 里名为 Hips 的那根。
        /// </summary>
        Transform FindPoseHips()
        {
            Transform hips = GetBone(HumanBodyBones.Hips);
            if (hips && Array.IndexOf(bones, hips) >= 0)
                return hips;

            hips = FindHipsByName(preview ? preview.transform : null);
            if (hips) return hips;

            if (bones != null)
            {
                for (int i = 0; i < bones.Length; i++)
                {
                    if (bones[i] && bones[i].name == "Hips")
                        return bones[i];
                }
            }

            if (previewSmr && previewSmr.rootBone)
                return previewSmr.rootBone;

            return hips;
        }

        /// <summary>按名字找实际 Hips，跳过 Muscles 布娃娃副本。</summary>
        static Transform FindHipsByName(Transform root)
        {
            if (!root) return null;
            if (root.name == "Hips") return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (!child || child.name == "Muscles") continue;
                Transform found = FindHipsByName(child);
                if (found) return found;
            }
            return null;
        }

        /// <summary>
        /// 预览 pivot：Hips 有效且靠近模型中心就用 Hips；否则选离 SMR 中心最近的骨。
        /// 这一步只影响预览，资产仍是 Hips-local。
        /// </summary>
        Vector3 ChoosePreviewPivot(out string pivotName)
        {
            Bounds b = previewSmr ? previewSmr.bounds : new Bounds();
            Vector3 center = b.center;
            if (center.sqrMagnitude < 1e-8f && bones != null && bones.Length > 0)
            {
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                for (int i = 0; i < bones.Length; i++)
                {
                    if (!bones[i]) continue;
                    min = Vector3.Min(min, bones[i].position);
                    max = Vector3.Max(max, bones[i].position);
                }
                center = (min + max) * 0.5f;
            }

            Transform hips = FindPoseHips();
            if (hips && !string.IsNullOrEmpty(hips.name) &&
                (hips.position - center).sqrMagnitude <= 0.25f)
            {
                pivotName = hips.name;
                return hips.position;
            }

            Transform best = null;
            int bestIndex = -1;
            float bestSq = float.MaxValue;
            if (bones != null)
            {
                for (int i = 0; i < bones.Length; i++)
                {
                    if (!bones[i]) continue;
                    float d = (bones[i].position - center).sqrMagnitude;
                    if (d < bestSq)
                    {
                        bestSq = d;
                        best = bones[i];
                        bestIndex = i;
                    }
                }
            }

            if (best)
            {
                pivotName = string.IsNullOrEmpty(best.name) ? $"bone[{bestIndex}]" : best.name;
                return best.position;
            }

            pivotName = "SMR center";
            return center;
        }

        void ResetPreviewToBase()
        {
            for (int i = 0; i < bones.Length; i++)
            {
                bones[i].localPosition = basePose[i].position;
                bones[i].localRotation = basePose[i].rotation;
                bones[i].localScale = basePose[i].scale;
            }
        }

        #endregion

        #region 姿态应用 / 编辑

        void ApplySlot(int slotIndex)
        {
            if (!previewReady || draft == null || draft.slots == null) return;
            if (slotIndex < 0 || slotIndex >= draft.slots.Length) return;
            var slot = draft.slots[slotIndex];
            if (slot == null || slot.edited == null || slot.edited.Length != bones.Length) return;

            for (int i = 0; i < bones.Length; i++)
            {
                bones[i].localPosition = slot.edited[i].position;
                bones[i].localRotation = slot.edited[i].rotation;
                bones[i].localScale = slot.edited[i].scale;
            }

            if (previewSmr) previewSmr.enabled = showMesh;
            SceneView.RepaintAll();
        }

        void ApplyPreviewRoot()
        {
            if (!previewHipsPivot) return;
            Quaternion rot = lieDownPreview
                ? Quaternion.Euler(lieDownPitch, lieDownYaw, lieDownRoll)
                : Quaternion.identity;
            previewHipsPivot.transform.SetPositionAndRotation(previewHipsBasePosition, rot);
        }

        void CapturePose(CorpseBoneTRS[] target)
        {
            for (int i = 0; i < bones.Length; i++)
            {
                target[i] = new CorpseBoneTRS
                {
                    position = bones[i].localPosition,
                    rotation = bones[i].localRotation,
                    scale = bones[i].localScale,
                };
            }
        }

        void CaptureFromPreview()
        {
            if (!EnsurePreview() || draft == null || draft.slots == null) return;
            var slot = draft.slots[selectedSlot];
            Undo.RecordObject(draft, "Capture Corpse Pose");
            CapturePose(slot.edited);
            slot.editedManually = true;
            MarkDraftDirty();
            RecalculateMetrics(selectedSlot);
            SetStatus("已把当前预览骨骼写回 draft。", MessageType.Info);
        }

        void ResetSlotToGenerated()
        {
            if (draft == null) return;
            var slot = draft.slots[selectedSlot];
            Undo.RecordObject(draft, "Reset Corpse Pose To Generated");
            Array.Copy(slot.generated, slot.edited, bones.Length);
            slot.editedManually = false;
            MarkDraftDirty();
            ApplySlot(selectedSlot);
            RecalculateMetrics(selectedSlot);
        }

        void ResetSlotToBase()
        {
            if (draft == null || basePose == null) return;
            var slot = draft.slots[selectedSlot];
            Undo.RecordObject(draft, "Reset Corpse Pose To Base");
            Array.Copy(basePose, slot.edited, bones.Length);
            slot.editedManually = true;
            MarkDraftDirty();
            ApplySlot(selectedSlot);
            RecalculateMetrics(selectedSlot);
        }

        void MirrorSlot()
        {
            if (!EnsurePreview() || draft == null) return;
            var slot = draft.slots[selectedSlot];

            var originalPos = new Vector3[bones.Length];
            var originalRot = new Quaternion[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                originalPos[i] = bones[i].position;
                originalRot[i] = bones[i].rotation;
            }

            var dest = new int[bones.Length];
            for (int i = 0; i < dest.Length; i++) dest[i] = -1;

            for (int i = 0; i < bones.Length; i++)
            {
                if (!reverseHumanoid.TryGetValue(bones[i], out var srcSlot)) continue;
                HumanBodyBones dstSlot = MirrorSlotOf(srcSlot);
                if (humanoid.TryGetValue(dstSlot, out var dstT) && boneIndex.TryGetValue(dstT, out int dst))
                    dest[i] = dst;
            }

            var order = new List<int>();
            for (int i = 0; i < dest.Length; i++)
                if (dest[i] >= 0) order.Add(i);
            order.Sort((a, b) => Depth(bones[dest[a]]).CompareTo(Depth(bones[dest[b]])));

            var oldRot = previewHipsPivot.transform.rotation;
            previewHipsPivot.transform.rotation = Quaternion.identity;

            foreach (int src in order)
            {
                var dst = bones[dest[src]];
                dst.position = ReflectPoint(originalPos[src]);
                dst.rotation = ReflectRotation(originalRot[src]);
            }

            previewHipsPivot.transform.rotation = oldRot;

            Undo.RecordObject(draft, "Mirror Corpse Pose");
            CapturePose(slot.edited);
            slot.editedManually = true;
            MarkDraftDirty();
            ApplySlot(selectedSlot);
            RecalculateMetrics(selectedSlot);
            SetStatus("已镜像主要 humanoid 骨；未映射的毛发/裙摆等保持原样。", MessageType.Info);
        }

        static HumanBodyBones MirrorSlotOf(HumanBodyBones s)
        {
            switch (s)
            {
                case HumanBodyBones.LeftShoulder: return HumanBodyBones.RightShoulder;
                case HumanBodyBones.RightShoulder: return HumanBodyBones.LeftShoulder;
                case HumanBodyBones.LeftUpperArm: return HumanBodyBones.RightUpperArm;
                case HumanBodyBones.RightUpperArm: return HumanBodyBones.LeftUpperArm;
                case HumanBodyBones.LeftLowerArm: return HumanBodyBones.RightLowerArm;
                case HumanBodyBones.RightLowerArm: return HumanBodyBones.LeftLowerArm;
                case HumanBodyBones.LeftHand: return HumanBodyBones.RightHand;
                case HumanBodyBones.RightHand: return HumanBodyBones.LeftHand;
                case HumanBodyBones.LeftUpperLeg: return HumanBodyBones.RightUpperLeg;
                case HumanBodyBones.RightUpperLeg: return HumanBodyBones.LeftUpperLeg;
                case HumanBodyBones.LeftLowerLeg: return HumanBodyBones.RightLowerLeg;
                case HumanBodyBones.RightLowerLeg: return HumanBodyBones.LeftLowerLeg;
                case HumanBodyBones.LeftFoot: return HumanBodyBones.RightFoot;
                case HumanBodyBones.RightFoot: return HumanBodyBones.LeftFoot;
                case HumanBodyBones.LeftToes: return HumanBodyBones.RightToes;
                case HumanBodyBones.RightToes: return HumanBodyBones.LeftToes;
                default: return s;
            }
        }

        Vector3 ReflectPoint(Vector3 world)
        {
            Vector3 local = modelRoot.InverseTransformPoint(world);
            local.x = -local.x;
            return modelRoot.TransformPoint(local);
        }

        Quaternion ReflectRotation(Quaternion world)
        {
            Vector3 f = world * Vector3.forward;
            Vector3 u = world * Vector3.up;
            Vector3 lf = modelRoot.InverseTransformDirection(f);
            Vector3 lu = modelRoot.InverseTransformDirection(u);
            lf.x = -lf.x;
            lu.x = -lu.x;
            Vector3 wf = modelRoot.TransformDirection(lf);
            Vector3 wu = modelRoot.TransformDirection(lu);
            if (wf.sqrMagnitude < 1e-8f) return world;
            if (wu.sqrMagnitude < 1e-8f) return Quaternion.LookRotation(wf.normalized);
            return Quaternion.LookRotation(wf.normalized, wu.normalized);
        }

        int Depth(Transform t)
        {
            int d = 0;
            while (t && t != modelRoot && t.parent)
            {
                d++;
                t = t.parent;
            }
            return d;
        }

        #endregion

        #region 指标 / 差异矩阵

        void RecalculateMetrics(int slotIndex)
        {
            if (!EnsurePreview() || draft == null) return;
            if (slotIndex < 0 || slotIndex >= draft.slots.Length) return;

            var slot = draft.slots[slotIndex];
            ApplySlot(slotIndex);

            Quaternion oldRot = previewHipsPivot.transform.rotation;
            previewHipsPivot.transform.rotation = Quaternion.identity;
            if (previewSmr) previewSmr.enabled = true;

            MeasureBakedPose(out Vector3 center, out Vector3 size, out float radius, out float lowest);
            slot.boundsCenter = center;
            slot.boundsSize = size;
            slot.rollRadius = radius;
            slot.lowestY = lowest;

            previewHipsPivot.transform.rotation = oldRot;
            if (previewSmr) previewSmr.enabled = showMesh;
            MarkDraftDirty();
            SceneView.RepaintAll();
        }

        void MeasureBakedPose(out Vector3 center, out Vector3 size, out float radius, out float lowest)
        {
            center = Vector3.zero;
            size = Vector3.zero;
            radius = 0f;
            lowest = 0f;
            if (!previewSmr || !bakedMesh) return;
            previewSmr.enabled = true;

            previewSmr.BakeMesh(bakedMesh);
            Vector3[] verts = bakedMesh.vertices;
            if (verts == null || verts.Length == 0)
            {
                Bounds b = previewSmr.bounds;
                center = b.center;
                size = b.size;
                radius = b.extents.magnitude;
                lowest = -b.extents.y;
                return;
            }

            Matrix4x4 m = previewSmr.transform.localToWorldMatrix;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 w = m.MultiplyPoint3x4(verts[i]);
                min = Vector3.Min(min, w);
                max = Vector3.Max(max, w);
            }

            center = (min + max) * 0.5f;
            size = max - min;
            radius = 0f;
            for (int i = 0; i < verts.Length; i++)
            {
                Vector3 w = m.MultiplyPoint3x4(verts[i]);
                radius = Mathf.Max(radius, Vector3.Distance(center, w));
            }
            lowest = min.y - center.y;
        }

        float[,] ComputeDifferenceMatrix()
        {
            if (!EnsurePreview() || draft == null || draft.slots == null) return null;

            int n = draft.slots.Length;
            var landmarks = new Vector3[n][];
            var angles = new float[n];
            var scales = new float[n];
            int previous = selectedSlot;

            var slotsForLandmark = new[]
            {
                HumanBodyBones.Head, HumanBodyBones.Chest, HumanBodyBones.Hips,
                HumanBodyBones.LeftHand, HumanBodyBones.RightHand,
                HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot,
                HumanBodyBones.LeftLowerLeg, HumanBodyBones.RightLowerLeg,
            };

            for (int s = 0; s < n; s++)
            {
                ApplySlot(s);
                var arr = new Vector3[slotsForLandmark.Length];
                for (int k = 0; k < slotsForLandmark.Length; k++)
                {
                    var t = GetBone(slotsForLandmark[k]);
                    arr[k] = t ? t.position : Vector3.zero;
                }
                landmarks[s] = arr;
                var hips = GetBone(HumanBodyBones.Hips);
                var chest = GetBone(HumanBodyBones.Chest);
                angles[s] = hips && chest ? Quaternion.Angle(hips.rotation, chest.rotation) : 0f;
                scales[s] = Mathf.Max(0.1f, draft.slots[s].boundsSize.magnitude);
            }

            ApplySlot(previous);

            var d = new float[n, n];
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    float scale = Mathf.Max(0.1f, (scales[i] + scales[j]) * 0.5f);
                    float sum = 0f;
                    for (int k = 0; k < landmarks[i].Length; k++)
                        sum += (landmarks[i][k] - landmarks[j][k]).sqrMagnitude;
                    float pos = Mathf.Sqrt(sum / landmarks[i].Length) / scale;
                    float ang = Mathf.Abs(angles[i] - angles[j]) / 180f;
                    float v = Mathf.Sqrt(pos * pos + ang * ang);
                    d[i, j] = d[j, i] = v;
                }
            }
            return d;
        }

        #endregion

        #region 烘焙

        void BakeKeptPoses()
        {
            if (!EnsurePreview() || !EnsureDraft()) return;

            var kept = new List<int>();
            for (int i = 0; i < draft.slots.Length; i++)
            {
                var s = draft.slots[i];
                if (s != null && s.kept && s.edited != null && s.edited.Length == bones.Length)
                    kept.Add(i);
            }

            if (kept.Count == 0)
            {
                SetStatus("没有保留的姿态可烘焙。先勾选至少一个槽。", MessageType.Error);
                return;
            }

            Transform hips = FindPoseHips();
            if (!hips)
            {
                SetStatus("找不到 Hips：无法以 Hips 为姿态根导出。", MessageType.Error);
                return;
            }
            int hipsIndex = Array.IndexOf(bones, hips);
            if (hipsIndex < 0)
            {
                SetStatus("Hips 不在 SkinnedMeshRenderer.bones 里：无法导出 Hips-local 姿态。", MessageType.Error);
                return;
            }

            int boneCount = bones.Length;
            int poseCount = kept.Count;
            var positions = new Vector3[poseCount * boneCount];
            var rotations = new Quaternion[poseCount * boneCount];
            var poseNames = new string[poseCount];
            var archetypes = new int[poseCount];
            var seeds = new int[poseCount];
            var radii = new float[poseCount];
            var centerOffsets = new Vector3[poseCount];
            var sizes = new Vector3[poseCount];
            var centers = new Vector3[poseCount];
            var lowests = new float[poseCount];
            var edited = new bool[poseCount];

            int previous = selectedSlot;
            Quaternion oldRot = previewHipsPivot.transform.rotation;
            previewHipsPivot.transform.rotation = Quaternion.identity;
            if (previewSmr) previewSmr.enabled = true;

            for (int k = 0; k < poseCount; k++)
            {
                int slotIndex = kept[k];
                var slot = draft.slots[slotIndex];
                ApplySlot(slotIndex);

                MeasureBakedPose(out Vector3 center, out Vector3 size, out float radius, out float lowest);
                Matrix4x4 hipsWorld = hips.localToWorldMatrix;
                Matrix4x4 hipsInv = hipsWorld.inverse;

                int baseIndex = k * boneCount;
                for (int b = 0; b < boneCount; b++)
                {
                    Matrix4x4 local = hipsInv * bones[b].localToWorldMatrix;
                    Vector4 col = local.GetColumn(3);
                    positions[baseIndex + b] = new Vector3(col.x, col.y, col.z);
                    rotations[baseIndex + b] = local.rotation;

                    Vector3 sc = local.lossyScale;
                    if (Mathf.Abs(sc.x - 1f) > 0.01f || Mathf.Abs(sc.y - 1f) > 0.01f || Mathf.Abs(sc.z - 1f) > 0.01f)
                        if (enableLogs) Debug.LogWarning($"[CorpsePoseStudio] 槽 {slotIndex} 骨 {b} 的烘焙 scale={sc}，预期 1。", draft);
                }

                poseNames[k] = slot.name;
                archetypes[k] = slot.archetype;
                seeds[k] = slot.seed;
                radii[k] = radius;
                centerOffsets[k] = hipsInv.MultiplyPoint3x4(center);
                sizes[k] = size;
                centers[k] = center;
                lowests[k] = lowest;
                edited[k] = slot.editedManually;
            }

            previewHipsPivot.transform.rotation = oldRot;
            ApplySlot(previous);
            if (previewSmr) previewSmr.enabled = showMesh;

            EnsureFolder(OutputFolder);
            string bytesPath = $"{OutputFolder}/CorpsePose_{prefab.name}.bytes";
            string assetPath = $"{OutputFolder}/CorpsePose_{prefab.name}.asset";

            try
            {
                CorpsePoseAsset.WriteBinary(bytesPath, boneCount, poseCount, boneNames, positions, rotations);
                AssetDatabase.ImportAsset(bytesPath, ImportAssetOptions.ForceUpdate);
                var ta = AssetDatabase.LoadAssetAtPath<TextAsset>(bytesPath);
                if (!ta)
                {
                    SetStatus($"写出的 .bytes 没有被导入为 TextAsset：{bytesPath}", MessageType.Error);
                    return;
                }

                var asset = AssetDatabase.LoadAssetAtPath<CorpsePoseAsset>(assetPath);
                if (!asset)
                {
                    asset = CreateInstance<CorpsePoseAsset>();
                    AssetDatabase.CreateAsset(asset, assetPath);
                }

                asset.sourcePrefab = prefab ? prefab.name : "";
                asset.boneCount = boneCount;
                asset.poseCount = poseCount;
                asset.totalElements = poseCount * boneCount;
                asset.hipsBoneIndex = hipsIndex;
                asset.hipsBoneName = hips.name;
                asset.boneNames = boneNames;
                asset.poseNames = poseNames;
                asset.archetypes = archetypes;
                asset.seeds = seeds;
                asset.rollRadii = radii;
                asset.centerOffsets = centerOffsets;
                asset.boundsSize = sizes;
                asset.boundsCenter = centers;
                asset.lowestY = lowests;
                asset.editedManually = edited;
                asset.dataFile = ta;

                EditorUtility.SetDirty(asset);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                EditorGUIUtility.PingObject(asset);

                SetStatus(
                    $"烘焙完成（Hips 根）：{poseCount} 个姿态 × {boneCount} 骨。\n" +
                    $"Hips 骨：{hips.name} [index {hipsIndex}]，已记录每姿态 centerOffset。\n" +
                    $"姿态：{assetPath}\n数据：{bytesPath}\n" +
                    $"数据大小：{asset.ByteSize / 1024f:F1} KB",
                    MessageType.Info);
            }
            catch (Exception e)
            {
                SetStatus("烘焙异常：" + e, MessageType.Error);
            }
        }

        #endregion

        #region 场景交互

        void OnSceneGUI(SceneView sceneView)
        {
            if (!previewReady || draft == null || draft.slots == null || bones == null) return;
            if (selectedSlot < 0 || selectedSlot >= draft.slots.Length) return;
            if (draft.slots[selectedSlot] == null) return;
            if (Event.current.type == EventType.Layout) return;

            var slot = draft.slots[selectedSlot];
            Vector3 ground = previewReady
                ? previewBaseModelPosition
                : preview.transform.position;

            Handles.color = new Color(1f, 1f, 1f, 0.25f);
            float spacing = navData && navData.CellSpacing > 0.0001f ? navData.CellSpacing : cellSize;
            float circumRadius = spacing / Mathf.Sqrt(3f);
            DrawHex(ground + Vector3.up * 0.002f, circumRadius);

            Handles.color = Color.magenta;
            Handles.DrawWireDisc(previewHipsBasePosition, Vector3.up, 0.03f);
            Handles.Label(previewHipsBasePosition + Vector3.up * 0.06f, $"Hips pivot [{previewHipsName}]");

            if (slot != null && slot.rollRadius > 0.001f)
            {
                Vector3 c = slot.boundsCenter;
                Handles.DrawWireDisc(new Vector3(c.x, ground.y + 0.004f, c.z), Vector3.up, slot.rollRadius);
            }

            if (showSkeleton)
            {
                Handles.color = new Color(0.2f, 1f, 0.9f, 0.45f);
                for (int i = 0; i < bones.Length; i++)
                {
                    Transform t = bones[i];
                    if (!t || !t.parent) continue;
                    if (!boneIndex.ContainsKey(t.parent)) continue;
                    Handles.DrawLine(t.parent.position, t.position);
                }
            }

            for (int i = 0; i < bones.Length; i++)
            {
                Transform t = bones[i];
                if (!t) continue;
                float size = HandleUtility.GetHandleSize(t.position) * 0.022f;
                Handles.color = (i == selectedBone)
                    ? new Color(1f, 0.85f, 0.2f, 0.95f)
                    : new Color(1f, 1f, 1f, 0.55f);

                if (Handles.Button(t.position, Quaternion.identity, size, size * 2.2f, Handles.SphereHandleCap))
                {
                    selectedBone = i;
                    Repaint();
                }
            }

            if (selectedBone >= 0 && selectedBone < bones.Length)
            {
                Transform bone = bones[selectedBone];
                if (bone)
                {
                    Quaternion handleRot = bone.rotation;
                    EditorGUI.BeginChangeCheck();
                    Quaternion newWorld = Handles.RotationHandle(handleRot, bone.position);
                    if (EditorGUI.EndChangeCheck())
                    {
                        Quaternion parentWorld = bone.parent ? bone.parent.rotation : Quaternion.identity;
                        Quaternion newLocal = Quaternion.Inverse(parentWorld) * newWorld;

                        Undo.RecordObject(draft, "Rotate Corpse Bone");
                        var s = draft.slots[selectedSlot];
                        var trs = s.edited[selectedBone];
                        trs.rotation = newLocal;
                        s.edited[selectedBone] = trs;
                        s.editedManually = true;
                        EditorUtility.SetDirty(draft);
                        ApplySlot(selectedSlot);
                        metricsDirty = true;
                    }

                    Handles.color = Color.yellow;
                    Handles.Label(bone.position + Vector3.up * 0.08f,
                        $"{selectedBone}: {boneNames[selectedBone]}");
                }
            }

            Handles.color = Color.white;
        }

        /// <summary>与高度场 gizmo 同一口径：尖顶六边形，顶点从 90° 起每 60° 一个。</summary>
        static void DrawHex(Vector3 center, float circumRadius)
        {
            var points = new Vector3[7];
            for (int i = 0; i <= 6; i++)
            {
                float angle = Mathf.Deg2Rad * (90f + 60f * i);
                points[i] = center + new Vector3(
                    Mathf.Cos(angle) * circumRadius,
                    0f,
                    Mathf.Sin(angle) * circumRadius);
            }
            Handles.DrawAAPolyLine(2f, points);
        }

        #endregion

        #region 骨骼分组

        class BoneGroup
        {
            public string name;
            public readonly List<int> indices = new List<int>();
        }

        List<BoneGroup> BuildBoneGroups()
        {
            var groups = new List<BoneGroup>
            {
                new BoneGroup { name = "躯干" },
                new BoneGroup { name = "左臂" },
                new BoneGroup { name = "右臂" },
                new BoneGroup { name = "左腿" },
                new BoneGroup { name = "右腿" },
                new BoneGroup { name = "其他" },
            };

            for (int i = 0; i < bones.Length; i++)
            {
                string g = GroupFor(bones[i]);
                int idx = groups.FindIndex(x => x.name == g);
                if (idx < 0) idx = groups.Count - 1;
                groups[idx].indices.Add(i);
            }
            return groups;
        }

        string GroupFor(Transform t)
        {
            if (!reverseHumanoid.TryGetValue(t, out var slot)) return "其他";
            string n = slot.ToString();
            if (n.Contains("Left") && (n.Contains("Arm") || n.Contains("Hand") || n.Contains("Shoulder"))) return "左臂";
            if (n.Contains("Right") && (n.Contains("Arm") || n.Contains("Hand") || n.Contains("Shoulder"))) return "右臂";
            if (n.Contains("Left") && (n.Contains("Leg") || n.Contains("Foot") || n.Contains("Toe"))) return "左腿";
            if (n.Contains("Right") && (n.Contains("Leg") || n.Contains("Foot") || n.Contains("Toe"))) return "右腿";
            return "躯干";
        }

        #endregion

        #region 工具

        static Transform FindDeep(Transform root, string name)
        {
            if (!root) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var r = FindDeep(root.GetChild(i), name);
                if (r) return r;
            }
            return null;
        }

        static void EnsureFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder) || AssetDatabase.IsValidFolder(folder)) return;

            string parent = Path.GetDirectoryName(folder)?.Replace('\\', '/');
            string leaf = Path.GetFileName(folder);
            if (!string.IsNullOrEmpty(parent) && !AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);

            if (!string.IsNullOrEmpty(parent) && !string.IsNullOrEmpty(leaf))
                AssetDatabase.CreateFolder(parent, leaf);
        }

        #endregion
    }
}
