// One problem shown to an artist: a short title, with the why and the fix in its tooltip.
class FxAuditIssue
{
    public enum Level { Info, Check, Fix }

    public readonly Level level;
    public readonly string title, why, fix;

    public FxAuditIssue(Level level, string title, string why, string fix)
    {
        this.level = level;
        this.title = title;
        this.why = why;
        this.fix = fix;
    }

    public string Tooltip => fix.Length > 0 ? $"WHY\n{why}\n\nHOW TO FIX\n{fix}" : why;

    static FxAuditIssue Info(string title, string why, string fix = "") => new FxAuditIssue(Level.Info, title, why, fix);
    static FxAuditIssue Check(string title, string why, string fix) => new FxAuditIssue(Level.Check, title, why, fix);

    // ------------------------------------------------- Overdraw, per emitter

    public static readonly FxAuditIssue Stacks = Check("Particles pile up",
        "This emitter draws many see-through layers on the same spot. The phone draws every layer, even the ones you can't see.",
        "Lower Rate over Time, burst Count or Start Lifetime, or spread particles out with a bigger Shape. Fewer, stronger particles often look the same.");
    public static readonly FxAuditIssue Covers = Check("Covers a lot of the screen",
        "Every see-through pixel costs time, including the nearly invisible edges of soft textures.",
        "Lower Start Size, use fewer particles, or crop empty space out of the texture.");
    public static readonly FxAuditIssue HeavyMaterial = Check("Heavy material",
        "This material reads several textures for every pixel of every particle.",
        "Use a simpler material if the effect doesn't need the extra maps. Clear texture slots that make no visible difference.");

    // ------------------------------------------------------ Modules and CPU

    public static readonly FxAuditIssue WorldCollision = Check("World collision",
        "Particles test against the scene's physics colliders, which is slow.",
        "Turn off the Collision module, or set Type to Planes. If it must stay, lower Collision Quality.");
    public static readonly FxAuditIssue Lights = Check("Particle lights",
        "Real lights attached to particles are expensive on phones.",
        "Turn off the Lights module and use a soft additive glow sprite instead.");
    public static readonly FxAuditIssue Trails = Check("Trails",
        "Trails build extra geometry every frame and add a draw call. Their overdraw isn't included in these numbers.",
        "Try Stretched Billboard in the Renderer module, or a streak texture. If you keep trails, shorten them and raise Minimum Vertex Distance.");
    public static readonly FxAuditIssue Forces = Check("External forces",
        "Wind zones and force fields are calculated for each particle.",
        "Turn off External Forces and use Velocity over Lifetime or Force over Lifetime.");
    public static readonly FxAuditIssue Noise = Check("Expensive noise",
        "High quality or multiple octaves multiply the cost of the Noise module.",
        "Set Octaves to 1 and Quality to Low or Medium. Small fast particles rarely show the difference.");
    public static FxAuditIssue CantCull(string because) => Check("Keeps running off screen",
        $"Unity can't pause this emitter when nobody can see it. Cause: {because}.",
        "Remove the cause if the effect doesn't need it. Setting Simulation Space to Local is often enough. Short one-shot effects can usually ignore this.");
    public static readonly FxAuditIssue Prewarm = Info("Prewarm",
        "The effect simulates a full loop when it appears, which can cause a small hitch.",
        "Turn off Prewarm if players won't notice the effect starting empty.");
    public static readonly FxAuditIssue SlowPrewarm = Check("Slow prewarm",
        "Prewarm simulates a full loop on spawn, and this emitter's settings force Unity to do it the slow way.",
        "Turn off Prewarm, or fix the \"Keeps running off screen\" problem first.");
    public static readonly FxAuditIssue AlwaysSimulate = Check("Always simulates",
        "Culling Mode is set to Always Simulate, so it runs even when off screen.",
        "Set Culling Mode to Automatic in the main module.");
    public static readonly FxAuditIssue Sorting = Info("Sorts particles",
        "Unity re-sorts these particles every frame.",
        "Set Sort Mode to None in the Renderer module unless the draw order looks wrong.");
    public static readonly FxAuditIssue Shadows = Check("Casts shadows",
        "The particles are drawn again for the shadow map.",
        "Set Cast Shadows to Off in the Renderer module.");
    public static readonly FxAuditIssue NoInstancing = Check("Mesh without instancing",
        "Mesh particles are much faster when the graphics chip draws the copies.",
        "Turn on Enable GPU Mesh Instancing in the Renderer module. The material's shader has to support it, so ask an engineer if the effect disappears.");
    public static readonly FxAuditIssue MeshNotReadable = Check("Mesh needs Read/Write",
        "The mesh may not show up on a device.",
        "Turn on Read/Write in the mesh's import settings.");

