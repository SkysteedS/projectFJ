using System;
using UnityEngine;

/// <summary>
/// 怪物死亡掉落生成器：每次死亡随机选择若干种配置好的交互物，每种只生成一具；
/// 每具携带的资源值在该类别的范围内随机。所有掉落从死亡单位 Hips 位置朝上半球随机方向射出。
/// 配置只保存注册编号；编号 → 池的换算与借池全部由 <see cref="InteractableManager.Launch"/> 负责。
/// </summary>
[DisallowMultipleComponent]
public sealed class EnemyDropGenerator : MonoBehaviour, IEnemyDeathObserver
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    [Serializable]
    public struct DropEntry
    {
        [Tooltip("交互物注册编号：必须与 InteractableRegistry 中的 id 一致")]
        public string id;

        [Tooltip("该类掉落物单次携带的资源值下限（含）")]
        [Min(0)] public int minAmount;

        [Tooltip("该类掉落物单次携带的资源值上限（含）")]
        [Min(0)] public int maxAmount;
    }

    [Header("场景服务（留空自动查找）")]
    [SerializeField] private EnemyManager enemyManager;
    [SerializeField] private InteractableManager interactableManager;

    [Header("掉落表")]
    [Tooltip("死亡时从非空条目中等概率选择不重复的若干类别；每个类别生成一具")]
    [SerializeField] private DropEntry[] drops = Array.Empty<DropEntry>();

    [Header("每次掉落类别数")]
    [Tooltip("本次死亡最少掉落几类（含）")]
    [Min(0)] [SerializeField] private int minDropTypes = 1;

    [Tooltip("本次死亡最多掉落几类（含）；超过有效条目数时自动夹取")]
    [Min(0)] [SerializeField] private int maxDropTypes = 1;

    [Header("生成表现")]
    [Min(0f)] [SerializeField] private float minLaunchSpeed = 4f;
    [Min(0f)] [SerializeField] private float maxLaunchSpeed = 7f;

    [Tooltip("上半球方向的最小 Y 分量。0 = 可贴水平面，接近 1 = 几乎只向上")]
    [Range(0f, 0.99f)] [SerializeField] private float minUpwardY = 0.2f;

    [Header("调试")]
    [SerializeField] private bool logDrops;

    private bool registered;
    private bool warnedMissingManagers;
    private bool warnedInvalidDropEntry;
    private int[] validEntryIndices = Array.Empty<int>();

    private void OnEnable()
    {
        TryRegister();
    }

    private void Start()
    {
        TryRegister();
    }

    private void OnDisable()
    {
        if (registered && enemyManager != null)
            enemyManager.UnregisterDeathObserver(this);
        registered = false;
    }

    private void TryRegister()
    {
        if (registered) return;

        if (enemyManager == null)
            enemyManager = FindObjectOfType<EnemyManager>();
        if (interactableManager == null)
            interactableManager = FindObjectOfType<InteractableManager>();

        if (enemyManager == null || interactableManager == null)
        {
            if (!warnedMissingManagers)
            {
                warnedMissingManagers = true;
                if (enableLogs) Debug.LogWarning(
                    $"[{nameof(EnemyDropGenerator)}] 未找到 EnemyManager / InteractableManager，死亡掉落不可用。",
                    this);
            }
            return;
        }

        enemyManager.RegisterDeathObserver(this);
        registered = true;
    }

    public void OnEnemyDeath(in EnemyCorpseHandover handover)
    {
        if (drops == null || drops.Length == 0) return;
        if (interactableManager == null)
        {
            TryRegister();
            if (interactableManager == null) return;
        }

        int validCount = CollectValidEntryIndices();
        if (validCount == 0)
        {
            WarnInvalidDropTable();
            return;
        }

        int minTypes = Mathf.Clamp(minDropTypes, 0, validCount);
        int maxTypes = Mathf.Clamp(maxDropTypes, minTypes, validCount);
        int typeCount = maxTypes == minTypes
            ? minTypes
            : UnityEngine.Random.Range(minTypes, maxTypes + 1);
        if (typeCount <= 0) return;

        Vector3 hips = GetHipsWorld(in handover);
        Vector3 gravity = Physics.gravity;
        int spawned = 0;

        // 只洗牌前 typeCount 项：随机选类别，且同一次死亡不会重复选同一类。
        for (int i = 0; i < typeCount; i++)
        {
            int pick = UnityEngine.Random.Range(i, validCount);
            (validEntryIndices[i], validEntryIndices[pick]) =
                (validEntryIndices[pick], validEntryIndices[i]);

            DropEntry entry = drops[validEntryIndices[i]];
            int minAmount = Mathf.Max(0, entry.minAmount);
            int maxAmount = Mathf.Max(minAmount, entry.maxAmount);
            int resourceAmount = maxAmount == minAmount
                ? minAmount
                : UnityEngine.Random.Range(minAmount, maxAmount + 1);

            Vector3 direction = RandomUpperHemisphereDirection();
            float speed = maxLaunchSpeed <= minLaunchSpeed
                ? minLaunchSpeed
                : UnityEngine.Random.Range(minLaunchSpeed, maxLaunchSpeed);
            Vector3 velocity = direction * speed;

            Vector3 upReference = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.99f
                ? Vector3.forward
                : Vector3.up;
            Quaternion rotation = Quaternion.LookRotation(direction, upReference);

            var request = new InteractableSpawnRequest(
                entry.id,
                resourceAmount,
                hips,
                rotation,
                velocity,
                gravity);
            if (interactableManager.Launch(in request) != null)
                spawned++;
        }

        if (logDrops)
        {
            if (enableLogs) Debug.Log(
                $"[{nameof(EnemyDropGenerator)}] 怪物 {handover.UnitId} 死亡：掉落 {spawned}/{typeCount} 类，Hips={hips}。",
                this);
        }
    }

    private int CollectValidEntryIndices()
    {
        if (validEntryIndices.Length < drops.Length)
            validEntryIndices = new int[drops.Length];

        int count = 0;
        for (int i = 0; i < drops.Length; i++)
            if (!string.IsNullOrEmpty(drops[i].id))
                validEntryIndices[count++] = i;
        return count;
    }

    private void WarnInvalidDropTable()
    {
        if (!warnedInvalidDropEntry)
        {
            warnedInvalidDropEntry = true;
            if (enableLogs) Debug.LogWarning($"[{nameof(EnemyDropGenerator)}] 掉落表没有任何有效交互物编号。", this);
        }
    }

    private Vector3 RandomUpperHemisphereDirection()
    {
        // y 在 [minUpwardY, 1] 上均匀采样 ⇒ 半球球面上的方向按立体角均匀分布。
        float y = UnityEngine.Random.Range(minUpwardY, 1f);
        float radius = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
        float angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
        return new Vector3(Mathf.Cos(angle) * radius, y, Mathf.Sin(angle) * radius);
    }

    private static Vector3 GetHipsWorld(in EnemyCorpseHandover handover)
    {
        Vector3 hips = new Vector3(
            handover.HipsWorld.m03,
            handover.HipsWorld.m13,
            handover.HipsWorld.m23);

        return IsFinite(hips) ? hips : handover.Position + Vector3.up;
    }

    private static bool IsFinite(Vector3 value)
    {
        return !float.IsNaN(value.x) && !float.IsInfinity(value.x) &&
               !float.IsNaN(value.y) && !float.IsInfinity(value.y) &&
               !float.IsNaN(value.z) && !float.IsInfinity(value.z);
    }

    private void OnValidate()
    {
        minDropTypes = Mathf.Max(0, minDropTypes);
        maxDropTypes = Mathf.Max(minDropTypes, maxDropTypes);
        minLaunchSpeed = Mathf.Max(0f, minLaunchSpeed);
        maxLaunchSpeed = Mathf.Max(minLaunchSpeed, maxLaunchSpeed);

        if (drops == null) return;
        for (int i = 0; i < drops.Length; i++)
        {
            DropEntry entry = drops[i];
            entry.minAmount = Mathf.Max(0, entry.minAmount);
            entry.maxAmount = Mathf.Max(entry.minAmount, entry.maxAmount);
            drops[i] = entry;
        }
    }
}
