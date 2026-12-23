// FX Performance Auditor. Put this file in any Editor folder.
// Window > Analysis > FX Performance Auditor, or right-click prefabs/folders > Audit FX Performance
// Simulates particle prefabs and lists what they cost. Never modifies them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

public class FxPerformanceAuditor : EditorWindow
{
    // ---- Project settings: edit these ----

    static readonly Metric[] Metrics =
    {
        //         name         budget  format  effect value           emitter value      fix, then what the column means
        new Metric("Peak stack", 6f,    "0.0",  r => r.peakStack,      e => e.peakStack,  "Merge or remove emitters covering the same area. Lower rate or lifetime.",
            "Most transparent layers stacked on any one spot. Ignores how big that spot is, so use Overdraw for total GPU cost."),
        new Metric("Overdraw",  0.5f,   "0.00", r => r.overdraw,       e => e.overdraw,   "Lower Start Size or particle count. Crop empty texture space.",
            "Total transparent pixels drawn in the worst frame, in full screens. 0.5 = half a screen. Already counts every stacked layer, so don't multiply it by Peak stack. Shader cost is not included."),
        new Metric("Particles", 150f,   "0",    r => r.particles,      e => e.particles,  "Lower rate, burst count or lifetime.",
            "Most particles alive at once. Mainly CPU cost."),
        new Metric("Emitters",  8f,     "0",    r => r.emitters.Count, null,              "Merge similar emitters.",
            "Particle systems in the effect. Each one adds CPU cost and usually a draw call."),
        new Metric("No cull",   2f,     "0",    r => r.noCull,         null,              "Expand to see the cause. Local simulation space often fixes it.",
            "Emitters Unity keeps simulating when they are off screen."),
        new Metric("Draws",     8f,     "0",    r => r.draws,          null,              "Merge emitters or share materials.",
            "Most draw calls at once, before batching."),
        new Metric("Tris",      5000f,  "0",    r => r.tris,           null,              "Use billboards or simpler meshes.",
            "Most triangles at once. A normal particle is 2."),
        new Metric("Tex MB",    4f,     "0.0",  r => r.textureMB,      null,              "Lower texture Max Size. Check compression.",
            "Memory used by the effect's textures. Editor estimate. Textures shared with other effects count in full."),
    };

    const float DefaultCameraZ = -200f, DefaultFov = 60f, DefaultAspect = 9f / 19.5f;
    const int HeavyTextureCount = 3;
    const int LargeTextureSize = 1024;
    const float MaxSeconds = 5f;

    // --------------------------------------

    const string SavePath = "Library/FxPerformanceAudit.json";
    const int SaveVersion = 1; // raise when measurements change, so old numbers are not shown as current
    const int Grid = 64;
    const float Step = 0.1f;
    static readonly Color Red = new Color(1f, 0.45f, 0.4f), Orange = new Color(1f, 0.8f, 0.4f), Green = new Color(0.55f, 0.9f, 0.55f);

    class Metric
    {
        public readonly string name, format, fix, meaning;
        public readonly float budget;
        public readonly Func<Result, float> value;
        public readonly Func<Emitter, float> emitterValue; // null = effect only

        public Metric(string name, float budget, string format, Func<Result, float> value, Func<Emitter, float> emitterValue, string fix, string meaning)
        {
            this.name = name;
            this.budget = budget;
            this.format = format;
            this.value = value;
            this.emitterValue = emitterValue;
            this.fix = fix;
            this.meaning = meaning;
        }
    }

    // Everything saved to Library, so a scan survives closing the window or restarting Unity.
    [Serializable]
    class SaveData
    {
        public int version;
        public string folder = "", scanned = "";
        public float cameraZ = DefaultCameraZ, fov = DefaultFov, aspect = DefaultAspect;
        public List<Result> results = new List<Result>();
    }

