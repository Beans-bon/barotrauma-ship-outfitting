using Barotrauma;
using Barotrauma.Plugins;

namespace ShipOutfitting;

public partial class Plugin
{
    public partial void InitProjectSpecific()
    {
        // outfitting_open is a client command (it opens the window there), but in multiplayer the game only lets a player
        // run a console command the server has given them permission for, and it can only grant commands it knows. So the
        // server knows it too: the listen-server host gets it with all other commands, and on a dedicated server it can be
        // granted (givecommandperm <player> outfitting_open, or "all"). Run on the server itself, it does nothing.
        Log.RegisterCommand(
            command: OpenCommand,
            helpMessage: OpenCommandHelp,
            flags: CommandFlags.IsCheat,
            onCommandExecuted: _ => Log.NewMessage($"{LogPrefix} {OpenCommand} opens the window in a player's game; it does nothing on the server.",
                Microsoft.Xna.Framework.Color.LightGray));
    }

    public partial void DisposeProjectSpecific()
    {
    }
}
