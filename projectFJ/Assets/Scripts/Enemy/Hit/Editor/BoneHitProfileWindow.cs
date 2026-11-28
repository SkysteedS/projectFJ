using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

/// <summary>
/// 骨骼命中体积编辑器：
/// - 通过 Animator.GetBoneTransform(HumanBodyBones) 把非标准 FBX 骨映射到标准 Avatar 槽位；
/// - 在骨骼局部空间编辑 Capsule / Sphere；
/// - 一根骨允许挂多个形状，用于大头、毛绒圈、裙摆等异形部位；
/// - 保存为 BoneHitProfileAsset。
/// </summary>
public sealed class BoneHitProfileWindow : EditorWindow
{
    const string PreviewName = "~BoneHitProfilePreview";

    struct AvatarBoneBinding
    {
        public HumanBodyBones slot;
        public string humanName;
        public string actualBoneName;
        public Transform bone;
    }

    BoneHitProfileAsset profile;
    GameObject prefab;
    GameObject preview;
    Animator previewAnimator;
    SkinnedMeshRenderer previewSmr;

    [Header("动态预览")]
    [SerializeField] private RuntimeAnimatorController previewController;
    [SerializeField] private bool animatePreview = true;
    [SerializeField] private float previewSpeed = 1f;
    [SerializeField] private int previewLayer;
    [SerializeField] private int previewStateIndex;

    Vector2 scroll;
    int selectedBoneIndex;
    bool drawAllBones = true;
    bool showOnlyMappedBones;
    bool showOnlyWithShapes;
    bool showBindingDetails;
    bool showAvatarMapping = true;
    string outputFolder = "Assets/Scripts/Enemy/Hit/Data";
    string report = "";
    readonly List<AvatarBoneBinding> avatarBindings = new List<AvatarBoneBinding>();
    readonly Dictionary<HumanBodyBones, AvatarBoneBinding> bindingBySlot =
        new Dictionary<HumanBodyBones, AvatarBoneBinding>();
    readonly List<string> previewStateNames = new List<string>();
    double lastEditorTime;

    [MenuItem("CustomTool/Enemy/烘焙工具/骨骼命中体积 Profile", priority = 112)]
    public static void Open()
    {
        var w = GetWindow<BoneHitProfileWindow>("骨骼命中体积");
        w.minSize = new Vector2(640f, 560f);
    }

    void OnEnable()
    {
        SceneView.duringSceneGui += OnSceneGUI;
        EditorApplication.update += OnEditorUpdate;
        lastEditorTime = EditorApplication.timeSinceStartup;
    }

