using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 屏幕中心受击方向弧：固定绘制四分之一圆环，圆环中点跟随目标平面方向。
/// 网格在 UI 中运行时生成，不依赖 Sprite 或贴图。
/// </summary>
[RequireComponent(typeof(CanvasRenderer))]
public sealed class PlayerDamageDirectionArc : MaskableGraphic
{
    const int ArcSegments = 24;

    private float innerRadius;
    private float outerRadius;
    private float startAngleDegrees;
    private float sweepDegrees;

    /// <summary>设置圆弧内外半径、起始角和扫描角；角度按 UI 平面逆时针计算。</summary>
    public void SetArc(float innerRadius, float outerRadius,
                       float startAngleDegrees, float sweepDegrees)
    {
        outerRadius = Mathf.Max(0.01f, outerRadius);
        innerRadius = Mathf.Clamp(innerRadius, 0f, outerRadius);
        sweepDegrees = Mathf.Clamp(sweepDegrees, 0f, 90f);

        if (Mathf.Approximately(this.innerRadius, innerRadius) &&
            Mathf.Approximately(this.outerRadius, outerRadius) &&
            Mathf.Approximately(this.startAngleDegrees, startAngleDegrees) &&
            Mathf.Approximately(this.sweepDegrees, sweepDegrees))
        {
            return;
        }

        this.innerRadius = innerRadius;
        this.outerRadius = outerRadius;
        this.startAngleDegrees = startAngleDegrees;
        this.sweepDegrees = sweepDegrees;
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper vertexHelper)
    {
        vertexHelper.Clear();
        if (outerRadius <= 0f || outerRadius <= innerRadius || sweepDegrees <= 0f) return;

        int segmentCount = Mathf.Max(2, Mathf.CeilToInt(ArcSegments * sweepDegrees / 90f));
        int startVertex = vertexHelper.currentVertCount;

        for (int i = 0; i <= segmentCount; i++)
        {
            float angle = (startAngleDegrees + sweepDegrees * i / segmentCount) * Mathf.Deg2Rad;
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
