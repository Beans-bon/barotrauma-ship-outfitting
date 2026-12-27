using Barotrauma;
using Barotrauma.Plugins;
using ShipOutfitting.Components;
using Microsoft.Xna.Framework;

namespace ShipOutfitting;

/// <summary>
/// ShipOutfitting - shared framework plugin. Content mods (e.g. ShipOutfittingVanilla / ShipOutfittingExtensions) depend on
/// this package and use what it registers (the &lt;Outfitting&gt; item component, catalog files) from their own XML.
/// </summary>
public partial class Plugin : IBarotraumaPlugin
{
    public const string LogPrefix = "[ShipOutfitting]";

    /// <summary>The console command that opens the Outfitting window (registered on the client, and on the server so it can be granted).</summary>
    public const string OpenCommand = "outfitting_open";
    public const string OpenCommandHelp = "outfitting_open: opens the Outfitting window without going to the shipyard (campaign only; " +
                                          "needs enablecheats; in multiplayer also the command's console permission, e.g. givecommandperm).";

    public static readonly IDebugConsole Log = PluginServiceProvider.GetService<IDebugConsole>();
    public static readonly IItemComponentRegistrar ItemComponents = PluginServiceProvider.GetService<IItemComponentRegistrar>();

    public void Init()
    {
        ItemComponents.RegisterItemComponent<Components.Outfitting>(); // qualified: ShipOutfitting.Outfitting is also a namespace (its XML element must be <Outfitting>)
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
