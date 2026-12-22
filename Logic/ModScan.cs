using System.Text.Json;

namespace DataCompressor.Logic;

/// <summary>What a texture is for, read from the game path(s) the mod redirects to it.</summary>
internal enum TexRole
{
    /// <summary>No redirect in the mod points at the file, so the game never loads it.</summary>
    Unused,
    Diffuse,
    Normal,
    Mask,

    /// <summary>Dawntrail index (_id) maps: data, never compressed.</summary>
    Id,

    /// <summary>A character texture whose name does not say its role.</summary>
    Other,

    /// <summary>Outside chara/ (UI, VFX, world): left alone.</summary>
    NotCharacter,

    /// <summary>Redirected under two different roles at once.</summary>
    Mixed,
}

/// <summary>Role and body rules. The suffixes are FFXIV's texture naming: _d/_n/_m/_s before Dawntrail,
/// _base/_norm/_mask/_id after it (mods use both).</summary>
internal static class TexRoles
{
    /// <summary>Item and NPC model roots. Anything else under chara/ (chara/human, chara/bibo*, other body
    /// projects' custom paths) is body, face, hair or skin.</summary>
    private static readonly string[] ItemRoots =
        ["chara/equipment/", "chara/accessory/", "chara/weapon/", "chara/monster/", "chara/demihuman/"];

    public static string NormalizeGamePath(string path) => path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    public static TexRole FromGamePath(string gamePath)
    {
        var p = NormalizeGamePath(gamePath);
        if (!p.EndsWith(".tex", StringComparison.Ordinal) || !p.StartsWith("chara/", StringComparison.Ordinal))
            return TexRole.NotCharacter;
        var stem = Path.GetFileNameWithoutExtension(p);
        var cut = stem.LastIndexOf('_');
        var suffix = cut < 0 ? string.Empty : stem[(cut + 1)..];
        return suffix switch
        {
            "id" => TexRole.Id,
            "n" or "norm" or "normal" => TexRole.Normal,
            "d" or "base" or "diffuse" => TexRole.Diffuse,
            "m" or "mask" or "s" or "spec" or "specular" => TexRole.Mask,
            _ => TexRole.Other,
        };
    }

    /// <summary>True for skin, face, hair and body textures, including custom body paths such as chara/bibo_mid_base.tex.</summary>
    public static bool IsBodyPath(string gamePath)
    {
        var p = NormalizeGamePath(gamePath);
        if (!p.StartsWith("chara/", StringComparison.Ordinal))
            return false;
        return p.StartsWith("chara/human/", StringComparison.Ordinal) || !ItemRoots.Any(r => p.StartsWith(r, StringComparison.Ordinal));
    }

    /// <summary>One role for a file redirected from several game paths: the same role everywhere, or Mixed.</summary>
    public static TexRole Combine(IEnumerable<string> gamePaths)
    {
        var roles = gamePaths.Select(FromGamePath).Distinct().ToList();
        return roles.Count switch
        {
            0 => TexRole.Unused,
            1 => roles[0],
            _ => TexRole.Mixed,
        };
    }

    public static string Describe(TexRole role) => role switch
    {
        TexRole.Diffuse => "diffuse",
        TexRole.Normal => "normal",
        TexRole.Mask => "mask",
        TexRole.Id => "ID map",
        TexRole.Other => "other",
        TexRole.NotCharacter => "not character",
        TexRole.Mixed => "mixed",
        _ => "unused",
    };
}

/// <summary>One texture of a mod, as found by a scan.</summary>
internal sealed record TexEntry(string Rel, IReadOnlyList<string> GamePaths, TexRole Role, bool Body, TexInfo? Info, string? HeaderError,
                                long Size, DateTime WriteUtc);

/// <summary>One mod's textures plus anything odd met on the way (bad JSON, paths outside the mod).</summary>
internal sealed record ModScan(string ModDir, string ModName, bool AetherPressTagged, IReadOnlyList<TexEntry> Textures,
                               IReadOnlyList<string> Problems)
{
    /// <summary>Why the whole mod was left out of the scan, or null.</summary>
    public string? Skipped { get; init; }
}

