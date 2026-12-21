using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using DataCompressor.Logic;
using KosLib;

namespace DataCompressor.Windows;

/// <summary>Preview (scan, per-texture plan, confirm one mod at a time), Backups (restore, forget, prune; plus the old
/// location read-only) and New installs.</summary>
internal sealed class MainWindow : Window
{
    private readonly DataCompressorPlugin app;
    private Dictionary<string, string> modList = [];
    private string? modsRoot;
    private string pickFilter = string.Empty;
    private string? picked;
    private string listFilter = string.Empty;
    private bool showIdle;

    // Confirmation state, filled when a dialog opens so its numbers do not move while it is shown.
    private ModPlan? confirmPlan;
    private long confirmBackupBytes;
    private string? confirmRoom;
    private bool openApply, openForget, openRestoreAll, openPrune;
    private List<string> forgetDirs = [];
    private List<BackupSummary> pruneList = [];

    public MainWindow(DataCompressorPlugin app)
        : base("DataCompressor###DataCompressorMain")
    {
        this.app = app;
        Size = new Vector2(820, 600);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(520, 320), MaximumSize = new Vector2(4000, 4000) };
    }

    public override void OnOpen()
    {
        RefreshMods();
        app.RefreshBackups();
    }

    private void RefreshMods()
    {
        app.Penumbra.Check();
        modsRoot = app.Penumbra.ModDirectory();
        modList = app.Penumbra.Mods();
    }

    public override void Draw()
    {
        DrawStatus();
        if (ImGui.BeginTabBar("##dcompTabs"))
        {
            if (ImGui.BeginTabItem("Preview"))
            {
                DrawPreview();
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem($"Backups ({app.Backups.Count})###backups"))
            {
                DrawBackups();
                ImGui.EndTabItem();
            }

            if ((app.Config.OnInstall == InstallMode.Ask || app.NewInstalls.Count > 0) &&
                ImGui.BeginTabItem($"New installs ({app.NewInstalls.Count})###newinstalls"))
            {
                DrawNewInstalls();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }

        DrawApplyDialog();
        DrawForgetDialog();
        DrawRestoreAllDialog();
        DrawPruneDialog();
    }

    // ---- Status ------------------------------------------------------------------------------------------------------

    private void DrawStatus()
    {
        if (app.AetherPressLoaded)
            Kos.Callout("AetherPress is still loaded. DataCompressor will not write anything while it is (two compressors on the same files is unsafe). " +
                        "Disable or uninstall AetherPress in /xlplugins; previews still work.", ImGuiColors.DalamudRed);
        if (!app.Penumbra.Ok)
        {
            Kos.Callout($"Penumbra: {app.Penumbra.Problem}.", ImGuiColors.DalamudOrange);
            ImGui.SameLine();
            if (ImGui.SmallButton("Check again"))
                RefreshMods();
        }

        if (app.Config.BackupFolder is null)
        {
            Kos.Callout(BackupFolder.NoneChosenMessage, ImGuiColors.DalamudOrange);
            ImGui.SameLine();
            if (ImGui.SmallButton("Settings"))
                app.OpenSettings();
        }

        if (app.Busy)
        {
            var total = Math.Max(1, app.JobTotal);
            ImGui.ProgressBar(Math.Clamp((float)app.JobDone / total, 0, 1), new Vector2(-90 * Scale(), 0), app.JobText);
            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                app.CancelJob();
        }
        else if (!string.IsNullOrEmpty(app.LastResult))
        {
            ImGui.TextWrapped(app.LastResult);
        }
    }

    private static float Scale() => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

    // ---- Preview -----------------------------------------------------------------------------------------------------

    private void DrawPreview()
    {
        Kos.Section("Scan");
        ImGui.TextWrapped("Scanning only reads. Each mod is compressed on its own, only after you confirm it, and every file replaced is backed up first.");
        using (ImRaii.Disabled(app.Busy || modsRoot is null))
        {
            if (Kos.IconButton(FontAwesomeIcon.Tshirt, "Scan what I'm wearing", "The mods supplying your character's loaded textures right now."))
            {
                var worn = app.Penumbra.WornMods(modsRoot!);
                app.StartScan("Scanning worn mods", modsRoot!, worn.Select(d => (d, modList.GetValueOrDefault(d, d))).ToList(), replace: true);
            }

            ImGui.SameLine();
            if (Kos.IconButton(FontAwesomeIcon.Search, "Scan all mods", "Every installed mod. Reads every texture header, so it can take a few minutes."))
                app.StartScan("Scanning all mods", modsRoot!, modList.OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).Select(m => (m.Key, m.Value)).ToList(), replace: true);
            ImGui.SameLine();
            if (ImGui.Button("Clear list"))
                app.ClearScans();
        }

        ImGui.SetNextItemWidth(200 * Scale());
        ImGui.InputTextWithHint("##pickfilter", "Find a mod", ref pickFilter, 128);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-160 * Scale());
        if (ImGui.BeginCombo("##pick", picked is null ? "Choose one mod" : modList.GetValueOrDefault(picked, picked)))
        {
            foreach (var (dir, name) in modList.OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase))
            {
                if (pickFilter.Length > 0 && !name.Contains(pickFilter, StringComparison.OrdinalIgnoreCase) && !dir.Contains(pickFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ImGui.Selectable($"{name}##{dir}", dir == picked))
                    picked = dir;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(app.Busy || picked is null || modsRoot is null))
        {
            if (ImGui.Button("Scan this mod") && picked is not null)
                app.StartScan("Scanning one mod", modsRoot!, [(picked, modList.GetValueOrDefault(picked, picked))], replace: false);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh list"))
            RefreshMods();

        var plans = app.Plans;
        Kos.Section("Preview");
        if (plans.Count == 0)
        {
            Kos.EmptyState("Scan something to see what can shrink.");
            return;
        }

        Kos.KeyValue("Can shrink", $"{plans.Sum(p => p.ChangeCount)} texture(s) in {plans.Count(p => p.ChangeCount > 0)} of {plans.Count} mod(s)");
        Kos.KeyValue("Disk saving", $"{Units.Bytes(plans.Sum(p => p.Saving))} (video memory about {Units.Bytes(plans.Sum(p => p.VramSaving))})");
        ImGui.TextDisabled("Mod by mod: use the Compress button on a mod's row.");
        ImGui.Checkbox("Show mods with nothing to do", ref showIdle);
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##listfilter", "Filter mods", ref listFilter, 128);

        using var child = ImRaii.Child("##plans", new Vector2(-1, -1), false);
        foreach (var plan in plans)
        {
            if (!showIdle && plan.ChangeCount == 0)
                continue;
            if (listFilter.Length > 0 && !plan.Scan.ModName.Contains(listFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            DrawModPlan(plan);
        }
    }

    private void DrawModPlan(ModPlan plan)
    {
        var dir = plan.Scan.ModDir;
        using var id = ImRaii.PushId(dir);
        var cannot = app.CannotCompressReason();
        using (ImRaii.Disabled(cannot is not null || plan.ChangeCount == 0 || modsRoot is null))
        {
            if (ImGui.SmallButton("Compress..."))
                BeginApply(plan);
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(cannot ?? (plan.ChangeCount == 0 ? "Nothing to compress in this mod." : "Shows this mod's totals and asks before writing."));
        ImGui.SameLine();
        var label = plan.ChangeCount > 0
            ? $"{plan.Scan.ModName}  -  {Units.Bytes(plan.Saving)} from {plan.ChangeCount} texture(s)"
            : $"{plan.Scan.ModName}  -  nothing to do";
        var open = ImGui.TreeNodeEx($"{label}###node", ImGuiTreeNodeFlags.SpanAvailWidth);
        if (plan.Scan.AetherPressTagged)
        {
            ImGui.SameLine();
            Kos.Badge("AetherPress", ImGuiColors.DalamudYellow);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("AetherPress compressed this mod before. Its originals are not in DataCompressor's backups.");
        }

        if (!open)
            return;
        try
        {
            var modOff = app.Config.IsModExcluded(dir);
            if (ImGui.Checkbox("Never compress this mod", ref modOff))
                app.EditRules(c => c.SetModExcluded(dir, modOff));
            foreach (var problem in plan.Scan.Problems.Take(5))
                ImGui.TextColored(ImGuiColors.DalamudOrange, problem);
            DrawTextureTable(plan);
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private void DrawTextureTable(ModPlan plan)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Resizable;
        if (!ImGui.BeginTable("##tex", 6, flags))
            return;
        try
        {
            ImGui.TableSetupColumn("Skip", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthStretch, 3);
            ImGui.TableSetupColumn("Role", ImGuiTableColumnFlags.WidthStretch, 1);
            ImGui.TableSetupColumn("Now", ImGuiTableColumnFlags.WidthStretch, 2);
            ImGui.TableSetupColumn("After", ImGuiTableColumnFlags.WidthStretch, 2);
            ImGui.TableSetupColumn("Why", ImGuiTableColumnFlags.WidthStretch, 3);
            ImGui.TableHeadersRow();
            foreach (var t in plan.Textures.OrderByDescending(t => t.Saving).ThenBy(t => t.Entry.Rel, StringComparer.OrdinalIgnoreCase))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var skip = app.Config.IsExcluded(plan.Scan.ModDir, t.Entry.Rel);
                if (ImGui.Checkbox($"##skip{t.Entry.Rel}", ref skip))
                {
                    var rel = t.Entry.Rel;
                    var dir = plan.Scan.ModDir;
                    app.EditRules(c => c.SetExcluded(dir, rel, skip));
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(t.Entry.Rel);
                if (ImGui.IsItemHovered() && t.Entry.GamePaths.Count > 0)
                    ImGui.SetTooltip(string.Join("\n", t.Entry.GamePaths.Take(12)));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(TexRoles.Describe(t.Entry.Role) + (t.Entry.Body ? " (body)" : string.Empty));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(t.Entry.Info is { } i ? $"{TexFile.FormatName(i.Format)} {i.Width}x{i.Height}, {Units.Bytes(t.Entry.Size)}" : Units.Bytes(t.Entry.Size));
                ImGui.TableNextColumn();
                if (t.Change)
                    ImGui.TextColored(ImGuiColors.HealerGreen, $"{TexFile.FormatName(t.NewFormat)} {t.NewWidth}x{t.NewHeight}, {Units.Bytes(t.NewSize)}");
                else
                    ImGui.TextDisabled("unchanged");
                ImGui.TableNextColumn();
                if (t.Change)
                    ImGui.TextUnformatted($"-{Units.Bytes(t.Saving)}: {t.Reason}");
                else
                    ImGui.TextDisabled(t.Reason);
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private void BeginApply(ModPlan plan)
    {
        confirmPlan = plan;
        try
        {
            var store = app.Store ?? throw new InvalidOperationException(BackupFolder.NoneChosenMessage);
            confirmBackupBytes = store.NewBackupBytes(plan);
            confirmRoom = BackupStore.CheckRoom(store.TotalBytes(), confirmBackupBytes, (long)app.Config.BackupCapGb << 30, long.MaxValue, 0);
        }
        catch (Exception ex)
        {
            confirmRoom = ex is InvalidOperationException ? ex.Message : $"Could not read the backups: {ex.Message}";
        }

        openApply = true;
    }

    private void DrawApplyDialog()
    {
        if (openApply)
        {
            ImGui.OpenPopup("Compress this mod?###dcompApply");
            openApply = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Compress this mod?###dcompApply", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            if (confirmPlan is not { } plan)
            {
                ImGui.CloseCurrentPopup();
                return;
            }

            ImGui.TextUnformatted($"{plan.Scan.ModName}: {plan.ChangeCount} texture(s); disk saving {Units.Bytes(plan.Saving)}.");
            ImGui.TextUnformatted($"First, {Units.Bytes(confirmBackupBytes)} of originals are copied to {app.Store?.Root ?? "(no backup folder)"} " +
                                  $"(cap {app.Config.BackupCapGb} GB).");
            ImGui.TextUnformatted("Each file is replaced in one step only after its backup is checked. Penumbra then reloads the mod.");
            if (confirmRoom is not null)
                Kos.Callout(confirmRoom, ImGuiColors.DalamudRed);
            if (app.CannotCompressReason() is { } cannot)
                Kos.Callout(cannot, ImGuiColors.DalamudOrange);
            using (ImRaii.Disabled(confirmRoom is not null || app.CannotCompressReason() is not null || modsRoot is null))
            {
                if (ImGui.Button("Back up and compress"))
                {
                    app.StartApply(modsRoot!, plan);
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                ImGui.CloseCurrentPopup();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    // ---- Backups -----------------------------------------------------------------------------------------------------

    private void DrawBackups()
    {
        var backups = app.Backups;
        var store = app.Store;
        if (app.OldBackups.Count > 0)
            DrawOldBackups();
        if (store is null)
        {
            Kos.EmptyState("No backup folder chosen. Choose one in Settings; nothing is compressed until then.");
            return;
        }

        ImGui.TextDisabled($"Folder: {store.Root}");
        if (app.BackupFolderProblem is { } problem)
            Kos.Callout(problem, ImGuiColors.DalamudOrange);
        var total = backups.Sum(b => b.Bytes);
        var cap = (long)app.Config.BackupCapGb << 30;
        Kos.KeyValue("Backups", $"{Units.Bytes(total)} of {app.Config.BackupCapGb} GB in {backups.Count} mod(s)");
        ImGui.ProgressBar(cap == 0 ? 0 : Math.Clamp((float)total / cap, 0, 1), new Vector2(-1, 0), string.Empty);
        ImGui.TextWrapped("Restore puts the original files back. Forget deletes a backup: the compressed files become the only copy.");
        if (ImGui.SmallButton("Refresh"))
            app.RefreshBackups();
        ImGui.SameLine();
        if (ImGui.SmallButton("Open backup folder"))
            OpenFolder(store.Root);

        using (ImRaii.Disabled(app.CannotWriteReason() is not null || backups.Count == 0 || modsRoot is null))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("Restore all..."))
                openRestoreAll = true;
            ImGui.SameLine();
            if (ImGui.SmallButton("Forget oldest to fit the cap..."))
            {
                pruneList = BackupStore.PickPrune(backups, cap);
                openPrune = true;
            }
        }

        if (backups.Count == 0)
        {
            Kos.EmptyState("No backups. Every compressed mod gets one here.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY;
        if (!ImGui.BeginTable("##backups", 5, flags, new Vector2(-1, -1)))
            return;
        try
        {
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Mod", ImGuiTableColumnFlags.WidthStretch, 3);
            ImGui.TableSetupColumn("Files", ImGuiTableColumnFlags.WidthStretch, 1);
            ImGui.TableSetupColumn("Originals", ImGuiTableColumnFlags.WidthStretch, 1);
            ImGui.TableSetupColumn("Last change", ImGuiTableColumnFlags.WidthStretch, 2);
            ImGui.TableSetupColumn(string.Empty, ImGuiTableColumnFlags.WidthStretch, 3);
            ImGui.TableHeadersRow();
            foreach (var b in backups)
            {
                using var id = ImRaii.PushId(b.ModDir);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(b.ModName);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(b.Files.ToString(System.Globalization.CultureInfo.InvariantCulture));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Units.Bytes(b.Bytes));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(b.UpdatedUtc == DateTime.MinValue ? "?" : b.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
                ImGui.TableNextColumn();
                using (ImRaii.Disabled(app.CannotWriteReason() is not null || modsRoot is null))
                {
                    if (ImGui.SmallButton("Restore"))
                        app.StartRestore(store, modsRoot!, [b.ModDir], force: false);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip("Files changed since DataCompressor wrote them (a mod update) are skipped.");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Restore anyway"))
                        app.StartRestore(store, modsRoot!, [b.ModDir], force: true);
                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip("Also puts back files that changed since (undoes a mod update for those files).");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Forget..."))
                    {
                        forgetDirs = [b.ModDir];
                        openForget = true;
                    }
                }
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    /// <summary>Backups left in pluginConfigs/KosHome/DataCompressor/backups by the first build (the KosHome app): shown read-only, with
    /// Restore (from that folder) and nothing else.</summary>
    private void DrawOldBackups()
    {
        Kos.Section("Old location (read-only)");
        ImGui.TextWrapped($"Backups found in {app.OldStore.Root}. They can be restored from there; new backups go to your chosen folder.");
        foreach (var b in app.OldBackups)
        {
            using var id = ImRaii.PushId("old-" + b.ModDir);
            ImGui.TextUnformatted($"{b.ModName}: {b.Files} file(s), {Units.Bytes(b.Bytes)}");
            ImGui.SameLine();
            using (ImRaii.Disabled(app.CannotWriteReason() is not null || modsRoot is null))
            {
                if (ImGui.SmallButton("Restore"))
                    app.StartRestore(app.OldStore, modsRoot!, [b.ModDir], force: false);
            }
        }

        ImGui.Separator();
    }

    private void DrawForgetDialog()
    {
        if (openForget)
        {
            ImGui.OpenPopup("Forget backup?###dcompForget");
            openForget = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Forget backup?###dcompForget", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            ImGui.TextUnformatted($"Delete the backup of {string.Join(", ", forgetDirs)}?");
            ImGui.TextUnformatted("The compressed files stay in the mod and become the only copy. This cannot be undone.");
            using (ImRaii.Disabled(app.Busy))
            {
                if (ImGui.Button("Forget"))
                {
                    app.StartForget(forgetDirs);
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                ImGui.CloseCurrentPopup();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawRestoreAllDialog()
    {
        if (openRestoreAll)
        {
            ImGui.OpenPopup("Restore every mod?###dcompRestoreAll");
            openRestoreAll = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Restore every mod?###dcompRestoreAll", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            ImGui.TextUnformatted($"Put the original textures back in all {app.Backups.Count} mod(s)? Files changed since are skipped.");
            using (ImRaii.Disabled(app.CannotWriteReason() is not null || modsRoot is null || app.Store is null))
            {
                if (ImGui.Button("Restore all"))
                {
                    app.StartRestore(app.Store!, modsRoot!, app.Backups.Select(b => b.ModDir).ToList(), force: false);
                    ImGui.CloseCurrentPopup();
                }
            }

            ImGui.SameLine();
            if (ImGui.Button("Cancel"))
                ImGui.CloseCurrentPopup();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawPruneDialog()
    {
        if (openPrune)
        {
            ImGui.OpenPopup("Forget the oldest backups?###dcompPrune");
            openPrune = false;
        }

        var open = true;
        if (!ImGui.BeginPopupModal("Forget the oldest backups?###dcompPrune", ref open, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        try
        {
            if (pruneList.Count == 0)
            {
                ImGui.TextUnformatted("The backups already fit the cap; nothing to forget.");
            }
            else
            {
                ImGui.TextUnformatted($"These {pruneList.Count} backup(s), oldest first, free {Units.Bytes(pruneList.Sum(b => b.Bytes))}:");
                foreach (var b in pruneList.Take(15))
                    ImGui.BulletText($"{b.ModName} ({Units.Bytes(b.Bytes)}, {b.UpdatedUtc.ToLocalTime():yyyy-MM-dd})");
                if (pruneList.Count > 15)
                    ImGui.TextDisabled($"... and {pruneList.Count - 15} more");
                ImGui.TextUnformatted("Their compressed files become the only copy. This cannot be undone.");
                using (ImRaii.Disabled(app.Busy))
                {
                    if (ImGui.Button("Forget these"))
                    {
                        app.StartForget(pruneList.Select(b => b.ModDir).ToList());
                        ImGui.CloseCurrentPopup();
                    }
                }

                ImGui.SameLine();
            }

            if (ImGui.Button("Cancel"))
                ImGui.CloseCurrentPopup();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    // ---- New installs ------------------------------------------------------------------------------------------------

    private void DrawNewInstalls()
    {
        if (app.NewInstalls.Count == 0)
        {
            Kos.EmptyState("No new mods since the game started.");
            return;
        }

        foreach (var dir in app.NewInstalls.ToList())
        {
            using var id = ImRaii.PushId(dir);
            ImGui.TextUnformatted(modList.GetValueOrDefault(dir, dir));
            ImGui.SameLine();
            using (ImRaii.Disabled(app.Busy || modsRoot is null))
            {
                if (ImGui.SmallButton("Preview"))
                {
                    RefreshMods();
                    if (modsRoot is not null)
                        app.StartScan("Scanning a new mod", modsRoot, [(dir, modList.GetValueOrDefault(dir, dir))], replace: false);
                    app.NewInstalls.Remove(dir);
                }
            }

            ImGui.SameLine();
            if (ImGui.SmallButton("Dismiss"))
                app.NewInstalls.Remove(dir);
        }
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Dalamud.Utility.Util.OpenLink(path);
        }
        catch (Exception ex)
        {
            app.Log.Error(ex, "DataCompressor: could not open {Path}", path);
        }
    }
}
