// FX Performance Auditor. Put this file in any Editor folder.
// Window > Analysis > FX Performance Auditor, or right-click prefabs/folders > Audit FX Performance
// Simulates particle prefabs and lists what they cost. Never modifies them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public class FxPerformanceAuditor : EditorWindow
{
    // ---- Project settings: edit these ----

    static readonly float ScreenHeight = 0f; // world units, top to bottom, where FX play. 0 = Fill is blank. Use Measure to get it.
    static readonly float ScreenAspect = 9f / 19.5f;

    static readonly Column[] Columns =
    {
        //         name         budget  format  value                  fix
        new Column("Layers",    6f,     "0.0",  r => r.layers,         "Merge or remove emitters covering the same area. Lower rate or lifetime."),
        new Column("Fill",      0.5f,   "0.00", r => r.fill,           "Lower Start Size or particle count. Crop empty texture space."),
        new Column("Particles", 150f,   "0",    r => r.particles,      "Lower rate, burst count or lifetime."),
        new Column("Emitters",  8f,     "0",    r => r.emitters.Count, "Merge similar emitters."),
        new Column("No cull",   2f,     "0",    r => r.noCull,         "Expand to see the cause. Local simulation space often fixes it."),
        new Column("Draws",     8f,     "0",    r => r.draws,          "Merge emitters or share materials."),
        new Column("Tris",      5000f,  "0",    r => r.tris,           "Use billboards or simpler meshes."),
        new Column("Tex MB",    4f,     "0.0",  r => r.textureMB,      "Lower texture Max Size. Check compression."),
    };

    const int HeavyTextureCount = 3;
    const int LargeTextureSize = 1024;
    const float MaxSeconds = 5f;

    // --------------------------------------

    const int Grid = 64;
    const float Step = 0.1f;
    const float NameWidth = 220f, StatusWidth = 55f, ColumnWidth = 62f;
    static readonly Color Red = new Color(1f, 0.45f, 0.4f), Orange = new Color(1f, 0.8f, 0.4f), Green = new Color(0.55f, 0.9f, 0.55f);

    class Column
    {
        public readonly string name, format, fix;
        public readonly float budget;
        public readonly Func<Result, float> value;

        public Column(string name, float budget, string format, Func<Result, float> value, string fix)
        {
            this.name = name;
            this.budget = budget;
            this.format = format;
            this.value = value;
            this.fix = fix;
        }

        public float Ratio(Result r) => float.IsNaN(value(r)) ? 0f : value(r) / budget;
    }

    class Result
    {
        public string path;
        public float layers, fill = float.NaN, textureMB;
        public int particles, noCull, draws, tris;
        public bool open;
        public readonly List<Emitter> emitters = new List<Emitter>();
        public readonly List<GUIContent> issues = new List<GUIContent>();
        public float Worst => Columns.Max(c => c.Ratio(this));
    }

    class Emitter
    {
        public ParticleSystem ps; // only valid during the scan
        public ParticleSystemRenderer renderer;
        public ParticleSystem.Particle[] buffer;
        public string name, path;
        public bool draws, transparent;
        public int trisEach, particles;
        public float layers, fill = float.NaN;
        public readonly List<GUIContent> issues = new List<GUIContent>();
    }

    struct Quad
    {
        public int emitter;
        public Rect rect;
    }

    [SerializeField] DefaultAsset folder;
    readonly List<Result> results = new List<Result>();
    int sortColumn = -1; // -1 = furthest over budget
    Vector2 scroll;

    [MenuItem("Window/Analysis/FX Performance Auditor")]
    static void Open() => GetWindow<FxPerformanceAuditor>("FX Performance");

    [MenuItem("Assets/Audit FX Performance")]
    static void AuditSelection() =>
        GetWindow<FxPerformanceAuditor>("FX Performance").Scan(Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath));

    // ------------------------------------------------------------ Window

    void OnGUI()
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            folder = (DefaultAsset)EditorGUILayout.ObjectField("Folder", folder, typeof(DefaultAsset), false);
            using (new EditorGUI.DisabledScope(!folder || EditorApplication.isPlayingOrWillChangePlaymode))
                if (GUILayout.Button("Scan", GUILayout.Width(80)))
                {
                    Scan(new[] { AssetDatabase.GetAssetPath(folder) });
                    GUIUtility.ExitGUI();
                }
            if (ScreenHeight <= 0f && GUILayout.Button(new GUIContent("Measure",
                    "Select an object where FX play in a gameplay scene, then click to get the ScreenHeight value for the top of the script."), GUILayout.Width(80)))
                Measure();
        }
        if (results.Count == 0) return;

        scroll = EditorGUILayout.BeginScrollView(scroll);
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Label("Effect", GUILayout.Width(NameWidth));
            Header("Status", -1, StatusWidth);
            for (int i = 0; i < Columns.Length; i++) Header(Columns[i].name, i, ColumnWidth);
        }
        foreach (var r in results) DrawResult(r);
        EditorGUILayout.EndScrollView();
    }

    void Header(string label, int column, float width)
    {
        if (!GUILayout.Button(label, EditorStyles.toolbarButton, GUILayout.Width(width))) return;
        sortColumn = column;
        Sort();
        GUIUtility.ExitGUI();
    }

    void Sort()
    {
        Func<Result, float> key = r => sortColumn < 0 ? r.Worst : Columns[sortColumn].Ratio(r);
        results.Sort((a, b) => key(b).CompareTo(key(a)));
    }

    static void DrawResult(Result r)
    {
        using (new EditorGUILayout.HorizontalScope())
        {
            var rect = GUILayoutUtility.GetRect(NameWidth, EditorGUIUtility.singleLineHeight, GUILayout.Width(NameWidth));
            r.open = EditorGUI.Foldout(rect, r.open, new GUIContent(Path.GetFileNameWithoutExtension(r.path), r.path), true);
            float worst = r.Worst;
            Tinted(worst, Green, new GUIContent(worst > 2f ? "FIX" : worst > 1f ? "CHECK" : "OK"), StatusWidth);
            foreach (var c in Columns)
            {
                float value = c.value(r);
                string text = float.IsNaN(value) ? "-" : value.ToString(c.format);
                Tinted(c.Ratio(r), GUI.color, new GUIContent(text, $"Budget {c.budget}. {c.fix}"), ColumnWidth);
            }
        }
        if (!r.open) return;

        Issues(r.issues, 16f);
        foreach (var e in r.emitters)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Space(16f);
                if (GUILayout.Button(e.name, EditorStyles.linkLabel))
                {
                    Select(r, e);
                    GUIUtility.ExitGUI();
                }
                string fill = float.IsNaN(e.fill) ? "" : $"   fill {e.fill:0.00}";
                GUILayout.Label($"layers {e.layers:0.0}{fill}   particles {e.particles}", EditorStyles.miniLabel);
                GUILayout.FlexibleSpace();
            }
            Issues(e.issues, 32f);
        }
        EditorGUILayout.Space(6);
    }

    static void Tinted(float ratio, Color normal, GUIContent content, float width)
    {
        var old = GUI.color;
        GUI.color = ratio > 2f ? Red : ratio > 1f ? Orange : normal;
        GUILayout.Label(content, GUILayout.Width(width));
        GUI.color = old;
    }

    static void Issues(List<GUIContent> issues, float indent)
    {
        if (issues.Count == 0) return;
        using (new EditorGUILayout.HorizontalScope())
        {
            GUILayout.Space(indent);
            foreach (var issue in issues) GUILayout.Label(issue, EditorStyles.helpBox, GUILayout.ExpandWidth(false));
            GUILayout.FlexibleSpace();
        }
    }

    static void Select(Result r, Emitter e)
    {
        if (!AssetDatabase.OpenAsset(AssetDatabase.LoadAssetAtPath<GameObject>(r.path))) return;
        var stage = PrefabStageUtility.GetCurrentPrefabStage();
        if (stage == null) return;
        var root = stage.prefabContentsRoot.transform;
        var target = e.path.Length == 0 ? root : root.Find(e.path);
        if (target) Selection.activeGameObject = target.gameObject;
    }

    void Measure()
    {
        var cam = Camera.main;
        var target = Selection.activeTransform;
        if (!cam || !target)
        {
            ShowNotification(new GUIContent("Needs a Main Camera and a selected scene object"));
            return;
        }
        float depth = Vector3.Dot(target.position - cam.transform.position, cam.transform.forward);
        float height = cam.orthographic ? cam.orthographicSize * 2f : 2f * depth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        Debug.Log($"FX Performance Auditor: set ScreenHeight = {height:0.##}f and ScreenAspect = {cam.aspect:0.###}f at the top of the script.");
        ShowNotification(new GUIContent($"ScreenHeight = {height:0.##} (also in the Console)"));
    }

    // -------------------------------------------------------------- Scan

    void Scan(IEnumerable<string> assetPaths)
    {
        results.Clear();
        var prefabs = assetPaths
            .SelectMany(p => AssetDatabase.IsValidFolder(p)
                ? AssetDatabase.FindAssets("t:Prefab", new[] { p }).Select(AssetDatabase.GUIDToAssetPath)
                : new[] { p })
            .Where(p => p.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
        try
        {
            for (int i = 0; i < prefabs.Length; i++)
            {
                if (EditorUtility.DisplayCancelableProgressBar("FX Performance Auditor", prefabs[i], (float)i / prefabs.Length)) break;
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabs[i]);
                if (!asset || !asset.GetComponentInChildren<ParticleSystem>(true)) continue;
                try { results.Add(Audit(prefabs[i])); }
                catch (Exception ex) { Debug.LogWarning($"FX Performance Auditor skipped {prefabs[i]}: {ex}", asset); }
            }
        }
        finally { EditorUtility.ClearProgressBar(); }
        Sort();
    }

    static Result Audit(string path)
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
                    if (e.transparent) AddQuads(e, n, root.transform.position, quads);
                }
                r.particles = Mathf.Max(r.particles, particles);
                r.draws = Mathf.Max(r.draws, draws);
                r.tris = Mathf.Max(r.tris, tris);
                frames.Add(quads);
            }

            MeasureLayers(r, frames);
            if (ScreenHeight > 0f) MeasureFill(r, frames);
            foreach (var e in r.emitters)
                if (e.particles == 0) Issue(e.issues, "Emitted nothing", "Started by script, movement or a sub-emitter? If not, delete it.");
            r.emitters.Sort((a, b) => b.layers.CompareTo(a.layers));
        }
        finally { PrefabUtility.UnloadPrefabContents(root); }
        return r;
    }

    static void Issue(List<GUIContent> list, string label, string fix) => list.Add(new GUIContent(label, fix));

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
        void Check(bool on, string label, string fix) { if (on) Issue(e.issues, label, fix); }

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
                Issue(r.issues, $"{t.name} is {t.width}x{t.height}", "Lower Max Size in the import settings.");
    }

    // ---------------------------------------------------------- Overdraw

    static void AddQuads(Emitter e, int index, Vector3 center, List<Quad> quads)
    {
        var ps = e.ps;
        var main = ps.main;
        var t = ps.transform;
        Vector3 scale = main.scalingMode == ParticleSystemScalingMode.Hierarchy ? t.lossyScale
            : main.scalingMode == ParticleSystemScalingMode.Local ? t.localScale : Vector3.one;
        bool isMesh = e.renderer.renderMode == ParticleSystemRenderMode.Mesh && e.renderer.mesh;
        bool isStretched = e.renderer.renderMode == ParticleSystemRenderMode.Stretch;
        bool isWorld = main.simulationSpace == ParticleSystemSimulationSpace.World;

        int count = ps.GetParticles(e.buffer);
        for (int i = 0; i < count; i++)
        {
            var p = e.buffer[i];
            Vector3 position = isWorld ? p.position : t.position + t.rotation * Vector3.Scale(scale, p.position);
            Vector3 size = Vector3.Scale(p.GetCurrentSize3D(ps), scale);
            if (isMesh) size = Vector3.Scale(size, e.renderer.mesh.bounds.size); // rough
            float w = Mathf.Abs(size.x), h = Mathf.Abs(size.y);
            if (isStretched)
            {
                Vector3 velocity = isWorld ? p.totalVelocity : t.rotation * p.totalVelocity;
                float length = h * Mathf.Abs(e.renderer.lengthScale) + velocity.magnitude * Mathf.Abs(e.renderer.velocityScale);
                if (Mathf.Abs(velocity.x) > Mathf.Abs(velocity.y)) { h = w; w = length; }
                else h = length;
            }
            if (w <= 0f || h <= 0f) continue;
            quads.Add(new Quad { emitter = index, rect = new Rect(position.x - center.x - w / 2f, position.y - center.y - h / 2f, w, h) });
        }
    }

    // Deepest stack of quads, on a grid fitted to the effect.
    static void MeasureLayers(Result r, List<List<Quad>> frames)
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
                r.emitters[group.Key].layers = Mathf.Max(r.emitters[group.Key].layers, own.Max());
            }
            r.layers = Mathf.Max(r.layers, total.Max());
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
    static void MeasureFill(Result r, List<List<Quad>> frames)
    {
        float halfH = ScreenHeight / 2f, halfW = halfH * ScreenAspect;
        r.fill = 0f;
        foreach (var e in r.emitters) e.fill = 0f;
        foreach (var frame in frames)
        {
            var fill = new float[r.emitters.Count];
            foreach (var q in frame)
            {
                float w = Mathf.Min(q.rect.xMax, halfW) - Mathf.Max(q.rect.xMin, -halfW);
                float h = Mathf.Min(q.rect.yMax, halfH) - Mathf.Max(q.rect.yMin, -halfH);
                if (w > 0f && h > 0f) fill[q.emitter] += w * h / (4f * halfW * halfH);
            }
            for (int i = 0; i < fill.Length; i++) r.emitters[i].fill = Mathf.Max(r.emitters[i].fill, fill[i]);
            r.fill = Mathf.Max(r.fill, fill.Sum());
        }
    }
}
