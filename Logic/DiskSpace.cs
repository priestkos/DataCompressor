namespace DataCompressor.Logic;

/// <summary>Free space where the backups go, measured on the folder itself, not on its drive letter: a UNC path has no
/// drive letter, and a junction or mount point can lead to another disk.</summary>
internal static class DiskSpace
{
    /// <summary>Free bytes for <paramref name="folder"/> (it must exist), or null with <paramref name="error"/> set when
    /// it cannot be read; unknown is never reported as 0.</summary>
    public static long? FreeBytes(string folder, out string? error)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                error = "the folder does not exist";
                return null;
            }

            return NativePath.FreeBytes(Path.GetFullPath(folder), out error);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return null;
        }
    }
}
