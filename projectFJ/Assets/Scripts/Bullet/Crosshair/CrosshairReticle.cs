using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 准星圆环绘制层：在 UI 网格中生成两个同心圆环。
/// - 中心圆：固定半径与线宽，作为瞄准中心；
/// - 外圈：内半径由 <see cref="CrosshairHud"/> 按当前散布实时写入，线宽向外扩展；
/// - 零纹理依赖：圆环直接由三角面片生成，不占用 Sprite 资源。
/// 可调参数由 CrosshairHud 只写、本组件只读并重建网格。
/// </summary>
[RequireComponent(typeof(CanvasRenderer))]
public sealed class CrosshairReticle : MaskableGraphic
{
    #region 结构常量
    /// <summary>圆环最小分段数：保证低配置下仍是可辨认的圆。</summary>
    const int MinSegments = 12;

    /// <summary>圆环最大分段数：避免 Inspector 误配产生过多顶点。</summary>
    const int MaxSegments = 128;
    #endregion

    [Tooltip("圆环分段数：越大越圆滑，64 已足够覆盖常规显示器")]
    [SerializeField, Range(MinSegments, MaxSegments)] int segments = 64;

    float centerRadius;        // 中心圆中心线半径（Canvas 参考像素）
    float centerThickness;     // 中心圆线宽（Canvas 参考像素）
    float spreadInnerRadius;   // 散布外圈内半径 = 实际散布投影半径（Canvas 参考像素）
    float spreadThickness;     // 散布外圈线宽（Canvas 参考像素），从内半径向外扩展

    /// <summary>
    /// 写入圆环尺寸（Canvas 参考像素）：中心圆用中心线半径，散布外圈用内半径；
    /// 外圈始终从 dynamicInnerRadius 向外扩展 dynamicThickness。只有数值变化时才重建网格。
    /// </summary>
    public void SetRingDimensions(float fixedRadius, float fixedThickness,
                                  float dynamicInnerRadius, float dynamicThickness)
    {
        fixedRadius = Mathf.Max(0f, fixedRadius);
        fixedThickness = Mathf.Max(0f, fixedThickness);
        dynamicInnerRadius = Mathf.Max(0f, dynamicInnerRadius);
        dynamicThickness = Mathf.Max(0f, dynamicThickness);

        if (Mathf.Approximately(centerRadius, fixedRadius)
            && Mathf.Approximately(centerThickness, fixedThickness)
            && Mathf.Approximately(spreadInnerRadius, dynamicInnerRadius)
            && Mathf.Approximately(spreadThickness, dynamicThickness))
        {
            return;
        }

        centerRadius = fixedRadius;
        centerThickness = fixedThickness;
        spreadInnerRadius = dynamicInnerRadius;
        spreadThickness = dynamicThickness;
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper vertexHelper)
    {
        vertexHelper.Clear();
        AddCenteredRing(vertexHelper, centerRadius, centerThickness);
        AddRingFromInnerEdge(vertexHelper, spreadInnerRadius, spreadThickness);
    }

    /// <summary>中心圆按中心线半径生成，线宽向内外各扩一半。</summary>
    void AddCenteredRing(VertexHelper vertexHelper, float radius, float thickness)
    {
        if (radius <= 0f || thickness <= 0f) return;

        float halfThickness = thickness * 0.5f;
        float innerRadius = Mathf.Max(0f, radius - halfThickness);
        float outerRadius = radius + halfThickness;
        AddRing(vertexHelper, innerRadius, outerRadius);
    }

    /// <summary>散布外圈固定内边缘：内半径就是实际散布投影半径，线宽只向外扩展。</summary>
    void AddRingFromInnerEdge(VertexHelper vertexHelper, float innerRadius, float thickness)
    {
        if (thickness <= 0f) return;

        innerRadius = Mathf.Max(0f, innerRadius);
        AddRing(vertexHelper, innerRadius, innerRadius + thickness);
    }

    /// <summary>按内外边界生成圆环：内外边界各一圈顶点，再用四边形拆成三角面。</summary>
    void AddRing(VertexHelper vertexHelper, float innerRadius, float outerRadius)
    {
        if (outerRadius <= innerRadius) return;

        int segmentCount = Mathf.Clamp(segments, MinSegments, MaxSegments);

        int startVertex = vertexHelper.currentVertCount;
        for (int i = 0; i <= segmentCount; i++)
        {
            float angle = (float)i / segmentCount * Mathf.PI * 2f;
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);
            vertexHelper.AddVert(new Vector3(cos * innerRadius, sin * innerRadius, 0f), color, Vector2.zero);
            vertexHelper.AddVert(new Vector3(cos * outerRadius, sin * outerRadius, 0f), color, Vector2.zero);
        }

        for (int i = 0; i < segmentCount; i++)
        {
            int inner = startVertex + i * 2;
            int outer = inner + 1;
            int nextInner = inner + 2;
            int nextOuter = outer + 2;
            vertexHelper.AddTriangle(inner, outer, nextOuter);
            vertexHelper.AddTriangle(inner, nextOuter, nextInner);
        }
    }
}
