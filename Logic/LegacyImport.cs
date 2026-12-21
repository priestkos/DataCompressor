using System.Text.Json;

namespace DataCompressor.Logic;

/// <summary>Maps AetherPress's saved settings (pluginConfigs/AetherPress.json, read once, never written) onto
/// DataCompressor's. Read with System.Text.Json, ignoring its "$type", so no type from that file is ever loaded.
/// AetherPress fields (its Configuration.cs, version 3): AutomaticallyCompressNewMods, AutomaticallyCompressEquippedItems,
/// SkipSkinTextures, and Scale/Format/Filter for Base, Normal and Mask.</summary>
internal static class LegacyImport
{
    public const string OldInternalName = "AetherPress";

    /// <summary>Applies the old settings to <paramref name="config"/> and returns what changed in behaviour, for the
    /// Settings page. Returns null when the text is not an AetherPress settings object.</summary>
    public static string? Apply(string json, Configuration config)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true });
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("BaseFormat", out _))
                return null;

            var notes = new List<string>();
            config.Diffuse = Rule(root, "Base", "diffuse", notes);
            config.Normal = Rule(root, "Normal", "normal", notes);
            // Masks stay uncompressed (the user's rule), whatever AetherPress was set to.
            config.Mask = Configuration.DefaultMask();
            if (Str(root, "MaskFormat") is { } maskFormat)
                notes.Add($"AetherPress's mask rule is ignored ({maskFormat}, {Str(root, "MaskScale") ?? "?"}): masks are always kept uncompressed");
            config.ProtectBody = Bool(root, "SkipSkinTextures") ?? true;

            // Never carried over as automatic: DataCompressor writes nothing without a preview unless the user turns
            // Automatic on here himself.
            if (Bool(root, "AutomaticallyCompressNewMods") == true)
            {
                config.OnInstall = InstallMode.Ask;
                notes.Add("AetherPress compressed new mods by itself; DataCompressor asks first (Settings > New installs to change)");
            }

            if (Bool(root, "AutomaticallyCompressEquippedItems") == true)
                notes.Add("automatic compression of worn items is not carried over; use \"Scan what I'm wearing\"");
            notes.Add("filters are not used: shrinking keeps the smaller levels already stored in each texture");
            return string.Join(". ", notes) + ".";
        }
    }

    private static RolePolicy Rule(JsonElement root, string prefix, string label, List<string> notes)
    {
        var scale = Str(root, prefix + "Scale");
        var format = Str(root, prefix + "Format");
        var side = scale switch
        {
            "4K" => 4096,
            "2K" => 2048,
            "1K" => 1024,
            "512" => 512,
            _ => 0,
        };
        var target = format switch
        {
            "BC7" => TargetFormat.Bc7,
            "BC5" => TargetFormat.Bc7, // BC5 keeps only red and green; BC7 keeps all four channels
            _ => TargetFormat.Keep,    // "8.8.8.8 BGRA" (uncompressed) or anything unknown
        };
        if (format == "BC5")
            notes.Add($"{label}: BC5 became BC7 (BC5 drops the blue and alpha channels)");
        return new RolePolicy { Format = target, MaxSide = side };
    }

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
