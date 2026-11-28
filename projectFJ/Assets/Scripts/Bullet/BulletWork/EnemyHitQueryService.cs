using System;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

/// <summary>
/// 子弹侧复用的怪物命中查询服务：空间哈希粗筛 → EnemyManager.QueryHits → 可选施加受击。
/// 由 BulletManager 持有一份，所有子弹顺序调用，因此 Native 容器可跨子弹、跨帧复用。
/// </summary>
public sealed class EnemyHitQueryService : IDisposable
{
    private EnemyManager enemyManager;
    private SpatialHashManager spatialHash;
    private NativeList<int> hashIndices;
    private NativeList<EnemyBoneHit> enemyHits;
    private int[] unitIds = Array.Empty<int>();

    public bool IsConfigured => enemyManager != null && spatialHash != null;

    public void Configure(EnemyManager enemies, SpatialHashManager hash)
    {
        enemyManager = enemies;
        spatialHash = hash;

        if (!hashIndices.IsCreated)
            hashIndices = new NativeList<int>(64, Allocator.Persistent);
        if (!enemyHits.IsCreated)
            enemyHits = new NativeList<EnemyBoneHit>(8, Allocator.Persistent);
    }

    /// <summary>
    /// 只执行查询并填充结果；结果按沿线段距离升序排列。不会选择目标，也不会施加受击。
    /// 查询结果的生存期到下一次 <see cref="Query"/> 为止。
    /// </summary>
    public bool Query(Vector3 start, Vector3 end, float radius)
    {
        if (!IsConfigured || spatialHash.Hash == null)
        {
            if (enemyHits.IsCreated) enemyHits.Clear();
            return false;
        }
        if (!hashIndices.IsCreated || !enemyHits.IsCreated) Configure(enemyManager, spatialHash);
        enemyHits.Clear();

        UnitSpatialHash hash = spatialHash.Hash;
        hashIndices.Clear();
        hash.QuerySegment(
            new float3(start.x, start.y, start.z),
            new float3(end.x, end.y, end.z),
            Mathf.Max(0f, radius),
            hashIndices);
        if (hashIndices.Length == 0) return false;

        EnsureUnitIdCapacity(hashIndices.Length);
        for (int i = 0; i < hashIndices.Length; i++)
            unitIds[i] = hash.GetSnapshot(hashIndices[i]).UnitId;

        enemyManager.QueryHits(unitIds, hashIndices.Length, start, end, radius, enemyHits);
        return enemyHits.Length > 0;
    }

    /// <summary>
    /// 爆炸查询：空间哈希只做一次范围粗筛，随后把候选交给怪物侧做“爆炸球 × 单位骨骼”
    /// 的批量精测。每个 UnitId 最多返回一条命中。
    /// </summary>
    public bool QueryExplosion(Vector3 center, float range, float shrapnelRadius)
    {
        if (!IsConfigured || spatialHash.Hash == null)
        {
            if (enemyHits.IsCreated) enemyHits.Clear();
            return false;
        }
        if (!hashIndices.IsCreated || !enemyHits.IsCreated) Configure(enemyManager, spatialHash);
        enemyHits.Clear();

        UnitSpatialHash hash = spatialHash.Hash;
        hashIndices.Clear();
        hash.QueryCircle(
            new float3(center.x, center.y, center.z),
            Mathf.Max(0f, range),
            hashIndices);
        if (hashIndices.Length == 0) return false;

        EnsureUnitIdCapacity(hashIndices.Length);
        for (int i = 0; i < hashIndices.Length; i++)
            unitIds[i] = hash.GetSnapshot(hashIndices[i]).UnitId;

        enemyManager.QueryExplosionHits(
            unitIds, hashIndices.Length, center, range, shrapnelRadius, enemyHits);
        return enemyHits.Length > 0;
    }

    /// <summary>查询结果数量；仅在最近一次查询后有效。</summary>
    public int HitCount => enemyHits.IsCreated ? enemyHits.Length : 0;

    /// <summary>读取最近一次查询的命中结果。</summary>
    public EnemyBoneHit GetHit(int index) => enemyHits[index];

    /// <summary>把命中 UnitId 解析为当前活体代理；施加爆炸击飞前使用。</summary>
    public bool TryGetProxy(in EnemyBoneHit hit, out EnemyProxy proxy)
    {
        if (enemyManager != null &&
            enemyManager.TryGetUnitById(hit.UnitId, out proxy) &&
            proxy != null && proxy.Alive && !proxy.KillPending)
            return true;

        proxy = null;
        return false;
    }

    /// <summary>对查询结果中的单位施加一记怪物侧受击。</summary>
    public bool ApplyHit(in EnemyBoneHit hit, Vector3 worldDirection,
                         float impulseMagnitude, float damage)
    {
        return ApplyHit(hit, worldDirection, impulseMagnitude, damage, float.NaN);
    }

    /// <summary>对查询结果中的单位施加受击；directionElevationDeg 为 NaN 时沿用受击表烘焙仰角。</summary>
    public bool ApplyHit(in EnemyBoneHit hit, Vector3 worldDirection,
                         float impulseMagnitude, float damage,
                         float directionElevationDeg)
    {
        if (enemyManager == null) return false;
        if (!enemyManager.TryGetUnitById(hit.UnitId, out EnemyProxy proxy) ||
            proxy == null || !proxy.Alive || proxy.KillPending)
            return false;

        enemyManager.TriggerHit(proxy, hit.Bone, worldDirection, hit.AlongBone,
                                impulseMagnitude, damage, directionElevationDeg);
        return true;
    }

    private void EnsureUnitIdCapacity(int required)
    {
        if (unitIds.Length >= required) return;

        int size = Mathf.Max(required, unitIds.Length * 2);
        Array.Resize(ref unitIds, size);
    }

    public void Dispose()
    {
        if (hashIndices.IsCreated) hashIndices.Dispose();
        if (enemyHits.IsCreated) enemyHits.Dispose();
    }
}
