using UnityEngine;

/// <summary>
/// GPU 状态数组的唯一 CPU 打包口径：一条 <see cref="EnemySubmitRecord"/> = 4 个 float4。
/// 怪物 B 档每帧提交与尸体 B 档起点必须共用这里，避免两边字段顺序漂移。
/// </summary>
public static class EnemyGpuStatePacking
{
    public const int VectorsPerRecord = 4;

    public static void Pack(
        in EnemySubmitRecord record,
        Vector4[] destination,
        int recordIndex)
    {
        int offset = recordIndex * VectorsPerRecord;
        destination[offset + 0] = new Vector4(
            record.Position.x,
            record.Position.y,
            record.Position.z,
            record.Velocity);
        destination[offset + 1] = new Vector4(
            record.Rotation.x,
            record.Rotation.y,
            record.Rotation.z,
            record.Rotation.w);
        destination[offset + 2] = new Vector4(
            record.Phase,
            record.HitPhase,
            record.HitTau,
            record.HitW);
        destination[offset + 3] = new Vector4(
            record.HitBone,
            record.HitAzimuthDeg,
            0f,
            0f);
    }
}
