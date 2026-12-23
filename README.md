# FX Performance Auditor

A Unity editor tool that scans particle prefabs and ranks them by how far they go over budget. It simulates each prefab in an isolated scene and never saves changes to it.

Early version. Targets Unity 6.

## Install

In Unity, open **Window > Package Manager > + > Install package from git URL** and enter:

```
https://github.com/JoshOClock/particle-performance.git
```

Or copy `Editor/FxPerformanceAuditor.cs` into any `Editor` folder. It's one file.

## Use

1. Open **Window > Analysis > FX Performance Auditor**.
2. Set **Camera Z**, **FOV** and **Aspect** to match the game, or click **Copy Main Camera** with a gameplay scene open.
3. Pick a folder and click **Scan**, or right-click prefabs or folders and choose **Audit FX Performance**.
4. Hover a number or problem for the fix. Expand an effect to see its emitters. Double-click a row to open it.

Search matches effect, emitter and problem names. Drag column headers to move or resize them, and click one to sort.

The last scan is saved to `Library/FxPerformanceAudit.json` and reloads when the window opens.

The icon on the left of each row is ✔ within budget, ⚠ over budget, or ✖ more than double.

| Column | Meaning |
| --- | --- |
| Peak stack | Most transparent layers on any one spot, however small |
| Overdraw | Total transparent pixels drawn in the worst frame, in full screens. Already includes stacking |
| Particles | Most alive at once |
| Emitters | Active particle systems |
| No cull | Systems Unity can't pause off screen |
| Draws | Draw calls before batching |
| Tris | Most triangles at once |
| Tex MB | Texture memory, editor estimate |

## Settings

Budgets and default camera values are at the top of the script. Tune the budgets against effects you have profiled on a device.

## Limits

- Trails, sprites and ordinary meshes are not in the overdraw numbers. Mesh particles count as the full rectangle around the rotated mesh, so curved or hollow meshes read high.
- Emission from scripts or movement is not simulated.
- Shader cost is only a texture count, and shader checks rely on URP names.

## References

- [Particle system culling](https://unity.com/blog/engine-platform/particlesystem-performance-culling-tips)
- [Particle system GPU instancing](https://docs.unity3d.com/Manual/PartSysInstancing.html)

## License

MIT. See [LICENSE.md](LICENSE.md).
