using System.Security.Cryptography;
using System.Text.Json;

namespace DataCompressor.Logic;

/// <summary>Writes through a uniquely created same-directory temporary file, flushed before atomic replacement.</summary>
internal static class AtomicFile
{
    public const string TempSuffix = ".dcomp-new";

    public static void Write(string target, Action<Stream> write)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + TempSuffix;
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(stream);
                stream.Flush(flushToDisk: true);
            }

            MoveWithRetry(temp, target);
        }
        catch
        {
            if (created)
                TryDelete(temp);
            throw;
        }
    }

    /// <summary>Suffix of the file a swap moved out of the way, for the moment it takes to check it.</summary>
    public const string AsideSuffix = ".dcomp-old";

    /// <summary>Tests only: runs after the last check of a mod file, right before it is replaced.</summary>
    internal static Action<string>? TestBeforeSwap = null;

    /// <summary>Tests only: runs while the old file is moved aside and the new one is not in yet (temp file, target).</summary>
    internal static Action<string, string>? TestMidSwap = null;

    /// <summary>Replaces a mod file with a copy of <paramref name="source"/> only while it still holds
    /// <paramref name="expectedHash"/>, and never over another program's newer file. The old file is hashed through a
    /// handle that lets nobody else write, delete or rename over it, moved aside through that same handle, and the new
    /// file is then moved in without overwriting: a file another program created in between wins.
    /// (File.Replace is not enough: its second step overwrites whatever took the name meanwhile. A plain overwriting
    /// move is refused by Windows while such a handle is open.)</summary>
    /// <param name="newHash">What the copy must hash to; checked on disk before the target is touched.</param>
    /// <returns>The write time of the new file.</returns>
    /// <exception cref="TargetChangedException">The target held something else; that is what it holds now.</exception>
    /// <exception cref="OldFileAsideException">The new file could not go in nor the old one back.</exception>
    public static DateTime SwapIn(string source, string target, string newHash, string expectedHash)
    {
        var temp = MakeTemp(target, source, newHash);
        try
        {
            var written = File.GetLastWriteTimeUtc(temp);
            var aside = target + "." + Guid.NewGuid().ToString("N") + AsideSuffix;
            using (var held = Retry(() => NativePath.OpenToMove(target)))
            {
                using (var old = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(held.DangerousGetHandle(), ownsHandle: false), FileAccess.Read))
                {
                    if (!string.Equals(Convert.ToHexString(SHA256.HashData(old)), expectedHash, StringComparison.Ordinal))
                        throw new TargetChangedException();
                }

                if ((File.GetAttributes(target) & FileAttributes.ReadOnly) != 0)
                    throw new UnauthorizedAccessException("the file is read-only");
                TestBeforeSwap?.Invoke(target);
                Retry(() => Exchange(held, temp, target, aside));
            }

            TryDelete(aside);
            return written;
        }
        finally
        {
            TryDelete(temp); // already gone after a swap
        }
    }

    /// <summary>Old file aside, new file in. When the new one cannot go in, the old one goes back before the error is
    /// reported, unless another program's file has the name by then.</summary>
    private static void Exchange(Microsoft.Win32.SafeHandles.SafeFileHandle held, string temp, string target, string aside)
    {
        NativePath.Rename(held, aside);
        try
        {
            TestMidSwap?.Invoke(temp, target);
            File.Move(temp, target, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                NativePath.Rename(held, target); // never overwrites
            }
            catch (IOException back)
            {
                if (!File.Exists(target))
                    throw new OldFileAsideException($"it could not be replaced ({ex.Message}) nor put back ({back.Message}); it is kept beside its place as {Path.GetFileName(aside)}");
                NativePath.DeleteOnClose(held); // the old version, superseded by the other program's file
                throw new TargetChangedException();
            }

            throw;
        }
    }

    /// <summary>Writes a copy of <paramref name="source"/> where no file exists; one that appears meanwhile is kept
    /// (IOException).</summary>
    public static void CopyNew(string source, string target, string newHash)
    {
        var temp = MakeTemp(target, source, newHash);
        try
        {
            TestBeforeSwap?.Invoke(target);
            File.Move(temp, target, overwrite: false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>A flushed copy of <paramref name="source"/> next to <paramref name="target"/>, read back and compared.</summary>
    private static string MakeTemp(string target, string source, string newHash)
    {
        var temp = target + "." + Guid.NewGuid().ToString("N") + TempSuffix;
        var created = false;
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                input.CopyTo(stream, 1 << 20);
                stream.Flush(flushToDisk: true);
            }

            if (!string.Equals(Sha256(temp), newHash, StringComparison.Ordinal))
                throw new InvalidDataException("the copy does not match what it was made from; nothing was replaced");
            return temp;
        }
        catch
        {
            if (created)
                TryDelete(temp);
            throw;
        }
    }

    public static void WriteAllBytes(string target, byte[] bytes) => Write(target, s => s.Write(bytes));

    /// <summary>Leftovers younger than this may belong to a job still running in another game client; they are kept.</summary>
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromMinutes(30);

    /// <summary>Recursive listing that never enters a junction or symbolic link (nor any other reparse point).</summary>
    internal static readonly EnumerationOptions NoLinks = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>True only for a name DataCompressor itself makes: "&lt;name&gt;.&lt;32 lowercase hex&gt;&lt;suffix&gt;"
    /// (a Guid "N" string) with a non-empty name. A file is never treated as a leftover by its extension alone.</summary>
    internal static bool IsOwnedLeftover(string fileName, string suffix)
    {
        if (!fileName.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var stem = fileName.AsSpan(0, fileName.Length - suffix.Length);
        if (stem.Length < 34 || stem[^33] != '.')
            return false;
        foreach (var c in stem[^32..])
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }

        return true;
    }

    /// <summary>The newest write time of a folder and of the entries directly in it.</summary>
    internal static DateTime NewestWriteUtc(DirectoryInfo dir)
    {
        var newest = dir.LastWriteTimeUtc;
        try
        {
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                if (entry.LastWriteTimeUtc > newest)
                    newest = entry.LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return newest;
    }

    /// <summary>Deletes <paramref name="file"/> when it has an owned leftover name and is older than
    /// <see cref="LeftoverAge"/>. True when it was deleted.</summary>
    internal static bool RemoveLeftover(FileInfo file, string suffix)
    {
        if (!IsOwnedLeftover(file.Name, suffix) || DateTime.UtcNow - file.LastWriteTimeUtc < LeftoverAge)
            return false;
        TryDelete(file.FullName);
        return !File.Exists(file.FullName);
    }

    private static void MoveWithRetry(string from, string to) => Retry(() => File.Move(from, to, overwrite: true));

    private static void Retry(Action work) => Retry(() =>
    {
        work();
        return true;
    });

    /// <summary>The game can hold a texture open for a moment while it loads it; try a few times before giving up.</summary>
    private static T Retry<T>(Func<T> work)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return work();
            }
            catch (Exception ex) when (attempt < 4 && ex is (IOException or UnauthorizedAccessException) and not (TargetChangedException or OldFileAsideException))
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

/// <summary>The mod file no longer held what was checked before; it was left with what the other program wrote.</summary>
internal sealed class TargetChangedException() : IOException("another program changed this file at the same moment; its version was kept");

/// <summary>The mod file is missing: its old version was moved aside and could not go back. The message says where it is;
/// Restore, or the next start (<see cref="BackupStore.RecoverSwaps"/>), puts the file back.</summary>
internal sealed class OldFileAsideException(string message) : IOException(message);

/// <summary>One backed-up texture: the original's size and hash, and what DataCompressor last wrote over it.</summary>
public sealed class BackupFile
{
    public string Rel { get; set; } = string.Empty;
    public long OriginalSize { get; set; }
    public string OriginalSha256 { get; set; } = string.Empty;
    public long WrittenSize { get; set; }
    public string? WrittenSha256 { get; set; }

    /// <summary>What is being written right now: saved before the mod file is replaced, so a restore recognises the new
    /// file even when a later step (reading it back, saving the index) fails.</summary>
    public string? PendingSha256 { get; set; }

    public DateTime BackedUpUtc { get; set; }
}

/// <summary>A mod's backup: &lt;store&gt;/&lt;mod folder&gt;/manifest.json plus files/&lt;path in the mod&gt;. <see cref="Format"/>
/// marks it as DataCompressor's: a manifest.json without it (another program's) is never read, listed or deleted.</summary>
public sealed class BackupManifest
{
    public string? Format { get; set; }
    public int Version { get; set; } = 2;
    public string ModDir { get; set; } = string.Empty;
    public string ModName { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public List<BackupFile> Files { get; set; } = [];
}

/// <summary>A summary row for the Backups list and for pruning.</summary>
internal sealed record BackupSummary(string ModDir, string ModName, int Files, long Bytes, DateTime CreatedUtc, DateTime UpdatedUtc);

internal sealed record RestoreResult(int Restored, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Errors)
{
    public bool Complete => Conflicts.Count == 0 && Errors.Count == 0;
}

/// <summary>The original bytes of every texture DataCompressor changed, kept in a "DataCompressor backups" sub-folder of
/// the folder the user chose (one sub-folder per mod, each with its own manifest.json index) until the user restores or
/// forgets them. Rules: only a manifest DataCompressor wrote (format marker, ModDir equal to its folder name) is treated
/// as a backup, so other data in the chosen folder is never touched; the first backup of a file is the original and is
/// never overwritten by a later run; a backup is complete (copied to ".partial", hash-checked, renamed) before the mod
/// file is touched; a restore only writes over a file that still holds what DataCompressor wrote (or the original),
/// unless forced; nothing is read or written through a junction or symbolic link.</summary>
/// <param name="root">The store folder.</param>
/// <param name="legacy">The first build's folder in pluginConfigs: its manifests have no format marker.</param>
internal sealed class BackupStore(string root, bool legacy = false)
{
    public const string PartialSuffix = ".partial";
    // Named while DataCompressor was a KosHome app. Kept: the backups that app made carry this mark, and a folder
    // without it is never listed, restored, cleaned or deleted.
    public const string FormatId = "KosHome.DataCompressor.Backup";
    public const string SubFolderName = "DataCompressor backups";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private enum State
    {
        Missing,
        Ours,
        Foreign,
        Unreadable,
    }

    public string Root { get; } = root;

    public bool Legacy { get; } = legacy;

    /// <summary>The store for a folder the user chose: its own sub-folder, so the rest of that folder is never scanned.</summary>
    public static BackupStore ForChosenFolder(string chosen) => new(Path.Combine(chosen, SubFolderName));

    /// <summary>Tests only: runs before each manifest save with what the save is for.</summary>
    internal Action<string>? BeforeSave { get; set; }

    private string ModRoot(string modDir) =>
        ModScanner.IsPlainFolderName(modDir) ? Path.Combine(Root, modDir) : throw new ArgumentException($"bad mod folder name: {modDir}");

    private string ManifestPath(string modDir) => Path.Combine(ModRoot(modDir), "manifest.json");

    /// <summary>Where the backup copy of <paramref name="rel"/> lives.</summary>
    public string BackupPath(string modDir, string rel)
    {
        var files = Path.Combine(ModRoot(modDir), "files") + Path.DirectorySeparatorChar;
        var contained = ModScanner.ContainedRel(files, rel) ?? throw new ArgumentException($"bad path: {rel}");
        return Path.Combine(files, contained.Replace('/', Path.DirectorySeparatorChar));
    }

    private (State State, BackupManifest? Manifest, string? Error) Read(string modDir)
    {
        var path = ManifestPath(modDir);
        if (!File.Exists(path))
            return (State.Missing, null, null);
        try
        {
            var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllBytes(path), Json);
            if (m is null || m.Files is null || m.Files.Any(f => f is null))
                return (State.Unreadable, null, "the index is empty or incomplete");
            var ours = string.Equals(m.ModDir, modDir, StringComparison.OrdinalIgnoreCase) &&
                       (m.Format == FormatId || (Legacy && m.Format is null));
            return ours ? (State.Ours, m, null) : (State.Foreign, null, null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return (State.Unreadable, null, ex.Message);
        }
    }

    /// <summary>The mod's backup index; null when there is none (or the manifest.json there is not DataCompressor's).
    /// Throws when it is DataCompressor's but cannot be read.</summary>
    public BackupManifest? Load(string modDir)
    {
        var (state, manifest, error) = Read(modDir);
        return state == State.Unreadable ? throw new InvalidDataException($"the backup index of {modDir} is unreadable: {error}") : manifest;
    }

    private void Save(BackupManifest manifest, string why)
    {
        BeforeSave?.Invoke(why);
        manifest.UpdatedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(ModRoot(manifest.ModDir));
        AtomicFile.WriteAllBytes(ManifestPath(manifest.ModDir), JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
    }

    /// <summary>Bytes of originals a plan would add to the store (files already backed up cost nothing).</summary>
    public long NewBackupBytes(ModPlan plan)
    {
        var have = Load(plan.Scan.ModDir)?.Files.Select(f => f.Rel).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        return plan.Changes.Where(t => !have.Contains(t.Entry.Rel)).Sum(t => t.Entry.Size);
    }

    public BackupFile? Find(string modDir, string rel) =>
        Load(modDir)?.Files.FirstOrDefault(f => string.Equals(f.Rel, rel, StringComparison.OrdinalIgnoreCase));

    /// <summary>Makes sure the original of <paramref name="rel"/> is backed up before it is replaced. Returns the entry;
    /// an existing entry is kept as it is (it holds the true original).</summary>
    public BackupFile EnsureBackup(string modDir, string modName, string modFolder, string rel)
    {
        var (state, manifest, error) = Read(modDir);
        if (state == State.Foreign)
            throw new IOException($"{ModRoot(modDir)} holds a manifest.json that DataCompressor did not write; nothing was backed up there");
        if (state == State.Unreadable)
            throw new InvalidDataException($"the backup index of {modDir} is unreadable ({error}); restore or forget this mod's backup first");
        var isNew = manifest is null;
        manifest ??= new BackupManifest { Format = FormatId, ModDir = modDir, ModName = modName, CreatedUtc = DateTime.UtcNow };
        var existing = manifest.Files.FirstOrDefault(f => string.Equals(f.Rel, rel, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing;

        var source = Path.Combine(modFolder, rel.Replace('/', Path.DirectorySeparatorChar));
        var target = BackupPath(modDir, rel);
        if ((PathSafety.WhyNotInMod(modFolder, source) ?? (PathSafety.LinkBelow(Root, target) is null ? null : PathSafety.LinkedMessage)) is { } linked)
            throw new IOException($"{rel}: {linked}");

        // The index (with its marker) is written before the first backup file, so every file the store writes sits
        // next to a manifest that says it is DataCompressor's.
        if (isNew)
            Save(manifest, "create");
        var firstEntry = manifest.Files.Count == 0;
        var partial = target + "." + Guid.NewGuid().ToString("N") + PartialSuffix;
        var partialCreated = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var originalHash = AtomicFile.Sha256(source);
            var size = new FileInfo(source).Length;
            try
            {
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    partialCreated = true;
                    input.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                if (!string.Equals(AtomicFile.Sha256(partial), originalHash, StringComparison.Ordinal))
                    throw new IOException($"backup of {rel} does not match the original");
                File.Move(partial, target, overwrite: true);
            }
            catch
            {
                if (partialCreated)
                    AtomicFile.TryDelete(partial);
                throw;
            }

            var entry = new BackupFile { Rel = rel, OriginalSize = size, OriginalSha256 = originalHash, BackedUpUtc = DateTime.UtcNow };
            manifest.ModName = modName;
            manifest.Files.Add(entry);
            Save(manifest, "backup");
            return entry;
        }
        catch
        {
            // Nothing in the mod was touched yet; an index left with no files would only block a folder change.
            if (firstEntry)
                TryForgetQuietly(modDir);
            throw;
        }
    }

    /// <summary>Notes the hash about to be written over the original, before the mod file is replaced.</summary>
    public void RecordPending(string modDir, string rel, string sha256)
    {
        var manifest = Load(modDir) ?? throw new InvalidOperationException("no backup manifest");
        var entry = manifest.Files.First(f => string.Equals(f.Rel, rel, StringComparison.OrdinalIgnoreCase));
        entry.PendingSha256 = sha256;
        Save(manifest, "pending");
    }

    /// <summary>Records what was written over the original, so a restore can tell our file from a later mod update.</summary>
    public void RecordWritten(string modDir, string rel, long size, string sha256)
    {
        var manifest = Load(modDir) ?? throw new InvalidOperationException("no backup manifest");
        var entry = manifest.Files.First(f => string.Equals(f.Rel, rel, StringComparison.OrdinalIgnoreCase));
        entry.WrittenSize = size;
        entry.WrittenSha256 = sha256;
        entry.PendingSha256 = null;
        Save(manifest, "written");
    }

    /// <summary>Whether <paramref name="sha256"/> is a file DataCompressor wrote for this entry.</summary>
    public static bool IsOurs(BackupFile entry, string sha256) =>
        string.Equals(sha256, entry.WrittenSha256, StringComparison.Ordinal) || string.Equals(sha256, entry.PendingSha256, StringComparison.Ordinal);

    /// <summary>Puts every backed-up original back. A file that changed since DataCompressor wrote it (a mod update)
    /// is a conflict and is skipped unless <paramref name="force"/>. The index is saved after each file, before its copy
    /// is deleted, and a file that already holds the original counts as restored, so a restore that stopped half-way
    /// can simply be run again. When no entries remain, the mod's backup folder goes too. Never throws for a bad
    /// backup: problems come back in the result.</summary>
    public RestoreResult Restore(string modDir, string modFolder, bool force)
    {
        State state;
        BackupManifest? manifest;
        string? error;
        try
        {
            (state, manifest, error) = Read(modDir);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new RestoreResult(0, [], [ex.Message]);
        }

        switch (state)
        {
            case State.Missing:
                return new RestoreResult(0, [], ["no backup for this mod"]);
            case State.Foreign:
                return new RestoreResult(0, [], ["its manifest.json was not written by DataCompressor; left alone"]);
            case State.Unreadable:
                return new RestoreResult(0, [], [$"the backup index is unreadable ({error}); left alone"]);
        }

        if (PathSafety.IsLinkedMod(modFolder))
            return new RestoreResult(0, [], [PathSafety.LinkedModMessage]);
        var conflicts = new List<string>();
        var errors = new List<string>();
        var restored = 0;
        foreach (var entry in manifest!.Files.ToList())
        {
            try
            {
                var backup = BackupPath(modDir, entry.Rel);
                var target = Path.Combine(modFolder, entry.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (PathSafety.LinkBelow(modFolder, target) is not null || PathSafety.LinkBelow(Root, backup) is not null)
                {
                    errors.Add($"{entry.Rel}: {PathSafety.LinkedMessage}");
                    continue;
                }

                if (!File.Exists(backup))
                {
                    // A restore that stopped after putting this file back and deleting its copy, before the index was saved.
                    if (File.Exists(target) && string.Equals(AtomicFile.Sha256(target), entry.OriginalSha256, StringComparison.Ordinal))
                    {
                        manifest.Files.Remove(entry);
                        Save(manifest, "restore");
                        restored++;
                        continue;
                    }

                    errors.Add($"{entry.Rel}: backup file missing");
                    continue;
                }

                if (!string.Equals(AtomicFile.Sha256(backup), entry.OriginalSha256, StringComparison.Ordinal))
                {
                    errors.Add($"{entry.Rel}: backup file is damaged; left in place");
                    continue;
                }

                if (File.Exists(target))
                {
                    var now = AtomicFile.Sha256(target);
                    var original = string.Equals(now, entry.OriginalSha256, StringComparison.Ordinal);
                    if (!IsOurs(entry, now) && !original && !force)
                    {
                        conflicts.Add($"{entry.Rel}: changed since DataCompressor wrote it");
                        continue;
                    }

                    if (!original)
                    {
                        try
                        {
                            AtomicFile.SwapIn(backup, target, entry.OriginalSha256, expectedHash: now);
                        }
                        catch (TargetChangedException ex)
                        {
                            conflicts.Add($"{entry.Rel}: {ex.Message}");
                            continue;
                        }
                    }
                }
                else
                {
                    if (!Directory.Exists(modFolder))
                    {
                        errors.Add($"{entry.Rel}: mod folder is gone");
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    AtomicFile.CopyNew(backup, target, entry.OriginalSha256);
                }

                if (!string.Equals(AtomicFile.Sha256(target), entry.OriginalSha256, StringComparison.Ordinal))
                {
                    errors.Add($"{entry.Rel}: restored file does not match the backup");
                    continue;
                }

                // The index forgets the file before its copy is deleted: a stop in between leaves a spare copy, never
                // an index entry without one.
                manifest.Files.Remove(entry);
                Save(manifest, "restore");
                File.Delete(backup);
                restored++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                errors.Add($"{entry.Rel}: {ex.Message}");
            }
        }

        if (manifest.Files.Count == 0)
        {
            try
            {
                Forget(modDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"restored, but the empty backup folder could not be removed: {ex.Message}");
            }
        }

        return new RestoreResult(restored, conflicts, errors);
    }

    /// <summary>Clears up a swap that a crash or power loss interrupted: "&lt;file&gt;.&lt;guid&gt;.dcomp-old" beside a
    /// backed-up mod file is the file that was being replaced. When the mod file itself is missing it is moved back;
    /// otherwise it is deleted once the swap is older than <see cref="AtomicFile.LeftoverAge"/>, and only when its
    /// content is the backed-up original or DataCompressor's own output. Anything else is kept.</summary>
    public int RecoverSwaps(string modDir, string modFolder)
    {
        var (state, manifest, _) = Read(modDir);
        if (state != State.Ours || PathSafety.IsLinkedMod(modFolder))
            return 0;
        var done = 0;
        foreach (var entry in manifest!.Files)
        {
            try
            {
                var target = Path.Combine(modFolder, entry.Rel.Replace('/', Path.DirectorySeparatorChar));
                var folder = new DirectoryInfo(Path.GetDirectoryName(target)!);
                if (PathSafety.LinkBelow(modFolder, target) is not null || !folder.Exists)
                    continue;
                foreach (var aside in folder.EnumerateFiles(Path.GetFileName(target) + ".*" + AtomicFile.AsideSuffix))
                {
                    if (aside.Name.Length != Path.GetFileName(target).Length + 33 + AtomicFile.AsideSuffix.Length ||
                        !AtomicFile.IsOwnedLeftover(aside.Name, AtomicFile.AsideSuffix))
                        continue;
                    // A swap still running in another game client holds the file open, so this open fails and it is kept.
                    string hash;
                    using (var s = new FileStream(aside.FullName, FileMode.Open, FileAccess.Read, FileShare.None))
                        hash = Convert.ToHexString(SHA256.HashData(s));
                    if (!File.Exists(target))
                    {
                        File.Move(aside.FullName, target, overwrite: false);
                        done++;
                    }
                    else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(target) >= AtomicFile.LeftoverAge &&
                             (IsOurs(entry, hash) || string.Equals(hash, entry.OriginalSha256, StringComparison.Ordinal)))
                    {
                        aside.Delete();
                        done++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Tidying up only: tried again at the next start.
            }
        }

        return done;
    }

    /// <summary>Deletes a mod's backup: its compressed files become the only copy. Only a backup DataCompressor wrote is
    /// deleted, and only what the store made (the manifest and files/); the mod's folder goes only when nothing else is
    /// left in it. Returns false (and deletes nothing) when the folder's manifest is unreadable or not DataCompressor's.</summary>
    public bool Forget(string modDir)
    {
        var dir = ModRoot(modDir);
        if (!Directory.Exists(dir))
            return true;
        var (state, _, _) = Read(modDir);
        if (state is State.Foreign or State.Unreadable)
            return false;
        if (state == State.Missing)
            return true; // nothing of DataCompressor's here
        var files = Path.Combine(dir, "files");
        if (PathSafety.LinkBelow(Root, files) is not null)
            return false;
        if (Directory.Exists(files))
            Directory.Delete(files, recursive: true);
        var manifest = ManifestPath(modDir);
        if (File.Exists(manifest))
            File.Delete(manifest);
        if (!Directory.EnumerateFileSystemEntries(dir).Any())
            Directory.Delete(dir);
        return true;
    }

    private void TryForgetQuietly(string modDir)
    {
        try
        {
            Forget(modDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>DataCompressor's backups in the store, plus a row for each one whose index cannot be read. Throws when the
    /// store folder exists but cannot be listed (the caller must not mistake that for "no backups").</summary>
    public List<BackupSummary> List()
    {
        var list = new List<BackupSummary>();
        if (!Directory.Exists(Root))
            return list;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var name = Path.GetFileName(dir);
            if (!ModScanner.IsPlainFolderName(name))
                continue;
            var (state, m, _) = Read(name);
            if (state == State.Ours)
                list.Add(new BackupSummary(name, m!.ModName, m.Files.Count, m.Files.Sum(f => f.OriginalSize), m.CreatedUtc, m.UpdatedUtc));
            else if (state == State.Unreadable)
                list.Add(new BackupSummary(name, $"{name} (manifest unreadable)", 0, 0, DateTime.MinValue, DateTime.MinValue));
        }

        return list.OrderBy(b => b.UpdatedUtc).ToList();
    }

    public long TotalBytes() => List().Sum(b => b.Bytes);

    /// <summary>Removes what an interrupted backup or index save left, and nothing else: in each of DataCompressor's own
    /// backups only, "&lt;file&gt;.&lt;guid&gt;.partial" under files/ and "manifest.json.&lt;guid&gt;.dcomp-new" beside the
    /// index (see <see cref="AtomicFile.IsOwnedLeftover"/>), once older than <see cref="AtomicFile.LeftoverAge"/>.
    /// Links are never followed.</summary>
    public int CleanPartials()
    {
        if (!Directory.Exists(Root))
            return 0;
        var removed = 0;
        var manifestTempLength = "manifest.json".Length + 33 + AtomicFile.TempSuffix.Length;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var name = Path.GetFileName(dir);
            if (!ModScanner.IsPlainFolderName(name) || PathSafety.LinkBelow(Root, dir) is not null || Read(name).State != State.Ours)
                continue;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("manifest.json.*" + AtomicFile.TempSuffix))
            {
                if (file.Name.Length == manifestTempLength && AtomicFile.RemoveLeftover(file, AtomicFile.TempSuffix))
                    removed++;
            }

            var files = Path.Combine(dir, "files");
            if (!Directory.Exists(files) || PathSafety.LinkBelow(Root, files) is not null)
                continue;
            foreach (var file in new DirectoryInfo(files).EnumerateFiles("*" + PartialSuffix, AtomicFile.NoLinks))
            {
                if (AtomicFile.RemoveLeftover(file, PartialSuffix))
                    removed++;
            }
        }

        return removed;
    }

    /// <summary>The oldest backups to forget, oldest first, until the rest fit in <paramref name="capBytes"/>.</summary>
    public static List<BackupSummary> PickPrune(IEnumerable<BackupSummary> backups, long capBytes)
    {
        var ordered = backups.OrderBy(b => b.UpdatedUtc).ThenBy(b => b.ModDir, StringComparer.OrdinalIgnoreCase).ToList();
        var total = ordered.Sum(b => b.Bytes);
        var pick = new List<BackupSummary>();
        foreach (var b in ordered)
        {
            if (total <= capBytes)
                break;
            pick.Add(b);
            total -= b.Bytes;
        }

        return pick;
    }

    /// <summary>Whether a run that needs <paramref name="newBackupBytes"/> more backup fits under the cap and on the disk.</summary>
    public static string? CheckRoom(long currentBytes, long newBackupBytes, long capBytes, long freeBytes, long largestFile)
    {
        const long margin = 512L * 1024 * 1024;
        if (currentBytes + newBackupBytes > capBytes)
            return $"Backups would use {Units.Bytes(currentBytes + newBackupBytes)}, over your cap of {Units.Bytes(capBytes)}. " +
                   "Raise the cap in Settings, or restore or forget older backups.";
        if (newBackupBytes + largestFile + margin > freeBytes)
            return $"Not enough free disk space: the backups need {Units.Bytes(newBackupBytes)} plus room to work, " +
                   $"and {Units.Bytes(freeBytes)} is free.";
        return null;
    }
}

internal static class Units
{
    /// <summary>"1 mod", "2 mods": a count with its noun in the right number.</summary>
    public static string Count(int n, string one, string many) =>
        n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many);

    public static string Bytes(long bytes)
    {
        var b = Math.Abs((double)bytes);
        var sign = bytes < 0 ? "-" : string.Empty;
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return b switch
        {
            >= 1024d * 1024 * 1024 => sign + (b / (1024d * 1024 * 1024)).ToString("0.00", c) + " GB",
            >= 1024d * 1024 => sign + (b / (1024d * 1024)).ToString("0.0", c) + " MB",
            >= 1024 => sign + (b / 1024d).ToString("0", c) + " KB",
            _ => sign + b.ToString("0", c) + " B",
        };
    }
}
