using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 子弹视觉特效管理器：枪口、命中与手雷爆炸分别从自己的特效池租用、播放，并在粒子播完后归还。
/// - 只接收位置与 forward，不改 Prefab 内的粒子参数；
/// - 枪口 forward = 子弹速度方向；命中 forward = 子弹速度反方向；
/// - 回收依据 Prefab 自己的粒子播放状态，管理器不配置播放时长；
/// - 额外用 maxPlaybackGuardSeconds 兜底，防 Prefab 配置异常导致实例永不归还。
/// </summary>
[DisallowMultipleComponent]
public sealed class BulletEffectManager : MonoBehaviour
{
    [Header("日志")]
    [SerializeField, Tooltip("启用本组件的全部日志（含警告与错误）；默认关闭。")]
    private bool enableLogs = false;

    struct ActiveEffect
    {
        public BulletEffectPool Pool;
        public BulletEffectWork Work;
        public int LaunchFrame;
        public float Deadline;
    }

    [Header("特效池")]
    [Tooltip("枪口特效池：池组件上配置 MuzzleFlash Prefab 与 PoolSettings")]
    [SerializeField] BulletEffectPool muzzlePool;

    [Tooltip("命中特效池：池组件上配置 HitFlash Prefab 与 PoolSettings")]
    [SerializeField] BulletEffectPool hitPool;

    [Tooltip("手雷爆炸特效池：池组件上配置 GrenadeExplosion Prefab 与 PoolSettings")]
    [SerializeField] BulletEffectPool explosionPool;

    [Header("安全兜底")]
    [Tooltip("单个特效最长在外时间（s）：超过则强制归还，仅用于兜底异常 Prefab")]
    [Min(0.1f)] [SerializeField] float maxPlaybackGuardSeconds = 2f;

    readonly List<ActiveEffect> active = new List<ActiveEffect>(16);
    bool warnedMissingSetup;

    /// <summary>当前在外、尚未归还的特效数量（调试观测）。</summary>
    public int ActiveCount => active.Count;

    void Awake()
    {
        WarnIfMissingPoolOnce();
    }

    void LateUpdate()
    {
        float now = Time.unscaledTime;
        for (int i = active.Count - 1; i >= 0; i--)
        {
            ActiveEffect entry = active[i];
            if (entry.Work == null)
            {
                active.RemoveAt(i);
                continue;
            }

            // 发射当帧粒子系统还没完成第一次模拟，不在这里过早归还。
            bool simulated = Time.frameCount > entry.LaunchFrame;
            if ((simulated && !entry.Work.IsPlaying) || now >= entry.Deadline)
            {
                entry.Pool.Release(entry.Work);
                active.RemoveAt(i);
            }
        }
    }

    void OnDisable()
    {
        if (Application.isPlaying) ReleaseAll();
    }

    /// <summary>播放枪口特效：forward 应为子弹速度方向。</summary>
    public void PlayMuzzle(Vector3 position, Vector3 forward, bool power)
    {
        Play(muzzlePool, position, forward, power);
    }

    /// <summary>播放命中特效：forward 应为子弹速度反方向。</summary>
    public void PlayHit(Vector3 position, Vector3 forward, bool power)
    {
        Play(hitPool, position, forward, power);
    }

    /// <summary>播放手雷爆炸特效：forward 为起爆表面的法线或投掷物朝向。</summary>
    public void PlayExplosion(Vector3 position, Vector3 forward, bool power)
    {
        Play(explosionPool, position, forward, power);
    }

    void Play(BulletEffectPool pool, Vector3 position, Vector3 forward, bool power)
    {
        if (pool == null)
        {
            WarnIfMissingPoolOnce();
            return;
        }

        BulletEffectWork work = pool.Rent();
        if (work == null) return;

        work.Launch(new BulletEffectLaunch(
            position,
            RotationFromForward(forward),
            power));
        active.Add(new ActiveEffect
        {
            Pool = pool,
            Work = work,
            LaunchFrame = Time.frameCount,
            Deadline = Time.unscaledTime + Mathf.Max(0.1f, maxPlaybackGuardSeconds),
        });
    }

    void WarnIfMissingPoolOnce()
    {
        if (warnedMissingSetup) return;
        if (muzzlePool != null && hitPool != null && explosionPool != null) return;

        warnedMissingSetup = true;
        if (enableLogs) Debug.LogWarning($"[{nameof(BulletEffectManager)}] 特效池引用不完整：" +
                         $"MuzzlePool={(muzzlePool != null ? "有" : "缺")}，" +
                         $"HitPool={(hitPool != null ? "有" : "缺")}，" +
                         $"ExplosionPool={(explosionPool != null ? "有" : "缺")}。", this);
    }

    void ReleaseAll()
    {
        for (int i = 0; i < active.Count; i++)
        {
            ActiveEffect entry = active[i];
            if (entry.Work != null && entry.Pool != null)
                entry.Pool.Release(entry.Work);
        }
        active.Clear();
    }

    static Quaternion RotationFromForward(Vector3 forward)
    {
        if (forward.sqrMagnitude < 1e-8f) forward = Vector3.forward;
        forward.Normalize();

        Vector3 up = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.99f
            ? Vector3.right
            : Vector3.up;
        return Quaternion.LookRotation(forward, up);
    }
}
