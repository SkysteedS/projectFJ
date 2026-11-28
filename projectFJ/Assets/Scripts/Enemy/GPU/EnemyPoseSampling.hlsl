#ifndef ENEMY_POSE_SAMPLING_INCLUDED
#define ENEMY_POSE_SAMPLING_INCLUDED

#include "BoneMath.hlsl"

// 怪物 PoseSkin、尸体 PrepareStart 与 Editor 探针共用的姿态采样/重建。
// 静态表只读；_States 每具单位占 4 个 float4，布局与 EnemyGpuAnim.compute 一致。
StructuredBuffer<float3>   _LocoPos;
StructuredBuffer<float4>   _LocoRot;
StructuredBuffer<float4>   _LocoTracks;
StructuredBuffer<float4>   _HitPose;
StructuredBuffer<int>      _BoneParent;
StructuredBuffer<int>      _BoneOrder;
StructuredBuffer<uint>     _HitMask;
StructuredBuffer<int>      _HitSlotToIndex;
StructuredBuffer<int>      _BoneRigid;
StructuredBuffer<float4>   _States;

RWStructuredBuffer<float4x4> _AnimLocal;
RWStructuredBuffer<float4x4> _FinalWorld;

uint  _StateCount;
uint  _BoneCount;
uint  _TrackCount;
uint  _HitSlotCount;
int   _HitDirCount;
int   _HitBoneCount;
int   _HitTrackCount;
int   _HitPhaseCount;
int   _HitTauCount;
int   _HitRigidBoneCount;
float _HitFps;

// 速度值 → 连续档位坐标（与 CPU 侧 TrackLength / 回放台同式）。
float TrackPosOf(float speed)
{
    if (_TrackCount <= 1) return 0.0;
    float vMin = _LocoTracks[0].z;
    float vMax = _LocoTracks[_TrackCount - 1].z;
    if (vMax <= vMin) return 0.0;
    return saturate((speed - vMin) / (vMax - vMin)) * (float)(_TrackCount - 1);
}

// 采一档、一根骨：环形相邻两帧（位置线性 / 旋转球面）。
void SampleLoco(uint track, float phase, uint bone, out float3 pos, out float4 rot)
{
    float4 meta = _LocoTracks[track];
    uint frames = max(1u, (uint)meta.x);
    uint offset = (uint)meta.y;
    float f = frac(phase) * (float)frames;
    uint f0 = (uint)floor(f);
    uint f1 = (f0 + 1u) % frames;
    float t = f - (float)f0;
    uint i0 = (offset + f0) * _BoneCount + bone;
    uint i1 = (offset + f1) * _BoneCount + bone;
    pos = lerp(_LocoPos[i0], _LocoPos[i1], t);
    rot = QSlerp(_LocoRot[i0], _LocoRot[i1], t);
}

// 相邻两档各按自己的帧数采一次，再按档位小数混合。
void SampleTwoTracks(uint track0, uint track1, float trackWeight, float phase, uint bone,
                     out float3 pos, out float4 rot)
{
    float3 p0;
    float4 r0;
    SampleLoco(track0, phase, bone, p0, r0);
    pos = p0;
    rot = r0;
    if (track1 == track0 || trackWeight <= 0.0) return;

    float3 p1;
    float4 r1;
    SampleLoco(track1, phase, bone, p1, r1);
    pos = lerp(p0, p1, trackWeight);
    rot = QSlerp(r0, r1, trackWeight);
}

