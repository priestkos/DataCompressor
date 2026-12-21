namespace DataCompressor;

/// <summary>What happens when Penumbra reports a newly installed mod.</summary>
public enum InstallMode
{
    /// <summary>Nothing (default).</summary>
    Off,

    /// <summary>A notification and a "New installs" row with a Preview button; nothing is written until confirmed.</summary>
    Ask,

    /// <summary>Opt-in: preview and apply with the current rules (backups are still made first).</summary>
    Automatic,
}

/// <summary>Target format for one texture role.</summary>
public enum TargetFormat
{
    /// <summary>Leave the format alone (sizes can still shrink by dropping stored mip levels).</summary>
    Keep,

    /// <summary>Plain BGRA becomes BC7 (4 bytes a pixel to 1). Already block-compressed textures are never re-encoded.</summary>
    Bc7,
}

/// <summary>Who to redraw after a mod's files changed.</summary>
public enum RedrawMode
{
    None,
    Me,
    Everyone,
}

/// <summary>The rule for one texture role (diffuse, normal, mask).</summary>
public sealed class RolePolicy
{
    public TargetFormat Format { get; set; } = TargetFormat.Keep;

    /// <summary>Largest side allowed, in pixels; 0 = any size. Shrinking only drops stored mip levels.</summary>
    public int MaxSide { get; set; }

    public RolePolicy Clone() => new() { Format = Format, MaxSide = MaxSide };
}

/// <summary>DataCompressor's settings: pluginConfigs/DataCompressor/DataCompressor.json. Pure (no Dalamud types), so the test
/// harness compiles it. Collections have no initialisers (they are made in <see cref="Normalize"/>), so a loaded list is
/// never appended to a default one.</summary>
public sealed class Configuration
{
    public static readonly int[] SideChoices = [0, 4096, 2048, 1024, 512];

    public int Version { get; set; } = 1;

    /// <summary>Diffuse/base maps (_d, _base). BGRA to BC7 by default; their size is kept.</summary>
    public RolePolicy? Diffuse { get; set; }

    /// <summary>Normal maps (_n, _norm). Kept as they are by default: normals carry data in blue and alpha.</summary>
    public RolePolicy? Normal { get; set; }

    /// <summary>Masks (_m, _mask, legacy _s). Always Keep at any size: the user's standing rule is that masks stay
    /// uncompressed, so <see cref="Normalize"/> resets any other value and the planner skips masks regardless.</summary>
    public RolePolicy? Mask { get; set; }

    /// <summary>Leave chara/human and custom body paths (skin, face, hair, tails) alone.</summary>
    public bool ProtectBody { get; set; } = true;

    /// <summary>The folder the user chose for backups (one sub-folder per mod). Null until chosen; nothing is compressed
    /// while it is null.</summary>
    public string? BackupFolder { get; set; }

    public InstallMode OnInstall { get; set; } = InstallMode.Off;

    public RedrawMode Redraw { get; set; } = RedrawMode.Me;

    /// <summary>The backup store refuses a run that would take it past this.</summary>
    public int BackupCapGb { get; set; } = 25;

    /// <summary>Mod folder name to the relative texture paths the user excluded in that mod.</summary>
    public Dictionary<string, List<string>>? Excluded { get; set; }

    /// <summary>Mod folder names excluded as a whole.</summary>
    public List<string>? ExcludedMods { get; set; }

    /// <summary>Set once AetherPress's settings were read, so they are never imported twice.</summary>
    public string? ImportedFrom { get; set; }

    /// <summary>A note shown in Settings about how the import mapped (what changed from AetherPress's behaviour).</summary>
    public string? ImportNote { get; set; }

    /// <summary>The family's frosted look: the game shows through the windows, blurred. Off by default.</summary>
    public bool FrostedWindow { get; set; }

    public static RolePolicy DefaultDiffuse() => new() { Format = TargetFormat.Bc7, MaxSide = 0 };

    public static RolePolicy DefaultNormal() => new() { Format = TargetFormat.Keep, MaxSide = 0 };

    public static RolePolicy DefaultMask() => new() { Format = TargetFormat.Keep, MaxSide = 0 };

    public const string MaskRuleText = "Masks (_m, _mask, legacy _s) are always kept uncompressed";

    /// <summary>Fills missing parts and clamps values; returns true when anything changed (the caller saves).</summary>
    public bool Normalize()
    {
        var changed = false;
        if (Diffuse is null) { Diffuse = DefaultDiffuse(); changed = true; }
        if (Normal is null) { Normal = DefaultNormal(); changed = true; }
        if (Mask is null) { Mask = DefaultMask(); changed = true; }
        foreach (var p in new[] { Diffuse, Normal, Mask })
        {
            if (!SideChoices.Contains(p.MaxSide)) { p.MaxSide = 0; changed = true; }
            if (!Enum.IsDefined(p.Format)) { p.Format = TargetFormat.Keep; changed = true; }
        }

        if (Mask.Format != TargetFormat.Keep || Mask.MaxSide != 0) { Mask = DefaultMask(); changed = true; }
        if (BackupFolder is not null && string.IsNullOrWhiteSpace(BackupFolder)) { BackupFolder = null; changed = true; }

        if (!Enum.IsDefined(OnInstall)) { OnInstall = InstallMode.Off; changed = true; }
        if (!Enum.IsDefined(Redraw)) { Redraw = RedrawMode.Me; changed = true; }
        if (BackupCapGb is < 1 or > 2000) { BackupCapGb = Math.Clamp(BackupCapGb, 1, 2000); changed = true; }
        if (Excluded is null) { Excluded = []; changed = true; }
        if (ExcludedMods is null) { ExcludedMods = []; changed = true; }
        return changed;
    }

    internal RolePolicy PolicyFor(Logic.TexRole role) => role switch
    {
        Logic.TexRole.Diffuse => Diffuse ?? DefaultDiffuse(),
        Logic.TexRole.Normal => Normal ?? DefaultNormal(),
        Logic.TexRole.Mask => DefaultMask(), // never anything else, whatever the file says
        _ => new RolePolicy(),
    };

    public bool IsExcluded(string modDir, string rel) =>
        Excluded is not null && Excluded.TryGetValue(modDir, out var list) &&
        list.Contains(rel, StringComparer.OrdinalIgnoreCase);

    public void SetExcluded(string modDir, string rel, bool excluded)
    {
        Excluded ??= [];
        if (!Excluded.TryGetValue(modDir, out var list))
            Excluded[modDir] = list = [];
        list.RemoveAll(r => string.Equals(r, rel, StringComparison.OrdinalIgnoreCase));
        if (excluded)
            list.Add(rel);
        if (list.Count == 0)
            Excluded.Remove(modDir);
    }

    public bool IsModExcluded(string modDir) =>
        ExcludedMods is not null && ExcludedMods.Contains(modDir, StringComparer.OrdinalIgnoreCase);

    public void SetModExcluded(string modDir, bool excluded)
    {
        ExcludedMods ??= [];
        ExcludedMods.RemoveAll(m => string.Equals(m, modDir, StringComparison.OrdinalIgnoreCase));
        if (excluded)
            ExcludedMods.Add(modDir);
    }
}
