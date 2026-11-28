using UnityEngine;

/// <summary>一次子弹特效初始化：提供世界位姿与 Buff 材质选择。</summary>
public readonly struct BulletEffectLaunch
{
    /// <summary>特效根位置（世界坐标）。</summary>
    public readonly Vector3 Position;

    /// <summary>特效根旋转（世界旋转）；枪口用子弹方向，命中用反向子弹方向。</summary>
    public readonly Quaternion Rotation;
    /// <summary>是否使用 Buff 材质变体。</summary>
    public readonly bool Power;

    public BulletEffectLaunch(Vector3 position, Quaternion rotation, bool power)
    {
        Position = position;
        Rotation = rotation;
        Power = power;
    }
}

/// <summary>
/// 枪口 / 命中类粒子特效的池元素。
/// - 池接口：缓存宿主引用与所属池，销毁时按统一契约报丧；
/// - Launch：摆放根节点，清空全部子 ParticleSystem 后从头播放；
/// - StopAndClear：停止发射并清空残留，由特效池在归还前统一调用；
/// - Prefab 自身关闭 Play On Awake，避免池激活瞬间先误播一次。
/// </summary>
[DisallowMultipleComponent]
public sealed class BulletEffectWork : MonoBehaviour, IPooledElement
{
    [System.Serializable]
    public sealed class MaterialVariant
    {
        [Tooltip("需要替换材质的粒子系统；Renderer 从该粒子系统所在物体获取")]
        [SerializeField] private ParticleSystem particleSystem;

        [Tooltip("Power = false 时使用的首材质；留空则恢复 Prefab 原始材质")]
        [SerializeField] private Material normalMaterial;

        [Tooltip("Power = true 时使用的首材质；留空则回退到 Normal / 原始材质")]
        [SerializeField] private Material powerMaterial;

        public ParticleSystem ParticleSystem => particleSystem;
        public Material NormalMaterial => normalMaterial;
        public Material PowerMaterial => powerMaterial;
    }

    private sealed class RendererMaterialCache
    {
        public Renderer Renderer;
        public Material[] Original;
        public Material[] Working;
    }

    [Header("Buff 材质映射")]
    [Tooltip("按 ParticleSystem 一对一配置首材质的 Normal / Buff 版本；多粒子系统可添加多条")]
    [SerializeField] private MaterialVariant[] materialVariants;

    [Header("日志")]
    [SerializeField] private bool enableLogs = true;
    [SerializeField] private bool logMaterialVariantDetails = true;

    Transform cachedTransform;
    GameObject cachedGameObject;
    ParticleSystem[] particleSystems;
    RendererMaterialCache[] rendererMaterialCaches;
    bool[] dirtyRenderers;
    bool materialVariantsCached;

    /// <summary>发牌的池；由池写入，业务不得修改。</summary>
    public IPool OwnPool { get; set; }

    /// <summary>池借用状态；由池写入，业务不得修改。</summary>
    public PooledState State { get; set; }

    /// <summary>宿主 Transform 缓存。</summary>
    public Transform CachedTransform => cachedTransform;

    /// <summary>宿主 GameObject 缓存。</summary>
    public GameObject CachedGameObject => cachedGameObject;

    /// <summary>当前是否仍有粒子存活（供调用方判断特效何时可以归还）。</summary>
    public bool IsPlaying
    {
        get
        {
            if (particleSystems == null) return false;
            for (int i = 0; i < particleSystems.Length; i++)
            {
                if (IsEnabledParticle(particleSystems[i]) && particleSystems[i].IsAlive(true))
                    return true;
            }
            return false;
        }
    }

    void Awake()
    {
        CacheHostReferences();
        StopAndClear();
    }

    /// <summary>缓存宿主与全部子粒子系统；关闭 Play On Awake，统一由 Launch 启动。</summary>
    public void CacheHostReferences()
    {
        cachedTransform = transform;
        cachedGameObject = gameObject;
        particleSystems = GetComponentsInChildren<ParticleSystem>(true);
        CacheMaterialVariants();

        for (int i = 0; i < particleSystems.Length; i++)
        {
            ParticleSystem particles = particleSystems[i];
            if (particles == null) continue;
            ParticleSystem.MainModule main = particles.main;
            main.playOnAwake = false;
        }
    }