// 受击表四轴嵌套插值：折叠顺序 τ → 相位 → 档 → 方位。
float4 HitSample(uint hitIndex, float dirF, float trackF, float phaseF, float tauF, uint rigid)
{
    uint strideTau = (uint)_HitRigidBoneCount;
    uint stridePhase = (uint)_HitTauCount * strideTau;
    uint strideTrack = (uint)_HitPhaseCount * stridePhase;
    uint strideHit = (uint)_HitTrackCount * strideTrack;
    uint strideDir = (uint)_HitBoneCount * strideHit;

    uint d0, d1; float wd; SplitCyclic(dirF, (uint)_HitDirCount, d0, d1, wd);
    uint t0, t1; float wt; SplitClamped(trackF, (uint)_HitTrackCount, t0, t1, wt);
    uint p0, p1; float wp; SplitCyclic(phaseF, (uint)_HitPhaseCount, p0, p1, wp);
    uint k0, k1; float wk; SplitClamped(tauF, (uint)_HitTauCount, k0, k1, wk);

    uint b = hitIndex * strideHit + rigid;
    uint i000 = b + d0 * strideDir + t0 * strideTrack + p0 * stridePhase + k0 * strideTau;
    uint i001 = b + d0 * strideDir + t0 * strideTrack + p0 * stridePhase + k1 * strideTau;
    uint i010 = b + d0 * strideDir + t0 * strideTrack + p1 * stridePhase + k0 * strideTau;
    uint i011 = b + d0 * strideDir + t0 * strideTrack + p1 * stridePhase + k1 * strideTau;
    uint i100 = b + d0 * strideDir + t1 * strideTrack + p0 * stridePhase + k0 * strideTau;
    uint i101 = b + d0 * strideDir + t1 * strideTrack + p0 * stridePhase + k1 * strideTau;
    uint i110 = b + d0 * strideDir + t1 * strideTrack + p1 * stridePhase + k0 * strideTau;
    uint i111 = b + d0 * strideDir + t1 * strideTrack + p1 * stridePhase + k1 * strideTau;
    uint j000 = b + d1 * strideDir + t0 * strideTrack + p0 * stridePhase + k0 * strideTau;
    uint j001 = b + d1 * strideDir + t0 * strideTrack + p0 * stridePhase + k1 * strideTau;
    uint j010 = b + d1 * strideDir + t0 * strideTrack + p1 * stridePhase + k0 * strideTau;
    uint j011 = b + d1 * strideDir + t0 * strideTrack + p1 * stridePhase + k1 * strideTau;
    uint j100 = b + d1 * strideDir + t1 * strideTrack + p0 * stridePhase + k0 * strideTau;
    uint j101 = b + d1 * strideDir + t1 * strideTrack + p0 * stridePhase + k1 * strideTau;
    uint j110 = b + d1 * strideDir + t1 * strideTrack + p1 * stridePhase + k0 * strideTau;
    uint j111 = b + d1 * strideDir + t1 * strideTrack + p1 * stridePhase + k1 * strideTau;

    float4 s000 = QSlerp(_HitPose[i000], _HitPose[i001], wk);
    float4 s010 = QSlerp(_HitPose[i010], _HitPose[i011], wk);
    float4 s100 = QSlerp(_HitPose[i100], _HitPose[i101], wk);
    float4 s110 = QSlerp(_HitPose[i110], _HitPose[i111], wk);
    float4 u000 = QSlerp(_HitPose[j000], _HitPose[j001], wk);
    float4 u010 = QSlerp(_HitPose[j010], _HitPose[j011], wk);
    float4 u100 = QSlerp(_HitPose[j100], _HitPose[j101], wk);
    float4 u110 = QSlerp(_HitPose[j110], _HitPose[j111], wk);

    s000 = QSlerp(s000, s010, wp);
    s100 = QSlerp(s100, s110, wp);
    u000 = QSlerp(u000, u010, wp);
    u100 = QSlerp(u100, u110, wp);

    s000 = QSlerp(s000, s100, wt);
    u000 = QSlerp(u000, u100, wt);
    return QSlerp(s000, u000, wd);
}

// 非法槽位、下半身无表项或 w<=0 都退化回纯动画。
int ResolveHitIndex(int hitSlot, float w)
{
    int hitIndex = (hitSlot >= 0 && hitSlot < (int)_HitSlotCount)
        ? _HitSlotToIndex[hitSlot]
        : -1;
    return (hitIndex >= 0 && w > 0.0) ? hitIndex : -1;
}

