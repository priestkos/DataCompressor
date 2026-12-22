namespace DataCompressor.Logic;

/// <summary>Junctions and symbolic links inside a mod (or the backup store) could send a read or write anywhere on the
/// disk. Any file whose path passes through one, from the mod's own folder down, is left alone.</summary>
internal static class PathSafety
{
    public const string LinkedMessage = "reached through a junction or symbolic link, so it could be outside the folder; left alone";

    public const string LinkedModMessage = "this mod's folder is a junction or symbolic link, so its files are not in Penumbra's mod directory; the whole mod is left alone";

    /// <summary>Whether the mod's own folder is a link. Penumbra's mod directory above it is the user's choice and may be
    /// one.</summary>
    public static bool IsLinkedMod(string modFolder)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modFolder));
        return Path.GetDirectoryName(folder) is not { } modsRoot || LinkBelow(modsRoot, folder) is not null;
    }

    /// <summary>Why a file of a mod must be left alone (a link at the mod folder or anywhere below it, or a path outside
    /// the mod), or null.</summary>
    public static string? WhyNotInMod(string modFolder, string path) =>
        IsLinkedMod(modFolder) ? LinkedModMessage : LinkBelow(modFolder, path) is not null ? LinkedMessage : null;

    /// <summary>The first folder or file on the way from <paramref name="root"/> (not included) down to
    /// <paramref name="path"/> that is a junction, symbolic link or mount point; the path itself when it is not below
    /// <paramref name="root"/>; null when there is none. Parts that do not exist yet end the walk (nothing to follow).
    /// Other reparse points that are not links (cloud placeholders, deduplicated files) are allowed.</summary>
    public static string? LinkBelow(string root, string path)
    {
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        var p = Path.GetFullPath(path);
        if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || p.Length == prefix.Length)
            return p;
        var current = r;
        foreach (var part in p[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = new FileInfo(current);
            if (!info.Exists)
            {
                info = new DirectoryInfo(current);
                if (!info.Exists)
                    return null;
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null)
                return current;
        }

        return null;
    }
}
