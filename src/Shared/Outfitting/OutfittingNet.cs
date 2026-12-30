using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

// ── messages ──────────────────────────────────────────────────────────────────
// Field order matters (it's the wire order): change both sides together (they're compiled from this one file).

public enum OutfittingNetHeader
{
    /// <summary>Client → server: a change to the change list or the settings (OutfittingRequestData).</summary>
    Request,
    /// <summary>Server → clients: the whole change list + settings (OutfittingSyncData).</summary>
    Sync,
    /// <summary>Client → server: where this player is in the window (cursor, item being placed, record being dragged).</summary>
    Presence,
    /// <summary>Server → clients: another player's presence, with their name.</summary>
    PresenceRelay,
    /// <summary>Server → one client: a message for them (e.g. why Apply failed).</summary>
    Notice
}

// Must stay int-backed: the game's network serializer reads enum ranges with Cast<int>() and crashes on byte enums.
public enum OutfittingOp
{
    RequestSync, AddDraft, Edit, Discard, MarkForRemoval, CancelRemoval, Revert, ResetLook, Apply, DiscardAll, SetSettings, ToggleLink,
    /// <summary>Mark one of the sub's own items for removal; RecordId = the item's entity id.</summary>
    RemoveOriginal
}

[NetworkSerialize]
public readonly record struct OutfittingSettingsData(
    bool ApplyOnDeparture,
    bool AdminOnlyApply,
    bool RulesEnabled,
    bool Refunds,
    int RefundMarksPercent,
    int RefundMaterialsPercent,
    bool DoorsSolid,
    byte HullRule,
    int HitboxSizePercent,
    Identifier BudgetPreset,
    int CustomBaseStructural,
    int CustomBaseAmenities,
    int CustomTierStructural,
    int CustomTierAmenities,
    int CustomUpgradeStructural,
    int CustomUpgradeAmenities,
    bool RemoveAnyItem) : INetSerializableStruct;

[NetworkSerialize]
public readonly record struct OutfittingRecordData(
    int Id,
    Identifier Item,
    string SubName,
    Vector2 Position,
    bool HasDepth,
    float Depth,
    float Scale,
    byte State,
    bool Adopted,
    bool HasBaseline,
    Vector2 BasePosition,
    bool BaseHasDepth,
    float BaseDepth,
    float BaseScale,
    byte BaseState,
    ushort ItemId,
    bool Queued,
    string LastEditor,
    byte CreatorId,
    int Nonce,
    int PaidMarks,
    string PaidMaterials,
    bool RefundSettled,
    string Links,
    string BaseLinks,
    bool HasColor,
    uint Color,
    bool BaseHasColor,
    uint BaseColor,
    bool FlippedX,
    bool BaseFlippedX,
    float Rotation,
    float BaseRotation,
    bool Original) : INetSerializableStruct;

[NetworkSerialize]
public readonly record struct OutfittingSyncData(
    OutfittingRecordData[] Records,
    OutfittingSettingsData Settings) : INetSerializableStruct;

/// <summary>Positions are in sub-file coordinates (OutfittingLedger.Placement.SubFilePosition).</summary>
[NetworkSerialize]
public readonly record struct OutfittingRequestData(
    OutfittingOp Op,
    int Nonce,
    int RecordId,
    Identifier Item,
    bool HasPosition,
    Vector2 Position,
    bool HasDepth,
    float Depth,
    bool HasScale,
    float Scale,
    OutfittingSettingsData Settings,
    string Key,
    bool HasColor,
    uint Color,
    bool HasFlip,
    bool FlippedX,
    bool HasRotation,
    float Rotation) : INetSerializableStruct;

/// <summary>Positions in sub-file coordinates. Placing empty = not placing; DraggingId 0 = not dragging.</summary>
[NetworkSerialize]
public readonly record struct OutfittingPresenceData(
    bool Open,
    bool HasCursor,
    Vector2 Cursor,
    Identifier Placing,
    Vector2 PlacingPosition,
    float PlacingScale,
    int DraggingId) : INetSerializableStruct;

[NetworkSerialize]
public readonly record struct OutfittingPresenceRelayData(
    byte SessionId,
    string Name,
    OutfittingPresenceData Presence) : INetSerializableStruct;

[NetworkSerialize]
public readonly record struct OutfittingNoticeData(string Text) : INetSerializableStruct;