// 把一条状态重建为最终世界姿态，写入 base 起的 _FinalWorld。
// 顺序固定为：动画世界矩阵 → 动画本地关系 → 受击覆盖链 + 子树跟随。
void BuildFinalWorldPose(uint sourceIndex, uint base)
{
    if (sourceIndex >= _StateCount) return;

    float4 posVel = _States[sourceIndex * 4u + 0u];
    float4 rootQ = _States[sourceIndex * 4u + 1u];
    float4 a = _States[sourceIndex * 4u + 2u];
    float4 c = _States[sourceIndex * 4u + 3u];

    float3 rootPos = posVel.xyz;
    float phase = a.x;
    float hitPhase = a.y;
    float tau = a.z;
    float w = a.w;
    int hitSlot = (int)c.x;
    float azimuth = c.y;

    int hitIndex = ResolveHitIndex(hitSlot, w);
    if (hitIndex < 0) w = 0.0;

    float trackPos = TrackPosOf(posVel.w);
    uint lt0 = (uint)floor(trackPos);
    uint lt1 = min(lt0 + 1u, _TrackCount - 1u);
    float ltw = trackPos - (float)lt0;

    float dirF = azimuth / 45.0;
    float trackF = (_TrackCount > 1u)
        ? (trackPos / (float)(_TrackCount - 1u)) * (float)(_HitTrackCount - 1)
        : 0.0;
    float phaseF = hitPhase * (float)_HitPhaseCount;
    float tauF = tau * _HitFps - 1.0;
    uint hitMask = (hitIndex >= 0) ? _HitMask[hitIndex] : 0u;

    for (uint k = 0; k < _BoneCount; k++)
    {
        uint bone = (uint)_BoneOrder[k];
        float3 localPos;
        float4 localRot;
        SampleTwoTracks(lt0, lt1, ltw, phase, bone, localPos, localRot);

        float4x4 animWorld = MatrixOf(
            rootPos + RotateByQuat(rootQ, localPos),
            QuatMul(rootQ, localRot));
        _FinalWorld[base + bone] = animWorld;

        int parent = _BoneParent[bone];
        _AnimLocal[base + bone] = (parent >= 0)
            ? mul(InverseRigid(_FinalWorld[base + (uint)parent]), animWorld)
            : animWorld;
    }

    for (uint k2 = 0; k2 < _BoneCount; k2++)
    {
        uint bone = (uint)_BoneOrder[k2];
        int parent = _BoneParent[bone];
        float4x4 animWorld = _FinalWorld[base + bone];
        float4x4 finalWorld;

        int rigid = _BoneRigid[bone];
        bool covered = (rigid >= 0) && (((hitMask >> (uint)rigid) & 1u) != 0u);

        if (covered)
        {
            float3 aPos;
            float4 aRot;
            SampleTwoTracks(lt0, lt1, ltw, phase, bone, aPos, aRot);
            float4 physWorld = QuatMul(
                rootQ,
                HitSample((uint)hitIndex, dirF, trackF, phaseF, tauF, (uint)rigid));
            float4 animWorldRot = QuatMul(rootQ, aRot);
            finalWorld = MatrixOf(
                PositionOf(animWorld),
                QSlerp(animWorldRot, physWorld, w));
        }
        else
        {
            bool underCovered = false;
            int guard = 0;
            for (int p = parent; p >= 0 && guard < 64; p = _BoneParent[p], guard++)
            {
                int pr = _BoneRigid[p];
                if (pr >= 0 && (((hitMask >> (uint)pr) & 1u) != 0u))
                {
                    underCovered = true;
                    break;
                }
            }

            finalWorld = underCovered
                ? mul(_FinalWorld[base + (uint)parent], _AnimLocal[base + bone])
                : animWorld;
        }

        _FinalWorld[base + bone] = finalWorld;
    }
}

#endif
