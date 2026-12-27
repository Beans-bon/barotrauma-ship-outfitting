using Barotrauma;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Live co-editing (M08): who else has the Outfitting window open, and what they're doing — their cursor, the item they're
/// about to place, the record they're dragging. Received through the server (OutfittingNet PresenceRelay); ours is sent
/// 10 times a second while someone else is in the window, otherwise once a second (so the others learn we're there).
/// Someone we haven't heard from for 2.5 s is gone. A record another player is dragging can't be grabbed (soft lock: the
/// server would still take both, in order).
/// </summary>
internal static class OutfittingPresence
{
    public sealed record Remote(byte SessionId, string Name, OutfittingPresenceData Data, double Time);

    private const double Timeout = 2.5, FastInterval = 0.1, SlowInterval = 1.0;
    private static readonly Dictionary<byte, Remote> remotes = new();
    private static double lastSent = -10;
    private static OutfittingPresenceData lastData;
    private static bool sentOpen;

    private static double Now => Timing.TotalTime;

    /// <summary>The record we're dragging (0 / null = none): kept local through syncs, and told to the others.</summary>
    public static int? LocalDraggingId { get; set; }

    /// <summary>The other players in the window right now.</summary>
    public static IEnumerable<Remote> Active => remotes.Values.Where(r => r.Data.Open && Now - r.Time < Timeout);

    public static void Receive(OutfittingPresenceRelayData data)
    {
        if (GameMain.Client != null && data.SessionId == GameMain.Client.SessionId) { return; }
        if (!data.Presence.Open) { remotes.Remove(data.SessionId); return; }
        remotes[data.SessionId] = new Remote(data.SessionId, data.Name, data.Presence, Now);
    }

    /// <summary>Is another player dragging this record? (name = who)</summary>
    public static bool IsHeldByOther(int recordId, out string name)
    {
        foreach (Remote r in Active)
        {
            if (r.Data.DraggingId == recordId && recordId != 0) { name = r.Name; return true; }
        }
        name = "";
        return false;
    }

    /// <summary>Sends our presence when due (called every frame while the window is open).</summary>
    public static void Update(OutfittingPresenceData data)
    {
        if (!OutfittingLedger.IsMirror) { return; }
        bool othersHere = Active.Any();
        double interval = othersHere ? FastInterval : SlowInterval;
        double since = Now - lastSent;
        if (since < interval) { return; }
        if (othersHere && data == lastData && since < SlowInterval) { return; } // nothing new: once a second is enough
        OutfittingNet.SendPresence(data);
        lastData = data;
        lastSent = Now;
        sentOpen = true;
    }

    /// <summary>The window closed: tell the others right away.</summary>
    public static void SendClosed()
    {
        LocalDraggingId = null;
        if (!sentOpen) { return; }
        OutfittingNet.SendPresence(new OutfittingPresenceData(false, false, Vector2.Zero, Identifier.Empty, Vector2.Zero, 1f, 0));
        sentOpen = false;
        lastSent = -10;
    }

    /// <summary>A player name for a label: shortened if long.</summary>
    public static string ShortName(string name, int max = 14) =>
        name.Length <= max ? name : name[..(max - 1)] + "…";
}
