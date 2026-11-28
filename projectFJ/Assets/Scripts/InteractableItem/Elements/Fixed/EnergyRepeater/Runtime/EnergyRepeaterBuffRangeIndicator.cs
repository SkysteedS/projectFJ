using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// 中继器 Buff 范围的运行时场景提示器。
/// 以中继器为中心绘制平行地面的白色圆环，只在 EnergyWaiting 时显示，并带淡入淡出。
/// 编辑器选中时额外预览内外边框半径，不参与运行时可见性判断。
/// </summary>
[DisallowMultipleComponent]
public sealed class EnergyRepeaterBuffRangeIndicator : MonoBehaviour
{
    [Header("引用")]
    [SerializeField] private EnergyRepeaterWork energyRepeater;

    [Header("范围")]
    [Min(0f)] [SerializeField] private float outerRadius = 5f;
    [Min(0.001f)] [SerializeField] private float borderWidth = 0.1f;
    [Tooltip("相对中继器根节点的世界 Y 偏移，避免与地面发生深度闪烁")]
    [SerializeField] private float heightOffset = 0.02f;
    [Range(12, 256)] [SerializeField] private int segments = 128;

    [Header("显示")]
    [SerializeField] private Color color = new Color(1f, 1f, 1f, 0.7f);
    [Min(0.01f)] [SerializeField] private float fadeDuration = 0.2f;

    private GameObject ringObject;
    private MeshFilter meshFilter;
    private MeshRenderer meshRenderer;
    private Material runtimeMaterial;
    private Mesh ringMesh;
    private float visibility;

    private void Awake()
    {
        if (energyRepeater == null)
            energyRepeater = GetComponent<EnergyRepeaterWork>();

        BuildRuntimeVisual();
    }

    private void Update()
    {
        bool visible = energyRepeater != null && energyRepeater.IsEnergyWaiting;

        float target = visible ? 1f : 0f;
        visibility = Mathf.MoveTowards(
            visibility,
            target,
            Time.deltaTime / Mathf.Max(0.01f, fadeDuration));

        bool shouldRender = visibility > 0.001f;
        if (meshRenderer != null)
            meshRenderer.enabled = shouldRender;

        if (!shouldRender || energyRepeater == null)
            return;

        Vector3 center = energyRepeater.transform.position;
        center.y += heightOffset;
        ringObject.transform.SetPositionAndRotation(center, Quaternion.identity);

        Color current = color;
        current.a *= visibility;
        runtimeMaterial.SetColor("_BaseColor", current);
        runtimeMaterial.SetColor("_Color", current);
    }

    private void BuildRuntimeVisual()
    {
        if (outerRadius <= 0f || borderWidth <= 0f)
            return;

        ringObject = new GameObject(
            $"{name} Buff Range",
            typeof(MeshFilter),
            typeof(MeshRenderer));
        ringObject.transform.SetParent(transform, false);

        meshFilter = ringObject.GetComponent<MeshFilter>();
        meshRenderer = ringObject.GetComponent<MeshRenderer>();
        meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
        meshRenderer.receiveShadows = false;

        ringMesh = BuildRingMesh();
        meshFilter.sharedMesh = ringMesh;

        Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null)
            shader = Shader.Find("Sprites/Default");

        runtimeMaterial = new Material(shader)
        {
            name = $"{name} Buff Range Runtime",
        };
        ConfigureTransparentMaterial(runtimeMaterial);
        meshRenderer.sharedMaterial = runtimeMaterial;
        meshRenderer.enabled = false;
    }

    private Mesh BuildRingMesh()
    {
        int segmentCount = Mathf.Max(12, segments);
        float innerRadius = Mathf.Max(0f, outerRadius - borderWidth);
        Vector3[] vertices = new Vector3[segmentCount * 2];
        int[] triangles = new int[segmentCount * 6];

        for (int i = 0; i < segmentCount; i++)
        {
            float angle = i / (float)segmentCount * Mathf.PI * 2f;
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);
            vertices[i * 2] = new Vector3(cos * outerRadius, 0f, sin * outerRadius);
            vertices[i * 2 + 1] = new Vector3(cos * innerRadius, 0f, sin * innerRadius);
        }

        for (int i = 0; i < segmentCount; i++)
        {
            int next = (i + 1) % segmentCount;
            int a = i * 2;
            int b = i * 2 + 1;
            int c = next * 2;
            int d = next * 2 + 1;
            int triangle = i * 6;

            triangles[triangle] = a;
            triangles[triangle + 1] = b;
            triangles[triangle + 2] = c;
            triangles[triangle + 3] = b;
            triangles[triangle + 4] = d;
            triangles[triangle + 5] = c;
        }

        var mesh = new Mesh
        {
            name = $"{name} Buff Range Mesh",
        };
        mesh.SetVertices(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    private static void ConfigureTransparentMaterial(Material material)
    {
        material.SetOverrideTag("RenderType", "Transparent");
        if (material.HasProperty("_Surface"))
            material.SetFloat("_Surface", 1f);
        if (material.HasProperty("_Blend"))
            material.SetFloat("_Blend", 0f);
        if (material.HasProperty("_SrcBlend"))
            material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        if (material.HasProperty("_DstBlend"))
            material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        if (material.HasProperty("_ZWrite"))
            material.SetFloat("_ZWrite", 0f);

        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.renderQueue = (int)RenderQueue.Transparent;
    }

    private void OnDisable()
    {
        visibility = 0f;
        if (meshRenderer != null)
            meshRenderer.enabled = false;
    }

    private void OnValidate()
    {
        outerRadius = Mathf.Max(0f, outerRadius);
        borderWidth = Mathf.Max(0.001f, borderWidth);
        borderWidth = Mathf.Min(borderWidth, outerRadius);
        segments = Mathf.Clamp(segments, 12, 256);
        fadeDuration = Mathf.Max(0.01f, fadeDuration);
    }

    private void OnDestroy()
    {
        if (ringObject != null)
            Destroy(ringObject);
        if (ringMesh != null)
            Destroy(ringMesh);
        if (runtimeMaterial != null)
            Destroy(runtimeMaterial);
    }

#if UNITY_EDITOR
    private void OnDrawGizmosSelected()
    {
        float radius = Mathf.Max(0f, outerRadius);
        if (radius <= 0f)
            return;

        Vector3 center =
            (energyRepeater != null ? energyRepeater.transform : transform).position;
        center.y += heightOffset;

        Color outerGizmoColor = color;
        outerGizmoColor.a = 0.9f;
        Gizmos.color = outerGizmoColor;
        DrawGizmoCircle(center, radius);

        float innerRadius = Mathf.Max(0f, radius - borderWidth);
        if (innerRadius <= 0f)
            return;

        outerGizmoColor.a = 0.4f;
        Gizmos.color = outerGizmoColor;
        DrawGizmoCircle(center, innerRadius);
    }

    private static void DrawGizmoCircle(Vector3 center, float radius)
    {
        const int gizmoSegments = 96;
        Vector3 previous = center + new Vector3(radius, 0f, 0f);
        for (int i = 1; i <= gizmoSegments; i++)
        {
            float angle = i / (float)gizmoSegments * Mathf.PI * 2f;
            Vector3 point = center + new Vector3(
                Mathf.Cos(angle) * radius,
                0f,
                Mathf.Sin(angle) * radius);
            Gizmos.DrawLine(previous, point);
            previous = point;
        }
    }
#endif
}
