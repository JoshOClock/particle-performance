using UnityEngine;

// Shared settings for the FX Performance Auditor. Keep one asset per project in version control.
public class FxAuditSettings : ScriptableObject
{
    [Header("Game view")]
    [Tooltip("World units from the top to the bottom of the screen, at the depth where FX play. 0 = not set, screen fill is left blank.")]
    [Min(0f)] public float viewHeight;
    [Tooltip("Screen width / height.")]
    [Range(0.1f, 5f)] public float aspect = 9f / 19.5f;
    public Vector3 cameraAngles;

    [Header("Overdraw budgets, per effect")]
    [Tooltip("Deepest stack of transparent layers.")]
    public float peakLayers = 6f;
    [Tooltip("Average layers over the area the effect covers.")]
    public float averageLayers = 3f;
    [Tooltip("Transparent pixels drawn. 1 = one full screen.")]
    public float screenFill = 0.5f;
    [Tooltip("Screen fill multiplied by the textures on each material.")]
    public float fillTimesTextures = 1.5f;
    [Tooltip("Textures on one material before it is flagged as heavy.")]
    public int texturesPerMaterial = 3;

    [Header("CPU budgets, per effect")]
    public int particles = 150;
    public int systems = 8;
    public int costlyModules = 1;
    [Tooltip("Systems Unity must keep simulating off screen.")]
    public int uncullableSystems = 2;

    [Header("Draw budgets, per effect")]
    [Tooltip("Draw calls before any batching.")]
    public int draws = 8;
    public int materials = 6;
    public int triangles = 5000;

    [Header("Memory budget, per effect")]
    public float textureMB = 4f;
}
