using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;

namespace DataCompressor;

/// <summary>
/// The settings file, <c>pluginConfigs/DataCompressor/DataCompressor.json</c>. Until this plugin has saved once, the settings are
/// imported from where they lived before, and those files are only read, never changed:
/// <list type="number">
/// <item><c>pluginConfigs/KosHome/DataCompressor.json</c>: DataCompressor as an app inside KosHome (until 2026-12).</item>
/// </list>
/// With neither, AetherPress's settings are imported once (see <c>DataCompressorPlugin.ImportAetherPressOnce</c>).
/// The JSON side (type names, old names, the binder) is in <see cref="SettingsJson"/>, which the tests compile.
/// </summary>
internal static class SettingsStore
{
    internal const string Name = SettingsJson.Name;

    /// <summary>The file this start's settings came from (null: defaults). For the probe and the log.</summary>
    public static string? LoadedFrom { get; private set; }

    public static string OwnPath(IDalamudPluginInterface pi) => Path.Combine(pi.GetPluginConfigDirectory(), Name + ".json");

    public static T Load<T>(IDalamudPluginInterface pi, IPluginLog log) where T : class, new()
    {
        var own = OwnPath(pi);
        var source = SettingsJson.Candidates(own, pi.ConfigFile.DirectoryName!).FirstOrDefault(File.Exists);
        LoadedFrom = source;
        if (source is null)
            return new T();

        try
        {
            var config = SettingsJson.Deserialize<T>(File.ReadAllText(source)) ?? new T();
            if (source != own)
                log.Information("Settings imported from {Path} (that file is left as it is)", source);
            return config;
        }
        catch (Exception ex)
        {
            // Keep the unreadable file: the next save would otherwise overwrite the only copy.
            if (source == own)
                File.Copy(own, $"{own}.bad-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: false);
            log.Error(ex, "Could not read settings from {Path}; starting from defaults", source);
            LoadedFrom = null;
            return new T();
        }
    }

    public static void Save(IDalamudPluginInterface pi, object config) =>
        FilesystemUtil.WriteAllTextSafe(OwnPath(pi), SettingsJson.Serialize(config));
}
