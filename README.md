# FX Performance Auditor

A Unity editor tool that scans particle prefabs and ranks them by how far they go over budget. It simulates each prefab in an isolated scene and never saves changes to it.

Early version. Targets Unity 6.

## Install

In Unity, open **Window > Package Manager > + > Install package from git URL** and enter:

```
https://github.com/JoshOClock/particle-perforrmance.git
```

Or copy the `.cs` files from `Editor` into any `Editor` folder.

## Use

1. Open **Window > Analysis > FX Performance Auditor**.
2. Click **Create settings asset** and commit it, so the whole team shares one screen size and set of budgets.
3. Set the screen size once: open a gameplay scene, select an object where effects play, and click **Measure screen size**. Without it, Fill is left blank and everything else still works.
4. Pick a folder and click **Scan**. Click a column to sort by it.

To check specific effects, right-click prefabs or folders in the Project window and choose **Audit FX Performance**.

Set **Copies stacked** above 1 to see the cost of several instances overlapping. **Export CSV** saves the full results.

## Reading the results

Each effect is marked **GOOD**, **CHECK** (over budget) or **FIX** (more than twice the budget), with its main problem in plain words. Hover any problem or number to see why it matters and how to fix it.

Expand an effect to see its emitters and their problems. Click an emitter's name to open the prefab with that emitter selected.

## Numbers

Orange is over budget and red is more than twice the budget.

| Column | Meaning |
| --- | --- |
| Worst | The number furthest over its budget, as a percentage |
| Layers | Deepest stack of transparent layers |
| Avg layers | Average layers over the area the effect covers |
| Fill | Transparent pixels at the worst moment, where 1 is a full screen |
| Fill x tex | Fill multiplied by the textures on each material |
| Particles | Most particles alive at once |
| Systems | Active particle systems |
| Modules | World collision, lights, trails, external forces, expensive noise |
| No cull | Systems Unity must keep simulating off screen |
| Sim ms | Editor time to simulate one second, only for comparing effects |
| Draws | Most draw calls at once, before batching |
| Materials | Different materials in the prefab |
| Tris | Most triangles at once |
| Tex MB | Textures used by the prefab |

It also flags the reason a system can't be culled, prewarm, particle sorting, shadow casting, mesh particles without GPU instancing, lit shaders, alpha clipping, soft particles, distortion, and textures that are large, uncompressed or Read/Write enabled.

The default budgets are starting points. Tune them against effects you have profiled on a device.

## Limits

- Shader cost is a count of assigned textures, not instructions.
- Trails, sprites and ordinary meshes are not included in overdraw. Mesh particles are estimated from their bounds.
- Rotated particles are measured as if unrotated.
- Rate over distance and script-driven emission are not simulated.
- Changing or emitting from a playing system in script also stops Unity culling it. The scan can't see that.
- Shader flags rely on URP keyword names, so custom shaders may not trigger them.
- Texture memory is the editor's estimate and can differ from the device.

## References

- [Particle system culling](https://unity.com/blog/engine-platform/particlesystem-performance-culling-tips)
- [Particle system GPU instancing](https://docs.unity3d.com/Manual/PartSysInstancing.html)

## License

MIT. See [LICENSE.md](LICENSE.md).
