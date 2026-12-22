# FX Performance Auditor

A Unity editor tool that scans particle prefabs and ranks them by how far they go over budget. It simulates each prefab in an isolated scene and never saves changes to it.

Early version. Targets Unity 6.

## Install

In Unity, open **Window > Package Manager > + > Install package from git URL** and enter:

```
https://github.com/JoshOClock/particle-perforrmance.git
```

Or copy `Editor/FxPerformanceAuditor.cs` into any `Editor` folder.

## Use

1. Open **Window > Analysis > FX Performance Auditor**.
2. Set the game view size. Open a gameplay scene, select an object where effects play, and click **Measure from Main Camera to selected scene object**. Overdraw numbers depend on this.
3. Pick a folder and click **Scan**.

To check specific effects, right-click prefabs or folders in the Project window and choose **Audit FX Performance**.

Set **Copies stacked** above 1 to see the cost of several instances overlapping. **Export CSV** saves the full results.

## Scores

Each score is a percentage of the budgets set in the window. A category reports its worst metric.

| Score | Based on |
| --- | --- |
| Overdraw | Deepest stack of layers, screens of transparent fill, fill x textures |
| CPU | Live particles, particle systems, costly modules |
| Draws | Emitters drawing at once, triangles |
| Memory | Textures used by the prefab |

The default budgets are starting points. Tune them against effects you have profiled on a device.

## Limits

- Shader cost is a count of assigned textures, not instructions.
- Trails, sprites and ordinary meshes are not included in overdraw. Mesh particles are estimated from their bounds.
- Rate over distance and script-driven emission are not simulated.
- Draws ignores batching, so it is a worst case.
- Texture memory is the editor's estimate and can differ from the device.

## License

MIT. See [LICENSE.md](LICENSE.md).
