// FX Performance Auditor. Put this file in any Editor folder.
// Window > Analysis > FX Performance Auditor, or right-click prefabs/folders > Audit FX Performance
//
// Simulates every particle prefab and scores overdraw, CPU, draw calls/geometry and
// texture memory as a percentage of the budgets set in the window.
// Read-only: prefabs are loaded into an isolated scene and never saved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

public class FxPerformanceAuditor : EditorWindow
{
    const int Rows = 64;
    const float Step = 0.1f;
    const int AlphaTestQueue = 2450;

    enum SortBy { Worst, Overdraw, Cpu, Draws, Memory }

    class EmitterResult
    {
        public string path;
        public int peakAlive;
        public float peakLayers;
        public float peakFill;
        public float largest; // longest side as a fraction of screen height
        public int textures;
        public string shader = "";
        public readonly List<string> flags = new List<string>();
    }

    class PrefabResult
    {
        public string path;
        public float cost;       // peak of sum(fill * textures)
        public float peakLayers; // deepest grid cell, all emitters together
        public float peakFill;   // 1 = one full screen of transparent pixels
        public int peakParticles;
        public int systems;
        public int peakDraws;    // emitters drawing at once, before any batching
        public int peakTris;
        public int costlyModules;
        public int materials;
        public float textureMB;
        public string notes = "";
        public bool open;
        public List<EmitterResult> emitters = new List<EmitterResult>();
    }

    class Sim
    {
        public ParticleSystem ps;
        public ParticleSystemRenderer renderer;
        public EmitterResult result;
        public float[] grid;
        public ParticleSystem.Particle[] buffer;
        public bool counted;   // included in overdraw
        public bool draws;
        public int trisPerParticle;
    }

    [SerializeField] DefaultAsset folder;
    [SerializeField] float viewHeight = 10f;
    [SerializeField] float aspect = 9f / 19.5f;
    [SerializeField] Vector3 cameraAngles;
    [SerializeField] int copies = 1;
    [SerializeField] float maxSeconds = 5f;
    [SerializeField] bool showBudgets = true;
    [SerializeField] float maxLayers = 6f;
    [SerializeField] float maxFill = 0.5f;
    [SerializeField] float maxCost = 1.5f;
    [SerializeField] int maxTextures = 3;
    [SerializeField] int maxParticles = 150;
    [SerializeField] int maxSystems = 8;
    [SerializeField] int maxCostlyModules = 1;
    [SerializeField] int maxDraws = 8;
    [SerializeField] int maxTris = 5000;
    [SerializeField] float maxTextureMB = 4f;
    [SerializeField] SortBy sortBy = SortBy.Worst;

    readonly List<PrefabResult> results = new List<PrefabResult>();
    readonly List<string> errors = new List<string>();
    Vector2 scroll;

    int Cols => Mathf.Max(1, Mathf.RoundToInt(Rows * aspect));
    float Cell => viewHeight / Rows;

    [MenuItem("Window/Analysis/FX Performance Auditor")]
    static void Open() => GetWindow<FxPerformanceAuditor>("FX Performance");

    [MenuItem("Assets/Audit FX Performance", true)]
    static bool CanAuditSelection() => !EditorApplication.isPlayingOrWillChangePlaymode && SelectedPaths().Length > 0;

