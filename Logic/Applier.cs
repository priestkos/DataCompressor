namespace DataCompressor.Logic;

/// <summary>Turns a plain BGRA .tex into a BC7 .tex with a full mip chain. In the game this is Penumbra's
/// ConvertTextureFile IPC; the tests use a fake.</summary>
internal interface ITexConverter
{
    Task ToBc7Async(string input, string output, CancellationToken cancel);
}

/// <summary>One file's result. <paramref name="NeedsRestore"/>: the mod file was replaced but is not what was planned
/// and could not be put back, so the user must restore it.</summary>
internal sealed record FileOutcome(string Rel, bool Written, string Message, long Before, long After, bool NeedsRestore = false);

internal sealed record ApplyResult(string ModDir, IReadOnlyList<FileOutcome> Files)
{
    public int Written => Files.Count(f => f.Written);

    /// <summary>Files left as they were.</summary>
    public int Failed => Files.Count(f => !f.Written && !f.NeedsRestore);

    public int NeedsRestore => Files.Count(f => f.NeedsRestore);

    public long Saved => Files.Where(f => f.Written).Sum(f => f.Before - f.After);
}

/// <summary>Carries out one mod's plan, one file at a time. For each file: check it is unchanged since the preview,
/// build the new texture in the staging folder and check it, back up the original (copied and hash-checked), then
/// replace the mod file atomically and hash-check the result. A file that fails before the replace keeps what it had;
/// after the replace, the outcome reports what is on disk (a bad result is replaced by the original from the backup).
/// A cancel takes effect between files, never inside one. Files reached through a junction or symbolic link are
/// left alone, and so is a mod whose own folder is one.</summary>
internal static class Applier
{
    /// <summary>Tests only: runs right after a mod file is replaced, before it is checked. The harness compiles this file
    /// and sets it; the plugin never does (the explicit null keeps CS0649 quiet without an InternalsVisibleTo).</summary>
    internal static Action<string>? TestAfterReplace = null;

    /// <summary>Removes the replace temps an interrupted write left in a mod: "&lt;file&gt;.&lt;guid&gt;.dcomp-new" only (see
    /// <see cref="AtomicFile.IsOwnedLeftover"/>), once older than <see cref="AtomicFile.LeftoverAge"/>. A mod's own file
    /// that merely ends in .dcomp-new is kept, and links inside the mod are not followed.</summary>
    public static int CleanTemps(string modFolder)
    {
        if (!Directory.Exists(modFolder) || PathSafety.IsLinkedMod(modFolder))
            return 0;
        var removed = 0;
        foreach (var file in new DirectoryInfo(modFolder).EnumerateFiles("*" + AtomicFile.TempSuffix, AtomicFile.NoLinks))
        {
            if (AtomicFile.RemoveLeftover(file, AtomicFile.TempSuffix))
                removed++;
        }

        return removed;
    }

    /// <summary>Removes job folders (named by a Guid "N" string, as <see cref="ApplyAsync"/> makes them) that an interrupted
    /// run left in the staging folder, once nothing in them changed for <see cref="AtomicFile.LeftoverAge"/>. Anything
    /// else in the staging folder is kept; a link is removed as a link, never followed.</summary>
    public static int CleanStaging(string stagingDir)
    {
        if (!Directory.Exists(stagingDir))
            return 0;
        var removed = 0;
        foreach (var dir in new DirectoryInfo(stagingDir).EnumerateDirectories())
        {
            if (!IsJobFolderName(dir.Name) || DateTime.UtcNow - AtomicFile.NewestWriteUtc(dir) < AtomicFile.LeftoverAge)
                continue;
            if (DeleteJobFolder(dir))
                removed++;
        }

        return removed;
    }