/// <summary>
/// Outfitting in multiplayer (M07/M08). The server owns the change list and the settings (OutfittingLedger,
/// OutfittingSettings, as in single player); clients hold a mirror and send requests.
///  - Requests are handled in the order they arrive, which is the one truth: two players moving things quickly can't
///    end up with two different layouts. Laying out (place, move, resize, mark for removal) is open to everyone;
///    Apply / Discard and undoing applied changes need CanApplyAs (admin, unless "only admins can apply" is off);
///    settings need ManageCampaign.
///  - After any change the server sends everyone the whole change list (it's small), at most 10 times a second.
///    Clients also take the looks of installed items from it (position, depth, size, links), because vanilla doesn't
///    sync those for items that are moved, resized or linked after spawning.
///  - Presence (cursors, the item someone is placing, the record someone is dragging) is relayed by the server to the
///    other players. A client sends it 10 times a second while someone else has the window open, else once a second.
/// Placement rules (overlaps, rooms) are checked by the clients' windows (they have the whole layout); the server
/// checks permissions, the budget and the payment.
/// </summary>
internal static class OutfittingNet
{
    public static readonly IGameNetwork Network = PluginServiceProvider.GetService<IGameNetwork>();
    private static readonly ISimpleHookService Hooks = PluginServiceProvider.GetService<ISimpleHookService>();

    public static void Init()
    {
        Network.RegisterNetworkHeaders<OutfittingNetHeader>();
#if SERVER
        Network.RegisterHandler<OutfittingNetHeader, OutfittingRequestData>(OutfittingNetHeader.Request, OnRequest);
        Network.RegisterHandler<OutfittingNetHeader, OutfittingPresenceData>(OutfittingNetHeader.Presence, OnPresence);
        Hooks.RegisterHook<PluginOnPostUpdateDelegate>(OnPostUpdate);
        Hooks.RegisterHook<PluginClientJoinedRoundDelegate>(client => Network.SendToClient(client, OutfittingNetHeader.Sync, BuildSync()));
        Hooks.RegisterHook<PluginClientDisconnectedDelegate>(client =>
            Relay(client, new OutfittingPresenceData(false, false, Vector2.Zero, Identifier.Empty, Vector2.Zero, 1f, 0)));
#elif CLIENT
        Network.RegisterHandler<OutfittingNetHeader, OutfittingSyncData>(OutfittingNetHeader.Sync, OnSync);
        Network.RegisterHandler<OutfittingNetHeader, OutfittingPresenceRelayData>(OutfittingNetHeader.PresenceRelay, OutfittingPresence.Receive);
        Network.RegisterHandler<OutfittingNetHeader, OutfittingNoticeData>(OutfittingNetHeader.Notice, n => OutfittingUI.ShowNotice(OutfittingText.Show(n.Text)));
        OutfittingSettings.LocalChange += () =>
        {
            if (OutfittingLedger.IsMirror && OutfittingSettings.CanManage) { Send(OutfittingOp.SetSettings, settings: OutfittingSettings.ToData()); }
        };
#endif
    }

    // ── conversion ────────────────────────────────────────────────────────────

    private static OutfittingRecordData ToData(OutfittingLedger.Placement p)
    {
        var b = p.Baseline;
        return new OutfittingRecordData(
            p.Id, p.Item, p.SubName, p.SubFilePosition, p.Depth.HasValue, p.Depth ?? 0f, p.ScaleFactor, (byte)p.State, p.Adopted,
            b.HasValue, b?.SubFilePosition ?? Vector2.Zero, b?.Depth.HasValue ?? false, b?.Depth ?? 0f, b?.ScaleFactor ?? 1f, (byte)(b?.State ?? 0),
            p.LiveItem is { Removed: false } item ? item.ID : (ushort)0, p.Queued, p.LastEditor, p.CreatorId, p.Nonce, p.PaidMarks,
            OutfittingPayment.FormatItemList(p.PaidMaterials), p.RefundSettled, p.Links, b?.Links ?? "",
            p.SpriteColor.HasValue, p.SpriteColor?.PackedValue ?? 0u, b?.SpriteColor.HasValue ?? false, b?.SpriteColor?.PackedValue ?? 0u,
            p.FlippedX, b?.FlippedX ?? false, p.Rotation, b?.Rotation ?? 0f, p.Original);
    }

