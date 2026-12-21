using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DataCompressor.Logic;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace DataCompressor;

/// <summary>Every Penumbra IPC call DataCompressor makes (Penumbra.Api 5.19.2; each label is present in the installed
/// Penumbra 1.7.2.1's provider list, checked in its decompiled IpcProviders). Calls are made on the framework thread and
/// caught: Penumbra can unload between any two frames.</summary>
internal sealed class PenumbraBridge : ITexConverter, IDisposable
{
    public const int BreakingVersion = 5;

    /// <summary>One BC7 conversion of a 4096x4096 texture is the slowest case; give up on it after this.</summary>
    private static readonly TimeSpan ConvertTimeout = TimeSpan.FromMinutes(3);

    private readonly IFramework framework;
    private readonly ApiVersion apiVersion;
    private readonly GetModDirectory getModDirectory;
    private readonly GetModList getModList;
    private readonly ReloadMod reloadMod;
    private readonly RedrawObject redrawObject;
    private readonly RedrawAll redrawAll;
    private readonly GetPlayerResourcePaths getPlayerResourcePaths;
    private readonly ConvertTextureFile convertTextureFile;
    private readonly IDisposable[] events;

    /// <summary>Null when usable, otherwise why not. Written from IPC events (any thread) and the framework thread.</summary>
    public volatile string? Problem = "not checked";

    public PenumbraBridge(IDalamudPluginInterface pi, IFramework framework, Action<string> onModAdded)
    {
        this.framework = framework;
        apiVersion = new ApiVersion(pi);
        getModDirectory = new GetModDirectory(pi);
        getModList = new GetModList(pi);
        reloadMod = new ReloadMod(pi);
        redrawObject = new RedrawObject(pi);
        redrawAll = new RedrawAll(pi);
        getPlayerResourcePaths = new GetPlayerResourcePaths(pi);
        convertTextureFile = new ConvertTextureFile(pi);
        events =
        [
            Initialized.Subscriber(pi, Check),
            Disposed.Subscriber(pi, () => Problem = "Penumbra unloaded"),
            ModAdded.Subscriber(pi, onModAdded),
        ];
        Check();
    }

    public bool Ok => Problem is null;

    public (int Breaking, int Feature) Version { get; private set; }

    public void Check()
    {
        try
        {
            Version = apiVersion.Invoke();
            Problem = Version.Breaking == BreakingVersion ? null : $"Penumbra API {Version.Breaking}.{Version.Feature}, need {BreakingVersion}.x";
        }
        catch (Exception)
        {
            Problem = "Penumbra is not loaded";
        }
    }

    private T Try<T>(Func<T> call, T fallback)
    {
        if (!Ok)
            return fallback;
        try
        {
            return call();
        }
        catch (Exception ex)
        {
            Problem = $"Penumbra IPC failed: {ex.Message}";
            return fallback;
        }
    }

    /// <summary>Penumbra's mod directory, or null.</summary>
    public string? ModDirectory() => Try(() => getModDirectory.Invoke() is { Length: > 0 } d && Directory.Exists(d) ? d : null, null);

    /// <summary>Mod folder name to display name.</summary>
    public Dictionary<string, string> Mods() => Try(() => getModList.Invoke(), new Dictionary<string, string>());

    /// <summary>The mod folders supplying the local player's loaded files (object 0). Framework thread only.</summary>
    public List<string> WornMods(string modsRoot)
    {
        var root = Path.GetFullPath(modsRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resources = Try(() => getPlayerResourcePaths.Invoke(), new Dictionary<ushort, Dictionary<string, HashSet<string>>>());
        if (!resources.TryGetValue(0, out var mine))
            return [];
        foreach (var actual in mine.Keys)
        {
            if (!actual.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(actual))
                continue;
            string full;
            try
            {
                full = Path.GetFullPath(actual);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = full[root.Length..];
            var cut = rest.IndexOf(Path.DirectorySeparatorChar);
            if (cut > 0)
                found.Add(rest[..cut]);
        }

        return found.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Asks Penumbra to re-read a mod's files from disk. Framework thread only.</summary>
    public PenumbraApiEc Reload(string modDir) => Try(() => reloadMod.Invoke(modDir), PenumbraApiEc.UnknownError);

    public void Redraw(RedrawMode mode)
    {
        if (mode == RedrawMode.Me)
            Try(() => { redrawObject.Invoke(0); return true; }, false);
        else if (mode == RedrawMode.Everyone)
            Try(() => { redrawAll.Invoke(); return true; }, false);
    }

    /// <summary>Penumbra's own converter (TextureManager.SaveAs, BC7, mip maps on): it queues the work and returns a task.
    /// The call itself is made on the framework thread; the wait is not.</summary>
    public async Task ToBc7Async(string input, string output, CancellationToken cancel)
    {
        if (!Ok)
            throw new InvalidOperationException(Problem ?? "Penumbra is not available");
        // RunOnTick with the token: a call still queued when the job is cancelled (or the app stops) is dropped.
        var task = await framework.RunOnTick<Task>(() => convertTextureFile.Invoke(input, output, TextureType.Bc7Tex, mipMaps: true),
                                                   cancellationToken: cancel).ConfigureAwait(false);
        await task.WaitAsync(ConvertTimeout, cancel).ConfigureAwait(false);
        if (!File.Exists(output))
            throw new IOException("Penumbra did not write the converted texture");
    }

    public void Dispose()
    {
        foreach (var e in events)
            e.Dispose();
    }
}
