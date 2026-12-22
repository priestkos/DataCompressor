using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DataCompressor.Logic;
using DataCompressor.Windows;

namespace DataCompressor;

// Inside the namespace, as the KosHome app had it (KosHome had a MainWindow of its own); harmless here.
using MainWindow = DataCompressor.Windows.MainWindow;

/// <summary>DataCompressor: shrinks the textures of installed Penumbra mods, after a preview, with a backup of every
/// file it replaces. Based on AetherPress by ShaalaXIV (MIT); the logic is rewritten (see the README for what changed).
/// <para>Nothing is written without the user's confirmation unless he turns on Automatic for new installs. One job runs
/// at a time, off the framework thread; Penumbra calls are marshalled onto it.</para></summary>
public sealed class DataCompressorPlugin : IDalamudPlugin
{
    internal const string AppId = "DataCompressor";
    private const string CommandName = "/dcomp";

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IChatGui chat;
    private readonly INotificationManager notifications;
    private readonly WindowSystem windowSystem = new(AppId);
    private readonly MainWindow mainWindow;
    private readonly SettingsWindow settingsWindow;
    private readonly JobRunner runner = new(); // one job at a time; stopping never blocks the framework thread
    private readonly Queue<(string ModDir, DateTime At)> autoQueue = new(); // framework thread only
    private readonly object planLock = new(); // scans, plans and the exclusion lists: the job and the window both use them
    private volatile bool disposed;
    private bool commandRegistered;
    private DateTime nextCommandTry;
    private int commandTries; // Dalamud logs an error for each refused AddHandler, so the retries stop after a while
    private const int CommandTriesMax = 30;

    public DataCompressorPlugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework, IChatGui chat,
                                INotificationManager notifications, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.framework = framework;
        this.chat = chat;
        this.notifications = notifications;
        Log = log;

        Config = SettingsStore.Load<Configuration>(pi, log);
        var changed = ImportAetherPressOnce();
        changed |= Config.Normalize();
        if (changed)
            SaveConfig();

        Home = pi.GetPluginConfigDirectory();
        // The first build (the KosHome app) kept backups in KosHome's folder. Never used in game, but if an index turns up
        // it is shown read-only with Restore.
        KosHomeFolder = Path.Combine(pi.ConfigFile.DirectoryName!, "KosHome", AppId);
        OldStore = new BackupStore(Path.Combine(KosHomeFolder, "backups"), legacy: true);
        Store = Config.BackupFolder is { } chosen ? BackupStore.ForChosenFolder(chosen) : null;
        StagingDir = Path.Combine(Home, "staging");
        Penumbra = new PenumbraBridge(pi, framework, OnModAdded);
        AetherPressLoaded = CheckAetherPress();

