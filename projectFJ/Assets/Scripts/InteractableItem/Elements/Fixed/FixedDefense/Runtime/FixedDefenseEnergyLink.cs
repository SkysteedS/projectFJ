using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// 机枪塔与中继器之间的运行时充能连线。
///
/// - 只读取 <see cref="FixedDefenseWork.EnergyRepeater"/>，不参与能源状态判断；
/// - 配置了中继器后，在 Unready / Ready / Working 全阶段持续显示；
/// - 未配置或引用失效时隐藏；
/// - 运行时创建独立 LineRenderer 与 Material，不修改共享材质资产。
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(FixedDefenseWork))]
[AddComponentMenu("Interactable/Fixed Defense/Energy Link")]
public sealed class FixedDefenseEnergyLink : MonoBehaviour
{
    [Header("引用")]
    [SerializeField] private FixedDefenseWork defenseWork;

    [Tooltip("连线起点；留空时使用机枪塔根节点")]
    [SerializeField] private Transform lineOrigin;

    [Header("表现")]
    [Tooltip("可选模板材质；留空时使用 URP Unlit / Sprites Default 兜底")]
    [SerializeField] private Material sourceMaterial;

    [SerializeField] private Color color = new Color(0.7f, 0.9f, 1f, 1f);
    [Min(0.001f)] [SerializeField] private float width = 0.04f;

    private GameObject lineObject;
    private LineRenderer lineRenderer;
    private Material runtimeMaterial;

    private void Awake()
    {
        if (defenseWork == null)
            defenseWork = GetComponent<FixedDefenseWork>();

        BuildLine();
    }

    private void LateUpdate()
    {
        if (lineRenderer == null || defenseWork == null)
            return;

        EnergyRepeaterWork repeater = defenseWork.EnergyRepeater;
        bool visible = defenseWork.HasEnergyConnection && repeater != null;
        lineRenderer.enabled = visible;
        if (!visible)
            return;

        Transform start = lineOrigin != null ? lineOrigin : transform;
        lineRenderer.SetPosition(0, start.position);
        lineRenderer.SetPosition(1, repeater.transform.position);
    }

    private void BuildLine()
    {
        lineObject = new GameObject(
            $"{name} Energy Link",
            typeof(LineRenderer));
        lineObject.transform.SetParent(transform, false);

        lineRenderer = lineObject.GetComponent<LineRenderer>();
        lineRenderer.useWorldSpace = true;
        lineRenderer.positionCount = 2;
        lineRenderer.startWidth = width;
        lineRenderer.endWidth = width;
        lineRenderer.numCapVertices = 4;
        lineRenderer.numCornerVertices = 0;
        lineRenderer.alignment = LineAlignment.View;
        lineRenderer.textureMode = LineTextureMode.Stretch;
        lineRenderer.shadowCastingMode = ShadowCastingMode.Off;
        lineRenderer.receiveShadows = false;
        lineRenderer.startColor = color;
        lineRenderer.endColor = color;
        lineRenderer.enabled = false;

        Material template = sourceMaterial != null && sourceMaterial.shader != null
            ? sourceMaterial
            : null;
        Shader shader = template != null
            ? template.shader
            : Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null)
            shader = Shader.Find("Sprites/Default");
        if (shader == null)
        {
            Debug.LogError(
                $"[{nameof(FixedDefenseEnergyLink)}]「{name}」找不到可用的连线 Shader。",
                this);
            lineRenderer.enabled = false;
            return;
        }

        runtimeMaterial = template != null
            ? new Material(template)
            : new Material(shader);
        runtimeMaterial.name = $"{name} Energy Link Runtime";
        if (runtimeMaterial.HasProperty("_BaseColor"))
            runtimeMaterial.SetColor("_BaseColor", color);
        if (runtimeMaterial.HasProperty("_Color"))
            runtimeMaterial.SetColor("_Color", color);
        lineRenderer.sharedMaterial = runtimeMaterial;
    }

    private void OnDisable()
    {
        if (lineRenderer != null)
            lineRenderer.enabled = false;
    }

    private void OnDestroy()
    {
        if (lineObject != null)
            Destroy(lineObject);
        if (runtimeMaterial != null)
            Destroy(runtimeMaterial);
    }

    private void OnValidate()
    {
        width = Mathf.Max(0.001f, width);
    }
}
