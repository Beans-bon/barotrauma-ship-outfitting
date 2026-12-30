using Barotrauma;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// What the window does to the change list. In single player it changes it directly (OutfittingLedger). As a
/// multiplayer client it asks the server (OutfittingNet requests) and waits for the sync, except for moves / depth / size /
/// colour edits: those are shown at once on the mirror and sent at most 10 times a second (the last one right away when a drag
/// ends), and the mirror keeps their look until the server has caught up, so dragging doesn't stutter.
/// </summary>
internal static class OutfittingActions
{
    public static bool Online => OutfittingLedger.IsMirror;

    private static int nonce;
    /// <summary>The draft we asked the server to add: the window selects it once it arrives.</summary>
    public static int? PendingSelectNonce { get; private set; }

    private const double SendInterval = 0.1, KeepLocalFor = 0.75;
    private static readonly HashSet<int> dirty = new();                 // records with an edit not sent yet
    private static readonly Dictionary<int, double> lastSent = new();   // record id → when its last edit was sent
    private static readonly Dictionary<int, double> keepLocal = new();  // record id → keep our look until

    private static double Now => Timing.TotalTime;

    /// <summary>For the sync: keep our own look for records we're editing / dragging right now.</summary>
    public static bool KeepLocalLook(int recordId) =>
        OutfittingPresence.LocalDraggingId == recordId || (keepLocal.TryGetValue(recordId, out double until) && until > Now);

    /// <summary>The draft the server created for our AddDraft request, if it has arrived.</summary>
    public static OutfittingLedger.Placement? TakeArrivedDraft(Submarine sub)
    {
        if (PendingSelectNonce is not int n || GameMain.Client == null) { return null; }
        var p = OutfittingLedger.ForSub(sub).FirstOrDefault(r => r.Nonce == n && r.CreatorId == GameMain.Client.SessionId);
        if (p != null) { PendingSelectNonce = null; }
        return p;
    }

    public static OutfittingLedger.Placement? AddDraft(Identifier item, Vector2 local, Submarine sub)
    {
        if (!Online) { return OutfittingLedger.AddDraft(item, local, sub); }
        PendingSelectNonce = ++nonce;
        OutfittingNet.Send(OutfittingOp.AddDraft, item: item, position: local - sub.HiddenSubPosition,
            scale: OutfittingLedger.ScaleRange(item).Default, nonce: nonce);
        return null;
    }

    /// <summary>Move / re-layer / resize. Shown at once; online, sent throttled (immediately if sendNow).</summary>
    public static void Edit(OutfittingLedger.Placement p, Submarine sub, Vector2? localPosition = null, float? depth = null,
        float? scaleFactor = null, bool sendNow = false, Color? color = null, bool? flippedX = null, float? rotation = null)
    {
        OutfittingLedger.Edit(p, sub, localPosition, depth, scaleFactor, color, flippedX, rotation);
        if (!Online) { return; }
        keepLocal[p.Id] = Now + KeepLocalFor;
        dirty.Add(p.Id);
        if (sendNow) { Flush(p.Id); }
    }

    public static void RestoreAfterCancelledDrag(OutfittingLedger.Placement p, Vector2 filePosition)
    {
        OutfittingLedger.RestoreAfterCancelledDrag(p, filePosition);
        if (!Online) { return; }
        keepLocal[p.Id] = Now + KeepLocalFor;
        Flush(p.Id);
    }

    /// <summary>Sends our pending edits (at most every 0.1 s per record). Called every frame while the window is open.</summary>
    public static void Update()
    {
        if (!Online || dirty.Count == 0) { return; }
        foreach (int id in dirty.ToList())
        {
            if (!lastSent.TryGetValue(id, out double at) || Now - at >= SendInterval) { Flush(id); }
        }
    }

    private static void Flush(int id)
    {
        dirty.Remove(id);
        if (OutfittingLedger.Find(id) is not { } p) { return; }
        lastSent[id] = Now;
        keepLocal[id] = Now + KeepLocalFor;
        OutfittingNet.Send(OutfittingOp.Edit, recordId: id, position: p.SubFilePosition, depth: p.Depth, scale: p.ScaleFactor,
            color: p.SpriteColor, flippedX: p.FlippedX, rotation: p.Rotation);
    }

    private static void FlushAll()
    {
        foreach (int id in dirty.ToList()) { Flush(id); }
    }

    public static void ResetLook(OutfittingLedger.Placement p, Submarine sub)
    {
        if (!Online) { OutfittingLedger.ResetLook(p, sub); return; }
        OutfittingNet.Send(OutfittingOp.ResetLook, recordId: p.Id);
    }

    /// <summary>Links / unlinks the record and a target (OutfittingLinks key). Online: a request, shown with the next sync.</summary>
    public static void ToggleLink(OutfittingLedger.Placement p, string targetKey, Submarine sub)
    {
        if (!Online) { OutfittingLedger.ToggleLink(p, targetKey, sub); return; }
        OutfittingNet.Send(OutfittingOp.ToggleLink, recordId: p.Id, key: targetKey);
    }

    public static void Discard(OutfittingLedger.Placement p)
    {
        if (!Online) { OutfittingLedger.Discard(p, Character.Controlled); return; }
        OutfittingNet.Send(OutfittingOp.Discard, recordId: p.Id);
    }

    public static void MarkForRemoval(OutfittingLedger.Placement p, Submarine sub)
    {
        if (!Online) { OutfittingLedger.MarkForRemoval(p, sub); return; }
        OutfittingNet.Send(OutfittingOp.MarkForRemoval, recordId: p.Id);
    }

    /// <summary>Marks one of the sub's own items for removal (a draft). Online: a request, shown with the next sync.</summary>
    public static void RemoveOriginal(Item item, Submarine sub)
    {
        if (!Online) { OutfittingLedger.MarkOriginalForRemoval(item, sub); return; }
        OutfittingNet.Send(OutfittingOp.RemoveOriginal, recordId: item.ID, nonce: ++nonce);
    }

    public static void CancelRemoval(OutfittingLedger.Placement p, Submarine sub)
    {
        if (!Online) { OutfittingLedger.CancelRemoval(p, sub); return; }
        OutfittingNet.Send(OutfittingOp.CancelRemoval, recordId: p.Id);
    }

    public static void RevertChanges(OutfittingLedger.Placement p, Submarine sub)
    {
        if (!Online) { OutfittingLedger.RevertChanges(p, sub); return; }
        OutfittingNet.Send(OutfittingOp.Revert, recordId: p.Id);
    }

    /// <summary>Apply. Single player: done here (false + why if it can't be paid). Online: asked of the server, which answers with a notice if it fails.</summary>
    public static bool Apply(Submarine sub, out string error)
    {
        error = "";
        if (!Online) { return OutfittingLedger.ApplyLayout(sub, Character.Controlled, out error); }
        FlushAll();
        OutfittingNet.Send(OutfittingOp.Apply);
        return true;
    }

    public static void DiscardAll(Submarine sub)
    {
        if (!Online) { OutfittingLedger.DiscardDrafts(sub); return; }
        FlushAll();
        OutfittingNet.Send(OutfittingOp.DiscardAll);
    }

    public static void RequestSync()
    {
        if (Online) { OutfittingNet.Send(OutfittingOp.RequestSync); }
    }
}
