using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace RagDoll.EditorTools
{
    /// <summary>
    /// 唯一功能：**造结构** —— 在角色实例身上建出 `Muscles` 层级，每根骨一个
    /// <see cref="Rigidbody"/> + <see cref="ConfigurableJoint"/>。
    ///
    /// <para><b>它不设任何参数值。</b> 质量、转动惯量、质心、阻尼、限位、驱动、坐标系……
    /// 全部在场景实例的组件上直接调。构建脚本里出现"参数值"就是职责错位。</para>
    ///
    /// <para>骨骼定位走 <see cref="Animator.GetBoneTransform"/>（Avatar 的 humanoid 映射），
    /// **不按名字猜** —— FBX 里骨骼的真实名字和 Unity 的槽位名通常不是一回事。</para>
    /// </summary>
    public class BuildRagdollWindow : EditorWindow
    {
        [Header("日志")]
        [SerializeField, Tooltip("启用本窗口的全部日志（含警告与错误）；默认关闭。")]
        private bool enableLogs = false;

        #region 配置与窗口状态

        const string MusclesRootName = "Muscles";

        [SerializeField] GameObject target;
        [SerializeField] string status = "";
        [SerializeField] MessageType statusType = MessageType.None;
        [SerializeField] bool showMap = false;

        Vector2 scroll;

        #endregion

        #region 菜单入口

        [MenuItem("CustomTool/RagDoll/构建布娃娃", priority = 200)]
        static void Open()
        {
            var w = GetWindow<BuildRagdollWindow>("Build Ragdoll");
            w.minSize = new Vector2(430f, 420f);
            if (!w.target) w.target = Selection.activeGameObject;
            w.Show();
        }

        #endregion

        #region GUI（目标 / 自检 / 骨映射 / Build）

        // ─────────────────────────────────────────────────────────────
        void OnGUI()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("目标", EditorStyles.boldLabel);

            var picked = (GameObject)EditorGUILayout.ObjectField("角色实例（拖进来）", target, typeof(GameObject), true);
            if (picked != target) { target = picked; status = ""; }

            // ── 自检 ──
            var animator = target ? target.GetComponentInChildren<Animator>() : null;
            string block;
            MessageType blockType;
            var resolved = new Transform[Bones.Length];
            var missing = new List<string>();

            if (!target)
            {
                block = "把一个角色实例从 Hierarchy 拖到上面的字段里。";
                blockType = MessageType.Info;
            }
            else if (!animator)
            {
                block = $"\"{target.name}\" 下面没有 Animator —— 要靠它的 Avatar 做骨骼映射。";
                blockType = MessageType.Error;
            }
            else if (!animator.avatar || !animator.avatar.isHuman)
            {
                block = "这个 Animator 没有 humanoid Avatar（或者不是 Humanoid 导入）。\n" +
                        "把它在 Import Settings 里设成 Humanoid 再回来。";
                blockType = MessageType.Error;
            }
            else
            {
                blockType = MessageType.Info;
                for (int i = 0; i < Bones.Length; i++)
                {
                    resolved[i] = GetBone(animator, Bones[i].bone);
                    if (!resolved[i]) missing.Add(Bones[i].bone.ToString());
                }
                block = missing.Count == 0
                    ? "骨架就绪：12 根骨全部由 Avatar 映射解析到了。"
                    : $"Avatar 里没有映射这几根骨（{missing.Count} 个槽位）：\n  {string.Join("、", missing)}";
                if (missing.Count > 0) blockType = MessageType.Error;
            }

            bool ready = target && animator && animator.avatar && animator.avatar.isHuman && missing.Count == 0;

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(!ready))
                if (GUILayout.Button("Build", GUILayout.Height(30))) DoBuild(animator, resolved);

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(block, blockType);

            if (ready)
            {
                showMap = EditorGUILayout.Foldout(showMap, "看一下 Avatar 映射到了哪些骨（核对用）");
                if (showMap)
                {
                    scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.MaxHeight(150f));
                    for (int i = 0; i < Bones.Length; i++)
                        EditorGUILayout.LabelField(Bones[i].bone.ToString(), resolved[i] ? resolved[i].name : "—");
                    EditorGUILayout.EndScrollView();
                }
            }

            if (!string.IsNullOrEmpty(status))
            {
                EditorGUILayout.Space();
                EditorGUILayout.LabelField("上次结果", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(status, statusType);
            }

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "只造结构：Muscles 层级 + 每根骨一个 Rigidbody + ConfigurableJoint。\n\n" +
                "它设的仅有：\n" +
                "  · 各骨的父子关系与静置位姿（从 Target 骨复制）\n" +
                "  · Rigidbody.mass（骨表里那个数）\n" +
                "  · 关节的 connectedBody / anchor / connectedAnchor —— 连接关系本身\n\n" +
                "**其余一切参数都不设**，全部在场景实例的组件上直接调：\n" +
                "转动惯量、质心、drag/angularDrag、useGravity、isKinematic、\n" +
                "axis/secondaryAxis、角限位、slerpDrive……",
                MessageType.None);
        }

        #endregion

        #region 骨定位（Avatar 槽位 → 骨，不猜名字）

        // ─────────────────────────────────────────────────────────────
        static Transform GetBone(Animator animator, HumanBodyBones slot)
        {
            var t = animator.GetBoneTransform(slot);
            if (t) return t;

            var avatar = animator.avatar;
            if (avatar && avatar.isHuman)
            {
                string want = slot.ToString();
                foreach (var h in avatar.humanDescription.human)
                    if (h.humanName == want && !string.IsNullOrEmpty(h.boneName))
                        return FindDeep(animator.transform, h.boneName);
            }
            return null;
        }

        #endregion

        #region 构建（12 刚体 + 11 关节，零碰撞体）

        // ─────────────────────────────────────────────────────────────
        void DoBuild(Animator animator, Transform[] resolved)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                status = "正在 Play 模式。布娃娃骨架是场景资产，先停止 Play 再 Build。";
                statusType = MessageType.Error;
                return;
            }

            int n = Bones.Length;

            var parentIdx = new int[n];
            for (int i = 0; i < n; i++)
            {
                parentIdx[i] = -1;
                if (!Bones[i].parent.HasValue) continue;
                parentIdx[i] = Array.FindIndex(Bones, b => b.bone == Bones[i].parent.Value);
                if (parentIdx[i] < 0 || parentIdx[i] >= i)
                {
                    status = $"{Bones[i].bone} 的父槽位 \"{Bones[i].parent}\" 有问题（不在表里或排在后面）。";
                    statusType = MessageType.Error;
                    return;
                }
            }

            Undo.RegisterFullObjectHierarchyUndo(target, "Build Ragdoll");

            var old = target.transform.Find(MusclesRootName);
            if (old) Undo.DestroyObjectImmediate(old.gameObject);

            var musclesRoot = new GameObject(MusclesRootName);
            Undo.RegisterCreatedObjectUndo(musclesRoot, "Build Ragdoll");
            musclesRoot.transform.SetParent(target.transform, false);

            var gos = new GameObject[n];
            var rbs = new Rigidbody[n];
            int jointCount = 0;

            // ── 层级 ──
            // 表里的父子关系可能跳过中间的骨（Head 的父槽位是 Chest，实际父级是 Neck），
            // 所以一律用世界空间换算，不能直接抄 localPosition / localRotation
            for (int i = 0; i < n; i++)
            {
                var go = new GameObject(Bones[i].bone.ToString());
                go.transform.SetParent(parentIdx[i] < 0 ? musclesRoot.transform : gos[parentIdx[i]].transform, false);
                go.transform.localScale = Vector3.one;

                var tp = parentIdx[i] < 0 ? animator.transform : resolved[parentIdx[i]];
                go.transform.localPosition = tp.InverseTransformPoint(resolved[i].position);
                go.transform.localRotation = Quaternion.Inverse(tp.rotation) * resolved[i].rotation;
                gos[i] = go;
            }

            // ── 组件 ──
            for (int i = 0; i < n; i++)
            {
                var go = gos[i];

                var rb = go.AddComponent<Rigidbody>();
                rb.mass = Bones[i].mass;        // 骨表里唯一带进来的数值
                rbs[i] = rb;

                if (parentIdx[i] < 0) continue;

                // 关节只给连接关系。其余字段保持 AddComponent 的默认值，
                // 由使用者在 Inspector 里自己配
                var j = go.AddComponent<ConfigurableJoint>();
                j.connectedBody = rbs[parentIdx[i]];
                j.autoConfigureConnectedAnchor = false;
                j.anchor = Vector3.zero;
                j.connectedAnchor = go.transform.localPosition;
                jointCount++;
            }

            EditorUtility.SetDirty(target);
            UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(target.scene);

            Selection.activeGameObject = musclesRoot;
            EditorGUIUtility.PingObject(musclesRoot);

            status = $"建好了：{n} 刚体 + {jointCount} 关节。\n" +
                     $"Muscles 层级在 {target.name} 下面。参数全部是默认值，在 Inspector 里自己配。";
            statusType = MessageType.Info;
            if (enableLogs) Debug.Log($"[Ragdoll] {status}", musclesRoot);
        }

        static Transform FindDeep(Transform root, string name)
        {
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var r = FindDeep(root.GetChild(i), name);
                if (r) return r;
            }
            return null;
        }

        #endregion

        #region 骨表（只有结构：骨名 / 父子 / 质量）

        // ─────────────────────────────────────────────────────────────
        //  骨表 —— 只有**结构**：骨名、父子关系、质量。
        //  没有限位、没有驱动、没有坐标系、没有惯量 —— 那些都不是构建的事。
        // ─────────────────────────────────────────────────────────────
        class BoneDef
        {
            public HumanBodyBones  bone;
            public HumanBodyBones? parent;   // null = 根刚体
            public float mass;

            public BoneDef(HumanBodyBones b, HumanBodyBones? p, float m)
            { bone = b; parent = p; mass = m; }
        }

        static readonly BoneDef[] Bones =
        {
            new BoneDef(HumanBodyBones.Hips,          null,                          4.0f),
            new BoneDef(HumanBodyBones.Spine,         HumanBodyBones.Hips,           2.5f),
            new BoneDef(HumanBodyBones.Chest,         HumanBodyBones.Spine,          2.5f),
            new BoneDef(HumanBodyBones.Head,          HumanBodyBones.Chest,          2.5f),
            new BoneDef(HumanBodyBones.LeftUpperArm,  HumanBodyBones.Chest,          0.8f),
            new BoneDef(HumanBodyBones.LeftLowerArm,  HumanBodyBones.LeftUpperArm,   0.6f),
            new BoneDef(HumanBodyBones.RightUpperArm, HumanBodyBones.Chest,          0.8f),
            new BoneDef(HumanBodyBones.RightLowerArm, HumanBodyBones.RightUpperArm,  0.6f),
            new BoneDef(HumanBodyBones.LeftUpperLeg,  HumanBodyBones.Hips,           1.6f),
            new BoneDef(HumanBodyBones.LeftLowerLeg,  HumanBodyBones.LeftUpperLeg,   1.2f),
            new BoneDef(HumanBodyBones.RightUpperLeg, HumanBodyBones.Hips,           1.6f),
            new BoneDef(HumanBodyBones.RightLowerLeg, HumanBodyBones.RightUpperLeg,  1.2f),
        };

        #endregion
    }
}