    private static bool IsJobFolderName(string name) => name.Length == 32 && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool DeleteJobFolder(DirectoryInfo dir)
    {
        try
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                dir.Delete(); // a link: remove the link itself, never what it points at
            else
                dir.Delete(recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static async Task<ApplyResult> ApplyAsync(ModPlan plan, string modFolder, BackupStore store, ITexConverter converter,
                                                     string stagingDir, Action<int, int, string>? progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(stagingDir);
        var jobDir = Path.Combine(stagingDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(jobDir);
        var outcomes = new List<FileOutcome>();
        try
        {
            var changes = plan.Changes.ToList();
            for (var i = 0; i < changes.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var t = changes[i];
                progress?.Invoke(i, changes.Count, $"{plan.Scan.ModName}: {i + 1}/{changes.Count} {t.Entry.Rel}");
                outcomes.Add(await ApplyFileAsync(plan.Scan, t, modFolder, store, converter, jobDir, cancel).ConfigureAwait(false));
            }

            progress?.Invoke(changes.Count, changes.Count, $"{plan.Scan.ModName}: {changes.Count}/{changes.Count} done");
        }
        finally
        {
            // This job's own folder: everything in it was made by this job (a converter may leave side files).
            DeleteJobFolder(new DirectoryInfo(jobDir));
        }

        return new ApplyResult(plan.Scan.ModDir, outcomes);
    }

    private static async Task<FileOutcome> ApplyFileAsync(ModScan mod, TexPlan t, string modFolder, BackupStore store, ITexConverter converter,
                                                          string stagingDir, CancellationToken cancel)
    {
        var rel = t.Entry.Rel;
        var path = Path.Combine(modFolder, rel.Replace('/', Path.DirectorySeparatorChar));
        FileOutcome Fail(string why) => new(rel, false, why, t.Entry.Size, t.Entry.Size);

        var temps = new List<string>();
        string Temp()
        {
            var p = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".tex");
            temps.Add(p);
            return p;
        }

        try
        {
            string newHash;
            long newSize;
            DateTime newWriteUtc;
            try
            {
                if (PathSafety.WhyNotInMod(modFolder, path) is { } linked)
                    return Fail(linked);
                if (!Unchanged(path, t.Entry))
                    return Fail("changed since the preview; scan again");

                // A file with a backup may be processed again only while it still holds our output or the original;
                // anything else is a newer version of the mod, and its backup would restore the old one.
                var sourceHash = AtomicFile.Sha256(path);
                var existing = store.Find(mod.ModDir, rel);
                if (existing is not null && !BackupStore.IsOurs(existing, sourceHash) &&
                    !string.Equals(sourceHash, existing.OriginalSha256, StringComparison.Ordinal))
                    return Fail("its backup is from an older version of the mod; restore or forget this mod's backup first");

                // 1. Build the new file outside the mod.
                var info = t.Entry.Info!;
                string output;
                switch (t.Steps)
                {
                    case PlanSteps.DropOnly:
                        output = Temp();
                        Drop(path, info, t.Drop, output);
                        break;
                    case PlanSteps.ConvertOnly:
                        output = Temp();
                        await converter.ToBc7Async(path, output, cancel).ConfigureAwait(false);
                        break;
                    case PlanSteps.DropThenConvert:
                    {
                        var smaller = Temp();
                        Drop(path, info, t.Drop, smaller);
                        output = Temp();
                        await converter.ToBc7Async(smaller, output, cancel).ConfigureAwait(false);
                        break;
                    }
                    case PlanSteps.ConvertThenDrop:
                    {
                        var converted = Temp();
                        await converter.ToBc7Async(path, converted, cancel).ConfigureAwait(false);
                        var full = TexFile.ReadInfo(converted, out var convError) ?? throw new InvalidDataException($"converter output: {convError}");
                        if (!full.IsRegular || full.UsableMips <= t.Drop || full.Width != info.Width || full.Height != info.Height)
                            throw new InvalidDataException("converter output has no smaller levels");
                        output = Temp();
                        Drop(converted, full, t.Drop, output);
                        break;
                    }
                    default:
                        return Fail("nothing to do");
                }

                // 2. Check what was built before anything in the mod changes.
                var made = TexFile.ReadInfo(output, out var error);
                if (made is null)
                    return Fail($"the new texture is unreadable: {error}");
                if (made.Format != t.NewFormat || made.Width != t.NewWidth || made.Height != t.NewHeight || !made.IsRegular)
                    return Fail($"the new texture is not what was planned ({TexFile.FormatName(made.Format)} {made.Width}x{made.Height})");
                newSize = new FileInfo(output).Length;
                if (newSize >= t.Entry.Size)
                    return Fail("the new texture is not smaller; original kept");

                // 3. Back up the original (no-op when this file's original is already backed up), and note the new
                //    file's hash in the index before the mod changes, so a restore recognises it whatever happens next.
                cancel.ThrowIfCancellationRequested();
                var backup = store.EnsureBackup(mod.ModDir, mod.ModName, modFolder, rel);
                if (!Unchanged(path, t.Entry) ||
                    (existing is null && !string.Equals(backup.OriginalSha256, sourceHash, StringComparison.Ordinal)))
                    return Fail("changed while it was being converted; original kept");
                newHash = AtomicFile.Sha256(output);
                store.RecordPending(mod.ModDir, rel, newHash);
                if (PathSafety.WhyNotInMod(modFolder, path) is { } linkedSince) // the conversion can take seconds
                    return Fail(linkedSince);

                // 4. Replace it, only while it still holds the exact bytes that were converted and backed up. When this
                //    throws, the mod holds the old file, or the newer one another program put there meanwhile.
                newWriteUtc = AtomicFile.SwapIn(output, path, newHash, expectedHash: sourceHash);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OldFileAsideException ex)
            {
                return new FileOutcome(rel, false, ex.Message, t.Entry.Size, t.Entry.Size, NeedsRestore: true);
            }
            catch (Exception ex)
            {
                return Fail(ex.Message);
            }

            // 5. The mod file is replaced: from here on the outcome says what is on disk.
            return AfterReplace(store, mod.ModDir, rel, path, t, newHash, newSize, newWriteUtc);
        }
        finally
        {
            foreach (var temp in temps)
                AtomicFile.TryDelete(temp);
        }
    }

    private static FileOutcome AfterReplace(BackupStore store, string modDir, string rel, string path, TexPlan t, string newHash, long newSize,
                                            DateTime newWriteUtc)
    {
        try
        {
            TestAfterReplace?.Invoke(path);
            var written = AtomicFile.Sha256(path);
            if (!string.Equals(written, newHash, StringComparison.Ordinal))
            {
                // The copy was read back before it went in, so a new size or write time means another program wrote here
                // since: its version stays. With both unchanged the disk returned bad data, and the original goes back.
                var now = new FileInfo(path);
                if (now.Length != newSize || now.LastWriteTimeUtc != newWriteUtc)
                    return new FileOutcome(rel, false, "another program changed this file right after it was replaced; its version was kept", t.Entry.Size, now.Length);
                return PutBack(store, modDir, rel, path, written, t.Entry.Size, "the written file did not match what was built");
            }

            try
            {
                store.RecordWritten(modDir, rel, newSize, written);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                // The pending hash saved before the replace already lets Restore recognise this file.
                return new FileOutcome(rel, true, $"{t.Reason} (the backup index could not be updated: {ex.Message}; Restore still works)", t.Entry.Size, newSize);
            }

            return new FileOutcome(rel, true, t.Reason, t.Entry.Size, newSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileOutcome(rel, false, $"replaced, but it could not be checked ({ex.Message}); restore this mod", t.Entry.Size, t.Entry.Size, NeedsRestore: true);
        }
    }

    /// <summary>Puts the original back from the backup after a bad write, and says what the mod holds now.</summary>
    private static FileOutcome PutBack(BackupStore store, string modDir, string rel, string path, string badHash, long before, string why)
    {
        try
        {
            var entry = store.Find(modDir, rel) ?? throw new IOException("no backup entry");
            var backup = store.BackupPath(modDir, rel);
            AtomicFile.SwapIn(backup, path, entry.OriginalSha256, expectedHash: badHash); // also refuses a damaged backup
            if (string.Equals(AtomicFile.Sha256(path), entry.OriginalSha256, StringComparison.Ordinal))
                return new FileOutcome(rel, false, $"{why}; the original was put back", before, entry.OriginalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new FileOutcome(rel, false, $"{why}, and the original could not be put back ({ex.Message}); restore this mod", before, before, NeedsRestore: true);
        }

        return new FileOutcome(rel, false, $"{why}, and the original could not be put back; restore this mod", before, before, NeedsRestore: true);
    }

    private static void Drop(string source, TexInfo info, int drop, string output)
    {
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        TexFile.WriteWithoutTopMips(source, info, drop, stream);
    }

    /// <summary>Same size and write time as when it was scanned.</summary>
    private static bool Unchanged(string path, TexEntry entry)
    {
        var fi = new FileInfo(path);
        return fi.Exists && fi.Length == entry.Size && fi.LastWriteTimeUtc == entry.WriteUtc;
    }

}
