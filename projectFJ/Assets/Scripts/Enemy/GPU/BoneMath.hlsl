#ifndef ENEMY_BONE_MATH_INCLUDED
#define ENEMY_BONE_MATH_INCLUDED

// 怪物/尸体共用的骨骼数学。约定：行主序矩阵、平移在第 4 列，v 按列向量参与 mul(M,v)。
float4 QSlerp(float4 a, float4 b, float t)
{
    float d = dot(a, b);
    if (d < 0.0) { b = -b; d = -d; }
    if (d > 0.9995) return normalize(lerp(a, b, t));
    float theta = acos(clamp(d, -1.0, 1.0));
    float s = sin(theta);
    return (sin((1.0 - t) * theta) * a + sin(t * theta) * b) / s;
}

float4 QuatMul(float4 a, float4 b)
{
    return float4(
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
}

float3 RotateByQuat(float4 q, float3 v)
{
    return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v);
}

float4x4 MatrixOf(float3 pos, float4 q)
{
    float x = q.x, y = q.y, z = q.z, w = q.w;
    float3x3 r = float3x3(
        1.0 - 2.0 * (y * y + z * z), 2.0 * (x * y - z * w),       2.0 * (x * z + y * w),
        2.0 * (x * y + z * w),       1.0 - 2.0 * (x * x + z * z), 2.0 * (y * z - x * w),
        2.0 * (x * z - y * w),       2.0 * (y * z + x * w),       1.0 - 2.0 * (x * x + y * y));
    return float4x4(
        float4(r[0], pos.x),
        float4(r[1], pos.y),
        float4(r[2], pos.z),
        float4(0.0, 0.0, 0.0, 1.0));
}

float3 PositionOf(float4x4 m)
{
    return float3(m[0][3], m[1][3], m[2][3]);
}

float4x4 InverseRigid(float4x4 m)
{
    float3x3 r = (float3x3)m;
    float3 t = PositionOf(m);
    float3x3 rt = transpose(r);
    return float4x4(
        float4(rt[0], -mul(rt, t).x),
        float4(rt[1], -mul(rt, t).y),
        float4(rt[2], -mul(rt, t).z),
        float4(0.0, 0.0, 0.0, 1.0));
}

float4 QuatFromRigid(float4x4 m)
{
    float3x3 r = (float3x3)m;
    float tr = r[0][0] + r[1][1] + r[2][2];
    float4 q;
    if (tr > 0.0)
    {
        float s = sqrt(tr + 1.0) * 2.0;
        q = float4(
            (r[2][1] - r[1][2]) / s,
            (r[0][2] - r[2][0]) / s,
            (r[1][0] - r[0][1]) / s,
            0.25 * s);
    }
    else if (r[0][0] > r[1][1] && r[0][0] > r[2][2])
    {
        float s = sqrt(1.0 + r[0][0] - r[1][1] - r[2][2]) * 2.0;
        q = float4(
            0.25 * s,
            (r[0][1] + r[1][0]) / s,
            (r[0][2] + r[2][0]) / s,
            (r[2][1] - r[1][2]) / s);
    }
    else if (r[1][1] > r[2][2])
    {
        float s = sqrt(1.0 + r[1][1] - r[0][0] - r[2][2]) * 2.0;
        q = float4(
            (r[0][1] + r[1][0]) / s,
            0.25 * s,
            (r[1][2] + r[2][1]) / s,
            (r[0][2] - r[2][0]) / s);
    }
    else
    {
        float s = sqrt(1.0 + r[2][2] - r[0][0] - r[1][1]) * 2.0;
        q = float4(
            (r[0][2] + r[2][0]) / s,
            (r[1][2] + r[2][1]) / s,
            0.25 * s,
            (r[1][0] - r[0][1]) / s);
    }
    return normalize(q);
}

void SplitCyclic(float f, uint n, out uint i0, out uint i1, out float w)
{
    if (n <= 1) { i0 = 0; i1 = 0; w = 0; return; }
    float ff = floor(f);
    w = f - ff;
    float nonNegative = ff - (float)n * floor(ff / (float)n);
    uint idx = (uint)nonNegative % n;
    i0 = idx;
    i1 = (idx + 1u >= n) ? 0u : idx + 1u;
}

void SplitClamped(float f, uint n, out uint i0, out uint i1, out float w)
{
    if (n <= 1) { i0 = 0; i1 = 0; w = 0; return; }
    f = clamp(f, 0.0, (float)(n - 1));
    uint fi = (uint)floor(f);
    i0 = fi;
    i1 = min(fi + 1, n - 1);
    w = f - (float)fi;
}

#endif
