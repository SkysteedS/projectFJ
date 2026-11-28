# Cel Shot VFX

当前版本已接入枪口、枪弹拖尾、命中与手雷爆炸运行时链路。枪弹拖尾直接挂在手枪 / 步枪弹预制体上，
不单独实例化一个拖尾 Prefab。

## 资产

| 资产 | 用途 |
|---|---|
| `Prefabs/MuzzleFlash_CelShot.prefab` | 枪口火焰：沿本地 +Z 发射窄锥形细长棱刺 |
| `Prefabs/HitFlash_CelShot.prefab` | 命中闪光：反向棱刺锥 + 短核心闪片 |
| `Prefabs/GrenadeExplosion_CelShot.prefab` | 手雷爆炸：放大的白热核心、64 颗外壳径向高亮菱形弹片、少量冷色碎片 |
| `Prefabs/TurretSmoke_CelShot.prefab` | 机枪塔受损暗红菱形烟：细小菱形持续向上锥形飘散，随机三轴翻转；`FixedDefenseSmoke` 按剩余生命反向调节密度 |
| `Materials/TurretSmokeGrayDiamond.mat` | 机枪塔烟柱的灰黑粒子层，占最大密度的 30% |
| `Meshes/SharpDiamond.asset` | 两端尖锐、四棱赤道面的八面体网格 |
| `Shaders/CelShotParticle.shader` | 两段式硬切面粒子材质 |
| `Shaders/CelShotTrail.shader` | 硬边、亮芯的拖尾材质 |

## 朝向约定

- `MuzzleFlash_CelShot`：Prefab 本地 **+Z = 枪口/子弹前进方向**。
- `HitFlash_CelShot`：Prefab 本地 **+Z = 子弹方向的反方向**；实例化时让 forward 指向法线外侧或朝射手一侧均可，由后续接线统一。
- 手枪 / 步枪弹：拖尾直接挂在子弹视觉根节点，自身不需要额外朝向。

枪口和命中的每颗粒子都使用 `Render Alignment = Velocity`：八面体网格的长轴是本地 Z，
因此棱形长边始终跟随该粒子自身的移动方向。粒子初始滚转固定为 0，不随机扭转长轴。

## 风格参数入口

- 棱刺长度：ParticleSystem `Main > Start Size > Z`。
- 棱刺粗细：`Main > Start Size > X/Y`。
- 枪口锥角：`Shape > Angle`，默认 10°。
- 命中锥角：`Sharp Reverse Spikes > Shape > Angle`，默认 42°。
- 棱形数量：`Emission > Bursts`。
- 生命周期淡出：`Color over Lifetime`。
- 枪弹拖尾：在 `PistolBullet` / `RifleBullet` Prefab 上配置；发射后延迟 `trailStartDelay`（默认 `0.1s`）再开始显示。
- 拖尾长度：子弹自身的 `TrailRenderer > Time`。
- 拖尾宽度：子弹自身的 `TrailRenderer > Width` 与 `Width Multiplier`。

## 视觉规则

- 不使用软边、烟雾或模糊贴图；轮廓由几何面片和硬边材质决定。
- 枪口和命中都由细长棱形组成，但命中锥角更宽、长度更短、方向反转。
- 拖尾保持单条高速彗星感，不叠加宽大的烟带。
- 爆炸核心保持白热；外围高亮暖黄菱形从球壳向外径向扩散，冷蓝只用于少量碎片反差，不使用烟雾贴图或冲击环。
- 机枪塔烟柱使用 `World` 渲染对齐，不沿速度拉长；粒子尺寸保持细小，通过随机初始旋转和持续三轴旋转表现翻面。
- 机枪塔满血时发射率为 0；生命降低后发射率按 `maxSmokeEmissionRate × (1 - 生命百分比)` 增加，当前最大值为 60 粒子 / 秒。
- `FixedDefenseSmoke` 只写发射率，不调用 `Play / Stop / Clear`；粒子的启停、生命周期和余量全部由 ParticleSystem 自行处理。
- 烟柱固定配比为 70% 暗红 + 30% 灰黑；最大密度时分别是 42 粒子 / 秒和 18 粒子 / 秒。