/// <summary>Reads a Penumbra mod folder: its redirects (default_mod.json, group_*.json) and the header of every .tex
/// they point at. Read-only; never writes.</summary>
internal static class ModScanner
{
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Relative path (forward slashes, as written in the mod) to the game paths redirected to it. Only files inside
    /// the mod folder are kept; a path that leaves it is reported as a problem.</summary>
    public static Dictionary<string, HashSet<string>> ReadRedirects(string modFolder, List<string> problems)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(modFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var jsons = new List<string>();
        var defaultMod = Path.Combine(modFolder, "default_mod.json");
        if (File.Exists(defaultMod))
            jsons.Add(defaultMod);
        jsons.AddRange(Directory.EnumerateFiles(modFolder, "group_*.json", SearchOption.TopDirectoryOnly)
                                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

        foreach (var json in jsons)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(json), JsonOptions);
                Walk(doc.RootElement, root, map, problems, Path.GetFileName(json));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                problems.Add($"{Path.GetFileName(json)}: {ex.Message}");
            }
        }

        return map;
    }

    private static void Walk(JsonElement e, string root, Dictionary<string, HashSet<string>> map, List<string> problems, string source)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in e.EnumerateArray())
                Walk(child, root, map, problems, source);
            return;
        }

        if (e.ValueKind != JsonValueKind.Object)
            return;
        foreach (var prop in e.EnumerateObject())
        {
            // Penumbra's option shape: "Files": { "<game path>": "<path in the mod>" }. FileSwaps map game to game.
            if (prop.NameEquals("Files") && prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var redirect in prop.Value.EnumerateObject())
                {
                    if (redirect.Value.ValueKind != JsonValueKind.String)
                        continue;
                    var local = redirect.Value.GetString() ?? string.Empty;
                    var rel = ContainedRel(root, local);
                    if (rel is null)
                    {
                        problems.Add($"{source}: \"{local}\" is outside the mod folder; ignored");
                        continue;
                    }

                    if (!map.TryGetValue(rel, out var set))
                        map[rel] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(TexRoles.NormalizeGamePath(redirect.Name));
                }
            }
            else
            {
                Walk(prop.Value, root, map, problems, source);
            }
        }
    }

    /// <summary>The path relative to the mod folder with forward slashes, or null when it is empty, rooted or escapes.</summary>
    public static string? ContainedRel(string rootWithSeparator, string local)
    {
        if (string.IsNullOrWhiteSpace(local))
            return null;
        var cleaned = local.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(cleaned))
            return null;
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(rootWithSeparator, cleaned));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) || full.Length == rootWithSeparator.Length)
            return null;
        return full[rootWithSeparator.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Scans one mod. <paramref name="modsRoot"/> is Penumbra's mod directory, <paramref name="modDir"/> the
    /// mod's folder name (as Penumbra's IPC names it).</summary>
    public static ModScan Scan(string modsRoot, string modDir, string modName, CancellationToken cancel)
    {
        var problems = new List<string>();
        var folder = Path.Combine(modsRoot, modDir);
        if (!IsPlainFolderName(modDir) || !Directory.Exists(folder))
            return new ModScan(modDir, modName, false, [], ["mod folder not found"]);
        if (PathSafety.IsLinkedMod(folder))
            return new ModScan(modDir, modName, false, [], [PathSafety.LinkedModMessage]) { Skipped = PathSafety.LinkedModMessage };

        var tagged = ReadAetherPressTag(folder);
        var redirects = ReadRedirects(folder, problems);
        var list = new List<TexEntry>();
        foreach (var (rel, gamePaths) in redirects.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            if (!rel.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                continue;
            var path = Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar));
            FileInfo fi;
            try
            {
                if (PathSafety.LinkBelow(folder, path) is not null)
                {
                    problems.Add($"{rel}: {PathSafety.LinkedMessage}");
                    continue;
                }

                fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    problems.Add($"{rel}: redirected but missing");
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                problems.Add($"{rel}: {ex.Message}");
                continue;
            }

            var paths = gamePaths.OrderBy(p => p, StringComparer.Ordinal).ToList();
            var info = TexFile.ReadInfo(path, out var error);
            list.Add(new TexEntry(rel, paths, TexRoles.Combine(paths), paths.Any(TexRoles.IsBodyPath), info, error, fi.Length,
                                  fi.LastWriteTimeUtc));
        }

        return new ModScan(modDir, modName, tagged, list, problems);
    }

    /// <summary>A single folder name: no separators, not "." or "..", no invalid characters.</summary>
    public static bool IsPlainFolderName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name.IndexOfAny(['/', '\\']) < 0;

    /// <summary>AetherPress wrote "Compressed by AetherPress" (or "Optimized by AetherPress") into meta.json's description.</summary>
    private static bool ReadAetherPressTag(string folder)
    {
        try
        {
            var meta = Path.Combine(folder, "meta.json");
            if (!File.Exists(meta))
                return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(meta), JsonOptions);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("Description", out var d) && d.ValueKind == JsonValueKind.String &&
                   (d.GetString() ?? string.Empty) is var s &&
                   (s.Contains("Compressed by AetherPress", StringComparison.OrdinalIgnoreCase) ||
                    s.Contains("Optimized by AetherPress", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