    [Serializable]
    class Result
    {
        public string path;
        public float peakStack, overdraw, textureMB; // overdraw is in full screens
        public int particles, noCull, draws, tris;
        public List<Emitter> emitters = new List<Emitter>();
        public List<Issue> issues = new List<Issue>();
        public string Name => Path.GetFileNameWithoutExtension(path);
        public float Worst => Metrics.Max(m => m.value(this) / m.budget);
    }

    [Serializable]
    class Emitter
    {
        public string name, path;
        public int particles;
        public float peakStack, overdraw;
        public List<Issue> issues = new List<Issue>();

        // Only used during the scan.
        [NonSerialized] public ParticleSystem ps;
        [NonSerialized] public ParticleSystemRenderer renderer;
        [NonSerialized] public ParticleSystem.Particle[] buffer;
        [NonSerialized] public bool draws, transparent;
        [NonSerialized] public int trisEach;
    }

    [Serializable]
    class Issue
    {
        public string label, fix;
    }

    struct Quad
    {
        public int emitter;
        public Rect rect;
    }

    // A table row: an effect, or one of its emitters.
    class Row
    {
        public Result result;
        public Emitter emitter;
    }

    SaveData data = new SaveData();
    string search = "";
    MultiColumnTreeView table;
    Label status;

    float ScreenHeight => 2f * Mathf.Max(0.01f, Mathf.Abs(data.cameraZ)) * Mathf.Tan(data.fov * 0.5f * Mathf.Deg2Rad);

    [MenuItem("Window/Analysis/FX Performance Auditor")]
    static void Open() => GetWindow<FxPerformanceAuditor>("FX Performance");

