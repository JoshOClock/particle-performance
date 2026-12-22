// FX Performance Auditor. Put this file in any Editor folder.
// Window > Analysis > FX Performance Auditor, or right-click prefabs/folders > Audit FX Performance
//
// Simulates every particle prefab and lists its overdraw, CPU, draw call, geometry and
// texture memory numbers. Budgets and screen size come from a shared FxAuditSettings asset.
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
    const int GridSize = 64;
    const float Step = 0.1f;
    const int AlphaTestQueue = 2450;
    const float ColumnWidth = 68f, NameWidth = 220f, StatusWidth = 50f, ProblemWidth = 210f;
    static readonly Color FixColor = new Color(1f, 0.45f, 0.4f), CheckColor = new Color(1f, 0.8f, 0.4f), GoodColor = new Color(0.55f, 0.9f, 0.55f);

    class EmitterResult
    {
        public string path, transformPath;
        public int peakAlive;
        public float peakLayers, averageLayers;
        public float peakFill = float.NaN; // NaN = screen size not set
        public float largest;              // longest side of any particle, in world units
        public int textures;
        public string shader = "";
        public readonly List<FxAuditIssue> issues = new List<FxAuditIssue>();
    }

    class PrefabResult
    {
        public string path;
        public float peakLayers, averageLayers;
        public float peakFill = float.NaN, peakCost = float.NaN;
        public int peakParticles, systems, costlyModules, uncullable;
        public int peakDraws; // before any batching
        public int peakTris, materials;
        public float textureMB;
        public float simMs;   // editor time per simulated second
        public readonly List<FxAuditIssue> issues = new List<FxAuditIssue>();
        public bool open;
        public List<EmitterResult> emitters = new List<EmitterResult>();
    }

    struct Quad
    {
        public int sim;
        public float x0, y0, x1, y1;
    }

    class Sim
    {
        public ParticleSystem ps;
        public ParticleSystemRenderer renderer;
        public EmitterResult result;
        public ParticleSystem.Particle[] buffer;
        public bool counted;   // included in overdraw
        public bool draws;
        public bool procedural; // Unity can stop simulating it off screen
        public int trisPerParticle;
    }

    class Metric
    {
        public string name, tip, format;
        public string problem = "", fix = ""; // shown to artists when over budget
        public Func<PrefabResult, float> value;
        public Func<float> budget; // null = information only
    }

    [SerializeField] DefaultAsset folder;
    [SerializeField] FxAuditSettings settings;
    [SerializeField] bool showSettings;
    [SerializeField] int copies = 1;
    [SerializeField] float maxSeconds = 5f;
    [SerializeField] int sortColumn;

    readonly List<PrefabResult> results = new List<PrefabResult>();
    readonly List<string> errors = new List<string>();
    FxAuditSettings defaults;
    Editor settingsEditor;
    Metric[] metrics;
    Vector2 scroll;

    FxAuditSettings S => settings ? settings : defaults;
    bool HasView => S.viewHeight > 0f;

    void OnEnable()
    {
        defaults = CreateInstance<FxAuditSettings>();
        defaults.hideFlags = HideFlags.HideAndDontSave;
        if (!settings)
            settings = AssetDatabase.FindAssets("t:FxAuditSettings").Select(AssetDatabase.GUIDToAssetPath)
                .Select(AssetDatabase.LoadAssetAtPath<FxAuditSettings>).FirstOrDefault(x => x);

        metrics = new[]
        {
            new Metric { name = "Worst", tip = "The number furthest over its budget. 100% = on budget.", format = "P0", value = Worst, budget = () => 1f },
            new Metric { name = "Layers", problem = "Too many layers", fix = "Click an emitter's name to open it, then turn emitters off one at a time. Remove or merge the ones you don't miss, and bake soft glows into one texture.", tip = "Deepest stack of transparent layers.", format = "0.0", value = r => r.peakLayers * copies, budget = () => S.peakLayers },
            new Metric { name = "Avg layers", problem = "Layers stack everywhere", fix = "Spread particles out, or lower Rate over Time, burst Count or Start Lifetime.", tip = "Average layers over the area the effect covers, across its lifetime.", format = "0.0", value = r => r.averageLayers * copies, budget = () => S.averageLayers },
            new Metric { name = "Fill", problem = "Covers too much screen", fix = "Lower Start Size on the biggest emitters, or use fewer, stronger particles.", tip = "Transparent pixels at the worst moment. 1 = one full screen. Needs the screen size.", format = "0.00", value = r => r.peakFill * copies, budget = () => S.screenFill },
            new Metric { name = "Fill x tex", problem = "Heavy material on big particles", fix = "Use a simpler material on the emitters that cover the most screen.", tip = "Fill multiplied by the textures on each material.", format = "0.00", value = r => r.peakCost * copies, budget = () => S.fillTimesTextures },
            new Metric { name = "Particles", problem = "Too many particles", fix = "Lower Rate over Time, burst Count or Start Lifetime.", tip = "Most particles alive at once.", format = "0", value = r => r.peakParticles * copies, budget = () => S.particles },
            new Metric { name = "Systems", problem = "Too many emitters", fix = "Merge emitters that look alike, and delete ones you don't miss.", tip = "Active particle systems.", format = "0", value = r => r.systems * copies, budget = () => S.systems },
            new Metric { name = "Modules", problem = "Too many costly modules", fix = "Expand the effect to see which emitters use them, and turn off the ones that don't show.", tip = "Costly modules: world collision, lights, trails, external forces, expensive noise.", format = "0", value = r => r.costlyModules * copies, budget = () => S.costlyModules },
            new Metric { name = "No cull", problem = "Keeps running off screen", fix = "Expand the effect to see which setting causes it. Local Simulation Space is often enough.", tip = "Systems Unity must keep simulating off screen. Expand the prefab for the reason.", format = "0", value = r => r.uncullable * copies, budget = () => S.uncullableSystems },
            new Metric { name = "Sim ms", tip = "Editor time to simulate one second. Only for comparing effects with each other.", format = "0.00", value = r => r.simMs * copies },
            new Metric { name = "Draws", problem = "Too many draw calls", fix = "Merge emitters, or share one material between them.", tip = "Most draw calls at once, before any batching.", format = "0", value = r => r.peakDraws * copies, budget = () => S.draws },
            new Metric { name = "Materials", problem = "Too many materials", fix = "Put textures on one sheet so emitters can share a material.", tip = "Different materials in the prefab.", format = "0", value = r => r.materials, budget = () => S.materials },
            new Metric { name = "Tris", problem = "Too many triangles", fix = "Use simpler meshes, fewer mesh particles, or billboards.", tip = "Most triangles at once.", format = "0", value = r => r.peakTris * copies, budget = () => S.triangles },
            new Metric { name = "Tex MB", problem = "Textures use too much memory", fix = "Lower Max Size in the texture import settings and reuse textures from other effects.", tip = "Textures used by the prefab. Editor estimate.", format = "0.0", value = r => r.textureMB, budget = () => S.textureMB },
        };
        sortColumn = Mathf.Clamp(sortColumn, 0, metrics.Length - 1);
    }

    void OnDisable()
    {
        DestroyImmediate(settingsEditor);
        DestroyImmediate(defaults);
    }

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

    static float Ratio(float value, float budget) => value / Mathf.Max(0.0001f, budget);

    float Worst(PrefabResult r)
    {
        WorstMetric(r, out float ratio);
        return ratio;
    }

    Metric WorstMetric(PrefabResult r, out float ratio)
    {
        Metric worst = null;
        ratio = 0f;
        for (int i = 1; i < metrics.Length; i++) // 0 is the Worst column itself
        {
            if (metrics[i].budget == null) continue;
            float value = metrics[i].value(r);
            if (float.IsNaN(value) || value <= 0f) continue;
            float current = Ratio(value, metrics[i].budget());
            if (current <= ratio) continue;
            ratio = current;
            worst = metrics[i];
        }
        return worst;
    }

    // ---------------------------------------------------------------- UI

    void OnGUI()
    {
        folder = (DefaultAsset)EditorGUILayout.ObjectField("Folder", folder, typeof(DefaultAsset), false);
        DrawSettings();
        copies = Mathf.Max(1, EditorGUILayout.IntField(
            new GUIContent("Copies stacked", "Multiplies results. Use 4 to see four overlapping shields."), copies));
        maxSeconds = Mathf.Clamp(EditorGUILayout.FloatField("Max seconds simulated", maxSeconds), 0.5f, 30f);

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

        scroll = EditorGUILayout.BeginScrollView(scroll);
        DrawHeader();
        foreach (var r in results) DrawResult(r);
        EditorGUILayout.EndScrollView();
    }

    void DrawSettings()
    {
        settings = (FxAuditSettings)EditorGUILayout.ObjectField("Settings", settings, typeof(FxAuditSettings), false);
        if (!settings)
        {
            EditorGUILayout.HelpBox("Using default budgets with no screen size. Create a settings asset to change them and share them with the team.", MessageType.Info);
            if (GUILayout.Button("Create settings asset"))
            {
                CreateSettings();
                GUIUtility.ExitGUI();
            }
            return;
        }

        if (!HasView)
            EditorGUILayout.HelpBox("Screen size is not set, so Fill is blank. Open a gameplay scene, select an object where FX play, and click Measure.", MessageType.Info);
        using (new EditorGUI.DisabledScope(Camera.main == null || Selection.activeTransform == null))
            if (GUILayout.Button("Measure screen size: Main Camera to selected object"))
                MeasureView();

        showSettings = EditorGUILayout.Foldout(showSettings, "Screen size and budgets", true);
        if (!showSettings) return;
        EditorGUI.indentLevel++;
        Editor.CreateCachedEditor(settings, null, ref settingsEditor);
        settingsEditor.OnInspectorGUI();
        EditorGUILayout.LabelField("Rescan after changing the screen size.", EditorStyles.miniLabel);
        EditorGUI.indentLevel--;
    }

    void CreateSettings()
    {
        string path = EditorUtility.SaveFilePanelInProject("Create FX audit settings", "FxAuditSettings", "asset", "");
        if (string.IsNullOrEmpty(path)) return;
        settings = CreateInstance<FxAuditSettings>();
        AssetDatabase.CreateAsset(settings, path);
        AssetDatabase.SaveAssets();
        showSettings = true;
    }

    void MeasureView()
    {
        var cam = Camera.main;
        float depth = Vector3.Dot(Selection.activeTransform.position - cam.transform.position, cam.transform.forward);
        if (!cam.orthographic && depth <= 0f)
        {
            ShowNotification(new GUIContent("The selected object is behind the camera"));
            return;
        }
        if (!AssetDatabase.MakeEditable(AssetDatabase.GetAssetPath(settings))) // version control checkout
        {
            ShowNotification(new GUIContent("Could not check out the settings asset"));
            return;
        }
        Undo.RecordObject(settings, "Measure FX screen size");
        settings.viewHeight = cam.orthographic
            ? cam.orthographicSize * 2f
            : 2f * depth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        settings.aspect = cam.aspect;
        settings.cameraAngles = cam.transform.eulerAngles;
        EditorUtility.SetDirty(settings);
        AssetDatabase.SaveAssetIfDirty(settings);
        ShowNotification(new GUIContent($"Screen is {settings.viewHeight:0.##} units tall. Rescan to update."));
    }

    void DrawHeader()
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Label("Effect (hover anything for help, click a column to sort)", EditorStyles.miniLabel, GUILayout.Width(NameWidth + StatusWidth + ProblemWidth + 8f));
            for (int i = 0; i < metrics.Length; i++)
            {
                var label = new GUIContent(metrics[i].name, metrics[i].tip);
                if (GUILayout.Toggle(sortColumn == i, label, EditorStyles.toolbarButton, GUILayout.Width(ColumnWidth)) && sortColumn != i)
                {
                    sortColumn = i;
                    Sort();
                    GUIUtility.ExitGUI();
                }
            }
        }
    }

    void DrawResult(PrefabResult r)
    {
        var top = WorstMetric(r, out float worst);
        using (new EditorGUILayout.HorizontalScope())
        {
            var rect = GUILayoutUtility.GetRect(NameWidth, EditorGUIUtility.singleLineHeight, GUILayout.Width(NameWidth));
            r.open = EditorGUI.Foldout(rect, r.open, new GUIContent(Path.GetFileNameWithoutExtension(r.path), r.path), true);

            string status = worst > 2f ? "FIX" : worst > 1f ? "CHECK" : "GOOD";
            string problem = worst > 1f ? top.problem : "";
            string help = worst > 1f ? MetricHelp(top, r) : "Every number is within budget.";
            Tinted(BudgetColor(worst, GoodColor), new GUIContent(status, help), StatusWidth);
            GUILayout.Label(new GUIContent(problem, help), GUILayout.Width(ProblemWidth));

            foreach (var m in metrics)
            {
                float value = m.value(r);
                float ratio = m.budget != null && value > 0f ? Ratio(value, m.budget()) : 0f;
                Tinted(BudgetColor(ratio, GUI.color), new GUIContent(Text(value, m.format), MetricHelp(m, r)), ColumnWidth);
            }
            if (GUILayout.Button(new GUIContent("Open", "Open this effect for editing."), EditorStyles.miniButton, GUILayout.Width(55)))
            {
                OpenEmitter(r, "");
                GUIUtility.ExitGUI();
            }
        }
        if (!r.open) return;

        foreach (var issue in r.issues) DrawIssue(issue, 16f);
        foreach (var e in r.emitters)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(16f);
                if (GUILayout.Button(new GUIContent(e.path, "Open the effect and select this emitter."), EditorStyles.linkLabel))
                {
                    OpenEmitter(r, e.transformPath);
                    GUIUtility.ExitGUI();
                }
                GUILayout.FlexibleSpace();
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(32f);
                Number("layers", (e.peakLayers * copies).ToString("0.0"), "Most see-through layers this emitter puts on one spot.");
                Number("avg", (e.averageLayers * copies).ToString("0.0"), "Average layers over the area it covers.");
                Number("fill", Text(e.peakFill * copies, "0.00"), "See-through pixels it draws. 1 = one full screen.");
                Number("particles", (e.peakAlive * copies).ToString(), "Most particles alive at once.");
                Number("largest", e.largest.ToString("0.##"), "Longest side of its biggest particle, in world units.");
                Number("textures", e.textures.ToString(), "Textures assigned on its material.");
                GUILayout.Label(new GUIContent(e.shader, "The material's shader."), EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
            }
            foreach (var issue in EmitterIssues(e)) DrawIssue(issue, 32f);
        }
        EditorGUILayout.Space(6);
    }

    static Color BudgetColor(float ratio, Color fine) => ratio > 2f ? FixColor : ratio > 1f ? CheckColor : fine;

    static void Tinted(Color color, GUIContent content, float width)
    {
        var old = GUI.color;
        GUI.color = color;
        GUILayout.Label(content, GUILayout.Width(width));
        GUI.color = old;
    }

    static void Number(string name, string value, string tip) =>
        GUILayout.Label(new GUIContent($"{name} {value}", tip), EditorStyles.miniLabel);

    static void DrawIssue(FxAuditIssue issue, float indent)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Space(indent);
            var old = GUI.color;
            if (issue.level == FxAuditIssue.Level.Fix) GUI.color = FixColor;
            else if (issue.level == FxAuditIssue.Level.Check) GUI.color = CheckColor;
            GUILayout.Label(new GUIContent(issue.title, issue.Tooltip), EditorStyles.helpBox, GUILayout.ExpandWidth(false));
            GUI.color = old;
            GUILayout.FlexibleSpace();
        }
    }

    string MetricHelp(Metric m, PrefabResult r)
    {
        if (m.budget == null) return m.tip;
        float value = m.value(r);
        if (float.IsNaN(value)) return m.tip;
        string text = $"{m.tip}\n\n{Text(value, m.format)}, budget {Text(m.budget(), m.format)}";
        return Ratio(value, m.budget()) > 1f && m.fix.Length > 0 ? $"{text}\n\nHOW TO FIX\n{m.fix}" : text;
    }

    // Overdraw problems depend on the budgets and copies set in the window, so they are worked out here.
    IEnumerable<FxAuditIssue> EmitterIssues(EmitterResult e)
    {
        if (e.peakLayers * copies > S.peakLayers) yield return FxAuditIssue.Stacks;
        if (e.peakFill * copies > S.screenFill) yield return FxAuditIssue.Covers;
        if (e.textures >= S.texturesPerMaterial) yield return FxAuditIssue.HeavyMaterial;
        foreach (var issue in e.issues) yield return issue;
    }

    static void OpenEmitter(PrefabResult r, string transformPath)
    {
        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(r.path);
        if (!asset || !AssetDatabase.OpenAsset(asset)) return;
        var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
        if (stage == null || stage.assetPath != r.path) return;
        var root = stage.prefabContentsRoot.transform;
        var target = transformPath.Length == 0 ? root : root.Find(transformPath);
        if (target) Selection.activeGameObject = target.gameObject;
    }

    static string Text(float value, string format) => float.IsNaN(value) ? "-" : value.ToString(format);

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
        var value = metrics[sortColumn].value;
        float Key(float v) => float.IsNaN(v) ? -1f : v; // unknown goes last
        results.Sort((a, b) => Key(value(b)).CompareTo(Key(value(a))));
        foreach (var r in results)
            r.emitters.Sort((a, b) => b.peakLayers.CompareTo(a.peakLayers));
    }

    PrefabResult Audit(string path)
    {
        var result = new PrefabResult { path = path };
        var root = PrefabUtility.LoadPrefabContents(path);
        try
        {
            root.SetActive(true);
            var sims = new List<Sim>();
            float seconds = 0f;

            foreach (var ps in root.GetComponentsInChildren<ParticleSystem>(true))
            {
                bool procedural = ps.proceduralSimulationSupported; // read before touching anything
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false;
                ps.randomSeed = 12345; // same result every scan
                var sim = Describe(ps, root.transform);
                sim.procedural = procedural;
                sims.Add(sim);
                result.emitters.Add(sim.result);
                var main = ps.main;
                seconds = Mathf.Max(seconds, main.startDelay.constantMax + main.duration + main.startLifetime.constantMax);
            }
            seconds = Mathf.Clamp(seconds, Step, maxSeconds);
            result.systems = sims.Count(x => x.ps.gameObject.activeInHierarchy);
            result.costlyModules = sims.Where(x => x.ps.gameObject.activeInHierarchy).Sum(x => ModuleFlags(x));
            result.uncullable = sims.Count(x => x.ps.gameObject.activeInHierarchy && !x.procedural);
            DescribeAssets(root, result);

            // Each top-level system drives its own children and sub-emitters.
            var tops = sims.Select(s => s.ps).Where(p => p.gameObject.activeInHierarchy && !HasSystemAbove(p)).ToList();
            foreach (var top in tops) top.Simulate(0f, true, true);

            // Record every quad first, so the layer grid can be fitted to the effect.
            var steps = new List<List<Quad>>();
            var toCamera = Quaternion.Inverse(Quaternion.Euler(S.cameraAngles));
            int stepCount = Mathf.CeilToInt(seconds / Step);
            var clock = new System.Diagnostics.Stopwatch();

            for (int i = 0; i <= stepCount; i++)
            {
                if (i > 0)
                {
                    clock.Start();
                    foreach (var top in tops) top.Simulate(Step, true, false);
                    clock.Stop();
                }

                var quads = new List<Quad>();
                int particles = 0, draws = 0, tris = 0;
                for (int s = 0; s < sims.Count; s++)
                {
                    var sim = sims[s];
                    int alive = sim.ps.particleCount;
                    sim.result.peakAlive = Mathf.Max(sim.result.peakAlive, alive);
                    particles += alive;
                    if (sim.draws && alive > 0)
                    {
                        draws += sim.ps.trails.enabled ? 2 : 1;
                        tris += alive * sim.trisPerParticle;
                    }
                    if (sim.counted) CollectQuads(sim, s, root.transform.position, toCamera, quads);
                }
                steps.Add(quads);
                result.peakParticles = Mathf.Max(result.peakParticles, particles);
                result.peakDraws = Mathf.Max(result.peakDraws, draws);
                result.peakTris = Mathf.Max(result.peakTris, tris);
            }
            result.simMs = (float)clock.Elapsed.TotalMilliseconds / (stepCount * Step);

            MeasureLayers(steps, sims, result);
            if (HasView) MeasureFill(steps, sims, result);
            foreach (var sim in sims) AddScanNotes(sim);
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
        return result;
    }

    // How deeply the effect stacks on itself, on a grid fitted to its lifetime bounds.
    void MeasureLayers(List<List<Quad>> steps, List<Sim> sims, PrefabResult result)
    {
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var quads in steps)
            foreach (var q in quads)
            {
                minX = Mathf.Min(minX, q.x0);
                minY = Mathf.Min(minY, q.y0);
                maxX = Mathf.Max(maxX, q.x1);
                maxY = Mathf.Max(maxY, q.y1);
            }
        if (HasView) // ignore anything off screen
        {
            float halfH = S.viewHeight * 0.5f, halfW = halfH * S.aspect;
            minX = Mathf.Max(minX, -halfW);
            maxX = Mathf.Min(maxX, halfW);
            minY = Mathf.Max(minY, -halfH);
            maxY = Mathf.Min(maxY, halfH);
        }
        if (maxX <= minX || maxY <= minY) return;

        float cell = Mathf.Max(maxX - minX, maxY - minY) / GridSize;
        var total = new float[GridSize * GridSize];
        var own = new float[GridSize * GridSize];
        double area = 0, covered = 0;
        var ownArea = new double[sims.Count];
        var ownCovered = new double[sims.Count];

        foreach (var quads in steps)
        {
            Array.Clear(total, 0, total.Length);
            int i = 0;
            while (i < quads.Count) // quads are grouped by emitter
            {
                int s = quads[i].sim;
                Array.Clear(own, 0, own.Length);
                for (; i < quads.Count && quads[i].sim == s; i++) Splat(quads[i], minX, minY, cell, own);
                var e = sims[s].result;
                for (int c = 0; c < own.Length; c++)
                {
                    float v = own[c];
                    if (v <= 0f) continue;
                    total[c] += v;
                    ownArea[s] += v;
                    ownCovered[s] += Mathf.Min(1f, v);
                    if (v > e.peakLayers) e.peakLayers = v;
                }
            }
            foreach (float v in total)
            {
                area += v;
                covered += Mathf.Min(1f, v);
                if (v > result.peakLayers) result.peakLayers = v;
            }
        }
        if (covered > 0) result.averageLayers = (float)(area / covered);
        for (int s = 0; s < sims.Count; s++)
            if (ownCovered[s] > 0) sims[s].result.averageLayers = (float)(ownArea[s] / ownCovered[s]);
    }

    // Adds the exact overlap per cell, so particles smaller than a cell count correctly.
    static void Splat(Quad q, float minX, float minY, float cell, float[] grid)
    {
        float x0 = (q.x0 - minX) / cell, x1 = (q.x1 - minX) / cell;
        float y0 = (q.y0 - minY) / cell, y1 = (q.y1 - minY) / cell;
        int cx0 = Mathf.Max(0, Mathf.FloorToInt(x0)), cx1 = Mathf.Min(GridSize - 1, Mathf.FloorToInt(x1));
        int cy0 = Mathf.Max(0, Mathf.FloorToInt(y0)), cy1 = Mathf.Min(GridSize - 1, Mathf.FloorToInt(y1));
        for (int cy = cy0; cy <= cy1; cy++)
        {
            float oy = Mathf.Min(y1, cy + 1) - Mathf.Max(y0, cy);
            for (int cx = cx0; cx <= cx1; cx++)
            {
                float a = oy * (Mathf.Min(x1, cx + 1) - Mathf.Max(x0, cx));
                if (a > 0f) grid[cy * GridSize + cx] += a;
            }
        }
    }

    // Transparent pixels as a fraction of the screen, with the prefab root at screen center.
    void MeasureFill(List<List<Quad>> steps, List<Sim> sims, PrefabResult result)
    {
        float halfH = S.viewHeight * 0.5f, halfW = halfH * S.aspect;
        float screen = 4f * halfW * halfH;
        result.peakFill = result.peakCost = 0f;
        foreach (var sim in sims) if (sim.counted) sim.result.peakFill = 0f;

        var own = new float[sims.Count];
        foreach (var quads in steps)
        {
            Array.Clear(own, 0, own.Length);
            foreach (var q in quads)
            {
                float w = Mathf.Min(q.x1, halfW) - Mathf.Max(q.x0, -halfW);
                float h = Mathf.Min(q.y1, halfH) - Mathf.Max(q.y0, -halfH);
                if (w > 0f && h > 0f) own[q.sim] += w * h / screen;
            }
            float cost = 0f;
            for (int s = 0; s < own.Length; s++)
            {
                if (!sims[s].counted) continue;
                sims[s].result.peakFill = Mathf.Max(sims[s].result.peakFill, own[s]);
                cost += own[s] * Mathf.Max(1, sims[s].result.textures);
            }
            result.peakFill = Mathf.Max(result.peakFill, own.Sum());
            result.peakCost = Mathf.Max(result.peakCost, cost);
        }
    }

    static bool HasSystemAbove(ParticleSystem ps)
    {
        for (var t = ps.transform.parent; t; t = t.parent)
            if (t.GetComponent<ParticleSystem>()) return true;
        return false;
    }

    static Sim Describe(ParticleSystem ps, Transform root)
    {
        var r = ps.GetComponent<ParticleSystemRenderer>();
        var sim = new Sim
        {
            ps = ps,
            renderer = r,
            result = new EmitterResult(),
            buffer = new ParticleSystem.Particle[Mathf.Max(1, ps.main.maxParticles)]
        };

        sim.result.transformPath = AnimationUtility.CalculateTransformPath(ps.transform, root);
        sim.result.path = ps.transform == root ? root.name : sim.result.transformPath;

        var mat = r ? r.sharedMaterial : null;
        bool draws = r && r.enabled && r.renderMode != ParticleSystemRenderMode.None;
        bool opaque = mat && mat.renderQueue < AlphaTestQueue;
        sim.draws = draws && ps.gameObject.activeInHierarchy;
        sim.trisPerParticle = TrisPerParticle(r);
        sim.counted = draws && !opaque && ps.gameObject.activeInHierarchy;

        if (!ps.gameObject.activeInHierarchy) sim.result.issues.Add(FxAuditIssue.Inactive);
        else if (!draws) sim.result.issues.Add(FxAuditIssue.NotRendered);
        else if (opaque) sim.result.issues.Add(FxAuditIssue.Opaque);
        if (draws && !mat) sim.result.issues.Add(FxAuditIssue.MissingMaterial);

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
        var issues = sim.result.issues;
        int costly = 0;
        void Costly(bool on, FxAuditIssue issue) { if (on) { costly++; issues.Add(issue); } }
        void Note(bool on, FxAuditIssue issue) { if (on) issues.Add(issue); }

        Costly(ps.collision.enabled && ps.collision.type == ParticleSystemCollisionType.World, FxAuditIssue.WorldCollision);
        Costly(ps.lights.enabled, FxAuditIssue.Lights);
        Costly(ps.trails.enabled, FxAuditIssue.Trails);
        Costly(ps.externalForces.enabled, FxAuditIssue.Forces);
        Costly(ps.noise.enabled && (ps.noise.octaveCount > 1 || ps.noise.quality == ParticleSystemNoiseQuality.High), FxAuditIssue.Noise);
        if (!sim.procedural) issues.Add(FxAuditIssue.CantCull(CullBlockers(ps)));
        Note(ps.main.loop && ps.main.prewarm, sim.procedural ? FxAuditIssue.Prewarm : FxAuditIssue.SlowPrewarm);
        Note(ps.main.loop && ps.main.cullingMode == ParticleSystemCullingMode.AlwaysSimulate, FxAuditIssue.AlwaysSimulate);

        var r = sim.renderer;
        if (!sim.draws) return costly;
        Note(r.sortMode != ParticleSystemSortMode.None, FxAuditIssue.Sorting);
        Note(r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off, FxAuditIssue.Shadows);
        if (r.renderMode == ParticleSystemRenderMode.Mesh)
        {
            Note(!r.enableGPUInstancing, FxAuditIssue.NoInstancing);
            Note(r.mesh && !r.mesh.isReadable, FxAuditIssue.MeshNotReadable);
        }
        var mat = r.sharedMaterial;
        if (mat && mat.shader)
        {
            string shader = mat.shader.name;
            Note(shader.IndexOf("Lit", StringComparison.Ordinal) >= 0 && shader.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) < 0, FxAuditIssue.LitShader);
            Note(mat.IsKeywordEnabled("_ALPHATEST_ON"), FxAuditIssue.AlphaClip);
            Note(mat.IsKeywordEnabled("_SOFTPARTICLES_ON"), FxAuditIssue.SoftParticles);
            Note(mat.IsKeywordEnabled("_DISTORTION_ON"), FxAuditIssue.Distortion);
        }
        return costly;
    }

    // Conditions Unity documents as breaking procedural mode.
    static string CullBlockers(ParticleSystem ps)
    {
        var why = new List<string>();
        void Add(bool on, string text) { if (on) why.Add(text); }
        bool Curve(ParticleSystem.MinMaxCurve c) => c.mode == ParticleSystemCurveMode.Curve || c.mode == ParticleSystemCurveMode.TwoCurves;

        Add(ps.main.simulationSpace != ParticleSystemSimulationSpace.Local, "not in local space");
        Add(Curve(ps.main.gravityModifier), "gravity curve");
        Add(ps.emission.enabled && ps.emission.rateOverDistance.constantMax > 0f, "rate over distance");
        Add(ps.externalForces.enabled, "external forces");
        Add(ps.limitVelocityOverLifetime.enabled, "limit velocity");
        Add(ps.rotationBySpeed.enabled, "rotation by speed");
        Add(ps.collision.enabled, "collision");
        Add(ps.trigger.enabled, "triggers");
        Add(ps.subEmitters.enabled, "sub-emitters");
        Add(ps.noise.enabled, "noise");
        Add(ps.trails.enabled, "trails");
        return why.Count > 0 ? string.Join(", ", why) : "unknown, hover the icon at the top right of the Particle System component";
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

        var issues = result.issues;
        var big = textures.Where(x => Mathf.Max(x.width, x.height) > 1024).Select(x => $"{x.name} {x.width}x{x.height}").ToArray();
        if (big.Length > 0) issues.Add(FxAuditIssue.LargeTextures(string.Join("\n", big)));
        var raw = textures.OfType<Texture2D>()
            .Where(x => !UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsCompressedFormat(x.graphicsFormat)).Select(x => x.name).ToArray();
        if (raw.Length > 0) issues.Add(FxAuditIssue.UncompressedTextures(string.Join("\n", raw)));
        var readable = textures.Where(x => x.isReadable).Select(x => x.name).ToArray();
        if (readable.Length > 0) issues.Add(FxAuditIssue.ReadableTextures(string.Join("\n", readable)));
        int others = renderers.Count(x => !(x is ParticleSystemRenderer));
        if (others > 0) issues.Add(FxAuditIssue.OtherRenderers(others));
        int lights = root.GetComponentsInChildren<Light>(true).Length;
        if (lights > 0) issues.Add(FxAuditIssue.LightComponents(lights));
        int animators = root.GetComponentsInChildren<Animator>(true).Length;
        if (animators > 0) issues.Add(FxAuditIssue.Animators(animators));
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
    void CollectQuads(Sim sim, int index, Vector3 center, Quaternion toCamera, List<Quad> quads)
    {
        var ps = sim.ps;
        var r = sim.renderer;
        // Max Particle Size is relative to the screen, so it only applies when the screen size is known.
        float sizeCap = HasView ? r.maxParticleSize * S.viewHeight * Mathf.Max(1f, S.aspect) : float.MaxValue;

        var main = ps.main;
        var t = ps.transform;
        Vector3 scale = main.scalingMode == ParticleSystemScalingMode.Hierarchy ? t.lossyScale
            : main.scalingMode == ParticleSystemScalingMode.Local ? t.localScale : Vector3.one;
        bool isMesh = r.renderMode == ParticleSystemRenderMode.Mesh;
        Vector3 meshSize = isMesh && r.mesh ? r.mesh.bounds.size : Vector3.one;

        int count = ps.GetParticles(sim.buffer);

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
            if (w <= 0f || h <= 0f) continue;
            sim.result.largest = Mathf.Max(sim.result.largest, Mathf.Max(w, h));
            quads.Add(new Quad
            {
                sim = index,
                x0 = view.x - w * 0.5f, x1 = view.x + w * 0.5f,
                y0 = view.y - h * 0.5f, y1 = view.y + h * 0.5f
            });
        }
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

    static void AddScanNotes(Sim sim)
    {
        if (!sim.counted) return;
        var ps = sim.ps;
        var e = sim.result;
        if (e.peakAlive == 0) e.issues.Add(FxAuditIssue.Empty);
        if (e.peakAlive > 0 && e.peakAlive >= ps.main.maxParticles) e.issues.Add(FxAuditIssue.HitsMax);
        if (ps.emission.enabled && ps.emission.rateOverDistance.constantMax > 0f) e.issues.Add(FxAuditIssue.OverDistance);
        if (sim.renderer.renderMode == ParticleSystemRenderMode.Mesh) e.issues.Add(FxAuditIssue.MeshEstimate);
    }

    // --------------------------------------------------------------- CSV

    void ExportCsv()
    {
        string file = EditorUtility.SaveFilePanel("Export FX audit", "", "fx_performance.csv", "csv");
        if (string.IsNullOrEmpty(file)) return;
        var sb = new StringBuilder();
        sb.AppendLine("prefab," + string.Join(",", metrics.Select(m => Q(m.name))) +
                      ",emitter,layers,avg_layers,fill,particles,largest_units,textures,shader,problems,prefab_problems");
        foreach (var r in results)
        {
            string prefab = Q(r.path) + "," + string.Join(",", metrics.Select(m => N(m.value(r))));
            foreach (var e in r.emitters)
                sb.AppendLine(string.Join(",", new[]
                {
                    prefab, Q(e.path), N(e.peakLayers * copies), N(e.averageLayers * copies), N(e.peakFill * copies),
                    (e.peakAlive * copies).ToString(), N(e.largest), e.textures.ToString(), Q(e.shader), Q(string.Join("; ", EmitterIssues(e).Select(x => x.title))),
                    Q(string.Join("; ", r.issues.Select(x => x.title)))
                }));
        }
        File.WriteAllText(file, sb.ToString());
        EditorUtility.RevealInFinder(file);
    }

    static string N(float v) => float.IsNaN(v) ? "" : v.ToString("0.###", CultureInfo.InvariantCulture);
    static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
}