    /// <summary>
    /// 发射一特效：只摆放根节点，清空每个子 ParticleSystem 的旧状态，再从时间 0 播放。
    /// 枪口根 +Z 指向子弹前进方向；命中根 +Z 指向子弹反方向。
    /// </summary>
    public void Launch(in BulletEffectLaunch launch)
    {
        if (cachedTransform == null) CacheHostReferences();

        cachedTransform.SetPositionAndRotation(launch.Position, launch.Rotation);
        LogMaterial(
            $"Launch：Power={launch.Power}，" +
            $"Variants={(materialVariants != null ? materialVariants.Length : 0)}，" +
            $"Renderers={(rendererMaterialCaches != null ? rendererMaterialCaches.Length : 0)}");
        ApplyMaterialVariant(launch.Power);

        for (int i = 0; i < particleSystems.Length; i++)
        {
            ParticleSystem particles = particleSystems[i];
            if (!IsEnabledParticle(particles)) continue;
            particles.Clear(true);
            particles.Play(true);
        }
    }

    /// <summary>停止所有子 ParticleSystem 并清空残留；池归还前必须调用。</summary>
    public void StopAndClear()
    {
        if (particleSystems == null) return;

        RestoreOriginalMaterials();

        for (int i = 0; i < particleSystems.Length; i++)
        {
            ParticleSystem particles = particleSystems[i];
            if (!IsEnabledParticle(particles)) continue;
            particles.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            particles.Clear(true);
        }
    }

    static bool IsEnabledParticle(ParticleSystem particles)
        => particles != null && particles.gameObject.activeSelf;

    private void CacheMaterialVariants()
    {
        if (materialVariantsCached)
            return;

        materialVariantsCached = true;
        if (materialVariants == null || materialVariants.Length == 0)
        {
            LogMaterial("初始化：未配置 Material Variants");
            return;
        }

        var cacheList = new System.Collections.Generic.List<RendererMaterialCache>();
        for (int i = 0; i < materialVariants.Length; i++)
        {
            MaterialVariant variant = materialVariants[i];
            ParticleSystem particles = variant != null ? variant.ParticleSystem : null;
            ParticleSystemRenderer renderer = particles != null
                ? particles.GetComponent<ParticleSystemRenderer>()
                : null;
            if (renderer == null)
            {
                LogMaterial(
                    $"初始化跳过 [{i}]：ParticleSystem={(particles != null)}，" +
                    $"Renderer={(renderer != null)}");
                continue;
            }

            if (FindRendererCache(cacheList, renderer) >= 0)
            {
                LogMaterial($"初始化 [{i}]：Renderer 已缓存，跳过重复项 {renderer.name}");
                continue;
            }

            Material[] materials = renderer.sharedMaterials;
            cacheList.Add(new RendererMaterialCache
            {
                Renderer = renderer,
                Original = materials,
                Working = (Material[])materials.Clone(),
            });
            LogMaterial(
                $"初始化 [{i}]：Particle={particles.name}，Renderer={renderer.name}，" +
                $"Slots={materials.Length}，Original0=" +
                $"{(materials.Length > 0 ? MaterialName(materials[0]) : "(无材质)")}，" +
                $"Normal={MaterialName(variant.NormalMaterial)}，" +
                $"Power={MaterialName(variant.PowerMaterial)}");
        }

        rendererMaterialCaches = cacheList.ToArray();
        dirtyRenderers = new bool[rendererMaterialCaches.Length];
        LogMaterial($"初始化完成：有效 Renderer={rendererMaterialCaches.Length}");
    }

