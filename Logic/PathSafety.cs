namespace DataCompressor.Logic;

/// <summary>Junctions and symbolic links inside a mod (or the backup store) could send a read or write anywhere on the
/// disk. Any file whose path below its folder passes through one is left alone.</summary>
internal static class PathSafety
{
    public const string LinkedMessage = "reached through a junction or symbolic link, so it could be outside the folder; left alone";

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