    // ------------------------------------------------------------ Materials

    public static readonly FxAuditIssue LitShader = Check("Lit shader",
        "Lighting is calculated for every pixel of every layer.",
        "Use an Unlit particle shader and paint the light into the texture.");
    public static readonly FxAuditIssue AlphaClip = Info("Alpha clipping",
        "Cutting pixels out in the shader slows down many phone graphics chips.",
        "Turn off Alpha Clipping on the material if normal transparency looks the same.");
    public static readonly FxAuditIssue SoftParticles = Check("Soft particles",
        "Fading near surfaces reads the scene's depth for every pixel.",
        "Turn off Soft Particles on the material if the effect doesn't cut into the ground or walls.");
    public static readonly FxAuditIssue Distortion = Check("Distortion",
        "Needs a copy of the whole screen, which is expensive on phones.",
        "Turn off Distortion, or keep it for big moments only.");
    public static readonly FxAuditIssue MissingMaterial = new FxAuditIssue(Level.Fix, "Missing material",
        "This emitter has no material, so it draws pink or not at all.",
        "Assign a material in the Renderer module, or delete the emitter.");

    // ------------------------------------------------------------- Textures

    public static FxAuditIssue LargeTextures(string names) => Check("Large textures",
        $"Over 1024 pixels:\n{names}",
        "Lower Max Size in the texture's import settings. Most particles are small on a phone, so 256 or 512 is usually enough.");
    public static FxAuditIssue UncompressedTextures(string names) => Check("Uncompressed textures",
        $"These use several times more memory than they need to:\n{names}",
        "Set Compression to Normal Quality in the texture's import settings.");
    public static FxAuditIssue ReadableTextures(string names) => Check("Read/Write textures",
        $"These keep a second copy in memory:\n{names}",
        "Turn off Read/Write in the texture's import settings, unless code needs to read the pixels.");
    public static FxAuditIssue OtherRenderers(int count) => Info($"{count} non-particle renderer(s)",
        "Sprites and meshes in this prefab aren't included in the overdraw, draw or triangle numbers.");
    public static FxAuditIssue LightComponents(int count) => Check($"{count} Light component(s)",
        "Real lights are expensive on phones.",
        "Use a soft additive glow sprite instead.");
    public static FxAuditIssue Animators(int count) => Info($"{count} Animator(s)",
        "An Animator costs CPU time every frame, even for a simple fade.",
        "Use the particle system's own curves where you can.");

    // ------------------------------------------------- Limits of the scan

    public static readonly FxAuditIssue Inactive = Info("Inactive", "This object is turned off, so it wasn't measured.",
        "Delete it if it isn't used.");
    public static readonly FxAuditIssue NotRendered = Info("Not drawn", "The Renderer is off or set to None, so it has no overdraw.");
    public static readonly FxAuditIssue Opaque = Info("Solid material", "Solid particles hide what's behind them, so they aren't counted as overdraw.");
    public static readonly FxAuditIssue Empty = Info("Nothing appeared",
        "No particles showed up in the scan. It may be started by a script, a sub-emitter or movement.",
        "If nothing starts it, delete it.");
    public static readonly FxAuditIssue HitsMax = Info("Hits Max Particles",
        "The emitter reached its limit, so some particles never appear.",
        "If it looks right, lower the emission rate to match. If not, raise Max Particles.");
    public static readonly FxAuditIssue OverDistance = Info("Emits while moving",
        "Rate over Distance only works when the object moves, so the real numbers will be higher.");
    public static readonly FxAuditIssue MeshEstimate = Info("Mesh particles", "Overdraw is a rough estimate based on the size of the mesh.");
}