    [MenuItem("Assets/Audit FX Performance")]
    static void AuditSelection() =>
        GetWindow<FxPerformanceAuditor>("FX Performance").Scan(Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath), true);

    // ------------------------------------------------------- Save / load

    void OnEnable()
    {
        try
        {
            if (File.Exists(SavePath)) data = JsonUtility.FromJson<SaveData>(File.ReadAllText(SavePath)) ?? new SaveData();
            if (data.version != SaveVersion) // keep the folder and camera, drop the outdated results
            {
                data.scanned = "";
                data.results.Clear();
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"FX Performance Auditor could not read {SavePath}: {ex.Message}");
        }
    }

    void Save()
    {
        data.version = SaveVersion;
        File.WriteAllText(SavePath, JsonUtility.ToJson(data, true));
    }

    // ------------------------------------------------------------ Window

    void CreateGUI()
    {
        rootVisualElement.Clear();

        var top = Bar();
        var folder = new ObjectField("Folder") { objectType = typeof(DefaultAsset), allowSceneObjects = false };
        folder.style.flexGrow = 1;
        folder.value = AssetDatabase.LoadAssetAtPath<DefaultAsset>(data.folder);
        folder.RegisterValueChangedCallback(e =>
        {
            data.folder = AssetDatabase.GetAssetPath(e.newValue);
            Save();
        });
        top.Add(folder);
        top.Add(new Button(() => { if (data.folder.Length > 0) Scan(new[] { data.folder }, false); }) { text = "Scan" });

        var camera = Bar();
        var z = Number(camera, "Camera Z", "Distance from the FX. -200 and 200 mean the same.", () => data.cameraZ, v => data.cameraZ = v);
        var fov = Number(camera, "FOV", "Vertical field of view, in degrees.", () => data.fov, v => data.fov = Mathf.Clamp(v, 1f, 179f));
        var aspect = Number(camera, "Aspect", "Screen width / height.", () => data.aspect, v => data.aspect = Mathf.Max(0.1f, v));
        camera.Add(new Button(() =>
        {
            if (!CopyMainCamera()) return;
            z.SetValueWithoutNotify(data.cameraZ);
            fov.SetValueWithoutNotify(data.fov);
            aspect.SetValueWithoutNotify(data.aspect);
        }) { text = "Copy Main Camera", tooltip = "Uses the distance to the selected scene object, or the camera's own Z if nothing is selected." });

        var find = Bar();
        var searchField = new ToolbarSearchField { tooltip = "Finds effects, emitters and problems." };
        searchField.style.flexGrow = 1;
        searchField.RegisterValueChangedCallback(e =>
        {
            search = e.newValue ?? "";
            Refresh();
        });
        find.Add(searchField);
        status = new Label();
        status.style.unityTextAlign = TextAnchor.MiddleLeft;
        find.Add(status);

        BuildTable();
        Refresh();
    }

    VisualElement Bar()
    {
        var bar = new VisualElement();
        bar.style.flexDirection = FlexDirection.Row;
        bar.style.flexShrink = 0;
        bar.style.marginTop = 2;
        rootVisualElement.Add(bar);
        return bar;
    }

    FloatField Number(VisualElement parent, string label, string tip, Func<float> get, Action<float> set)
    {
        var field = new FloatField(label) { value = get(), isDelayed = true, tooltip = tip + " Rescan after changing it." };
        field.labelElement.style.minWidth = 0;
        field.style.width = 130;
        field.RegisterValueChangedCallback(e =>
        {
            set(e.newValue);
            field.SetValueWithoutNotify(get());
            Save();
        });
        parent.Add(field);
        return field;
    }

    bool CopyMainCamera()
    {
        var cam = Camera.main;
        if (!cam)
        {
            ShowNotification(new GUIContent("No Main Camera in the open scenes"));
            return false;
        }
        var target = Selection.activeTransform;
        float distance = target && target != cam.transform
            ? Vector3.Dot(target.position - cam.transform.position, cam.transform.forward)
            : cam.transform.position.z;
        data.cameraZ = -Mathf.Max(0.01f, Mathf.Abs(distance));
        data.fov = cam.orthographic // same visible height as the orthographic camera
            ? 2f * Mathf.Atan(cam.orthographicSize / -data.cameraZ) * Mathf.Rad2Deg
            : cam.fieldOfView;
        data.aspect = cam.aspect;
        Save();
        return true;
    }

    void BuildTable()
    {
        table = new MultiColumnTreeView
        {
            viewDataKey = "fx-performance-table-3", // remembers column order and widths
            fixedItemHeight = 20,
            showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly,
            sortingMode = ColumnSortingMode.Custom
        };
        table.style.flexGrow = 1;
        table.columns.reorderable = true;
        table.columns.resizable = true;

        AddColumn("Status", 28, "\u2714 within budget\n\u26A0 over budget\n\u2716 more than double the budget", (cell, row) =>
        {
            if (row.emitter != null) return;
            float worst = row.result.Worst;
            cell.text = worst > 2f ? "\u2716" : worst > 1f ? "\u26A0" : "\u2714"; // cross, warning, check
            var over = Metrics.Where(m => m.value(row.result) > m.budget).Select(m => m.name).ToArray();
            cell.tooltip = over.Length == 0 ? "OK" : (worst > 2f ? "FIX: " : "CHECK: ") + string.Join(", ", over);
            cell.style.unityTextAlign = TextAnchor.MiddleCenter;
            Tint(cell, worst, Green);
        }, "");
        AddColumn("Effect", 220, "The effect prefab. Expand it to see its emitters. Double-click to open.", (cell, row) =>
        {
            cell.text = row.emitter == null ? row.result.Name : row.emitter.name;
            cell.tooltip = (row.emitter == null ? row.result.path : row.emitter.path) + "\nDouble-click to open.";
        });
        foreach (var m in Metrics)
            AddColumn(m.name, 65, $"{m.meaning}\n\nBudget: {m.budget}", (cell, row) =>
            {
                if (row.emitter != null && m.emitterValue == null) return;
                float value = row.emitter == null ? m.value(row.result) : m.emitterValue(row.emitter);
                cell.text = value.ToString(m.format);
                cell.tooltip = $"Budget {m.budget} per effect. {m.fix}";
                if (row.emitter != null) cell.tooltip += "\nThis emitter's own peak. Emitters peak at different times, so rows can add up to more than the effect.";
                Tint(cell, value / m.budget, StyleKeyword.Null);
            });
        AddColumn("Problems", 350, "Settings that cost performance. Hover a row for the fixes.", (cell, row) =>
        {
            var issues = row.emitter == null ? row.result.issues : row.emitter.issues;
            cell.text = string.Join("  |  ", issues.Select(x => x.label));
            cell.tooltip = string.Join("\n\n", issues.Select(x => $"{x.label}\n{x.fix}"));
        });
        table.columns.primaryColumnName = "Effect";

        table.columnSortingChanged += Refresh;
        table.itemsChosen += items => { foreach (var item in items.OfType<Row>()) OpenRow(item); };
        rootVisualElement.Add(table);
    }

    void AddColumn(string name, float width, string help, Action<Label, Row> bind, string title = null)
    {
        table.columns.Add(new Column
        {
            name = name,
            title = title ?? name,
            width = width,
            minWidth = Mathf.Min(40f, width),
            sortable = true,
            makeHeader = () =>
            {
                var header = new Label(title ?? name) { tooltip = help };
                header.style.flexGrow = 1;
                header.style.overflow = Overflow.Hidden;
                header.style.textOverflow = TextOverflow.Ellipsis;
                header.style.unityTextAlign = TextAnchor.MiddleLeft;
                return header;
            },
            bindHeader = _ => { }, // text and tooltip never change
            makeCell = () =>
            {
                var label = new Label();
                label.style.overflow = Overflow.Hidden; // never spill into the next column
                label.style.textOverflow = TextOverflow.Ellipsis;
                label.style.whiteSpace = WhiteSpace.NoWrap;
                label.style.unityTextAlign = TextAnchor.MiddleLeft;
                label.style.flexGrow = 1;
                label.style.flexShrink = 1;
                label.style.minWidth = 0;
                return label;
            },
            bindCell = (element, index) =>
            {
                var label = (Label)element; // cells are reused, so clear the old values
                label.text = label.tooltip = "";
                label.style.color = StyleKeyword.Null;
                bind(label, table.GetItemDataForIndex<Row>(index));
            }
        });
    }

    static void Tint(Label label, float ratio, StyleColor normal) =>
        label.style.color = ratio > 2f ? Red : ratio > 1f ? Orange : normal;

    // Applies search and sorting, then redraws.
    void Refresh()
    {
        if (table == null) return;
        var shown = Sorted(data.results.Where(Matches)).ToList();

        var items = new List<TreeViewItemData<Row>>();
        foreach (var r in shown)
        {
            int id = data.results.IndexOf(r) * 1000; // stable, so expanded rows stay expanded
            var children = r.emitters.Select((e, i) => new TreeViewItemData<Row>(id + i + 1, new Row { result = r, emitter = e })).ToList();
            items.Add(new TreeViewItemData<Row>(id, new Row { result = r }, children));
        }
        table.SetRootItems(items);
        table.Rebuild();
        status.text = data.scanned.Length == 0 ? "Not scanned yet" : $"{shown.Count} of {data.results.Count} effects, scanned {data.scanned}";
    }

    bool Matches(Result r)
    {
        bool Has(string text) => text.IndexOf(search.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
        return Has(r.path) || r.issues.Any(x => Has(x.label)) || r.emitters.Any(e => Has(e.name) || e.issues.Any(x => Has(x.label)));
    }

    IEnumerable<Result> Sorted(IEnumerable<Result> list)
    {
        var sort = table.sortedColumns.FirstOrDefault();
        if (sort == null) return list.OrderByDescending(r => r.Worst);
        bool up = sort.direction == SortDirection.Ascending;
        if (sort.columnName == "Effect") return up ? list.OrderBy(r => r.Name) : list.OrderByDescending(r => r.Name);

        var metric = Metrics.FirstOrDefault(m => m.name == sort.columnName);
        Func<Result, float> key = r => metric != null ? metric.value(r)
            : sort.columnName == "Problems" ? r.issues.Count + r.emitters.Sum(e => e.issues.Count) : r.Worst;
        return up ? list.OrderBy(key) : list.OrderByDescending(key);
    }

    static void OpenRow(Row row)
    {
        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(row.result.path);
        if (!asset || !AssetDatabase.OpenAsset(asset) || row.emitter == null) return;
        var stage = PrefabStageUtility.GetCurrentPrefabStage();
        if (stage == null) return;
        var root = stage.prefabContentsRoot.transform;
        var target = row.emitter.path.Length == 0 ? root : root.Find(row.emitter.path);
        if (target) Selection.activeGameObject = target.gameObject;
    }

    // -------------------------------------------------------------- Scan

    // keepOthers updates just these effects and leaves the rest of the saved results alone.
    void Scan(IEnumerable<string> assetPaths, bool keepOthers)
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            ShowNotification(new GUIContent("Exit Play mode to scan"));
            return;
        }
        var results = new List<Result>();
        var prefabs = assetPaths
            .SelectMany(p => AssetDatabase.IsValidFolder(p)
                ? AssetDatabase.FindAssets("t:Prefab", new[] { p }).Select(AssetDatabase.GUIDToAssetPath)
                : new[] { p })
            .Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
        try
        {
            for (int i = 0; i < prefabs.Length; i++)
            {
                if (EditorUtility.DisplayCancelableProgressBar("FX Performance Auditor", prefabs[i], (float)i / prefabs.Length)) return; // cancelled, keep the last scan
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabs[i]);
                if (!asset || !asset.GetComponentInChildren<ParticleSystem>(true)) continue;
                try { results.Add(Audit(prefabs[i])); }
                catch (Exception ex) { Debug.LogWarning($"FX Performance Auditor skipped {prefabs[i]}: {ex}", asset); }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }

        if (keepOthers) results.AddRange(data.results.Where(old => !prefabs.Contains(old.path)));
        data.results = results;
        data.scanned = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        Save();
        Refresh();
    }

    Result Audit(string path)
    {
        var r = new Result { path = path };
        var root = PrefabUtility.LoadPrefabContents(path); // isolated copy, never saved
        try
        {
            root.SetActive(true);
            float seconds = 0f;
            foreach (var ps in root.GetComponentsInChildren<ParticleSystem>()) // skips inactive emitters
            {
                var e = Describe(ps, root.transform);
                r.emitters.Add(e);
                if (!ps.proceduralSimulationSupported) r.noCull++;
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false;
                ps.randomSeed = 1; // same result every scan
                seconds = Mathf.Max(seconds, ps.main.startDelay.constantMax + ps.main.duration + ps.main.startLifetime.constantMax);
            }
            AuditTextures(root, r);

            // Parents simulate their children and sub-emitters.
            var parents = r.emitters.Select(e => e.ps)
                .Where(p => !p.transform.parent || !p.transform.parent.GetComponentInParent<ParticleSystem>()).ToList();
            int steps = Mathf.CeilToInt(Mathf.Clamp(seconds, Step, MaxSeconds) / Step);
            var frames = new List<List<Quad>>();

            for (int i = 0; i <= steps; i++)
            {
                foreach (var p in parents) p.Simulate(i == 0 ? 0f : Step, true, i == 0);

                var quads = new List<Quad>();
                int particles = 0, draws = 0, tris = 0;
                for (int n = 0; n < r.emitters.Count; n++)
                {
                    var e = r.emitters[n];
                    int alive = e.ps.particleCount;
                    e.particles = Mathf.Max(e.particles, alive);
                    particles += alive;
                    if (!e.draws || alive == 0) continue;
                    draws += e.ps.trails.enabled ? 2 : 1;
                    tris += alive * e.trisEach;
                    if (e.transparent) AddQuads(e, n, root.transform.position, ScreenHeight, quads);
                }
                r.particles = Mathf.Max(r.particles, particles);
                r.draws = Mathf.Max(r.draws, draws);
                r.tris = Mathf.Max(r.tris, tris);
                frames.Add(quads);
            }

            MeasurePeakStack(r, frames);
            MeasureOverdraw(r, frames, ScreenHeight, ScreenHeight * data.aspect);
            foreach (var e in r.emitters)
                if (e.particles == 0) AddIssue(e.issues, "Emitted nothing", "Started by script, movement or a sub-emitter? If not, delete it.");
            r.emitters.Sort((a, b) => b.overdraw.CompareTo(a.overdraw));
        }
        finally { PrefabUtility.UnloadPrefabContents(root); }
        return r;
    }

    static void AddIssue(List<Issue> list, string label, string fix) => list.Add(new Issue { label = label, fix = fix });

    // ------------------------------------------------------------ Checks

    static Emitter Describe(ParticleSystem ps, Transform root)
    {
        var r = ps.GetComponent<ParticleSystemRenderer>();
        var mat = r ? r.sharedMaterial : null;
        var e = new Emitter
        {
            ps = ps,
            renderer = r,
            buffer = new ParticleSystem.Particle[Mathf.Max(1, ps.main.maxParticles)],
            path = AnimationUtility.CalculateTransformPath(ps.transform, root),
            name = ps.name,
            draws = r && r.enabled && r.renderMode != ParticleSystemRenderMode.None,
            transparent = !mat || mat.renderQueue >= 2450,
            trisEach = 2
        };
        void Check(bool on, string label, string fix) { if (on) AddIssue(e.issues, label, fix); }

        var main = ps.main;
        Check(!ps.proceduralSimulationSupported, "No off-screen culling: " + CullBlocker(ps), "Turn it off if the effect doesn't need it.");
        Check(main.loop && main.prewarm, "Prewarm", "Turn off if the effect can start empty.");
        Check(main.loop && main.cullingMode == ParticleSystemCullingMode.AlwaysSimulate, "Always Simulate", "Set Culling Mode to Automatic.");
        Check(ps.collision.enabled && ps.collision.type == ParticleSystemCollisionType.World, "World collision", "Use Planes, or turn off.");
        Check(ps.lights.enabled, "Particle lights", "Use an additive glow sprite.");
        Check(ps.trails.enabled, "Trails (not in overdraw)", "Use a stretched billboard, or shorten them.");
        Check(ps.externalForces.enabled, "External forces", "Use Velocity or Force over Lifetime.");
        Check(ps.noise.enabled && (ps.noise.octaveCount > 1 || ps.noise.quality == ParticleSystemNoiseQuality.High),
            "Expensive noise", "Set Octaves to 1 and lower Quality.");
        if (!e.draws) return e;

        Check(r.sortMode != ParticleSystemSortMode.None, "Particle sorting", "Set Sort Mode to None.");
        Check(r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off, "Casts shadows", "Turn off Cast Shadows.");
        if (r.renderMode == ParticleSystemRenderMode.Mesh)
        {
            e.trisEach = 0;
            if (r.mesh)
                for (int i = 0; i < r.mesh.subMeshCount; i++) e.trisEach += (int)(r.mesh.GetIndexCount(i) / 3);
            Check(!r.enableGPUInstancing, "Mesh without GPU instancing", "Turn on in the Renderer module. The shader must support it.");
        }

        Check(!mat, "Missing material", "Assign one, or delete the emitter.");
        if (!mat) return e;
        int textures = mat.GetTexturePropertyNameIDs().Count(id => mat.GetTexture(id));
        Check(textures >= HeavyTextureCount, $"{textures} textures on material", "Use a simpler material.");
        string shader = mat.shader.name;
        Check(shader.Contains("Lit") && !shader.Contains("Unlit"), "Lit shader", "Use an unlit particle shader.");
        Check(mat.IsKeywordEnabled("_ALPHATEST_ON"), "Alpha clipping", "Turn off if blending looks the same.");
        Check(mat.IsKeywordEnabled("_SOFTPARTICLES_ON"), "Soft particles", "Turn off if it doesn't intersect geometry.");
        Check(mat.IsKeywordEnabled("_DISTORTION_ON"), "Distortion", "Copies the screen. Save for big moments.");
        return e;
    }

    // First setting that breaks procedural mode, which Unity needs to pause a system off screen.
    static string CullBlocker(ParticleSystem ps) =>
        ps.main.simulationSpace != ParticleSystemSimulationSpace.Local ? "world space" :
        ps.collision.enabled ? "collision" :
        ps.noise.enabled ? "noise" :
        ps.trails.enabled ? "trails" :
        ps.subEmitters.enabled ? "sub-emitters" :
        ps.limitVelocityOverLifetime.enabled ? "limit velocity" :
        ps.rotationBySpeed.enabled ? "rotation by speed" :
        ps.externalForces.enabled ? "external forces" :
        ps.trigger.enabled ? "triggers" :
        ps.emission.rateOverDistance.constantMax > 0f ? "rate over distance" : "see Inspector icon";

    static void AuditTextures(GameObject root, Result r)
    {
        var textures = root.GetComponentsInChildren<Renderer>().SelectMany(x => x.sharedMaterials).Where(m => m).Distinct()
            .SelectMany(m => m.GetTexturePropertyNameIDs().Select(id => m.GetTexture(id))).Where(t => t).Distinct().ToList();
        r.textureMB = textures.Sum(t => UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t)) / (1024f * 1024f);
        foreach (var t in textures)
            if (Mathf.Max(t.width, t.height) > LargeTextureSize)
                AddIssue(r.issues, $"{t.name} is {t.width}x{t.height}", "Lower Max Size in the import settings.");
    }

    // ---------------------------------------------------------- Overdraw

    static void AddQuads(Emitter e, int index, Vector3 center, float screenHeight, List<Quad> quads)
    {
        var ps = e.ps;
        var main = ps.main;
        var t = ps.transform;
        Vector3 scale = main.scalingMode == ParticleSystemScalingMode.Hierarchy ? t.lossyScale
            : main.scalingMode == ParticleSystemScalingMode.Local ? t.localScale : Vector3.one;
        bool isMesh = e.renderer.renderMode == ParticleSystemRenderMode.Mesh && e.renderer.mesh;
        bool isStretched = e.renderer.renderMode == ParticleSystemRenderMode.Stretch;
        bool isWorld = main.simulationSpace == ParticleSystemSimulationSpace.World;

        // Only Local alignment follows the transform. Velocity alignment is not handled.
        var meshRotation = e.renderer.alignment == ParticleSystemRenderSpace.Local ? t.rotation : Quaternion.identity;

        int count = ps.GetParticles(e.buffer);
        for (int i = 0; i < count; i++)
        {
            var p = e.buffer[i];
            Vector3 position = isWorld ? p.position : t.position + t.rotation * Vector3.Scale(scale, p.position);
            Vector3 size = Vector3.Scale(p.GetCurrentSize3D(ps), scale);
            if (isMesh)
            {
                // Screen-facing box around the rotated mesh. The camera looks along Z.
                var bounds = e.renderer.mesh.bounds;
                var rotation = meshRotation * Quaternion.Euler(p.rotation3D);
                position += rotation * Vector3.Scale(size, bounds.center);
                size = RotatedSize(rotation, Vector3.Scale(size, bounds.size));
            }
            float w = Mathf.Abs(size.x), h = Mathf.Abs(size.y);
            if (isStretched)
            {
                Vector3 velocity = isWorld ? p.totalVelocity : t.rotation * p.totalVelocity;
                float length = h * Mathf.Abs(e.renderer.lengthScale) + velocity.magnitude * Mathf.Abs(e.renderer.velocityScale);
                if (Mathf.Abs(velocity.x) > Mathf.Abs(velocity.y)) { h = w; w = length; }
                else h = length;
            }
            if (w <= 0f || h <= 0f) continue;
            if (!isMesh) // Max Particle Size in the Renderer module
            {
                float shrink = Mathf.Min(1f, e.renderer.maxParticleSize * screenHeight / Mathf.Max(w, h));
                w *= shrink;
                h *= shrink;
            }
            quads.Add(new Quad { emitter = index, rect = new Rect(position.x - center.x - w / 2f, position.y - center.y - h / 2f, w, h) });
        }
    }

    // Size of the axis-aligned box that fits a rotated box.
    static Vector3 RotatedSize(Quaternion rotation, Vector3 size)
    {
        Vector3 x = rotation * new Vector3(size.x, 0f, 0f), y = rotation * new Vector3(0f, size.y, 0f), z = rotation * new Vector3(0f, 0f, size.z);
        return new Vector3(
            Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x),
            Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y),
            Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
    }

    // Deepest stack of quads, on a grid fitted to the effect.
    static void MeasurePeakStack(Result r, List<List<Quad>> frames)
    {
        var all = frames.SelectMany(f => f).ToList();
        if (all.Count == 0) return;
        float minX = all.Min(q => q.rect.xMin), minY = all.Min(q => q.rect.yMin);
        float cell = Mathf.Max(all.Max(q => q.rect.xMax) - minX, all.Max(q => q.rect.yMax) - minY) / Grid;
        var total = new float[Grid * Grid];
        var own = new float[Grid * Grid];

        foreach (var frame in frames)
        {
            Array.Clear(total, 0, total.Length);
            foreach (var group in frame.GroupBy(q => q.emitter))
            {
                Array.Clear(own, 0, own.Length);
                foreach (var q in group) Splat(q.rect, minX, minY, cell, own);
                for (int i = 0; i < own.Length; i++) total[i] += own[i];
                r.emitters[group.Key].peakStack = Mathf.Max(r.emitters[group.Key].peakStack, own.Max());
            }
            r.peakStack = Mathf.Max(r.peakStack, total.Max());
        }
    }

    // Adds how much of each cell the quad covers, so tiny particles count correctly.
    static void Splat(Rect rect, float minX, float minY, float cell, float[] grid)
    {
        float x0 = (rect.xMin - minX) / cell, x1 = (rect.xMax - minX) / cell;
        float y0 = (rect.yMin - minY) / cell, y1 = (rect.yMax - minY) / cell;
        for (int y = Mathf.Max(0, (int)y0); y < Mathf.Min(Grid, y1); y++)
            for (int x = Mathf.Max(0, (int)x0); x < Mathf.Min(Grid, x1); x++)
                grid[y * Grid + x] += Mathf.Max(0f, Mathf.Min(x1, x + 1) - Mathf.Max(x0, x)) * Mathf.Max(0f, Mathf.Min(y1, y + 1) - Mathf.Max(y0, y));
    }

    // Transparent pixels drawn, where 1 = one full screen. Assumes the effect is at screen center.
    static void MeasureOverdraw(Result r, List<List<Quad>> frames, float screenHeight, float screenWidth)
    {
        float halfH = screenHeight / 2f, halfW = screenWidth / 2f;
        foreach (var frame in frames)
        {
            var overdraw = new float[r.emitters.Count];
            foreach (var q in frame)
            {
                float w = Mathf.Min(q.rect.xMax, halfW) - Mathf.Max(q.rect.xMin, -halfW);
                float h = Mathf.Min(q.rect.yMax, halfH) - Mathf.Max(q.rect.yMin, -halfH);
                if (w > 0f && h > 0f) overdraw[q.emitter] += w * h / (4f * halfW * halfH);
            }
            for (int i = 0; i < overdraw.Length; i++) r.emitters[i].overdraw = Mathf.Max(r.emitters[i].overdraw, overdraw[i]);
            r.overdraw = Mathf.Max(r.overdraw, overdraw.Sum());
        }
    }
}