    [MenuItem("Assets/Audit FX Performance")]
    static void AuditSelection()
    {
        var paths = SelectedPaths();
        var window = GetWindow<FxPerformanceAuditor>("FX Performance");
        window.Scan(paths.Where(AssetDatabase.IsValidFolder).SelectMany(PrefabsIn)
            .Concat(paths.Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))));
    }

    static string[] SelectedPaths() => Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath)
        .Where(p => AssetDatabase.IsValidFolder(p) || p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)).ToArray();

    static IEnumerable<string> PrefabsIn(string folderPath) =>
        AssetDatabase.FindAssets("t:Prefab", new[] { folderPath }).Select(AssetDatabase.GUIDToAssetPath);

    // ------------------------------------------------------------ Scores
    // 1 = exactly on budget. Each category reports its worst metric.

    static float Ratio(float value, float budget) => value / Mathf.Max(0.0001f, budget);

    float Overdraw(PrefabResult r) => copies * Mathf.Max(Ratio(r.peakLayers, maxLayers), Ratio(r.peakFill, maxFill), Ratio(r.cost, maxCost));

    float Cpu(PrefabResult r) => Mathf.Max(copies * Ratio(r.peakParticles, maxParticles),
        copies * Ratio(r.systems, maxSystems), Ratio(r.costlyModules, Mathf.Max(1, maxCostlyModules)));

    float Draws(PrefabResult r) => copies * Mathf.Max(Ratio(r.peakDraws, maxDraws), Ratio(r.peakTris, maxTris));

    float Memory(PrefabResult r) => Ratio(r.textureMB, maxTextureMB); // shared between copies

    float Worst(PrefabResult r) => Mathf.Max(Mathf.Max(Overdraw(r), Cpu(r)), Mathf.Max(Draws(r), Memory(r)));

    // ---------------------------------------------------------------- UI

    void OnGUI()
    {
        folder = (DefaultAsset)EditorGUILayout.ObjectField("Folder", folder, typeof(DefaultAsset), false);

        EditorGUILayout.LabelField("Game view", EditorStyles.boldLabel);
        viewHeight = Mathf.Max(0.01f, EditorGUILayout.FloatField(
            new GUIContent("Visible height (units)", "World units from top to bottom of screen, at the depth where FX play."), viewHeight));
        aspect = Mathf.Clamp(EditorGUILayout.FloatField("Aspect (width / height)", aspect), 0.1f, 5f);
        cameraAngles = EditorGUILayout.Vector3Field("Camera angles", cameraAngles);
        using (new EditorGUI.DisabledScope(Camera.main == null || Selection.activeTransform == null))
            if (GUILayout.Button(new GUIContent("Measure from Main Camera to selected scene object",
                    "Open a battle scene and select a character first.")))
                MeasureView();

        EditorGUILayout.LabelField("Scan", EditorStyles.boldLabel);
        copies = Mathf.Max(1, EditorGUILayout.IntField(
            new GUIContent("Copies stacked", "Multiplies results. Use 4 to see four bunched-up shields."), copies));
        maxSeconds = Mathf.Clamp(EditorGUILayout.FloatField("Max seconds simulated", maxSeconds), 0.5f, 30f);
        showBudgets = EditorGUILayout.Foldout(showBudgets, "Budgets per effect", true);
        if (showBudgets)
        {
            EditorGUI.indentLevel++;
            maxLayers = EditorGUILayout.FloatField("Overdraw: layers", maxLayers);
            maxFill = EditorGUILayout.FloatField("Overdraw: fill (screens)", maxFill);
            maxCost = EditorGUILayout.FloatField("Overdraw: fill x textures", maxCost);
            maxTextures = EditorGUILayout.IntField("Textures per material (flag)", maxTextures);
            maxParticles = EditorGUILayout.IntField("CPU: live particles", maxParticles);
            maxSystems = EditorGUILayout.IntField("CPU: particle systems", maxSystems);
            maxCostlyModules = EditorGUILayout.IntField("CPU: costly modules", maxCostlyModules);
            maxDraws = EditorGUILayout.IntField("Draws: unbatched", maxDraws);
            maxTris = EditorGUILayout.IntField("Draws: triangles", maxTris);
            maxTextureMB = EditorGUILayout.FloatField("Memory: textures (MB)", maxTextureMB);
            EditorGUI.indentLevel--;
        }

        string folderPath = folder ? AssetDatabase.GetAssetPath(folder) : null;
        bool validFolder = !string.IsNullOrEmpty(folderPath) && AssetDatabase.IsValidFolder(folderPath);

        using (new EditorGUILayout.HorizontalScope())
        {
            using (new EditorGUI.DisabledScope(!validFolder || EditorApplication.isPlayingOrWillChangePlaymode))
                if (GUILayout.Button("Scan", GUILayout.Height(26)))
                {
                    Scan(PrefabsIn(folderPath));
                    GUIUtility.ExitGUI();
                }
            using (new EditorGUI.DisabledScope(results.Count == 0))
                if (GUILayout.Button("Export CSV", GUILayout.Height(26), GUILayout.Width(100)))
                {
                    ExportCsv();
                    GUIUtility.ExitGUI();
                }
        }

        if (errors.Count > 0)
            EditorGUILayout.HelpBox($"{errors.Count} prefab(s) could not be scanned. See Console.", MessageType.Warning);
        if (results.Count == 0) return;

        EditorGUI.BeginChangeCheck();
        sortBy = (SortBy)EditorGUILayout.EnumPopup("Sort by", sortBy);
        if (EditorGUI.EndChangeCheck()) Sort();

        HeaderRow();
        scroll = EditorGUILayout.BeginScrollView(scroll);
        foreach (var r in results) DrawResult(r);
        EditorGUILayout.EndScrollView();
    }

    static void HeaderRow()
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            EditorGUILayout.LabelField("Prefab (% of budget)", EditorStyles.boldLabel, GUILayout.MinWidth(140));
            foreach (var title in new[] { "Overdraw", "CPU", "Draws", "Memory", "" })
                GUILayout.Label(title, EditorStyles.boldLabel, GUILayout.Width(65));
        }
    }

    static void Score(float ratio)
    {
        var old = GUI.color;
        if (ratio > 1f) GUI.color = ratio > 2f ? new Color(1f, 0.45f, 0.4f) : new Color(1f, 0.8f, 0.4f);
        GUILayout.Label(ratio.ToString("P0"), GUILayout.Width(65));
        GUI.color = old;
    }

    void DrawResult(PrefabResult r)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            r.open = EditorGUILayout.Foldout(r.open, Path.GetFileNameWithoutExtension(r.path), true);
            Score(Overdraw(r));
            Score(Cpu(r));
            Score(Draws(r));
            Score(Memory(r));
            if (GUILayout.Button("Select", EditorStyles.miniButton, GUILayout.Width(65)))
            {
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(r.path);
                Selection.activeObject = asset;
                EditorGUIUtility.PingObject(asset);
            }
        }
        if (!r.open) return;

        EditorGUI.indentLevel++;
        EditorGUILayout.LabelField(
            $"Overdraw: {r.peakLayers * copies:0.0} layers, {r.peakFill * copies:0.00} screens, {r.cost * copies:0.00} with textures\n" +
            $"CPU: {r.peakParticles * copies} particles, {r.systems * copies} systems, {r.costlyModules} costly modules\n" +
            $"Draws: up to {r.peakDraws * copies}, {r.materials} materials, {r.peakTris * copies} tris\n" +
            $"Memory: {r.textureMB:0.0} MB textures (editor estimate)" + (r.notes.Length > 0 ? "\n" + r.notes : ""),
            EditorStyles.wordWrappedLabel);
        foreach (var e in r.emitters)
        {
            EditorGUILayout.LabelField(e.path, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                $"layers {e.peakLayers * copies:0.0}   fill {e.peakFill * copies:0.00}   alive {e.peakAlive * copies}   " +
                $"largest {e.largest:P0} of height   textures {e.textures}   {e.shader}", EditorStyles.wordWrappedLabel);
            if (e.flags.Count > 0)
                EditorGUILayout.LabelField(string.Join(", ", e.flags), EditorStyles.wordWrappedMiniLabel);
        }
        EditorGUI.indentLevel--;
        EditorGUILayout.Space(4);
    }

    void MeasureView()
    {
        var cam = Camera.main;
        float depth = Vector3.Dot(Selection.activeTransform.position - cam.transform.position, cam.transform.forward);
        viewHeight = cam.orthographic
            ? cam.orthographicSize * 2f
            : Mathf.Max(0.01f, 2f * depth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad));
        aspect = cam.aspect;
        cameraAngles = cam.transform.eulerAngles;
    }

    // -------------------------------------------------------------- Scan

    void Scan(IEnumerable<string> prefabPaths)
    {
        results.Clear();
        errors.Clear();
        var paths = prefabPaths.Distinct().ToArray();
        try
        {
            for (int i = 0; i < paths.Length; i++)
            {
                if (EditorUtility.DisplayCancelableProgressBar("FX Performance Auditor", paths[i], (float)i / paths.Length))
                    break;
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(paths[i]);
                if (!asset || asset.GetComponentInChildren<ParticleSystem>(true) == null) continue;
                try
                {
                    results.Add(Audit(paths[i]));
                }
                catch (Exception ex)
                {
                    errors.Add(paths[i]);
                    Debug.LogWarning($"FX Performance Auditor: {paths[i]}: {ex}", asset);
                }
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
        }
        Sort();
    }

    void Sort()
    {
        results.Sort((a, b) => Key(b).CompareTo(Key(a)));
        foreach (var r in results)
            r.emitters.Sort((a, b) => (b.peakFill * Mathf.Max(1, b.textures)).CompareTo(a.peakFill * Mathf.Max(1, a.textures)));
    }

    float Key(PrefabResult r)
    {
        switch (sortBy)
        {
            case SortBy.Overdraw: return Overdraw(r);
            case SortBy.Cpu: return Cpu(r);
            case SortBy.Draws: return Draws(r);
            case SortBy.Memory: return Memory(r);
            default: return Worst(r);
        }
    }

    PrefabResult Audit(string path)
    {
        var result = new PrefabResult { path = path };
        var root = PrefabUtility.LoadPrefabContents(path);
        try
        {
            root.SetActive(true);
            int cells = Cols * Rows;
            var sims = new List<Sim>();
            float seconds = 0f;

            foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false;
                ps.randomSeed = 12345; // same result every scan
                var sim = Describe(ps, root.transform, cells);
                sims.Add(sim);
                result.emitters.Add(sim.result);
                var main = ps.main;
                seconds = Mathf.Max(seconds, main.startDelay.constantMax + main.duration + main.startLifetime.constantMax);
            }
            seconds = Mathf.Clamp(seconds, Step, maxSeconds);
            result.systems = sims.Count(x => x.ps.gameObject.activeInHierarchy);
            result.costlyModules = sims.Where(x => x.ps.gameObject.activeInHierarchy).Sum(x => ModuleFlags(x));
            DescribeAssets(root, result);

            // Each top-level system drives its own children and sub-emitters.
            var tops = sims.Select(s => s.ps).Where(p => p.gameObject.activeInHierarchy && !HasSystemAbove(p)).ToList();
            foreach (var top in tops) top.Simulate(0f, true, true);

            var total = new float[cells];
            var toCamera = Quaternion.Inverse(Quaternion.Euler(cameraAngles));
            int steps = Mathf.CeilToInt(seconds / Step);

            for (int i = 0; i <= steps; i++)
            {
                if (i > 0)
                    foreach (var top in tops) top.Simulate(Step, true, false);

                Array.Clear(total, 0, cells);
                float cost = 0f;
                int particles = 0, draws = 0, tris = 0;
                foreach (var sim in sims)
                {
                    int alive = sim.ps.particleCount;
                    sim.result.peakAlive = Mathf.Max(sim.result.peakAlive, alive);
                    particles += alive;
                    if (sim.draws && alive > 0)
                    {
                        draws += sim.ps.trails.enabled ? 2 : 1;
                        tris += alive * sim.trisPerParticle;
                    }
                    if (!sim.counted) continue;
                    float fill = Splat(sim, root.transform.position, toCamera, total);
                    cost += fill * Mathf.Max(1, sim.result.textures);
                }
                result.peakParticles = Mathf.Max(result.peakParticles, particles);
                result.peakDraws = Mathf.Max(result.peakDraws, draws);
                result.peakTris = Mathf.Max(result.peakTris, tris);
                result.cost = Mathf.Max(result.cost, cost);
                result.peakFill = Mathf.Max(result.peakFill, total.Sum() / cells);
                result.peakLayers = Mathf.Max(result.peakLayers, total.Max());
            }

            foreach (var sim in sims) AddFlags(sim);
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
        return result;
    }

    static bool HasSystemAbove(ParticleSystem ps)
    {
        for (var t = ps.transform.parent; t; t = t.parent)
            if (t.GetComponent<ParticleSystem>()) return true;
        return false;
    }

    static Sim Describe(ParticleSystem ps, Transform root, int cells)
    {
        var r = ps.GetComponent<ParticleSystemRenderer>();
        var sim = new Sim
        {
            ps = ps,
            renderer = r,
            result = new EmitterResult { path = ps.transform == root ? root.name : AnimationUtility.CalculateTransformPath(ps.transform, root) },
            grid = new float[cells],
            buffer = new ParticleSystem.Particle[Mathf.Max(1, ps.main.maxParticles)]
        };

        var mat = r ? r.sharedMaterial : null;
        bool draws = r && r.enabled && r.renderMode != ParticleSystemRenderMode.None;
        bool opaque = mat && mat.renderQueue < AlphaTestQueue;
        sim.draws = draws && ps.gameObject.activeInHierarchy;
        sim.trisPerParticle = TrisPerParticle(r);
        sim.counted = draws && !opaque && ps.gameObject.activeInHierarchy;

        if (!ps.gameObject.activeInHierarchy) sim.result.flags.Add("inactive, not counted");
        else if (!draws) sim.result.flags.Add("not rendered");
        else if (opaque) sim.result.flags.Add("opaque, not counted");
        if (draws && !mat) sim.result.flags.Add("missing material");

        if (mat && mat.shader)
        {
            sim.result.shader = mat.shader.name;
            sim.result.textures = CountTextures(mat);
        }
        return sim;
    }

    static int TrisPerParticle(ParticleSystemRenderer r)
    {
        if (!r || r.renderMode != ParticleSystemRenderMode.Mesh) return 2;
        if (!r.mesh) return 0;
        long indices = 0;
        for (int i = 0; i < r.mesh.subMeshCount; i++) indices += r.mesh.GetIndexCount(i);
        return (int)(indices / 3);
    }

    // Flags settings that cost CPU or extra passes. Returns how many costly modules are on.
    static int ModuleFlags(Sim sim)
    {
        var ps = sim.ps;
        var flags = sim.result.flags;
        int costly = 0;
        void Costly(bool on, string text) { if (on) { costly++; flags.Add(text); } }
        void Note(bool on, string text) { if (on) flags.Add(text); }

        Costly(ps.collision.enabled && ps.collision.type == ParticleSystemCollisionType.World, "WORLD COLLISION");
        Costly(ps.lights.enabled, "PARTICLE LIGHTS");
        Costly(ps.trails.enabled, "TRAILS (overdraw not counted)");
        Costly(ps.externalForces.enabled, "EXTERNAL FORCES");
        Costly(ps.noise.enabled && (ps.noise.octaveCount > 1 || ps.noise.quality == ParticleSystemNoiseQuality.High), "EXPENSIVE NOISE");
        Note(ps.subEmitters.enabled, "sub-emitters");
        Note(ps.main.loop && ps.main.prewarm, "prewarm (spike on spawn)");
        Note(ps.main.loop && ps.main.cullingMode == ParticleSystemCullingMode.AlwaysSimulate, "simulates off screen");
        Note(sim.draws && sim.renderer.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off, "casts shadows");
        return costly;
    }

    static void DescribeAssets(GameObject root, PrefabResult result)
    {
        var renderers = root.GetComponentsInChildren<Renderer>(true);
        var materials = new HashSet<Material>(renderers.SelectMany(x => x.sharedMaterials).Where(m => m));
        var textures = new HashSet<Texture>();
        foreach (var mat in materials)
            foreach (int id in mat.GetTexturePropertyNameIDs())
            {
                var tex = mat.GetTexture(id);
                if (tex) textures.Add(tex);
            }
        result.materials = materials.Count;
        result.textureMB = textures.Sum(x => UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(x)) / (1024f * 1024f);

        var notes = new List<string>();
        var big = textures.Where(x => Mathf.Max(x.width, x.height) > 1024).Select(x => $"{x.name} {x.width}x{x.height}").ToArray();
        if (big.Length > 0) notes.Add("Large textures: " + string.Join(", ", big));
        int others = renderers.Count(x => !(x is ParticleSystemRenderer));
        if (others > 0) notes.Add($"{others} non-particle renderer(s), only their materials and textures are counted");
        int lights = root.GetComponentsInChildren<Light>(true).Length;
        if (lights > 0) notes.Add($"{lights} Light component(s)");
        int animators = root.GetComponentsInChildren<Animator>(true).Length;
        if (animators > 0) notes.Add($"{animators} Animator(s)");
        result.notes = string.Join("\n", notes);
    }

    // Textures assigned on the material. A proxy for shader cost, not an instruction count.
    static int CountTextures(Material mat)
    {
        int n = 0;
        var shader = mat.shader;
        for (int i = 0; i < shader.GetPropertyCount(); i++)
        {
            if (shader.GetPropertyType(i) != UnityEngine.Rendering.ShaderPropertyType.Texture) continue;
            string prop = shader.GetPropertyName(i);
            if (prop.StartsWith("unity_", StringComparison.Ordinal)) continue;
            if (mat.GetTexture(prop)) n++;
        }
        return n;
    }

    // Adds this emitter's quads to the grid. Returns fill in screens.
    float Splat(Sim sim, Vector3 center, Quaternion toCamera, float[] total)
    {
        var ps = sim.ps;
        var r = sim.renderer;
        var res = sim.result;
        int cols = Cols;
        float cell = Cell;
        float halfW = cols * cell * 0.5f, halfH = viewHeight * 0.5f;
        float sizeCap = r.maxParticleSize * Mathf.Max(viewHeight, viewHeight * aspect);

        var main = ps.main;
        var t = ps.transform;
        Vector3 scale = main.scalingMode == ParticleSystemScalingMode.Hierarchy ? t.lossyScale
            : main.scalingMode == ParticleSystemScalingMode.Local ? t.localScale : Vector3.one;
        bool isMesh = r.renderMode == ParticleSystemRenderMode.Mesh;
        Vector3 meshSize = isMesh && r.mesh ? r.mesh.bounds.size : Vector3.one;

        int count = ps.GetParticles(sim.buffer);
        Array.Clear(sim.grid, 0, sim.grid.Length);
        float sum = 0f, deepest = 0f;

        for (int i = 0; i < count; i++)
        {
            var p = sim.buffer[i];
            Vector3 world = ToWorld(main, t, scale, p.position);
            Vector3 view = toCamera * (world - center);
            Vector3 size = Vector3.Scale(p.GetCurrentSize3D(ps), scale);
            float w, h;

            if (isMesh)
            {
                w = Mathf.Abs(size.x * meshSize.x);
                h = Mathf.Abs(size.y * meshSize.y);
            }
            else
            {
                w = Mathf.Abs(size.x);
                h = main.startSize3D ? Mathf.Abs(size.y) : w;
                if (r.renderMode == ParticleSystemRenderMode.Stretch)
                {
                    Vector3 vel = toCamera * (main.simulationSpace == ParticleSystemSimulationSpace.World
                        ? p.totalVelocity : t.rotation * p.totalVelocity);
                    float length = h * Mathf.Abs(r.lengthScale) + vel.magnitude * Mathf.Abs(r.velocityScale);
                    if (Mathf.Abs(vel.x) > Mathf.Abs(vel.y)) { h = w; w = length; }
                    else h = length;
                }
                float longest = Mathf.Max(w, h);
                if (longest > sizeCap && longest > 0f)
                {
                    float k = sizeCap / longest;
                    w *= k;
                    h *= k;
                }
            }
            res.largest = Mathf.Max(res.largest, Mathf.Max(w, h) / viewHeight);

            // Exact overlap per cell, so particles smaller than a cell count correctly.
            float x0 = (view.x - w * 0.5f + halfW) / cell, x1 = (view.x + w * 0.5f + halfW) / cell;
            float y0 = (view.y - h * 0.5f + halfH) / cell, y1 = (view.y + h * 0.5f + halfH) / cell;
            int cx0 = Mathf.Max(0, Mathf.FloorToInt(x0)), cx1 = Mathf.Min(cols - 1, Mathf.FloorToInt(x1));
            int cy0 = Mathf.Max(0, Mathf.FloorToInt(y0)), cy1 = Mathf.Min(Rows - 1, Mathf.FloorToInt(y1));
            for (int cy = cy0; cy <= cy1; cy++)
            {
                float oy = Mathf.Min(y1, cy + 1) - Mathf.Max(y0, cy);
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    float a = oy * (Mathf.Min(x1, cx + 1) - Mathf.Max(x0, cx));
                    if (a <= 0f) continue;
                    int idx = cy * cols + cx;
                    sim.grid[idx] += a;
                    total[idx] += a;
                    sum += a;
                    deepest = Mathf.Max(deepest, sim.grid[idx]);
                }
            }
        }

        float fill = sum / (cols * Rows);
        res.peakFill = Mathf.Max(res.peakFill, fill);
        res.peakLayers = Mathf.Max(res.peakLayers, deepest);
        return fill;
    }

    static Vector3 ToWorld(ParticleSystem.MainModule main, Transform t, Vector3 scale, Vector3 pos)
    {
        switch (main.simulationSpace)
        {
            case ParticleSystemSimulationSpace.World:
                return pos;
            case ParticleSystemSimulationSpace.Custom when main.customSimulationSpace:
                return main.customSimulationSpace.TransformPoint(pos);
            default:
                return t.position + t.rotation * Vector3.Scale(scale, pos);
        }
    }

    void AddFlags(Sim sim)
    {
        var e = sim.result;
        if (!sim.counted) return;
        var ps = sim.ps;
        if (e.peakLayers * copies >= maxLayers) e.flags.Add("STACKS DEEP");
        if (e.peakFill * copies >= maxFill) e.flags.Add("COVERS A LOT");
        if (e.textures >= maxTextures) e.flags.Add("HEAVY MATERIAL");
        if (e.peakAlive == 0) e.flags.Add("emitted nothing (script or event driven?)");
        if (e.peakAlive >= ps.main.maxParticles) e.flags.Add("hits Max Particles");
        if (ps.emission.enabled && ps.emission.rateOverDistance.constantMax > 0f) e.flags.Add("rate over distance not simulated");
        if (sim.renderer.renderMode == ParticleSystemRenderMode.Mesh) e.flags.Add("mesh, estimated from bounds");
    }

    // --------------------------------------------------------------- CSV

    void ExportCsv()
    {
        string file = EditorUtility.SaveFilePanel("Export FX audit", "", "fx_performance.csv", "csv");
        if (string.IsNullOrEmpty(file)) return;
        var sb = new StringBuilder();
        sb.AppendLine("prefab,overdraw_ratio,cpu_ratio,draws_ratio,memory_ratio,prefab_layers,prefab_fill,prefab_particles,prefab_systems,prefab_draws,prefab_tris,prefab_texture_mb," +
                      "emitter,layers,fill,alive,largest_of_height,textures,shader,flags");
        foreach (var r in results)
            foreach (var e in r.emitters)
                sb.AppendLine(string.Join(",", new[]
                {
                    Q(r.path), N(Overdraw(r)), N(Cpu(r)), N(Draws(r)), N(Memory(r)),
                    N(r.peakLayers * copies), N(r.peakFill * copies), (r.peakParticles * copies).ToString(),
                    (r.systems * copies).ToString(), (r.peakDraws * copies).ToString(), (r.peakTris * copies).ToString(), N(r.textureMB),
                    Q(e.path), N(e.peakLayers * copies), N(e.peakFill * copies), (e.peakAlive * copies).ToString(),
                    N(e.largest), e.textures.ToString(), Q(e.shader), Q(string.Join("; ", e.flags))
                }));
        File.WriteAllText(file, sb.ToString());
        EditorUtility.RevealInFinder(file);
    }

    static string N(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
