// B 档（GPU 池）的**顶点阶段** —— 与 SimpleURPToonLitOutlineExample_Shared.hlsl 的 VertexShaderWork
// 逐行同构，只把"物体空间 → 世界空间"那一步换成"用 compute 每帧算好的蒙皮矩阵做 4 骨 LBS"。
// 片元阶段一行不动（仍然调用共享实现），所以风格必然一致 —— 这就是"两份 shader、只换顶点"的落点。
//
// ⚠ 本文件必须在 Shared.hlsl **之后**、且在 pass 自己的 #define 之后被 include：
//   它要用 Varyings / TransformPositionWSToOutlinePositionWS，也要认
//   ToonShaderIsOutline / ToonShaderApplyShadowBiasFix 这两个 pass 级开关。

// compute 的出口：可见项 × 骨数，每项 = 骨骼世界矩阵 × bindpose（**已经在世界空间**，不再乘 objectToWorld）。
// ⚠ _GpuSkinMatrices / _GpuBoneCount / _GpuSkinBase 必须由 C# 侧 Material.SetBuffer / SetFloat
//   绑到**绘制材质**上（不是 compute，不是 RenderParams）——漏绑的症状是"不报错、但什么都没有"：
//   没绑的 StructuredBuffer 读到全零 ⇒ 顶点全乘成 0 ⇒ 几何退化。
StructuredBuffer<float4x4> _GpuSkinMatrices;

// 用 CBUFFER + 同名材质属性（ToonGpuSkin.shader 的 Properties 里那个 _GpuBoneCount）
// —— 裸全局变量在 SRP 下 Material.SetFloat 绑不上。
CBUFFER_START(GpuSkinParams)
    float _GpuBoneCount;
    float _GpuSkinBase;
CBUFFER_END

struct GpuSkinAttributes
{
    float3 positionOS  : POSITION;      // 网格空间（= bindpose 空间；蒙皮矩阵里已含 bindpose）
    half3  normalOS    : NORMAL;
    half4  tangentOS   : TANGENT;       // 声明但不参与（输出端没有切线字段）；留着以防将来用法线贴图
    float2 uv          : TEXCOORD0;
    float4 boneIndices : TEXCOORD2;     // 重打包 mesh 的两个额外通道
    float4 boneWeights : TEXCOORD3;
    uint   instanceID  : SV_InstanceID; // 间接绘制：实例号 = 可见列表槽位
};

Varyings GpuSkinVertexWork(GpuSkinAttributes input)
{
    Varyings output;
    UNITY_TRANSFER_INSTANCE_ID(input, output);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);

    // ── 4 骨 LBS：位置与法线一起蒙皮（只蒙位置会让描边挤出的方向错）──
    uint boneCount = (uint)max(1.0, _GpuBoneCount);
    uint skinBase = (uint)max(0.0, _GpuSkinBase) + input.instanceID * boneCount;
    float4 skinnedPosition = 0.0;
    float3 skinnedNormal = 0.0;
    float weightSum = 0.0;

    [unroll]
    for (int k = 0; k < 4; k++)
    {
        float w = input.boneWeights[k];
        if (w <= 0.0) continue;

        uint bone = (uint)input.boneIndices[k];
        float4x4 m = _GpuSkinMatrices[skinBase + bone];
        skinnedPosition += mul(m, float4(input.positionOS, 1.0)) * w;
        skinnedNormal += mul((float3x3)m, input.normalOS) * w;
        weightSum += w;
    }

    if (weightSum <= 0.0)               // 权重全零（不该发生）：退回网格空间，至少不闪成一点
    {
        skinnedPosition = float4(input.positionOS, 1.0);
        skinnedNormal = input.normalOS;
    }

    float3 positionWS = skinnedPosition.xyz;
    float3 normalWS = normalize(skinnedNormal);

    // ── 以下与 VertexShaderWork 逐行一致（fog 用**描边修正前**的裁剪空间 z，同原版）──
    float4 clipBeforeOutline = TransformWorldToHClip(positionWS);
    float viewZBeforeOutline = TransformWorldToView(positionWS).z;

#ifdef ToonShaderIsOutline
    positionWS = TransformPositionWSToOutlinePositionWS(positionWS, viewZBeforeOutline, normalWS);
#endif

    float fogFactor = ComputeFogFactor(clipBeforeOutline.z);

    output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
    output.positionWSAndFogFactor = float4(positionWS, fogFactor);
    output.normalWS = normalWS;
    output.positionCS = TransformWorldToHClip(positionWS);

#ifdef ToonShaderIsOutline
    // [读 ZOffset 遮罩]（顶点阶段不能用 tex2D，只能 tex2Dlod 指定 mip 0 —— 与原版一致）
    float outlineZOffsetMask = tex2Dlod(_OutlineZOffsetMaskTex, float4(input.uv, 0, 0)).r;
    outlineZOffsetMask = 1 - outlineZOffsetMask;
    outlineZOffsetMask = invLerpClamp(_OutlineZOffsetMaskRemapStart, _OutlineZOffsetMaskRemapEnd, outlineZOffsetMask);
    output.positionCS = NiloGetNewClipPosWithZOffset(output.positionCS, _OutlineZOffset * outlineZOffsetMask + 0.03 * _IsFace);
#endif

#ifdef ToonShaderApplyShadowBiasFix
    // 与 URP 的 ShadowCasterPass 同一式（法线方向 bias）；这里的 positionWS 已经是蒙皮后的世界位置
    float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, _LightDirection));
    #if UNITY_REVERSED_Z
    positionCS.z = min(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
    #else
    positionCS.z = max(positionCS.z, positionCS.w * UNITY_NEAR_CLIP_VALUE);
    #endif
    output.positionCS = positionCS;
#endif

    return output;
}