    private void ApplyMaterialVariant(bool power)
    {
        if (rendererMaterialCaches == null || rendererMaterialCaches.Length == 0)
        {
            LogMaterial($"Apply 跳过：没有有效 Renderer，Power={power}");
            return;
        }

        for (int i = 0; i < rendererMaterialCaches.Length; i++)
        {
            RendererMaterialCache cache = rendererMaterialCaches[i];
            System.Array.Copy(cache.Original, cache.Working, cache.Original.Length);
            dirtyRenderers[i] = false;
        }

        for (int i = 0; i < materialVariants.Length; i++)
        {
            MaterialVariant variant = materialVariants[i];
            ParticleSystem particles = variant != null ? variant.ParticleSystem : null;
            ParticleSystemRenderer renderer = particles != null
                ? particles.GetComponent<ParticleSystemRenderer>()
                : null;
            if (renderer == null)
                continue;

            int cacheIndex = FindRendererCache(rendererMaterialCaches, renderer);
            if (cacheIndex < 0)
                continue;

            RendererMaterialCache cache = rendererMaterialCaches[cacheIndex];
            if (cache.Original.Length == 0)
            {
                LogMaterial($"Apply 跳过：Renderer {renderer.name} 没有材质槽");
                continue;
            }

            Material selected = power
                ? variant.PowerMaterial != null
                    ? variant.PowerMaterial
                    : variant.NormalMaterial
                : variant.NormalMaterial;
            if (selected == null)
                selected = cache.Original[0];

            cache.Working[0] = selected;
            dirtyRenderers[cacheIndex] = true;
            LogMaterial(
                $"Apply [{i}]：Power={power}，Renderer={renderer.name}，" +
                $"Original0={MaterialName(cache.Original[0])}，" +
                $"Selected={MaterialName(selected)}");
        }

        for (int i = 0; i < rendererMaterialCaches.Length; i++)
        {
            if (!dirtyRenderers[i])
                continue;

            RendererMaterialCache cache = rendererMaterialCaches[i];
            cache.Renderer.sharedMaterials = cache.Working;
            Material[] applied = cache.Renderer.sharedMaterials;
            LogMaterial(
                $"写入完成：Renderer={cache.Renderer.name}，" +
                $"Applied0={(applied.Length > 0 ? MaterialName(applied[0]) : "(无材质)")}");
        }
    }

    private void RestoreOriginalMaterials()
    {
        if (rendererMaterialCaches == null)
            return;

        for (int i = 0; i < rendererMaterialCaches.Length; i++)
        {
            RendererMaterialCache cache = rendererMaterialCaches[i];
            System.Array.Copy(cache.Original, cache.Working, cache.Original.Length);
            cache.Renderer.sharedMaterials = cache.Working;
            if (dirtyRenderers != null)
                dirtyRenderers[i] = false;
            Material[] restored = cache.Renderer.sharedMaterials;
            LogMaterial(
                $"恢复原始材质：Renderer={cache.Renderer.name}，" +
                $"Restored0={(restored.Length > 0 ? MaterialName(restored[0]) : "(无材质)")}");
        }
    }

    private void LogMaterial(string message)
    {
        if (!enableLogs || !logMaterialVariantDetails)
            return;

        Debug.Log(
            $"[{nameof(BulletEffectWork)}]「{name}」{message}",
            this);
    }

    private static string MaterialName(Material material)
    {
        return material != null ? material.name : "(null)";
    }

    private static int FindRendererCache(
        System.Collections.Generic.List<RendererMaterialCache> caches,
        Renderer renderer)
    {
        for (int i = 0; i < caches.Count; i++)
        {
            if (ReferenceEquals(caches[i].Renderer, renderer))
                return i;
        }
        return -1;
    }

    private static int FindRendererCache(RendererMaterialCache[] caches, Renderer renderer)
    {
        for (int i = 0; i < caches.Length; i++)
        {
            if (ReferenceEquals(caches[i].Renderer, renderer))
                return i;
        }
        return -1;
    }

    void OnDestroy()
    {
        if (!Application.isPlaying) return;
        ((IPooledElement)this).DestroyClaim();
    }
}
