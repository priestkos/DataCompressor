namespace DataCompressor.Logic;

/// <summary>File count, total size and newest write time of a folder and everything below it.</summary>
internal readonly record struct FolderState(int Files, long Bytes, DateTime NewestWriteUtc);

/// <summary>Before an automatic run: Penumbra (or the user) may still be copying or re-writing a new mod's files, so the
/// folder must look the same over several checks some seconds apart.</summary>
internal static class FolderWatch
{
    public static FolderState Snapshot(string folder)
    {
        if (!Directory.Exists(folder))
            return new FolderState(-1, 0, default);
        var files = 0;
        var bytes = 0L;
        var newest = DateTime.MinValue;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            files++;
            bytes += f.Length;
            if (f.LastWriteTimeUtc > newest)
                newest = f.LastWriteTimeUtc;
        }

        return new FolderState(files, bytes, newest);
    }

    /// <summary>True once <paramref name="stableNeeded"/> checks in a row, <paramref name="interval"/> apart, found the
    /// folder unchanged; false when that did not happen within <paramref name="maxChecks"/> checks.</summary>
    public static async Task<bool> WaitUntilStableAsync(string folder, TimeSpan interval, int stableNeeded, int maxChecks,
                                                        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancel)
    {
        var last = Snapshot(folder);
        var stable = 0;
        for (var i = 0; i < maxChecks; i++)
        {
            await delay(interval, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            var now = Snapshot(folder);
            if (now == last)
            {
                if (++stable >= stableNeeded)
                    return true;
            }
            else
            {
                stable = 0;
                last = now;
            }
        }

        return false;
    }
}
