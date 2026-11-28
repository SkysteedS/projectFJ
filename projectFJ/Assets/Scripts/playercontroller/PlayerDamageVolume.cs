using UnityEngine;

/// <summary>
/// 最简单的地形伤害体：碰到 Player 层的对象时，向 PlayerData 应用一次配置的伤害。
/// 玩家生命归零后的 Level Flow 事件由 PlayerData 统一分发。
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerDamageVolume : MonoBehaviour
{
    [SerializeField, Min(0f)] private float damage = 10000f;
    [SerializeField] private LayerMask playerLayers = 1 << 6;

    private void OnTriggerEnter(Collider other)
    {
        ApplyDamage(other);
    }

    private void OnCollisionEnter(Collision collision)
    {
        ApplyDamage(collision.collider);
    }

    private void ApplyDamage(Collider other)
    {
        if (other == null ||
            (playerLayers.value & (1 << other.gameObject.layer)) == 0)
        {
            return;
        }

        PlayerData playerData = other.GetComponentInParent<PlayerData>();
        if (playerData != null)
            playerData.ApplyDamage(damage);
    }
}
