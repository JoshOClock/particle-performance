# FX Performance Auditor

A Unity editor tool that scans particle prefabs and ranks them by how far they go over budget. It simulates each prefab in an isolated scene and never saves changes to it.

Early version. Targets Unity 6.

## Install

In Unity, open **Window > Package Manager > + > Install package from git URL** and enter:

```
https://github.com/JoshOClock/particle-perforrmance.git
```

Or copy `Editor/FxPerformanceAuditor.cs` into any `Editor` folder. It's one file.

## Use

1. Open **Window > Analysis > FX Performance Auditor**.
2. Pick a folder and click **Scan**, or right-click prefabs or folders and choose **Audit FX Performance**.
3. Hover a number or problem for the fix. Expand an effect to see its emitters, and click one to open it.

**OK** is within budget, **CHECK** is over, and **FIX** is more than double.

| Column | Meaning |
| --- | --- |
| Layers | Deepest stack of transparent layers |
| Fill | Transparent pixels drawn, where 1 is a full screen |
| Particles | Most alive at once |
| Emitters | Active particle systems |
| No cull | Systems Unity can't pause off screen |
| Draws | Draw calls before batching |
| Tris | Most triangles at once |
| Tex MB | Texture memory, editor estimate |

## Settings

Budgets are at the top of the script. Tune them against effects you have profiled on a device.

Fill is blank until `ScreenHeight` is set there. To get the value, open a gameplay scene, select an object where effects play, and click **Measure**.

## Limits

- Trails, sprites and ordinary meshes are not in the overdraw numbers. Mesh particles are a rough estimate.
- Emission from scripts or movement is not simulated.
- Shader cost is only a texture count, and shader checks rely on URP names.

## References

- [Particle system culling](https://unity.com/blog/engine-platform/particlesystem-performance-culling-tips)
- [Particle system GPU instancing](https://docs.unity3d.com/Manual/PartSysInstancing.html)

## License

MIT. See [LICENSE.md](LICENSE.md).
