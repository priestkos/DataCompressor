using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using DataCompressor.Logic;
using KosLib;

namespace DataCompressor.Windows;

/// <summary>Backup folder, rules per texture role (masks are fixed), body protection, new installs, redraw, backup cap,
/// and where the settings came from.</summary>
internal sealed class SettingsWindow : Window, IDisposable
{
    private static readonly string[] FormatNames = ["Keep as it is", "BC7 (plain BGRA only)"];
    private static readonly string[] SideNames = ["Any size", "4096", "2048", "1024", "512"];
    private static readonly string[] InstallNames = ["Do nothing", "Ask (notify, preview on request)", "Automatic (backs up, then compresses)"];
    private static readonly string[] RedrawNames = ["Nobody", "Me", "Everyone"];
    private const string DiffuseLabel = "Diffuse (_d, _base)";
    private const string NormalLabel = "Normal (_n, _norm)";

    private readonly DataCompressorPlugin app;
    private readonly FileDialogManager fileDialog = new();
    private bool confirmAutomatic;
    private string? folderMessage;
    private KosTheme.Scope? windowTheme;

    public SettingsWindow(DataCompressorPlugin app)
        : base("DataCompressor Settings###DataCompressorSettings")
    {
        this.app = app;
        Size = new Vector2(560, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void Dispose() => windowTheme?.Dispose();

    public override void PreDraw()
    {
        windowTheme?.Dispose();
        var frosted = app.Config.FrostedWindow;
        AllowBackgroundBlur = !frosted; // the frosted look draws its own blur
        windowTheme = KosTheme.PushWindow(KosAccent.KosMos, material: true, frosted: frosted);
    }

    public override void PostDraw()
    {
        windowTheme?.Dispose();
        windowTheme = null;
    }

    public override void Draw()
    {
        KosTheme.Frost();
        var c = app.Config;
        DrawBackupFolder();
        Kos.Section("Rules");
        ImGui.TextWrapped("Plain BGRA can become BC7 (a quarter of the size). Textures that are already compressed are never re-encoded. " +
                          "A size limit drops the largest stored mip levels, so the smaller copies the author shipped are kept byte for byte.");
        // Fixed columns at fixed widths: a stretch-sized table whose combos fill their column made the combos creep.
        var formatWidth = Ui.ComboWidth(FormatNames);
        var sideWidth = Ui.ComboWidth(SideNames);
        if (ImGui.BeginTable("##rules", 3, ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Texture", ImGuiTableColumnFlags.WidthFixed, MathF.Max(ImGui.CalcTextSize(DiffuseLabel).X, ImGui.CalcTextSize(NormalLabel).X));
            ImGui.TableSetupColumn("Format", ImGuiTableColumnFlags.WidthFixed, MathF.Max(formatWidth, ImGui.CalcTextSize("Format").X));
            ImGui.TableSetupColumn("Largest side", ImGuiTableColumnFlags.WidthFixed, MathF.Max(sideWidth, ImGui.CalcTextSize("Largest side").X));
            ImGui.TableHeadersRow();
            Rule(DiffuseLabel, c.Diffuse!, p => app.EditRules(x => x.Diffuse = p), formatWidth, sideWidth);
            Rule(NormalLabel, c.Normal!, p => app.EditRules(x => x.Normal = p), formatWidth, sideWidth);
            ImGui.EndTable();
        }

        ImGui.TextUnformatted(Configuration.MaskRuleText + ".");

        if (c.Normal!.Format == TargetFormat.Bc7)
            Kos.Callout("Normal maps keep data in blue and alpha on some shaders; BC7 keeps all four channels but is lossy. Check a few in game.", ImGuiColors.DalamudOrange);
        ImGui.TextDisabled("ID maps (_id), UI, VFX and world textures are never touched.");

        var protect = c.ProtectBody;
        if (MaterialKos.Switch("Protect body, skin, face and hair", ref protect))
            app.EditRules(x => x.ProtectBody = protect);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Leaves chara/human/... and custom body paths (chara/bibo..., other body projects) alone.\nOnly equipment, accessory, weapon, monster and demihuman textures are compressed.");

        Kos.Section("New installs");
        var mode = (int)c.OnInstall;
        ImGui.SetNextItemWidth(Ui.ComboWidth(InstallNames));
        var installChanged = ImGui.Combo("##install", ref mode, InstallNames, InstallNames.Length);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Do nothing: new mods are left alone (default).\n" +
                             "Ask: a notification and a New installs row; you preview and compress it yourself.\n" +
                             "Automatic: the one new mod is backed up and compressed, no preview, once its files have stopped changing\n" +
                             "(about 25 seconds after install at the earliest; if they are still changing after about a minute, it asks instead).\n" +
                             "Automatic needs a backup folder; without one it asks instead.");
        if (installChanged)
        {
            if ((InstallMode)mode == InstallMode.Automatic && c.OnInstall != InstallMode.Automatic)
                confirmAutomatic = true;
            else
                app.EditRules(x => x.OnInstall = (InstallMode)mode);
        }

        if (c.OnInstall == InstallMode.Automatic && c.BackupFolder is null)
            Kos.Callout("No backup folder is chosen, so Automatic only asks (like Ask) until you choose one above.", ImGuiColors.DalamudOrange);

        if (confirmAutomatic)
        {
            Kos.Callout("Automatic compresses each new mod, one mod per run, once Penumbra has finished writing its files, with the rules above and " +
                        "no preview. Originals are still backed up first, to your backup folder.", ImGuiColors.DalamudOrange);
            if (MaterialKos.Button("Turn on Automatic", MaterialButton.Filled, FontAwesomeIcon.Check))
            {
                app.EditRules(x => x.OnInstall = InstallMode.Automatic);
                confirmAutomatic = false;
            }

            ImGui.SameLine();
            if (MaterialKos.Button("Keep it off", MaterialButton.Text))
                confirmAutomatic = false;
        }

        Kos.Section("After a change");
        var redraw = (int)c.Redraw;
        ImGui.TextUnformatted("Redraw");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Ui.ComboWidth(RedrawNames));
        if (ImGui.Combo("##redraw", ref redraw, RedrawNames, RedrawNames.Length))
            app.EditRules(x => x.Redraw = (RedrawMode)redraw);
        ImGui.TextDisabled("Penumbra always reloads each changed mod; the redraw shows the new textures at once.");

        Kos.Section("Backups");
        var cap = c.BackupCapGb;
        ImGui.TextUnformatted("Cap (GB)");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(140);
        if (ImGui.InputInt("##cap", ref cap, 5, 50))
            app.EditRules(x => x.BackupCapGb = cap);
        ImGui.TextDisabled("A run that would take the backups in your folder past the cap is refused.");

        if (c.ImportedFrom is not null)
        {
            Kos.Section("Imported");
            ImGui.TextWrapped($"Settings imported from {c.ImportedFrom}. {c.ImportNote}");
        }

        Kos.Section("Window");
        var frostedWindow = c.FrostedWindow;
        if (MaterialKos.Switch("Frosted window", ref frostedWindow))
        {
            c.FrostedWindow = frostedWindow;
            app.SaveConfig();
        }

        Kos.HelpMarker("The game shows through the window, blurred.");

        Kos.Section("About");
        ImGui.TextDisabled("Conversion is done by Penumbra; nothing is bundled.");
        fileDialog.Draw();
    }

    private void DrawBackupFolder()
    {
        Kos.Section("Backup folder");
        var folder = app.Config.BackupFolder;
        ImGui.TextWrapped($"Every original is copied before its mod is changed, into a \"{BackupStore.SubFolderName}\" folder inside the folder you choose " +
                          "(one sub-folder per mod); nothing else in your folder is touched. " +
                          "It must be outside the Penumbra mod folder, the game folder and the plugin's config folder.");
        var shown = folder ?? "(none chosen)";
        ImGui.SetNextItemWidth(-1);
        ImGui.InputText("##backupfolder", ref shown, 1024, ImGuiInputTextFlags.ReadOnly);
        if (folder is null)
            Kos.Callout("No backup folder: nothing can be compressed until you choose one. Scanning and previews still work.", ImGuiColors.DalamudOrange);

        // Backups in the folder block a change outright. A folder that cannot be checked (unplugged drive, no access)
        // blocks it too, unless the user Ctrl+clicks on purpose.
        var blocked = app.Busy ? "Wait for the running job to finish." : BackupFolder.CanChange(app.Backups.Count);
        var cannotCheck = blocked is null && folder is not null ? app.BackupFolderProblem : null;
        const string overrideTip = "The current folder cannot be checked for backups. Ctrl+click to change it anyway.";
        using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(blocked is not null))
        {
            if (MaterialKos.Button(folder is null ? "Choose folder..." : "Change folder...", MaterialButton.Tonal, FontAwesomeIcon.FolderOpen))
            {
                if (cannotCheck is not null && !ImGui.GetIO().KeyCtrl)
                {
                    folderMessage = cannotCheck + BackupFolder.OverrideHint;
                }
                else
                {
                    var force = cannotCheck is not null;
                    folderMessage = null;
                    fileDialog.OpenFolderDialog("Choose the DataCompressor backup folder", (ok, path) =>
                    {
                        if (ok)
                            folderMessage = app.SetBackupFolder(path, force) is { } why ? why : null;
                    }, folder, false);
                }
            }

            if (cannotCheck is not null && ImGui.IsItemHovered())
                ImGui.SetTooltip(overrideTip);
            if (folder is not null)
            {
                ImGui.SameLine();
                if (MaterialKos.Button("Clear", MaterialButton.Text))
                    folderMessage = cannotCheck is not null && !ImGui.GetIO().KeyCtrl ? cannotCheck + BackupFolder.OverrideHint : app.SetBackupFolder(null, cannotCheck is not null);
                if (cannotCheck is not null && ImGui.IsItemHovered())
                    ImGui.SetTooltip(overrideTip);
            }
        }

        if (blocked is not null && folder is not null)
            ImGui.TextDisabled(blocked);
        else if (cannotCheck is not null && folderMessage is null)
            Kos.Callout(cannotCheck + BackupFolder.OverrideHint, ImGuiColors.DalamudOrange);
        if (folderMessage is not null)
            Kos.Callout(folderMessage, ImGuiColors.DalamudRed);
    }

    private static void Rule(string label, RolePolicy policy, Action<RolePolicy> set, float formatWidth, float sideWidth)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        var f = (int)policy.Format;
        ImGui.SetNextItemWidth(formatWidth);
        if (ImGui.Combo($"##f{label}", ref f, FormatNames, FormatNames.Length))
        {
            var p = policy.Clone();
            p.Format = (TargetFormat)f;
            set(p);
        }

        ImGui.TableNextColumn();
        var s = Math.Max(0, Array.IndexOf(Configuration.SideChoices, policy.MaxSide));
        ImGui.SetNextItemWidth(sideWidth);
        if (ImGui.Combo($"##s{label}", ref s, SideNames, SideNames.Length))
        {
            var p = policy.Clone();
            p.MaxSide = Configuration.SideChoices[s];
            set(p);
        }
    }
}