    void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        EditorApplication.update -= OnEditorUpdate;
        DestroyPreview();
    }

    void OnEditorUpdate()
    {
        double now = EditorApplication.timeSinceStartup;
        float dt = (float)(now - lastEditorTime);
        lastEditorTime = now;

        if (!animatePreview || previewAnimator == null || Application.isPlaying ||
            previewAnimator.runtimeAnimatorController == null)
            return;

        previewAnimator.Update(Mathf.Clamp(dt, 0f, 0.1f) * previewSpeed);
        SceneView.RepaintAll();
    }

    void OnGUI()
    {
        EditorGUILayout.LabelField("骨骼命中体积烘焙", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "骨骼一律按标准 HumanBodyBones 槽位映射；不按 FBX 骨名猜。\n" +
            "形状保存在骨骼局部空间，A 档读当前 Animator，B 档采样移动表时同样可用。\n" +
            "一根骨可添加多个 Capsule / Sphere，用于头部毛绒圈、异形躯干等。\n" +
            "动态预览区可指定 Monster.controller 并播放选中状态，Gizmo 会实时跟随骨骼。",
            MessageType.Info);

        EditorGUILayout.Space();
        var newProfile = (BoneHitProfileAsset)EditorGUILayout.ObjectField(
            "命中 Profile", profile, typeof(BoneHitProfileAsset), false);
        var newPrefab = (GameObject)EditorGUILayout.ObjectField(
            "模型 Prefab", prefab, typeof(GameObject), false);
        var newController = (RuntimeAnimatorController)EditorGUILayout.ObjectField(
            "预览 Controller", previewController, typeof(RuntimeAnimatorController), false);

        if (newProfile != profile)
        {
            profile = newProfile;
            if (profile && !prefab) prefab = profile.sourcePrefab;
            if (profile) EnsureEntries();
        }
        if (newPrefab != prefab)
        {
            prefab = newPrefab;
            RebuildPreview();
            SceneView.RepaintAll();
        }
        if (newController != previewController)
        {
            previewController = newController;
            RebuildPreview();
            SceneView.RepaintAll();
        }

        if (profile && prefab == null && profile.sourcePrefab)
            prefab = profile.sourcePrefab;

        EditorGUILayout.Space(4f);
        EditorGUILayout.LabelField("动态预览", EditorStyles.boldLabel);
        using (new EditorGUILayout.HorizontalScope())
        {
            animatePreview = EditorGUILayout.ToggleLeft("播放动画", animatePreview);
            previewSpeed = EditorGUILayout.Slider("速度", previewSpeed, 0f, 2f);
            previewLayer = EditorGUILayout.IntField("Layer", previewLayer);
        }
        if (previewStateNames.Count > 0)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                previewStateIndex = EditorGUILayout.Popup(
                    "预览状态", Mathf.Clamp(previewStateIndex, 0, previewStateNames.Count - 1),
                    previewStateNames.ToArray());
                if (GUILayout.Button("播放", GUILayout.Width(60f)))
                    PlayPreviewState();
            }
        }
        else if (previewController == null)
        {
            EditorGUILayout.HelpBox("未指定 Controller：当前只能看绑定姿态。指定 Monster.controller 后可动态预览。", MessageType.None);
        }
        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("重置到绑定姿态"))
            {
                if (previewAnimator)
                {
                    previewAnimator.Rebind();
                    previewAnimator.Update(0f);
                    SceneView.RepaintAll();
                }
            }
            if (GUILayout.Button("立即播放选中状态"))
                PlayPreviewState();
        }

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("创建 Profile 资产"))
                CreateProfileAsset();
            if (GUILayout.Button("刷新预览"))
            {
                RebuildPreview();
                SceneView.RepaintAll();
            }
            if (GUILayout.Button("核心 12 骨恢复默认"))
                ResetAllDefault();
            if (GUILayout.Button("保存"))
                SaveProfile();
        }

        drawAllBones = EditorGUILayout.ToggleLeft("Scene 视图显示所有骨形状", drawAllBones);
        using (new EditorGUILayout.HorizontalScope())
        {
            showOnlyMappedBones = EditorGUILayout.ToggleLeft("只显示已映射骨", showOnlyMappedBones);
            showOnlyWithShapes = EditorGUILayout.ToggleLeft("只显示有形状的骨", showOnlyWithShapes);
            showBindingDetails = EditorGUILayout.ToggleLeft("显示内部绑定名", showBindingDetails);
        }
        if (profile == null)
        {
            EditorGUILayout.HelpBox("先创建或指定一个 BoneHitProfileAsset。", MessageType.Warning);
            return;
        }

        EnsureEntries();
        EnsurePreview();

        if (!string.IsNullOrEmpty(report))
            EditorGUILayout.HelpBox(report, MessageType.None);

        showAvatarMapping = EditorGUILayout.Foldout(
            showAvatarMapping,
            "Avatar 标准槽位 → 实际骨骼（内部映射）",
            true);
        if (showAvatarMapping)
        {
            using (new EditorGUI.IndentLevelScope())
            {
                for (int i = 0; i < avatarBindings.Count; i++)
                {
                    AvatarBoneBinding binding = avatarBindings[i];
                    EditorGUILayout.LabelField(
                        binding.slot.ToString(),
                        binding.actualBoneName +
                        (binding.humanName != binding.slot.ToString()
                            ? $"（humanName: {binding.humanName}）"
                            : ""));
                }
            }
        }

        scroll = EditorGUILayout.BeginScrollView(scroll);
        for (int i = 0; i < BoneHitProfileAsset.AvatarBones.Length; i++)
        {
            HumanBodyBones slot = BoneHitProfileAsset.AvatarBones[i];
            BoneHitEntry entry = profile.GetOrCreateEntry(slot);
            Transform bone = GetBone(slot);
            string boneName = bone ? bone.name : "（Avatar 未映射）";
            if (showOnlyMappedBones && !bone) continue;
            if (showOnlyWithShapes && (entry.shapes == null || entry.shapes.Count == 0)) continue;

            bool selected = i == selectedBoneIndex;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(selected ? "●" : "○", GUILayout.Width(24f)))
                {
                    selectedBoneIndex = i;
                    SceneView.RepaintAll();
                }
                EditorGUILayout.LabelField(
                    showBindingDetails ? $"{slot}  →  {boneName}" : slot.ToString(),
                    EditorStyles.boldLabel);
                if (!bone)
                    EditorGUILayout.LabelField("⚠ 未映射", GUILayout.Width(70f));
            }

            if (GUILayout.Button("恢复此骨默认形状"))
                ResetBoneDefault(entry, bone);

            DrawShapeList(entry, bone, slot);
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(3f);
        }
        EditorGUILayout.EndScrollView();
    }

    void DrawShapeList(BoneHitEntry entry, Transform bone, HumanBodyBones slot)
    {
        if (entry.shapes == null) entry.shapes = new List<BoneHitShape>();

        for (int s = 0; s < entry.shapes.Count; s++)
        {
            BoneHitShape shape = entry.shapes[s];
            EditorGUI.BeginChangeCheck();
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    shape.enabled = EditorGUILayout.ToggleLeft("启用", shape.enabled, GUILayout.Width(55f));
                    shape.kind = (BoneHitShapeKind)EditorGUILayout.EnumPopup(shape.kind, GUILayout.Width(90f));
                    shape.radius = EditorGUILayout.FloatField("半径", shape.radius);
                }

                shape.localStart = EditorGUILayout.Vector3Field("局部起点/球心", shape.localStart);
                if (shape.kind == BoneHitShapeKind.Capsule)
                    shape.localEnd = EditorGUILayout.Vector3Field("局部终点", shape.localEnd);

                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("选中骨并显示 Gizmo"))
                    {
                        selectedBoneIndex = IndexOfBone(slot);
                        SceneView.RepaintAll();
                    }
                    if (GUILayout.Button("删除形状", GUILayout.Width(90f)))
                    {
                        Undo.RecordObject(profile, "Delete Bone Hit Shape");
                        entry.shapes.RemoveAt(s);
                        MarkDirty();
                        break;
                    }
                }
            }

            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(profile, "Edit Bone Hit Shape");
                entry.shapes[s] = shape;
                MarkDirty();
                SceneView.RepaintAll();
            }
        }

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("+ Capsule"))
            {
                Undo.RecordObject(profile, "Add Bone Hit Capsule");
                entry.shapes.Add(CreateDefaultShape(slot, bone, BoneHitShapeKind.Capsule));
                MarkDirty();
                SceneView.RepaintAll();
            }
            if (GUILayout.Button("+ Sphere"))
            {
                Undo.RecordObject(profile, "Add Bone Hit Sphere");
                entry.shapes.Add(CreateDefaultShape(slot, bone, BoneHitShapeKind.Sphere));
                MarkDirty();
                SceneView.RepaintAll();
            }
        }
    }

    void CreateProfileAsset()
    {
        if (prefab == null)
        {
            report = "先指定模型 Prefab。";
            return;
        }

        EnsurePreview();
        if (previewAnimator == null || !previewAnimator.avatar || !previewAnimator.isHuman)
        {
            report = "Prefab 没有可用的 Humanoid Avatar，无法按标准槽位烘焙。";
            return;
        }

        string path = EditorUtility.SaveFilePanelInProject(
            "创建骨骼命中体积 Profile",
            "BoneHit_" + prefab.name,
            "asset",
            "保存 BoneHitProfileAsset",
            outputFolder);
        if (string.IsNullOrEmpty(path)) return;

        BoneHitProfileAsset asset = CreateInstance<BoneHitProfileAsset>();
        asset.sourcePrefab = prefab;
        asset.sourceAvatarName = previewAnimator && previewAnimator.avatar
            ? previewAnimator.avatar.name
            : null;
        asset.version = BoneHitProfileAsset.CurrentVersion;
        asset.EnsureEntries();
        AssetDatabase.CreateAsset(asset, path);
        profile = asset;
        ResetAllDefault();
        EditorUtility.SetDirty(profile);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        report = "已创建：" + path;
    }

    void SaveProfile()
    {
        if (profile == null) return;
        if (profile.Validate(out string error))
        {
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            report = "已保存并通过校验。";
        }
        else
        {
            report = "保存失败：" + error;
        }
    }

    void EnsureEntries()
    {
        if (profile == null) return;
        int before = profile.bones != null ? profile.bones.Count : 0;
        profile.EnsureEntries();
        if ((profile.bones != null ? profile.bones.Count : 0) != before)
            EditorUtility.SetDirty(profile);
    }

    void ResetAllDefault()
    {
        if (profile == null) return;
        EnsurePreview();
        if (previewAnimator == null)
        {
            report = "没有可用的预览 Animator，无法按标准槽位生成默认形状。";
            return;
        }

        // 默认骨段必须按参考绑定姿态生成，不能受当前预览动画影响。
        previewAnimator.Rebind();
        previewAnimator.Update(0f);
        Undo.RecordObject(profile, "Reset All Bone Hit Shapes");
        for (int i = 0; i < BoneHitProfileAsset.ForceBones.Length; i++)
        {
            HumanBodyBones slot = BoneHitProfileAsset.ForceBones[i];
            BoneHitEntry entry = profile.GetOrCreateEntry(slot);
            if (entry.shapes == null) entry.shapes = new List<BoneHitShape>();
            entry.shapes.Clear();
            entry.shapes.Add(CreateDefaultShape(slot, GetBone(slot), BoneHitShapeKind.Capsule));
        }
        MarkDirty();
        report = "已按标准 Avatar 骨段生成默认形状，请手动调整毛绒圈/异形部位。";
        SceneView.RepaintAll();
    }

    void ResetBoneDefault(BoneHitEntry entry, Transform bone)
    {
        if (profile == null || entry == null) return;
        if (previewAnimator != null)
        {
            previewAnimator.Rebind();
            previewAnimator.Update(0f);
        }
        Undo.RecordObject(profile, "Reset Bone Hit Shape");
        if (entry.shapes == null) entry.shapes = new List<BoneHitShape>();
        entry.shapes.Clear();
        entry.shapes.Add(CreateDefaultShape(entry.bone, bone, BoneHitShapeKind.Capsule));
        MarkDirty();
        SceneView.RepaintAll();
    }

    BoneHitShape CreateDefaultShape(HumanBodyBones slot, Transform bone, BoneHitShapeKind kind)
    {
        float radius = BoneHitProfileAsset.DefaultRadius(slot);
        if (kind == BoneHitShapeKind.Sphere || slot == HumanBodyBones.Head)
        {
            return new BoneHitShape
            {
                enabled = true,
                kind = BoneHitShapeKind.Sphere,
                localStart = Vector3.zero,
                localEnd = Vector3.zero,
                radius = radius,
            };
        }

        Vector3 end = Vector3.up * 0.1f;
        HumanBodyBones childSlot = NextSlot(slot);
        Transform child = childSlot == HumanBodyBones.LastBone ? null : GetBone(childSlot);
        if (bone && child == null)
            child = bone.childCount > 0 ? bone.GetChild(0) : null;
        if (bone && child)
            end = bone.InverseTransformPoint(child.position);
        if (end.sqrMagnitude < 1e-6f) end = Vector3.up * 0.1f;

        return new BoneHitShape
        {
            enabled = true,
            kind = BoneHitShapeKind.Capsule,
            localStart = Vector3.zero,
            localEnd = end,
            radius = radius,
        };
    }

    void EnsurePreview()
    {
        if (preview != null || prefab == null) return;
        RebuildPreview();
    }

    void RebuildPreview()
    {
        DestroyPreview();
        if (prefab == null) return;

        preview = Instantiate(prefab);
        preview.name = PreviewName;
        preview.hideFlags = HideFlags.HideAndDontSave;
        preview.transform.position = Vector3.zero;
        previewAnimator = preview.GetComponentInChildren<Animator>(true);
        previewSmr = preview.GetComponentInChildren<SkinnedMeshRenderer>(true);

        if (previewAnimator)
        {
            if (previewController)
                previewAnimator.runtimeAnimatorController = previewController;
            else
                previewController = previewAnimator.runtimeAnimatorController;

            previewAnimator.enabled = true;
            previewAnimator.applyRootMotion = false;
            previewAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            previewAnimator.updateMode = AnimatorUpdateMode.Normal;
            // 预览只消费骨骼姿态：Hit 等 clip 上的 AnimationEvent 没有业务接收方，
            // 关闭事件派发，避免每次都刷 "has no receiver"。
            previewAnimator.fireEvents = false;
            if (previewAnimator.avatar && previewAnimator.isHuman)
                previewAnimator.Rebind();
            previewAnimator.fireEvents = false;
            previewAnimator.Update(0f);
        }
        BuildAvatarBindings();
        RefreshPreviewStateNames();
    }

    void DestroyPreview()
    {
        if (preview != null)
            DestroyImmediate(preview);
        preview = null;
        previewAnimator = null;
        previewSmr = null;
        avatarBindings.Clear();
        bindingBySlot.Clear();
    }

    Transform GetBone(HumanBodyBones slot)
    {
        if (bindingBySlot.TryGetValue(slot, out AvatarBoneBinding binding) && binding.bone)
            return binding.bone;
        if (previewAnimator == null || !previewAnimator.avatar || !previewAnimator.isHuman)
            return null;
        return previewAnimator.GetBoneTransform(slot);
    }

    void BuildAvatarBindings()
    {
        avatarBindings.Clear();
        bindingBySlot.Clear();
        if (previewAnimator == null || !previewAnimator.avatar || !previewAnimator.isHuman)
            return;

        HumanDescription description = previewAnimator.avatar.humanDescription;
        if (description.human != null)
        {
            for (int i = 0; i < description.human.Length; i++)
            {
                HumanBone human = description.human[i];
                if (!System.Enum.TryParse(human.humanName, out HumanBodyBones slot))
                    continue;
                Transform bone = previewAnimator.GetBoneTransform(slot);
                if (bone == null) continue;
                AddBinding(slot, human.humanName, human.boneName, bone);
            }
        }

        // humanDescription 只列显式映射槽位；其余槽位也尝试解析，
        // 工具仍然显示完整标准骨架，并明确标出未映射项。
        for (int i = 0; i < BoneHitProfileAsset.AvatarBones.Length; i++)
        {
            HumanBodyBones slot = BoneHitProfileAsset.AvatarBones[i];
            if (bindingBySlot.ContainsKey(slot)) continue;
            Transform bone = previewAnimator.GetBoneTransform(slot);
            if (bone != null) AddBinding(slot, slot.ToString(), bone.name, bone);
        }
    }

    void AddBinding(HumanBodyBones slot, string humanName, string actualBoneName, Transform bone)
    {
        var binding = new AvatarBoneBinding
        {
            slot = slot,
            humanName = humanName,
            actualBoneName = actualBoneName,
            bone = bone,
        };
        avatarBindings.Add(binding);
        bindingBySlot[slot] = binding;
    }

    void RefreshPreviewStateNames()
    {
        previewStateNames.Clear();
        var controller = previewAnimator != null
            ? previewAnimator.runtimeAnimatorController as AnimatorController
            : null;
        if (controller != null)
        {
            AnimatorControllerLayer[] layers = controller.layers;
            for (int i = 0; i < layers.Length; i++)
                CollectStateNames(layers[i].stateMachine);
        }
        if (previewStateNames.Count > 0)
            previewStateIndex = Mathf.Clamp(previewStateIndex, 0, previewStateNames.Count - 1);
    }

    void CollectStateNames(AnimatorStateMachine stateMachine)
    {
        if (stateMachine == null) return;
        ChildAnimatorState[] states = stateMachine.states;
        for (int i = 0; i < states.Length; i++)
        {
            string name = states[i].state != null ? states[i].state.name : null;
            if (!string.IsNullOrEmpty(name) && !previewStateNames.Contains(name))
                previewStateNames.Add(name);
        }

        ChildAnimatorStateMachine[] children = stateMachine.stateMachines;
        for (int i = 0; i < children.Length; i++)
            CollectStateNames(children[i].stateMachine);
    }

    void PlayPreviewState()
    {
        if (previewAnimator == null || previewStateNames.Count == 0) return;
        previewStateIndex = Mathf.Clamp(previewStateIndex, 0, previewStateNames.Count - 1);
        previewAnimator.Play(previewStateNames[previewStateIndex], previewLayer, 0f);
        previewAnimator.Update(0f);
        SceneView.RepaintAll();
    }

    int IndexOfBone(HumanBodyBones slot)
    {
        for (int i = 0; i < BoneHitProfileAsset.AvatarBones.Length; i++)
            if (BoneHitProfileAsset.AvatarBones[i] == slot) return i;
        return 0;
    }

    static HumanBodyBones NextSlot(HumanBodyBones slot)
    {
        return slot switch
        {
            HumanBodyBones.Hips => HumanBodyBones.Spine,
            HumanBodyBones.Spine => HumanBodyBones.Chest,
            HumanBodyBones.Chest => HumanBodyBones.Neck,
            HumanBodyBones.Head => HumanBodyBones.LastBone,
            HumanBodyBones.LeftUpperArm => HumanBodyBones.LeftLowerArm,
            HumanBodyBones.LeftLowerArm => HumanBodyBones.LeftHand,
            HumanBodyBones.RightUpperArm => HumanBodyBones.RightLowerArm,
            HumanBodyBones.RightLowerArm => HumanBodyBones.RightHand,
            HumanBodyBones.LeftUpperLeg => HumanBodyBones.LeftLowerLeg,
            HumanBodyBones.LeftLowerLeg => HumanBodyBones.LeftFoot,
            HumanBodyBones.RightUpperLeg => HumanBodyBones.RightLowerLeg,
            HumanBodyBones.RightLowerLeg => HumanBodyBones.RightFoot,
            _ => HumanBodyBones.LastBone,
        };
    }

    void MarkDirty()
    {
        if (profile == null) return;
        EditorUtility.SetDirty(profile);
    }

    // ── Scene 视图 ─────────────────────────────────────────────

    void OnSceneGUI(SceneView sceneView)
    {
        if (profile == null || previewAnimator == null) return;
        EnsureEntries();

        for (int i = 0; i < BoneHitProfileAsset.AvatarBones.Length; i++)
        {
            HumanBodyBones slot = BoneHitProfileAsset.AvatarBones[i];
            if (!drawAllBones && i != selectedBoneIndex) continue;
            if (!profile.TryGetEntry(slot, out BoneHitEntry entry) || entry.shapes == null) continue;

            Transform bone = GetBone(slot);
            if (!bone) continue;

            bool selected = i == selectedBoneIndex;
            Color color = selected ? new Color(1f, 0.8f, 0.2f, 0.95f) : new Color(0.2f, 0.8f, 1f, 0.35f);
            Handles.color = color;

            for (int s = 0; s < entry.shapes.Count; s++)
            {
                BoneHitShape shape = entry.shapes[s];
                if (!shape.enabled) continue;
                DrawShape(sceneView, bone, shape, selected, entry.bone, s);
            }
        }
    }

    void DrawShape(SceneView sceneView, Transform bone, BoneHitShape shape,
                   bool selected, HumanBodyBones slot, int shapeIndex)
    {
        Vector3 scale = bone.lossyScale;
        float scaleMax = Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
        if (scaleMax <= 1e-5f) scaleMax = 1f;

        Vector3 start = bone.TransformPoint(shape.localStart);
        Vector3 end = bone.TransformPoint(shape.localEnd);
        float radius = shape.radius * scaleMax;
        Vector3 center = shape.kind == BoneHitShapeKind.Capsule ? (start + end) * 0.5f : start;

        Handles.color = selected ? new Color(1f, 0.75f, 0.15f, 0.95f) : new Color(0.2f, 0.8f, 1f, 0.35f);
        if (shape.kind == BoneHitShapeKind.Capsule)
            DrawWireCapsule(start, end, radius);
        else
            DrawWireSphere(start, radius);

        if (!selected) return;

        // 端点 / 中心 / 半径手柄
        Vector3 newStart = Handles.PositionHandle(start, bone.rotation);
        if (newStart != start)
        {
            Undo.RecordObject(profile, "Move Bone Hit Shape");
            shape.localStart = bone.InverseTransformPoint(newStart);
            WriteShape(slot, shapeIndex, shape);
        }

        if (shape.kind == BoneHitShapeKind.Capsule)
        {
            Vector3 newEnd = Handles.PositionHandle(end, bone.rotation);
            if (newEnd != end)
            {
                Undo.RecordObject(profile, "Move Bone Hit Shape");
                shape.localEnd = bone.InverseTransformPoint(newEnd);
                WriteShape(slot, shapeIndex, shape);
            }
        }

        float newRadius = Handles.RadiusHandle(bone.rotation, center, radius);
        if (Mathf.Abs(newRadius - radius) > 1e-5f)
        {
            Undo.RecordObject(profile, "Resize Bone Hit Shape");
            shape.radius = newRadius / scaleMax;
            WriteShape(slot, shapeIndex, shape);
        }

        Handles.Label(center + Vector3.up * (radius + 0.05f), $"{slot}\n{shape.kind}");
    }

    void WriteShape(HumanBodyBones slot, int index, BoneHitShape shape)
    {
        if (profile == null || !profile.TryGetEntry(slot, out BoneHitEntry entry) ||
            entry.shapes == null || index < 0 || index >= entry.shapes.Count) return;
        entry.shapes[index] = shape;
        MarkDirty();
        SceneView.RepaintAll();
    }

    static void DrawWireCapsule(Vector3 a, Vector3 b, float radius)
    {
        Vector3 dir = b - a;
        Vector3 axis = dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.up;
        Vector3 up = Mathf.Abs(Vector3.Dot(axis, Vector3.up)) > 0.98f ? Vector3.forward : Vector3.up;
        Quaternion q = Quaternion.LookRotation(axis, up);
        Vector3 right = q * Vector3.right;
        Vector3 up2 = q * Vector3.up;

        Handles.DrawWireDisc(a, axis, radius);
        Handles.DrawWireDisc(b, axis, radius);
        Handles.DrawLine(a + right * radius, b + right * radius);
        Handles.DrawLine(a - right * radius, b - right * radius);
        Handles.DrawLine(a + up2 * radius, b + up2 * radius);
        Handles.DrawLine(a - up2 * radius, b - up2 * radius);
    }

    static void DrawWireSphere(Vector3 center, float radius)
    {
        Handles.DrawWireDisc(center, Vector3.up, radius);
        Handles.DrawWireDisc(center, Vector3.right, radius);
        Handles.DrawWireDisc(center, Vector3.forward, radius);
    }
}