    private static OutfittingLedger.Placement FromData(OutfittingRecordData d) => new()
    {
        Id = d.Id,
        Item = d.Item,
        SubName = d.SubName,
        SubFilePosition = d.Position,
        Depth = d.HasDepth ? d.Depth : null,
        ScaleFactor = d.Scale,
        State = (OutfittingLedger.State)d.State,
        Adopted = d.Adopted,
        Original = d.Original,
        Baseline = d.HasBaseline
            ? new OutfittingLedger.Look(d.BasePosition, d.BaseHasDepth ? d.BaseDepth : null, d.BaseScale, (OutfittingLedger.State)d.BaseState, d.BaseLinks ?? "",
                d.BaseHasColor ? new Color { PackedValue = d.BaseColor } : null, d.BaseFlippedX, d.BaseRotation)
            : null,
        ItemId = d.ItemId,
        LiveItem = d.ItemId != 0 ? Entity.FindEntityByID(d.ItemId) as Item : null,
        Queued = d.Queued,
        LastEditor = d.LastEditor ?? "",
        CreatorId = d.CreatorId,
        Nonce = d.Nonce,
        PaidMarks = d.PaidMarks,
        PaidMaterials = OutfittingPayment.ParseItemList(d.PaidMaterials ?? ""),
        RefundSettled = d.RefundSettled,
        Links = d.Links ?? "",
        SpriteColor = d.HasColor ? new Color { PackedValue = d.Color } : null,
        FlippedX = d.FlippedX,
        Rotation = d.Rotation
    };

    public static OutfittingSyncData BuildSync() =>
        new(OutfittingLedger.All.Select(ToData).ToArray(), OutfittingSettings.ToData());

#if SERVER
    // ── server ────────────────────────────────────────────────────────────────

    private static int sentVersion = -1, sentSettingsVersion = -1;
    private static float syncTimer, reconcileTimer;

    private static void OnPostUpdate(float deltaTime)
    {
        if (GameMain.GameSession?.Campaign == null) { return; }

        // keep records and items matched, and apply changes that should happen right away (as the window does in single player)
        reconcileTimer -= deltaTime;
        if (reconcileTimer <= 0f)
        {
            reconcileTimer = 0.5f;
            if (Submarine.MainSub is { } sub && Level.Loaded != null)
            {
                OutfittingLedger.Reconcile(sub);
                OutfittingLedger.ApplyLeftoversIfImmediate(sub);
            }
        }

        syncTimer -= deltaTime;
        if (syncTimer > 0f) { return; }
        if (sentVersion == OutfittingLedger.Version && sentSettingsVersion == OutfittingSettings.Version) { return; }
        syncTimer = 0.1f;
        sentVersion = OutfittingLedger.Version;
        sentSettingsVersion = OutfittingSettings.Version;
        Network.Broadcast(OutfittingNetHeader.Sync, BuildSync());
    }

    private static void Notice(Client client, string text) => Network.SendToClient(client, OutfittingNetHeader.Notice, new OutfittingNoticeData(text));

