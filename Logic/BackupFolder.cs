namespace DataCompressor.Logic;

/// <summary>The backup folder the user chooses. Nothing is compressed until one is chosen, and it must be a full path,
/// creatable and writable, and outside the Penumbra mod folder, the game install and DataCompressor's own folder (backups
/// inside a mod folder would be read by Penumbra; inside the game or plugin config folders they would be lost or wiped
/// with them).</summary>
internal static class BackupFolder
{
    public const string NoneChosenMessage = "Choose a backup folder in Settings first. Nothing is compressed until one is chosen; scanning and previews still work.";

    /// <summary>Why compressing is blocked by the folder setting, or null.</summary>
    public static string? CompressBlock(string? folder) => string.IsNullOrWhiteSpace(folder) ? NoneChosenMessage : null;

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> itself or below it. Compared as real paths:
    /// "..", "\\?\" prefixes, short (8.3) names, junctions and symbolic links in the existing part are resolved, a drive
    /// root such as "E:\" contains everything on E:, and the same folder reached another way (a share of a local
    /// drive, a mapped drive) is recognised by its volume and file index. "C:\XIVMods2" is not inside "C:\XIVMods".</summary>
    public static bool IsInside(string path, string root)
    {
        var p = Canonical(path);
        var r = Canonical(root);
        if (TextInside(p, r))
            return true;
        if (NativePath.Identity(r) is not { } rootId)
            return false;
        for (var current = DeepestExisting(p); current is not null; current = Path.GetDirectoryName(current))
        {
            if (NativePath.Identity(current) == rootId)
                return true;
        }

        return false;
    }

    private static bool TextInside(string p, string r)
    {
        var prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return string.Equals(p, r, StringComparison.OrdinalIgnoreCase) || p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? DeepestExisting(string full)
    {
        string? current = full;
        while (current is not null && !Directory.Exists(current) && !File.Exists(current))
            current = Path.GetDirectoryName(current);
        return current;
    }

    /// <summary>The full path with the existing part replaced by its real path (links followed, short names expanded).</summary>
    private static string Canonical(string path)
    {
        var full = Trimmed(Path.GetFullPath(NativePath.StripLongPrefix(path)));
        var existing = DeepestExisting(full);
        if (existing is null || NativePath.FinalPath(existing) is not { } real)
            return full;
        var rest = full.Length > existing.Length ? full[existing.Length..].TrimStart(Path.DirectorySeparatorChar) : string.Empty;
        return Trimmed(rest.Length == 0 ? real : Path.Combine(real, rest));
    }

    private static string Trimmed(string full)
    {
        var root = Path.GetPathRoot(full) ?? string.Empty;
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    /// <summary>The checks that need no disk access. A forbidden root that is unknown (null) refuses: it cannot be
    /// checked.</summary>
    public static string? CheckPlace(string? path, IEnumerable<(string Label, string? Root)> forbidden)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "No folder chosen.";
        if (!Path.IsPathFullyQualified(path))
            return "Use a full path (for example D:\\DataCompressor backups).";
        try
        {
            foreach (var (label, root) in forbidden)
            {
                if (string.IsNullOrWhiteSpace(root))
                    return $"Cannot check the folder: {label} is unknown right now (is Penumbra loaded?).";
                if (IsInside(path, root))
                    return $"That folder is inside {label} ({root}). Choose a folder outside it.";
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"Not a usable path: {ex.Message}";
        }

        return null;
    }

    /// <summary>Creates the folder if needed and proves it is writable with a probe file that is deleted again.</summary>
    public static string? CheckWritable(string path)
    {
        var probe = Path.Combine(path, ".dcomp-probe-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(path);
            using (var s = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                s.WriteByte(1);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AtomicFile.TryDelete(probe);
            return $"Cannot write there: {ex.Message}";
        }
    }

    public static string? Validate(string? path, IEnumerable<(string Label, string? Root)> forbidden) =>
        CheckPlace(path, forbidden) ?? CheckWritable(path!);

    public const string OverrideHint = " Reconnect it, or Ctrl+click to change the folder anyway (any backups in it stay there).";

    /// <summary>How many backups the current folder holds, or why that cannot be known: a folder that cannot be found
    /// (an unplugged or network drive) or read is not the same as an empty one.</summary>
    public static (int Count, string? Problem) Survey(string? chosen, BackupStore? store)
    {
        var (backups, problem) = SurveyList(chosen, store);
        return (backups.Count, problem);
    }

    /// <summary><see cref="Survey"/> with the rows.</summary>
    public static (List<BackupSummary> Backups, string? Problem) SurveyList(string? chosen, BackupStore? store)
    {
        if (string.IsNullOrWhiteSpace(chosen) || store is null)
            return ([], null);
        try
        {
            if (!Directory.Exists(chosen))
                return ([], $"The current backup folder ({chosen}) cannot be found, so DataCompressor cannot tell whether it still holds backups.");
            return (store.List(), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return ([], $"The current backup folder ({chosen}) cannot be read ({ex.Message}), so DataCompressor cannot tell whether it still holds backups.");
        }
    }

    /// <summary>Backups in the folder always block a change; a folder that cannot be checked blocks it unless the user
    /// overrides on purpose (<paramref name="force"/>).</summary>
    public static string? CanChange(int backupCount, string? problem, bool force) =>
        CanChange(backupCount) ?? (problem is null || force ? null : problem + OverrideHint);

    /// <summary>The folder can change only while it holds no backups; files are never moved.</summary>
    public static string? CanChange(int backupCount) =>
        backupCount <= 0 ? null :
        $"Restore or forget the {backupCount} {(backupCount == 1 ? "backup" : "backups")} first. Backups are never moved; " +
        "they stay in the folder they were made in.";
}

internal enum InstallAction
{
    None,
    Ask,
    Compress,
}

/// <summary>What happens when Penumbra reports a new mod. Automatic compresses that one mod, and only with a backup
/// folder; without one it behaves as Ask and says why.</summary>
internal static class InstallPolicy
{
    public static (InstallAction Action, string? Why) Decide(InstallMode mode, bool hasBackupFolder) => mode switch
    {
        InstallMode.Ask => (InstallAction.Ask, null),
        InstallMode.Automatic when hasBackupFolder => (InstallAction.Compress, null),
        InstallMode.Automatic => (InstallAction.Ask, "Automatic is on but no backup folder is chosen, so DataCompressor only asks. Choose one in Settings."),
        _ => (InstallAction.None, null),
    };
}