        mainWindow = new MainWindow(this);
        settingsWindow = new SettingsWindow(this);
        windowSystem.AddWindow(mainWindow);
        windowSystem.AddWindow(settingsWindow);
        pi.UiBuilder.Draw += windowSystem.Draw;
        pi.UiBuilder.OpenMainUi += ToggleMain;
        pi.UiBuilder.OpenConfigUi += OpenSettings;
        commandRegistered = TryAddCommand();
        if (!commandRegistered)
            Log.Warning("{Command} is taken (KosHome's DataCompressor app, until KosHome stops it); trying again every second", CommandName);
        pi.ActivePluginsChanged += OnActivePluginsChanged;
        framework.Update += OnUpdate;
        StartCleanup();
    }

    internal IPluginLog Log { get; }

    internal Configuration Config { get; }

    /// <summary>The backups in the folder the user chose (in its "DataCompressor backups" sub-folder); null until he
    /// chooses one (nothing is compressed then). Replaced only by <see cref="SetBackupFolder"/>, which refuses while it
    /// holds backups or a job runs.</summary>
    internal BackupStore? Store { get; private set; }

    /// <summary>pluginConfigs/KosHome/DataCompressor/backups, where the first build (the KosHome app) kept backups:
    /// read-only, Restore only.</summary>
    internal BackupStore OldStore { get; }

    /// <summary>pluginConfigs/DataCompressor: settings and the staging folder.</summary>
    internal string Home { get; }

    /// <summary>pluginConfigs/KosHome/DataCompressor, the KosHome app's folder (old backups, its staging).</summary>
    internal string KosHomeFolder { get; }

    internal string StagingDir { get; }

    internal PenumbraBridge Penumbra { get; }

    /// <summary>AetherPress is installed and loaded: two compressors on the same files is unsafe, so writing is blocked.</summary>
    internal volatile bool AetherPressLoaded;

    /// <summary>The last scan's results per mod, planned with the current rules. Replaced whole, never mutated.</summary>
    internal IReadOnlyList<ModPlan> Plans { get; private set; } = [];

    private IReadOnlyList<ModScan> scans = [];

    /// <summary>Mods Penumbra reported as new while "Ask" is on (framework thread only).</summary>
    internal List<string> NewInstalls { get; } = [];

    /// <summary>Backup rows, refreshed after every job and on demand.</summary>
    internal IReadOnlyList<BackupSummary> Backups { get; private set; } = [];

    /// <summary>Backups found in the old location (normally none).</summary>
    internal IReadOnlyList<BackupSummary> OldBackups { get; private set; } = [];

    /// <summary>Why the chosen folder could not be checked at the last refresh (missing or unreadable), or null.</summary>
    internal string? BackupFolderProblem { get; private set; }

    internal volatile string JobText = string.Empty;
    internal volatile string LastResult = string.Empty;
    internal int JobDone;
    internal int JobTotal;

    internal bool Busy => runner.Busy;

    private void ToggleMain() => mainWindow.Toggle();

    internal void OpenSettings() => settingsWindow.IsOpen = true;

    internal void SaveConfig() => SettingsStore.Save(pi, Config);

    /// <summary>/dcomp can still belong to KosHome's DataCompressor app for a moment: an older KosHome stops that app
    /// when it sees this plugin load (its "old plugin still loaded" rule), and only then is the command free.</summary>
    private bool TryAddCommand() =>
        commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open DataCompressor. /dcomp settings · /dcomp probe (read-only report).",
        });

    /// <summary>Changes a setting the planner reads, saves, and re-plans the last scan (window thread).</summary>
    internal void EditRules(Action<Configuration> change)
    {
        lock (planLock)
        {
            change(Config);
            Config.Normalize();
        }

        SaveConfig();
        Replan();
    }

    /// <summary>Runs on the next framework tick; dropped (the task cancels) once the app is stopping.</summary>
    private Task OnFramework(Action action) => framework.RunOnTick(action, cancellationToken: runner.Lifetime);

    private Task<T> OnFramework<T>(Func<T> func) => framework.RunOnTick(func, cancellationToken: runner.Lifetime);

    internal string? CannotWriteReason()
    {
        if (AetherPressLoaded)
            return "AetherPress is still loaded. Two compressors on the same files is unsafe: disable AetherPress in /xlplugins first.";
        if (!Penumbra.Ok)
            return Penumbra.Problem;
        return Busy ? "Another job is running." : null;
    }

    /// <summary>Why a mod cannot be compressed now: everything <see cref="CannotWriteReason"/> checks, plus a chosen
    /// backup folder. Restoring does not need one.</summary>
    internal string? CannotCompressReason() => CannotWriteReason() ?? BackupFolder.CompressBlock(Config.BackupFolder);

    // ---- Backup folder ---------------------------------------------------------------------------------------------

    /// <summary>Folders a backup folder must not be in: the Penumbra mod folder (from Penumbra's GetModDirectory), the
    /// game install, DataCompressor's own config folder (settings and staging) and the KosHome app's (the old backups).
    /// Framework thread only (IPC).</summary>
    internal (string Label, string? Root)[] ForbiddenRoots() =>
    [
        ("the Penumbra mod folder", Penumbra.ModDirectory()),
        ("the game folder", GameInstallDir()),
        ("DataCompressor's own folder", Home),
        ("DataCompressor's old folder in KosHome", KosHomeFolder),
    ];

    /// <summary>The game runs as &lt;install&gt;\game\ffxiv_dx11.exe (XIVLauncher's GamePath is &lt;install&gt;, and the exe
    /// sits in its game sub-folder); the whole install is refused.</summary>
    private static string? GameInstallDir()
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrEmpty(exeDir))
                return null;
            return string.Equals(Path.GetFileName(exeDir), "game", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(exeDir) ?? exeDir : exeDir;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Sets (or clears, with null) the backup folder after the checks. Returns why it was refused, or null.
    /// Never moves files: a folder holding backups cannot be changed until they are restored or forgotten, and one that
    /// cannot be found or read only with <paramref name="force"/> (the user's Ctrl+click). Framework thread.</summary>
    internal string? SetBackupFolder(string? path, bool force = false)
    {
        if (Busy)
            return "Wait for the running job to finish.";
        var (count, problem) = BackupFolder.Survey(Config.BackupFolder, Store);
        if (BackupFolder.CanChange(count, problem, force) is { } blocked)
            return blocked;
        if (problem is not null)
            Log.Warning("DataCompressor: backup folder changed while the old one could not be checked: {Problem}", problem);
        if (path is null)
        {
            Config.BackupFolder = null;
            Store = null;
        }
        else
        {
            if (BackupFolder.Validate(path, ForbiddenRoots()) is { } why)
                return why;
            var full = Path.GetFullPath(path);
            Config.BackupFolder = full;
            Store = BackupStore.ForChosenFolder(full);
        }

        SaveConfig();
        RefreshBackups();
        return null;
    }

    // ---- Settings import -------------------------------------------------------------------------------------------

    /// <summary>On the very first start (no settings file of DataCompressor's anywhere: its own, or the KosHome app's),
    /// maps AetherPress's settings, reading its file only.</summary>
    private bool ImportAetherPressOnce()
    {
        if (Config.ImportedFrom is not null || SettingsStore.LoadedFrom is not null)
            return false;
        var old = Path.Combine(pi.ConfigFile.DirectoryName!, LegacyImport.OldInternalName + ".json");
        if (!File.Exists(old))
            return false;
        try
        {
            var note = LegacyImport.Apply(File.ReadAllText(old), Config);
            if (note is null)
                return false;
            Config.ImportedFrom = $"AetherPress.json ({DateTime.Now:yyyy-MM-dd})";
            Config.ImportNote = note;
            Log.Information("DataCompressor: imported AetherPress settings: {Note}", note);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DataCompressor: could not read AetherPress settings; using defaults");
            return false;
        }
    }

    // ---- Old plugin check ------------------------------------------------------------------------------------------

    private bool CheckAetherPress()
    {
        try
        {
            return pi.InstalledPlugins.Any(p => p.InternalName == LegacyImport.OldInternalName && p.IsLoaded);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DataCompressor: could not list installed plugins");
            return false;
        }
    }

    /// <summary>May arrive off the framework thread; a job in progress is cancelled if AetherPress loads.</summary>
    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args) =>
        framework.RunOnFrameworkThread(() =>
        {
            if (disposed)
                return;
            try
            {
                AetherPressLoaded = CheckAetherPress();
                if (AetherPressLoaded && Busy)
                {
                    runner.Cancel();
                    LastResult = "Stopped: AetherPress was loaded. The file being written finished; the rest were left alone.";
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DataCompressor: plugin check failed");
            }
        });

    // ---- Commands --------------------------------------------------------------------------------------------------

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "settings" or "config":
                settingsWindow.Toggle();
                break;
            case "probe":
                Probe();
                break;
            default:
                mainWindow.Toggle();
                break;
        }
    }

    /// <summary>Read-only: what DataCompressor can see. Writes nothing.</summary>
    private void Probe()
    {
        Penumbra.Check();
        var dir = Penumbra.ModDirectory();
        var mods = Penumbra.Mods();
        var backups = SafeBackups();
        Print($"Penumbra: {Penumbra.Problem ?? "OK"} (API {Penumbra.Version.Breaking}.{Penumbra.Version.Feature}); mod folder: {dir ?? "unknown"}; " +
              $"{Units.Count(mods.Count, "mod", "mods")}; AetherPress loaded: {(AetherPressLoaded ? "yes, writing blocked" : "no")}; " +
              $"backup folder: {Config.BackupFolder ?? "none chosen (compressing is off)"}; " +
              $"backups: {Units.Count(backups.Count, "mod", "mods")}, {Units.Bytes(backups.Sum(b => b.Bytes))} of {Config.BackupCapGb} GB; " +
              $"old location: {Units.Count(SafeList(OldStore).Count, "mod", "mods")}; " +
              $"settings imported: {Config.ImportedFrom ?? "no"}.");
    }

    private void Print(string message)
    {
        chat.Print($"[DataCompressor] {message}");
        Log.Information(message);
    }

    internal void Notify(string title, string content, NotificationType type) =>
        framework.RunOnFrameworkThread(() =>
        {
            if (!disposed)
                notifications.AddNotification(new Notification { Title = title, Content = content, Type = type, InitialDuration = TimeSpan.FromSeconds(10) });
        });

    // ---- New installs ----------------------------------------------------------------------------------------------

    /// <summary>Penumbra's ModAdded: the new mod's folder name. Can arrive on any thread.</summary>
    private void OnModAdded(string modDir) =>
        framework.RunOnFrameworkThread(() =>
        {
            if (disposed || !ModScanner.IsPlainFolderName(modDir))
                return;
            try
            {
                var (action, why) = InstallPolicy.Decide(Config.OnInstall, Store is not null);
                switch (action)
                {
                    case InstallAction.Ask:
                        AskAbout(modDir, why);
                        break;
                    case InstallAction.Compress:
                        // A first wait; the job then also waits until the folder has stopped changing.
                        autoQueue.Enqueue((modDir, DateTime.UtcNow.AddSeconds(15)));
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "DataCompressor: ModAdded handling failed");
            }
        });

    /// <summary>Lists a new mod under "New installs" and says so (framework thread).</summary>
    private void AskAbout(string modDir, string? why)
    {
        if (!NewInstalls.Contains(modDir, StringComparer.OrdinalIgnoreCase))
            NewInstalls.Add(modDir);
        Notify("New Penumbra mod", $"{modDir}: open DataCompressor to preview its textures." + (why is null ? string.Empty : " " + why),
               why is null ? NotificationType.Info : NotificationType.Warning);
    }

    /// <summary>Starts queued automatic runs one at a time, one mod each (framework thread).</summary>
    private void OnUpdate(IFramework _)
    {
        if (!commandRegistered && !disposed && commandTries < CommandTriesMax && DateTime.UtcNow >= nextCommandTry)
        {
            nextCommandTry = DateTime.UtcNow.AddSeconds(1);
            if (commandRegistered = TryAddCommand())
                Log.Information("{Command} registered", CommandName);
            else if (++commandTries == CommandTriesMax)
                Log.Warning("{Command} is still taken after {Tries} tries; open DataCompressor from /xlplugins until the game restarts", CommandName, CommandTriesMax);
        }

        if (autoQueue.Count == 0 || Busy || disposed)
            return;
        var (modDir, at) = autoQueue.Peek();
        if (DateTime.UtcNow < at)
            return;
        autoQueue.Dequeue();
        var (action, askWhy) = InstallPolicy.Decide(Config.OnInstall, Store is not null);
        if (action == InstallAction.Ask)
        {
            AskAbout(modDir, askWhy);
            return;
        }

        if (action != InstallAction.Compress)
            return;
        if (CannotCompressReason() is { } why)
        {
            Notify("DataCompressor", $"{modDir} was not compressed: {why}", NotificationType.Warning);
            return;
        }

        var mods = Penumbra.Mods();
        var root = Penumbra.ModDirectory();
        if (root is null || !mods.TryGetValue(modDir, out var name))
            return;
        StartJob($"New install: {name}", ct => ScanAndApplyAsync(root, modDir, name, ct));
    }

    /// <summary>Automatic: compresses a new mod only once its folder has stopped changing (Penumbra may still be copying
    /// or re-writing files, for example de-duplicating them); otherwise it falls back to Ask and says why.</summary>
    private async Task ScanAndApplyAsync(string root, string modDir, string name, CancellationToken ct)
    {
        JobText = $"New install: waiting until {name} stops changing on disk";
        var settled = await FolderWatch.WaitUntilStableAsync(Path.Combine(root, modDir), AutoCheckInterval, AutoStableChecks, AutoMaxChecks, Task.Delay, ct)
                                       .ConfigureAwait(false);
        if (!settled)
        {
            const string why = "Its files were still changing after about a minute, so it was not compressed automatically.";
            await OnFramework(() => AskAbout(modDir, why)).ConfigureAwait(false);
            LastResult = $"{name}: {why} Preview it under New installs.";
            return;
        }

        var scan = ModScanner.Scan(root, modDir, name, ct);
        ModPlan plan;
        lock (planLock)
            plan = Planner.PlanMod(scan, Config);
        MergeScans([scan]);
        if (plan.ChangeCount == 0)
        {
            LastResult = scan.Skipped is { } skipped ? $"{name} was not compressed: {skipped}." : $"{name}: nothing to compress.";
            if (scan.Skipped is not null)
                Notify("DataCompressor", LastResult, NotificationType.Warning);
            return;
        }

        await ApplyPlanAsync(root, plan, ct).ConfigureAwait(false);
    }

    /// <summary>Automatic's stability check: the folder must look the same at 2 checks in a row, 5 s apart, within 12.</summary>
    private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromSeconds(5);

    private const int AutoStableChecks = 2;
    private const int AutoMaxChecks = 12;

    // ---- Jobs ------------------------------------------------------------------------------------------------------

    private bool StartJob(string title, Func<CancellationToken, Task> work)
    {
        if (Busy || disposed)
            return false;
        JobText = title;
        JobDone = JobTotal = 0;
        return runner.Start(async token =>
        {
            try
            {
                await work(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (string.IsNullOrEmpty(LastResult) || !LastResult.StartsWith("Stopped", StringComparison.Ordinal))
                    LastResult = "Cancelled. Files already written are backed up; the rest were left alone.";
            }
            catch (Exception ex)
            {
                LastResult = $"Failed: {ex.Message}";
                if (!disposed)
                    Log.Error(ex, "DataCompressor job failed");
            }
            finally
            {
                JobText = string.Empty;
                RefreshBackups();
            }
        });
    }

    internal void CancelJob() => runner.Cancel();

    /// <summary>Scans mods (read-only) and plans them with the current rules.</summary>
    internal bool StartScan(string title, string modsRoot, IReadOnlyList<(string Dir, string Name)> mods, bool replace) =>
        StartJob(title, ct =>
        {
            var list = new List<ModScan>();
            JobTotal = mods.Count;
            for (var i = 0; i < mods.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                JobDone = i;
                JobText = $"Scanning {i + 1}/{mods.Count}: {mods[i].Name}";
                list.Add(ModScanner.Scan(modsRoot, mods[i].Dir, mods[i].Name, ct));
            }

            if (replace)
            {
                lock (planLock)
                    scans = list;
                Replan();
            }
            else
            {
                MergeScans(list);
            }

            List<ModPlan> plans;
            lock (planLock)
                plans = list.Select(s => Planner.PlanMod(s, Config)).ToList();
            LastResult = $"Scanned {list.Count} mod(s): {plans.Sum(p => p.ChangeCount)} texture(s) can shrink, saving {Units.Bytes(plans.Sum(p => p.Saving))}.{SkippedText(list)}";
            return Task.CompletedTask;
        });

    /// <summary>" Skipped 2 mods: ..." with their names and the reason, or nothing.</summary>
    private static string SkippedText(IReadOnlyList<ModScan> list)
    {
        var skipped = list.Where(s => s.Skipped is not null).ToList();
        if (skipped.Count == 0)
            return string.Empty;
        var names = string.Join(", ", skipped.Take(3).Select(s => s.ModName)) + (skipped.Count > 3 ? ", ..." : string.Empty);
        return $" Skipped {Units.Count(skipped.Count, "mod", "mods")} ({names}): {skipped[0].Skipped}.";
    }

    private void MergeScans(IReadOnlyList<ModScan> fresh)
    {
        lock (planLock)
        {
            var byDir = scans.ToDictionary(s => s.ModDir, StringComparer.OrdinalIgnoreCase);
            foreach (var s in fresh)
                byDir[s.ModDir] = s;
            scans = byDir.Values.ToList();
        }

        Replan();
    }

    /// <summary>Re-plans the last scans with the current rules (cheap: no file access). Call after a rule changes.</summary>
    internal void Replan()
    {
        lock (planLock)
            Plans = scans.Select(s => Planner.PlanMod(s, Config)).OrderByDescending(p => p.Saving).ThenBy(p => p.Scan.ModName).ToList();
    }

    /// <summary>Forgets the scan results (the list empties).</summary>
    internal void ClearScans()
    {
        lock (planLock)
        {
            scans = [];
            Plans = [];
        }
    }

    /// <summary>Compresses ONE mod after the room check: every run is a single mod, with its own backup. Called only after
    /// the user confirmed that mod's preview (or for an Automatic install).</summary>
    internal bool StartApply(string modsRoot, ModPlan plan) =>
        StartJob($"Compressing {plan.Scan.ModName}", ct => ApplyPlanAsync(modsRoot, plan, ct));

    private async Task ApplyPlanAsync(string modsRoot, ModPlan plan, CancellationToken ct)
    {
        if (CannotWriteReasonExceptBusy() is { } why)
        {
            LastResult = why;
            return;
        }

        // The folder is checked again here: it may have been unplugged or become unwritable since it was chosen.
        var store = Store;
        var chosen = Config.BackupFolder;
        if (store is null || chosen is null)
        {
            LastResult = "Nothing was written. " + BackupFolder.NoneChosenMessage;
            return;
        }

        // Penumbra's mod folder comes over IPC, so the forbidden list is read on the framework thread.
        var forbidden = await OnFramework(ForbiddenRoots).ConfigureAwait(false);
        if ((BackupFolder.CheckPlace(chosen, forbidden) ?? BackupFolder.Validate(store.Root, forbidden)) is { } folderWhy)
        {
            LastResult = $"Nothing was written. Backup folder: {folderWhy}";
            return;
        }

        // Room for the backups: only originals not backed up yet count; free space is measured on the backup folder.
        var needed = store.NewBackupBytes(plan);
        var largest = plan.Changes.Select(t => t.Entry.Size).DefaultIfEmpty(0).Max();
        if (DiskSpace.FreeBytes(store.Root, out var spaceError) is not { } free)
        {
            LastResult = $"Nothing was written. Could not read the free space of the backup folder: {spaceError}";
            return;
        }

        var room = BackupStore.CheckRoom(store.TotalBytes(), needed, (long)Config.BackupCapGb << 30, free, largest);
        if (room is not null)
        {
            LastResult = "Nothing was written. " + room;
            return;
        }

        ct.ThrowIfCancellationRequested();
        if (AetherPressLoaded)
            throw new OperationCanceledException();
        JobDone = 0;
        JobTotal = Math.Max(1, plan.ChangeCount);
        var folder = Path.Combine(modsRoot, plan.Scan.ModDir);
        ApplyResult result;
        try
        {
            result = await Applier.ApplyAsync(plan, folder, store, Penumbra, StagingDir, (done, total, s) =>
            {
                JobDone = done;
                JobTotal = total;
                JobText = s;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            // Penumbra re-reads the mod even after a cancel, so it never serves a stale file list.
            try
            {
                await OnFramework(() => Penumbra.Reload(plan.Scan.ModDir)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        foreach (var f in result.Files.Where(f => !f.Written || f.NeedsRestore))
            Log.Warning("DataCompressor: {Mod}/{File} {State}: {Why}", plan.Scan.ModName, f.Rel, f.NeedsRestore ? "needs a restore" : "kept", f.Message);
        MergeScans([ModScanner.Scan(modsRoot, plan.Scan.ModDir, plan.Scan.ModName, CancellationToken.None)]);

        await OnFramework(() => Penumbra.Redraw(Config.Redraw)).ConfigureAwait(false);
        LastResult = $"{plan.Scan.ModName}: compressed {result.Written} texture(s), saved {Units.Bytes(result.Saved)}" +
                     (result.Failed > 0 ? $"; {result.Failed} kept as they were" : string.Empty) +
                     (result.NeedsRestore > 0 ? $"; {result.NeedsRestore} replaced but not as planned, restore this mod" : string.Empty) +
                     (result.Failed + result.NeedsRestore > 0 ? " (details in /xllog)." : ".");
        Notify("DataCompressor", LastResult, result.Failed + result.NeedsRestore > 0 ? NotificationType.Warning : NotificationType.Success);
    }

    private string? CannotWriteReasonExceptBusy() =>
        AetherPressLoaded ? "AetherPress is still loaded; disable it in /xlplugins first." : Penumbra.Ok ? null : Penumbra.Problem;

    /// <summary>Restores mods from the backups in <paramref name="store"/> (the folder they were made in: the chosen one,
    /// or the old location). Conflicting files (changed since) are skipped unless forced.</summary>
    internal bool StartRestore(BackupStore store, string modsRoot, IReadOnlyList<string> modDirs, bool force) =>
        StartJob($"Restoring {modDirs.Count} mod(s)", async ct =>
        {
            if (CannotWriteReasonExceptBusy() is { } why)
            {
                LastResult = why;
                return;
            }

            int restored = 0, conflicts = 0, errors = 0;
            string? firstError = null;
            JobTotal = modDirs.Count;
            for (var i = 0; i < modDirs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                JobDone = i;
                JobText = $"Restoring {i + 1}/{modDirs.Count}: {modDirs[i]}";
                RestoreResult r;
                try
                {
                    r = store.Restore(modDirs[i], Path.Combine(modsRoot, modDirs[i]), force);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    r = new RestoreResult(0, [], [ex.Message]); // one bad backup never stops the rest
                }

                restored += r.Restored;
                conflicts += r.Conflicts.Count;
                errors += r.Errors.Count;
                if (r.Errors.Count > 0)
                    firstError ??= $"{modDirs[i]}: {r.Errors[0]}";
                foreach (var line in r.Conflicts.Concat(r.Errors))
                    Log.Warning("DataCompressor restore {Mod}: {Line}", modDirs[i], line);
                var dir = modDirs[i];
                await OnFramework(() => Penumbra.Reload(dir)).ConfigureAwait(false);
            }

            await OnFramework(() => Penumbra.Redraw(Config.Redraw)).ConfigureAwait(false);
            LastResult = $"Restored {restored} texture(s)" +
                         (conflicts > 0 ? $"; {conflicts} changed since DataCompressor wrote them and were skipped (Restore anyway to force)" : string.Empty) +
                         (errors > 0 ? $"; {errors} error(s), see /xllog. First: {firstError}" : string.Empty) + ".";
            Notify("DataCompressor", LastResult, conflicts + errors > 0 ? NotificationType.Warning : NotificationType.Success);
        });

    /// <summary>Forgets backups (the compressed files become the only copy).</summary>
    internal bool StartForget(IReadOnlyList<string> modDirs) =>
        StartJob($"Forgetting {modDirs.Count} backup(s)", ct =>
        {
            var store = Store;
            if (store is null)
                return Task.CompletedTask;
            int forgot = 0, left = 0;
            foreach (var d in modDirs)
            {
                ct.ThrowIfCancellationRequested();
                if (store.Forget(d))
                {
                    forgot++;
                }
                else
                {
                    left++;
                    Log.Warning("DataCompressor: {Dir} was not forgotten: its index is unreadable or not DataCompressor's", d);
                }
            }

            LastResult = $"Forgot {forgot} backup(s)." +
                         (left > 0 ? $" {left} left alone: its index could not be read as a DataCompressor backup (see /xllog)." : string.Empty);
            return Task.CompletedTask;
        });

    internal void RefreshBackups()
    {
        if (disposed)
            return;
        var (backups, problem) = BackupFolder.SurveyList(Config.BackupFolder, Store);
        Backups = backups;
        BackupFolderProblem = problem;
        OldBackups = SafeList(OldStore);
    }

    private List<BackupSummary> SafeBackups() => SafeList(Store);

    /// <summary>Leftovers of an interrupted run, matched by DataCompressor's exact names only (never by extension): partial
    /// backups and index temps in both stores, old staging job folders, and replace temps in the mods that have backups
    /// (the only mods DataCompressor writes to). Recent ones are kept: another game client may still be using them.</summary>
    private void StartCleanup()
    {
        var modsRoot = Penumbra.ModDirectory();
        var store = Store;
        StartJob("Tidying up", ct =>
        {
            store?.CleanPartials();
            OldStore.CleanPartials();
            Applier.CleanStaging(StagingDir);
            if (modsRoot is not null)
            {
                foreach (var s in new[] { store, OldStore })
                {
                    foreach (var b in SafeList(s))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!ModScanner.IsPlainFolderName(b.ModDir))
                            continue;
                        var folder = Path.Combine(modsRoot, b.ModDir);
                        s!.RecoverSwaps(b.ModDir, folder);
                        Applier.CleanTemps(folder);
                    }
                }
            }

            return Task.CompletedTask;
        });
    }

    private List<BackupSummary> SafeList(BackupStore? store)
    {
        if (store is null)
            return [];
        try
        {
            return store.List();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DataCompressor: could not list backups");
            return [];
        }
    }

    /// <summary>Never waits (this runs on the framework thread, which a job may be waiting on): the job is cancelled and
    /// ends on its own. A file in flight finishes its atomic replace; framework calls it queued are dropped by the
    /// cancelled token; what it shares (tokens, the log, notifications) is guarded or disposed only after it ends.</summary>
    public void Dispose()
    {
        disposed = true;
        framework.Update -= OnUpdate;
        pi.ActivePluginsChanged -= OnActivePluginsChanged;
        if (commandRegistered)
            commands.RemoveHandler(CommandName);
        runner.Dispose();
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        pi.UiBuilder.OpenMainUi -= ToggleMain;
        pi.UiBuilder.Draw -= windowSystem.Draw;
        windowSystem.RemoveAllWindows();
        mainWindow.Dispose();
        settingsWindow.Dispose();
        Penumbra.Dispose();
    }
}
