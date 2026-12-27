using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ShipOutfitting;

/// <summary>
/// ShipOutfitting - shared framework plugin. Content mods (e.g. ShipOutfittingVanilla / ShipOutfittingExtensions) describe
/// their placeable items in catalog files (or outfitting.* attributes on their own items), see OutfittingDefinitions.
/// </summary>
public partial class Plugin : IBarotraumaPlugin
{
    public const string LogPrefix = "[ShipOutfitting]";

    /// <summary>The console command that opens the Outfitting window (registered on the client, and on the server so it can be granted).</summary>
    public const string OpenCommand = "outfitting_open";
    public const string OpenCommandHelp = "outfitting_open: opens the Outfitting window without going to the shipyard (campaign only; " +
                                          "needs enablecheats; in multiplayer also the command's console permission, e.g. givecommandperm).";

    public static readonly IDebugConsole Log = PluginServiceProvider.GetService<IDebugConsole>();

    /// <summary>
    /// Whether <see cref="Info"/> writes to the console: the player's "Log messages" view setting on a client (set by
    /// OutfittingUI.Init); off on a dedicated server. Warnings always show.
    /// </summary>
    public static Func<bool> InfoEnabled { get; set; } = static () => false;

    /// <summary>A console message about what Outfitting does (catalogs, installs, payments); only if <see cref="InfoEnabled"/>.</summary>
    public static void Info(string message, Color color)
    {
        if (InfoEnabled()) { Log.NewMessage(message, color); }
    }

    public void Init()
    {
        Outfitting.OutfittingCore.Init(); // change list hooks + multiplayer networking (client and server)

        InitProjectSpecific();

        Log.NewMessage($"{LogPrefix} loaded ({(SideIsServer ? "server" : "client")})", Color.Lime);
    }

    public partial void InitProjectSpecific();

    public void OnContentLoaded()
    {
    }

    public partial void DisposeProjectSpecific();

    public void Dispose()
    {
        DisposeProjectSpecific();
        Log.NewMessage($"{LogPrefix} unloaded", Color.Red);
    }

#if SERVER
    private const bool SideIsServer = true;
#else
    private const bool SideIsServer = false;
#endif
}
