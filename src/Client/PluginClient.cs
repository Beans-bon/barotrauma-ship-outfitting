using Barotrauma;
using Barotrauma.Plugins;

namespace ShipOutfitting;

public partial class Plugin
{
    public partial void DisposeProjectSpecific()
    {
        Outfitting.OutfittingUI.Dispose();
    }

    public partial void InitProjectSpecific()
    {
        Outfitting.OutfittingUI.Init(); // the window, its entry points and its console command
    }
}