    private static void OnRequest(OutfittingRequestData r, Client client)
    {
        if (GameMain.GameSession?.Campaign == null || Submarine.MainSub is not { Info: not null } sub) { return; }
        OutfittingDefinitions.Refresh();
        if (r.Op == OutfittingOp.RequestSync)
        {
            Network.SendToClient(client, OutfittingNetHeader.Sync, BuildSync());
            return;
        }

        OutfittingLedger.CurrentEditor = client.Name ?? "";
        try { Handle(r, client, sub); }
        catch (Exception e) { Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: request {r.Op} from {client.Name} failed: {e.Message}"); }
        finally { OutfittingLedger.CurrentEditor = ""; }
    }

    private static void Handle(OutfittingRequestData r, Client client, Submarine sub)
    {
        bool canApply = OutfittingSettings.CanApplyAs(client);
        var p = OutfittingLedger.Find(r.RecordId);
        if (p != null && p.SubName != sub.Info.Name) { p = null; }
        Vector2? local = r.HasPosition ? r.Position + sub.HiddenSubPosition : null;

        switch (r.Op)
        {
            case OutfittingOp.AddDraft:
                if (local is not Vector2 at || !OutfittingLedger.Placeables.Contains(r.Item)) { return; }
                if (OutfittingLedger.LimitReached(r.Item, sub))
                {
                    Notice(client, OutfittingText.Msg("notice.limitreached", ("item", OutfittingText.Item(r.Item))));
                    return;
                }
                var added = OutfittingLedger.AddDraft(r.Item, at, sub, r.HasScale ? r.Scale : null);
                added.CreatorId = client.SessionId;
                added.Nonce = r.Nonce;
                break;
            case OutfittingOp.RemoveOriginal:
                // laying out is open to everyone, as marking a placed item for removal
                if (r.RecordId is <= 0 or > ushort.MaxValue || Entity.FindEntityByID((ushort)r.RecordId) is not Item original) { return; }
                if (OutfittingLedger.MarkOriginalForRemoval(original, sub) is not { } marked)
                {
                    Notice(client, OutfittingText.Msg("notice.cantremovethat", ("item", OutfittingText.Item(original.Prefab.Identifier))));
                    return;
                }
                marked.CreatorId = client.SessionId;
                marked.Nonce = r.Nonce;
                break;
            case OutfittingOp.Edit when p != null:
                OutfittingLedger.Edit(p, sub, local, r.HasDepth ? r.Depth : null, r.HasScale ? r.Scale : null,
                    r.HasColor ? new Color { PackedValue = r.Color } : null, r.HasFlip ? r.FlippedX : null, r.HasRotation ? r.Rotation : null);
                break;
            case OutfittingOp.ResetLook when p != null:
                OutfittingLedger.ResetLook(p, sub);
                break;
            case OutfittingOp.ToggleLink when p != null:
                if (OutfittingLedger.LinkProblem(p, r.Key ?? "", sub) is { Length: > 0 } linkProblem) { Notice(client, OutfittingText.Msg("notice.cantlink", ("reason", linkProblem))); return; }
                OutfittingLedger.ToggleLink(p, r.Key ?? "", sub);
                break;
            case OutfittingOp.Discard when p != null:
                // a draft is anyone's; a pending placement (paid) or a missing item needs the right to apply
                if (p.State != OutfittingLedger.State.Draft && !canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.cancel")); return; }
                OutfittingLedger.Discard(p, client.Character);
                break;
            case OutfittingOp.MarkForRemoval when p != null:
                if (p.State == OutfittingLedger.State.PendingChange && !canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.undo")); return; }
                OutfittingLedger.MarkForRemoval(p, sub);
                break;
            case OutfittingOp.CancelRemoval when p != null:
                if (p.State == OutfittingLedger.State.PendingRemoval && !canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.undo")); return; }
                if (OutfittingLedger.CancelRemovalProblem(p, sub) is { Length: > 0 } why) { Notice(client, OutfittingText.Msg("notice.cantkeep", ("reason", why))); return; }
                OutfittingLedger.CancelRemoval(p, sub);
                break;
            case OutfittingOp.Revert when p != null:
                if (p.State == OutfittingLedger.State.PendingChange && !canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.undo")); return; }
                OutfittingLedger.RevertChanges(p, sub);
                break;
            case OutfittingOp.Apply:
                if (!canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.apply")); return; }
                if (!OutfittingLedger.ApplyLayout(sub, client.Character, out string error)) { Notice(client, error); }
                break;
            case OutfittingOp.DiscardAll:
                if (!canApply) { Notice(client, OutfittingText.Msg("notice.adminonly.discard")); return; }
                OutfittingLedger.DiscardDrafts(sub);
                break;
            case OutfittingOp.SetSettings:
                if (!OutfittingSettings.CanManageAs(client)) { Notice(client, OutfittingText.Msg("notice.adminonly.settings")); return; }
                OutfittingSettings.FromData(r.Settings);
                break;
        }
    }

    private static void OnPresence(OutfittingPresenceData data, Client client) => Relay(client, data);

    private static void Relay(Client from, OutfittingPresenceData data)
    {
        if (GameMain.Server == null) { return; }
        var relay = new OutfittingPresenceRelayData(from.SessionId, from.Name ?? "", data);
        foreach (Client other in GameMain.Server.ConnectedClients)
        {
            if (other != from) { Network.SendToClient(other, OutfittingNetHeader.PresenceRelay, relay); }
        }
    }
#endif

#if CLIENT
    // ── client ────────────────────────────────────────────────────────────────

    public static void Send(OutfittingOp op, int recordId = 0, Identifier item = default, Vector2? position = null, float? depth = null,
        float? scale = null, int nonce = 0, OutfittingSettingsData settings = default, string key = "", Color? color = null, bool? flippedX = null,
        float? rotation = null)
    {
        if (!OutfittingLedger.IsMirror) { return; }
        Network.Send(OutfittingNetHeader.Request, new OutfittingRequestData(op, nonce, recordId, item,
            position.HasValue, position ?? Vector2.Zero, depth.HasValue, depth ?? 0f, scale.HasValue, scale ?? 1f, settings, key,
            color.HasValue, color?.PackedValue ?? 0u, flippedX.HasValue, flippedX ?? false, rotation.HasValue, rotation ?? 0f));
    }

    public static void SendPresence(OutfittingPresenceData data)
    {
        if (OutfittingLedger.IsMirror) { Network.Send(OutfittingNetHeader.Presence, data); }
    }

    /// <summary>
    /// The server's change list and settings arrive: replace the mirror (keeping the look of records with an edit of
    /// ours on its way), then give installed items the looks the server has (vanilla doesn't sync moves / resizes of
    /// existing items).
    /// </summary>
    private static void OnSync(OutfittingSyncData data)
    {
        if (!OutfittingLedger.IsMirror) { return; }
        OutfittingSettings.FromData(data.Settings);
        OutfittingLedger.ReplaceFromServer(data.Records.Select(FromData).ToList(), OutfittingActions.KeepLocalLook);
        EnforceLooks();
    }

    private static float lockTimer;

    private static float lookTimer;

    /// <summary>Client, every frame: twice a second, finds items that arrived after their sync and gives them their look.</summary>
    public static void ClientTick(float deltaTime)
    {
        if (!OutfittingLedger.IsMirror) { return; }
        lookTimer -= deltaTime;
        if (lookTimer > 0f) { return; }
        lookTimer = 0.5f;
        // attachable items stay locked (the game's flag isn't synced, and a newly joined client's items start unlocked)
        lockTimer -= 0.5f;
        if (lockTimer <= 0f && Submarine.MainSub is { Info: not null } lockSub)
        {
            lockTimer = 2f;
            foreach (var p in OutfittingLedger.PlacedFor(lockSub))
            {
                if (p.LiveItem is { Removed: false } locked) { OutfittingLedger.LockAttachment(locked); }
            }
        }
        bool found = false;
        foreach (var p in OutfittingLedger.All)
        {
            if (p.ItemId != 0 && p.LiveItem is not { Removed: false } && Entity.FindEntityByID(p.ItemId) is Item item)
            {
                p.LiveItem = item;
                found = true;
            }
        }
        if (found)
        {
            OutfittingLedger.Touch();
            EnforceLooks();
        }
    }

    /// <summary>Installed items get the look the server has (position, layer depth, size, colour, mirroring, rotation) and the links (M10).</summary>
    private static void EnforceLooks()
    {
        if (Submarine.MainSub is not { Info: not null } sub) { return; }
        foreach (var p in OutfittingLedger.PlacedFor(sub))
        {
            if (p.LiveItem is not { Removed: false } item) { continue; }
            OutfittingLedger.LockAttachment(item);
            if (OutfittingActions.KeepLocalLook(p.Id)) { continue; }
            if (p.State is OutfittingLedger.State.Installed or OutfittingLedger.State.RemovalDraft or OutfittingLedger.State.PendingRemoval)
            {
                OutfittingLedger.ApplyLook(item, p.SubFilePosition, p.Depth, p.ScaleFactor, p.SpriteColor, p.FlippedX, p.Rotation, sub);
            }
            else if (p.Baseline is { } b && p.State is OutfittingLedger.State.ChangeDraft or OutfittingLedger.State.PendingChange)
            {
                OutfittingLedger.ApplyLook(item, b.SubFilePosition, b.Depth, b.ScaleFactor, b.SpriteColor, b.FlippedX, b.Rotation, sub);
            }
        }
        OutfittingLinks.SyncLive(sub);
        OutfittingLedger.FollowRemovedOriginals(sub);
    }
#endif
}

/// <summary>Shared Outfitting set-up (client and server): the change list's campaign / round hooks and the networking.</summary>
internal static class OutfittingCore
{
    private static readonly ISimpleHookService Hooks = PluginServiceProvider.GetService<ISimpleHookService>();

    public static void Init()
    {
        Hooks.RegisterHook<PluginRoundStartedDelegate>(OutfittingLedger.OnRoundStarted);
        Hooks.RegisterHook<PluginCampaignLoadDelegate>(OutfittingLedger.OnCampaignLoad);
        Hooks.RegisterHook<PluginCampaignSaveDelegate>(OutfittingLedger.OnCampaignSave);
        OutfittingNet.Init();
    }
}
