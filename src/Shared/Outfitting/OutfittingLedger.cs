using System.Globalization;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// The Outfitting "change list": every object the mod adds is a <see cref="Placement"/> record here, and every item it
/// spawns carries two tags so the record and the item can always be matched:
///   outfitting_placed = "this item was added by Outfitting" (anything without it is never touched by the mod:
///                       vanilla sub items, items the sub designer placed, shelves an engineer attached by hand, ...)
///   outfitting_pid:&lt;id&gt; = which record it belongs to (internal; not shown to the player)
/// Item tags are saved with the submarine (Item.Tags is IsPropertySaveable.Yes), the records are saved in the campaign
/// save (PluginCampaignSave/LoadDelegate), so both survive save/load.
///
/// Workflow: lay out first, then Apply.
///   Draft          - laid out in the window, freely editable/removable, not applied (nothing happens to the sub)
///   Pending        - applied (paid), installs right away or when the sub departs ("changes on departure only")
///   Installed      - its tagged item exists in the sub
///   ChangeDraft    - an applied record (Pending, Installed or PendingChange) with unapplied edits (moved / layer
///                    depth / size). Its last applied version is kept in Baseline: Discard / Revert go back to it,
///                    Apply turns the edits into Pending (not installed yet) or PendingChange (installed).
///   PendingChange  - edits applied, carried out right away or on departure
///   RemovalDraft   - installed, marked for removal in the layout, not applied
///   PendingRemoval - removal applied, happens right away or on departure
///   Missing        - was installed but the item is gone (destroyed, deconstructed, ...). Never respawned automatically.
/// Tagged items without a record (e.g. older save) are adopted as Installed, so nothing tagged goes untracked.
/// While the game runs, a record keeps the item it installed (LiveItem): that item is the record's, whatever its tags say
/// now. Some mods' items overwrite their own tag list (a status effect setting "tags", e.g. Hungry Europans' fridge every
/// few seconds, or its bunks when slept in); nothing watches for that. The tags only matter after a save/load, when
/// Reconcile looks for each record's item: by its tags, else an untagged item of the same kind standing where the
/// record's item stood (within 2 units), else the record is Missing. Reconcile puts lost tags back when it runs (round
/// start, while the window is open). Entity ids can't be used for this: the game renumbers them when it loads a sub.
///
/// Removing the sub's own items (user request 2026-12-29): items a catalog marks outfitting.removable (or any item with the
/// "Remove any item" campaign setting) get a record with Original = true. It uses the same states, read the other way:
///   Draft / Pending = marked for removal / removal applied; Installed = removed (the item is switched off with the game's
///   disabled state: invisible, inert, saved with the sub (MapEntity.IsDisabled is a saved property, so it stays off even
///   without this mod), tagged outfitting_removed + its id; if its record is lost, Reconcile adopts it back as removed so
///   it can be restored); RemovalDraft /
///   PendingRemoval = being restored (switched on again, the record goes). Nothing is paid or refunded, it uses no
///   budget and no limits; such records can't be moved or edited.
///
/// Each record holds the *wanted* position, layer depth, size, links (M10, see OutfittingLinks), colour (for items a
/// catalog marks outfitting.colorable: the game's sprite colour, as in the sub editor), mirroring (FlipX, for items
/// the game lets you flip) and rotation (the game's item rotation, for items a catalog marks outfitting.rotatable).
/// For Installed / removal states they mirror the live item
/// (kept in sync by Reconcile); for drafts, pending placements and changes they are what will be applied.
///
/// Records are per submarine (SubmarineInfo.Name). Positions are stored in sub-file coordinates
/// (sub-local minus HiddenSubPosition), which stay the same between loads.
///
/// Who runs this (M07): single player and the multiplayer server own the change list (they reconcile, install, pay,
/// save). A multiplayer client only holds a mirror, replaced by every sync from the server (OutfittingNet); its window
/// sends requests instead of changing it (OutfittingActions), except for its own edits in progress, which it shows at once.
///
/// Payment (M09, user decision 2026-12-23): marks (from the campaign bank) and materials are taken at Apply, for each
/// item newly laid out, at the sub's class price, and remembered on the record. Cancelling a pending placement refunds
/// it in full; removing an installed item refunds it when it's actually removed, if the campaign has refunds on.
/// </summary>
internal static class OutfittingLedger
{
    public const string PlacedTag = "outfitting_placed";
    public const string IdTagPrefix = "outfitting_pid:";
    /// <summary>On a sub's own item that Outfitting switched off (a removed original; together with its outfitting_pid tag).</summary>
    public const string RemovedTag = "outfitting_removed";
    private const string SaveElementName = "Outfitting";

    /// <summary>Size limits relative to the prefab's own scale: per item (outfitting.scale), default 0.8–1.2.</summary>
    public static OutfittingScaleRange ScaleRange(Identifier item) =>
        FindPrefab(item) is { } prefab ? OutfittingDefinitions.Get(prefab).Scale : OutfittingScaleRange.Standard;
    /// <summary>Item sprite depth limits (the game clamps item sprite depth to 0.001–0.9). Lower = drawn in front.</summary>
    public const float MinDepth = 0.001f, MaxDepth = 0.9f;

    public enum State { Draft, Pending, Installed, ChangeDraft, PendingChange, RemovalDraft, PendingRemoval, Missing }

    public sealed class Placement
    {
        public int Id { get; init; }
        public Identifier Item { get; init; }
        public string SubName { get; init; } = "";
        public Vector2 SubFilePosition { get; set; }
        /// <summary>Sprite depth override (null = the prefab's default). Lower = drawn in front.</summary>
        public float? Depth { get; set; }
        /// <summary>Size relative to the prefab's scale (1 = default).</summary>
        public float ScaleFactor { get; set; } = 1f;
        /// <summary>The links this record stores (OutfittingLinks keys, ';'-separated); part of its wanted look.</summary>
        public string Links { get; set; } = "";
        /// <summary>Sprite colour override (null = the prefab's own); only used for colourable items.</summary>
        public Color? SpriteColor { get; set; }
        /// <summary>Mirrored horizontally (the game's FlipX); only for items the game lets you flip.</summary>
        public bool FlippedX { get; set; }
        /// <summary>Rotation in degrees, −180 to 180 (the game's Item.Rotation); only for rotatable items, else 0.</summary>
        public float Rotation { get; set; }
        public State State { get; set; }
        public bool Adopted { get; set; }
        /// <summary>
        /// One of the sub's own items (not placed by Outfitting) that's being removed: the states mean marked / applied /
        /// removed (switched off) / being restored (see the class summary). Never moved or edited.
        /// </summary>
        public bool Original { get; init; }
        /// <summary>ChangeDraft only: the last applied version (what Discard / Revert go back to).</summary>
        public Look? Baseline { get; set; }
        /// <summary>Runtime only: the matching item in the loaded sub (set by Reconcile / spawning; on clients from the sync).</summary>
        public Item? LiveItem { get; set; }
        /// <summary>Runtime only: a spawn/removal has been queued and not completed yet (prevents queuing twice).</summary>
        public bool Queued { get; set; }
        /// <summary>Multiplayer client: the item's entity id from the server (its item may arrive after the sync).</summary>
        public ushort ItemId { get; set; }

        /// <summary>Who last changed the layout of this record (multiplayer; empty in single player). Not saved.</summary>
        public string LastEditor { get; set; } = "";
        /// <summary>Multiplayer: the creator's session id and request number, so its window can select the new draft.</summary>
        public byte CreatorId { get; set; }
        public int Nonce { get; set; }

        /// <summary>What was paid at Apply (refunded when cancelled, or when removed if refunds are on).</summary>
        public int PaidMarks { get; set; }
        public List<(Identifier Item, int Count)> PaidMaterials { get; set; } = new();
        /// <summary>
        /// A removal whose refund was already counted at Apply (against that Apply's costs, the rest given back). Such a
        /// removal can't be cancelled any more (the item would be kept *and* refunded).
        /// </summary>
        public bool RefundSettled { get; set; }

        public bool IsDraftChange => State is State.Draft or State.ChangeDraft or State.RemovalDraft;
        /// <summary>The record's position/depth/size are what will be applied (not a mirror of the live item).</summary>
        public bool HasWantedLook => !Original && State is State.Draft or State.Pending or State.ChangeDraft or State.PendingChange;
        /// <summary>Can be moved / re-layered / resized in the window.</summary>
        public bool IsEditable => !Original && !Queued && State is State.Draft or State.Pending or State.Installed or State.ChangeDraft or State.PendingChange;
        /// <summary>A removed original that is switched off right now (or about to be restored).</summary>
        public bool IsSwitchedOff => Original && State is State.Installed or State.RemovalDraft or State.PendingRemoval;
    }

    /// <summary>A snapshot of a record's position / depth / size / links / colour and state.</summary>
    public readonly record struct Look(Vector2 SubFilePosition, float? Depth, float ScaleFactor, State State, string Links, Color? SpriteColor = null,
        bool FlippedX = false, float Rotation = 0f);

    private static Look Snapshot(Placement p) => new(p.SubFilePosition, p.Depth, p.ScaleFactor, p.State, p.Links, p.SpriteColor, p.FlippedX, p.Rotation);

    private static bool SameLook(Placement p, Look b) =>
        Vector2.DistanceSquared(p.SubFilePosition, b.SubFilePosition) <= 0.01f &&
        Math.Abs(EffectiveDepth(p) - (b.Depth ?? DefaultDepth(p.Item))) <= 0.00001f &&
        Math.Abs(p.ScaleFactor - b.ScaleFactor) <= 0.0001f &&
        p.Links == (b.Links ?? "") &&
        EffectiveColor(p) == (b.SpriteColor ?? DefaultColor(p.Item)) &&
        p.FlippedX == b.FlippedX &&
        SameAngle(p.Rotation, b.Rotation);

    /// <summary>Applied changes are installed on the spot (default), unless the campaign says "changes on departure only".</summary>
    public static bool ApplyImmediately => !OutfittingSettings.ApplyOnDeparture;

    /// <summary>A multiplayer client: holds a mirror of the server's change list and never changes the sub itself.</summary>
    public static bool IsMirror => GameMain.NetworkMember is { IsClient: true };

    /// <summary>
    /// Items that can be placed: those marked placeable in the catalogs or by an item's own outfitting.* attributes
    /// (see OutfittingDefinitions).
    /// </summary>
    public static IReadOnlyList<Identifier> Placeables =>
        OutfittingDefinitions.PlaceablePrefabs().Select(p => p.Identifier).ToList();

    private static readonly List<Placement> placements = new();
    private static int nextId = 1;

    /// <summary>The name written into LastEditor by changes made now (the server sets it while handling a request).</summary>
    public static string CurrentEditor { get; set; } = "";

    /// <summary>Incremented on every change, so UI can cheaply detect when to rebuild lists (and the server when to sync).</summary>
    public static int Version { get; private set; }
    /// <summary>Incremented only when items in the sub actually change (spawned/removed/edited), e.g. to refresh a rendered texture.</summary>
    public static int SubContentVersion { get; private set; }

    public static void Touch() => Version++;

    public static IReadOnlyList<Placement> All => placements;

    public static IEnumerable<Placement> ForSub(Submarine sub) => placements.Where(p => p.SubName == sub.Info.Name);

    /// <summary>The records of items Outfitting places (without the sub's own items being removed).</summary>
    public static IEnumerable<Placement> PlacedFor(Submarine sub) => ForSub(sub).Where(p => !p.Original);

    public static Placement? Find(int id) => placements.FirstOrDefault(p => p.Id == id);

    /// <summary>
    /// The item prefab, or null if no enabled mod has it (e.g. a record placed with a mod that's been switched off since).
    /// Quiet on purpose: ItemPrefab.Find logs an error for every miss, and the window asks many times a frame.
    /// </summary>
    public static ItemPrefab? FindPrefab(Identifier id) =>
        !id.IsEmpty && ItemPrefab.Prefabs.TryGet(id, out var prefab) ? prefab : null;

    public static string DisplayName(Placement p) => FindPrefab(p.Item)?.Name.Value ?? p.Item.Value;

    public static Vector2 ToLocal(Placement p, Submarine sub) => p.SubFilePosition + sub.HiddenSubPosition;

    public static float DefaultDepth(Identifier item) => FindPrefab(item)?.Sprite?.Depth ?? 0.5f;

    /// <summary>The layer depth the record stands for (override or the prefab's default).</summary>
    public static float EffectiveDepth(Placement p) => p.Depth ?? DefaultDepth(p.Item);

    public static Color DefaultColor(Identifier item) => FindPrefab(item)?.SpriteColor ?? Color.White;

    /// <summary>The colour the record stands for (override or the prefab's own).</summary>
    public static Color EffectiveColor(Placement p) => p.SpriteColor ?? DefaultColor(p.Item);

    /// <summary>Can players pick its colour (outfitting.colorable)?</summary>
    public static bool IsColorable(Identifier item) => FindPrefab(item) is { } prefab && OutfittingDefinitions.Get(prefab).Colorable;

    /// <summary>Can it be mirrored? The game's canflipx on the item and on its sprite (both default true).</summary>
    public static bool CanFlip(Identifier item) => FindPrefab(item) is { CanFlipX: true, CanSpriteFlipX: true };

    /// <summary>
    /// Can players rotate it? Only if a catalog marks it outfitting.rotatable (default false: meant for decorations), and
    /// the game would let you rotate it in the sub editor: its allowrotatingineditor (default true) and no physics body.
    /// </summary>
    public static bool CanRotate(Identifier item) =>
        FindPrefab(item) is { AllowRotatingInEditor: true } prefab && OutfittingDefinitions.Get(prefab).Rotatable &&
        !prefab.ConfigElement.Elements().Any(e => e.Name.LocalName.Equals("Body", StringComparison.OrdinalIgnoreCase));

    /// <summary>Degrees wrapped to −180..180, as the game keeps item rotation.</summary>
    public static float WrapDegrees(float degrees) => MathHelper.ToDegrees(MathUtils.WrapAnglePi(MathHelper.ToRadians(degrees)));

    private static bool SameAngle(float a, float b) => Math.Abs(WrapDegrees(a - b)) <= 0.001f;

    public static bool IsTracked(Item item) => item.HasTag(PlacedTag.ToIdentifier());

    public static int? GetPlacementId(Item item)
    {
        foreach (Identifier tag in item.GetTags())
        {
            string s = tag.Value;
            if (s.StartsWith(IdTagPrefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(s.AsSpan(IdTagPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                return id;
            }
        }
        return null;
    }

    private static void Edited(Placement p) { if (CurrentEditor.Length > 0) { p.LastEditor = CurrentEditor; } }

    // ── layout (drafts + edits) ───────────────────────────────────────────────

    public static Placement AddDraft(Identifier item, Vector2 localPosition, Submarine sub, float? scaleFactor = null)
    {
        var p = new Placement
        {
            Id = nextId++,
            Item = item,
            SubName = sub.Info.Name,
            SubFilePosition = localPosition - sub.HiddenSubPosition,
            ScaleFactor = scaleFactor is float s ? ScaleRange(item).Clamp(s) : ScaleRange(item).Default,
            State = State.Draft
        };
        Edited(p);
        placements.Add(p);
        Version++;
        return p;
    }

    /// <summary>
    /// Changes the wanted position / layer depth / size / colour / mirroring of a record (null = leave that one alone).
    /// Drafts just change. An applied record (Pending, Installed, PendingChange) becomes a ChangeDraft and remembers its
    /// applied version as Baseline; the sub itself is only changed once applied. If the edits end up matching the baseline
    /// again, the record goes back to its applied state. Values that don't actually change are ignored, so a click without
    /// moving changes nothing. Colour only for colourable items, mirroring only for items the game lets you flip, rotation
    /// only for rotatable items. Mirroring a rotated item turns its rotation the other way, as the game's FlipX does.
    /// </summary>
    public static void Edit(Placement p, Submarine sub, Vector2? localPosition = null, float? depth = null, float? scaleFactor = null,
        Color? color = null, bool? flippedX = null, float? rotation = null)
    {
        if (!p.IsEditable) { return; }
        Look before = Snapshot(p);
        bool changed = false;
        if (localPosition is Vector2 local)
        {
            Vector2 filePos = local - sub.HiddenSubPosition;
            if (Vector2.DistanceSquared(filePos, p.SubFilePosition) >= 0.01f) { p.SubFilePosition = filePos; changed = true; }
        }
        if (depth is float d)
        {
            d = MathHelper.Clamp(d, MinDepth, MaxDepth);
            if (Math.Abs(d - EffectiveDepth(p)) > 0.00001f) { p.Depth = d; changed = true; }
        }
        if (scaleFactor is float s)
        {
            s = ScaleRange(p.Item).Clamp(s);
            if (Math.Abs(s - p.ScaleFactor) > 0.0001f) { p.ScaleFactor = s; changed = true; }
        }
        if (color is Color c && IsColorable(p.Item) && c != EffectiveColor(p)) { p.SpriteColor = c; changed = true; }
        if (flippedX is bool f && f != p.FlippedX && CanFlip(p.Item))
        {
            p.FlippedX = f;
            if (CanRotate(p.Item)) { p.Rotation = WrapDegrees(-p.Rotation); }
            changed = true;
        }
        if (rotation is float r && CanRotate(p.Item) && !SameAngle(r, p.Rotation)) { p.Rotation = WrapDegrees(r); changed = true; }
        if (!changed) { return; }
        Changed(p, before);
    }

    /// <summary>After an edit: an applied record becomes a ChangeDraft (remembering its applied version), or goes back to it if nothing differs any more.</summary>
    private static void Changed(Placement p, Look before)
    {
        if (p.State is State.Pending or State.Installed or State.PendingChange)
        {
            p.Baseline = before;
            p.State = State.ChangeDraft;
        }
        BackToBaselineIfUnchanged(p);
        Edited(p);
        Version++;
    }

    // ── links (M10, see OutfittingLinks) ──────────────────────────────────────

    /// <summary>Why this record can't link to / unlink from that target right now ("" = it can; an OutfittingText message).</summary>
    public static string LinkProblem(Placement p, string targetKey, Submarine sub)
    {
        if (OutfittingLinks.TargetsFor(p, sub).FirstOrDefault(t => t.Key == targetKey) is not { Key: not null } target) { return OutfittingText.Msg("reason.cantlinkthat"); }
        Placement owner = LinkOwner(p, target);
        return owner.IsEditable ? "" : OutfittingText.Msg("reason.cantchangenow", ("item", OutfittingText.Item(owner.Item)));
    }

    /// <summary>Which record stores a link: the higher id when both ends are placed, else the placed one.</summary>
    private static Placement LinkOwner(Placement p, OutfittingLinks.Target target) =>
        target.Record is { } q && q.Id > p.Id ? q : p;

    /// <summary>Links or unlinks (an edit like any other: an applied record gets an unapplied change).</summary>
    public static void ToggleLink(Placement p, string targetKey, Submarine sub)
    {
        if (LinkProblem(p, targetKey, sub).Length > 0) { return; }
        var target = OutfittingLinks.TargetsFor(p, sub).First(t => t.Key == targetKey);
        Placement owner = LinkOwner(p, target);
        string key = owner == p ? targetKey : OutfittingLinks.KeyOf(p);
        Look before = Snapshot(owner);
        owner.Links = OutfittingLinks.Toggle(owner.Links, key);
        Changed(owner, before);
    }

    /// <summary>A record is gone: the others forget their links to it (the game clears the items' links itself).</summary>
    private static void PruneLinksTo(Placement gone)
    {
        string key = OutfittingLinks.KeyOf(gone);
        foreach (Placement q in placements)
        {
            bool changed = false;
            if (OutfittingLinks.Contains(q.Links, key)) { q.Links = OutfittingLinks.Without(q.Links, key); changed = true; }
            if (q.Baseline is Look b && OutfittingLinks.Contains(b.Links, key)) { q.Baseline = b with { Links = OutfittingLinks.Without(b.Links, key) }; changed = true; }
            if (changed) { BackToBaselineIfUnchanged(q); }
        }
    }

    private static void Forget(Placement p)
    {
        placements.Remove(p);
        PruneLinksTo(p);
    }

    /// <summary>A ChangeDraft whose values match its baseline again is simply its applied self.</summary>
    private static void BackToBaselineIfUnchanged(Placement p)
    {
        if (p.State == State.ChangeDraft && p.Baseline is Look b && SameLook(p, b))
        {
            p.State = b.State;
            p.Baseline = null;
        }
    }

    /// <summary>Puts a record back where it was before a cancelled drag.</summary>
    public static void RestoreAfterCancelledDrag(Placement p, Vector2 filePosition)
    {
        p.SubFilePosition = filePosition;
        BackToBaselineIfUnchanged(p);
        Version++;
    }

    /// <summary>Depth, size and colour back to the prefab's defaults (an edit like any other).</summary>
    public static void ResetLook(Placement p, Submarine sub)
    {
        if (!p.IsEditable) { return; }
        Edit(p, sub, depth: DefaultDepth(p.Item), scaleFactor: DefaultScale(p.Item), color: DefaultColor(p.Item), rotation: 0f);
        if (p.State == State.Draft) { p.Depth = null; p.SpriteColor = null; }
    }

    /// <summary>The size a new placement starts at (the catalog's outfitting.scale default); Reset goes back to it.</summary>
    public static float DefaultScale(Identifier item)
    {
        OutfittingScaleRange range = ScaleRange(item);
        return range.Clamp(range.Default);
    }

    /// <summary>Layer depth, size, colour and rotation are the item's defaults (nothing for Reset to do; mirroring isn't reset).</summary>
    public static bool HasDefaultLook(Placement p) =>
        Math.Abs(EffectiveDepth(p) - DefaultDepth(p.Item)) <= 0.00001f &&
        Math.Abs(p.ScaleFactor - DefaultScale(p.Item)) <= 0.0001f &&
        EffectiveColor(p) == DefaultColor(p.Item) &&
        SameAngle(p.Rotation, 0f);

    /// <summary>
    /// ChangeDraft → its last applied version (Pending, Installed or PendingChange). PendingChange → Installed (drops an
    /// applied change that hasn't been carried out yet; the record mirrors the item again).
    /// </summary>
    public static void RevertChanges(Placement p, Submarine sub)
    {
        if (p.State == State.ChangeDraft && p.Baseline is Look b)
        {
            p.SubFilePosition = b.SubFilePosition;
            p.Depth = b.Depth;
            p.ScaleFactor = b.ScaleFactor;
            p.Links = b.Links ?? "";
            p.SpriteColor = b.SpriteColor;
            p.FlippedX = b.FlippedX;
            p.Rotation = b.Rotation;
            p.State = b.State;
            p.Baseline = null;
        }
        else if (p.State is State.ChangeDraft or State.PendingChange)
        {
            // a pending change (or a change without baseline, from an older save): the record follows the live item again.
            // Links too: the item doesn't have the applied-but-not-carried-out ones yet, and as Installed the record's links
            // would otherwise be carried out by OutfittingLinks.SyncLive after all.
            p.Baseline = null;
            if (p.LiveItem is { Removed: false } item)
            {
                SyncFromItem(p, item, sub);
                p.Links = OutfittingLinks.LiveLinks(p, item, sub);
                p.State = State.Installed;
            }
            else { p.State = State.Missing; }
        }
        else { return; }
        Edited(p);
        Version++;
    }

    /// <summary>Installed (or with edits, which are dropped) → RemovalDraft (part of the layout until applied).</summary>
    public static void MarkForRemoval(Placement p, Submarine sub)
    {
        if (p.State is State.ChangeDraft) { RevertChanges(p, sub); }
        if (p.State is State.PendingChange) { RevertChanges(p, sub); }
        if (p.State != State.Installed) { return; }
        p.State = State.RemovalDraft;
        Edited(p);
        Version++;
    }

    /// <summary>Why a removal can't be cancelled ("" = it can; an OutfittingText message): its refund was already used, or keeping it would break the item's limit.</summary>
    public static string CancelRemovalProblem(Placement p, Submarine sub)
    {
        if (p.Original) { return ""; } // the sub's own items: nothing was refunded, no limits
        if (p.RefundSettled) { return OutfittingText.Msg("reason.refundcounted"); }
        if (OutfittingSettings.RulesEnabled && LimitOf(p.Item, sub) is int max && CountForLimit(p.Item, sub) >= max)
        {
            return OutfittingText.Msg("reason.limitreachedfor", ("item", OutfittingText.Item(p.Item)), ("max", max));
        }
        return "";
    }

    /// <summary>RemovalDraft/PendingRemoval → Installed (unless CancelRemovalProblem says no).</summary>
    public static void CancelRemoval(Placement p, Submarine sub)
    {
        if (p.State is not (State.RemovalDraft or State.PendingRemoval) || p.Queued || CancelRemovalProblem(p, sub).Length > 0) { return; }
        p.State = State.Installed;
        Edited(p);
        Version++;
    }

    // ── removing the sub's own items (user request 2026-12-29) ────────────────

    /// <summary>
    /// Can players remove this item of the sub (one Outfitting didn't place)? It must be in the sub itself (not carried, not
    /// in a container, not already switched off or hidden), not a wire, door or docking port, not already in the change
    /// list, and either marked outfitting.removable in a catalog or allowed by the "Remove any item" campaign setting.
    /// </summary>
    public static bool CanRemoveOriginal(Item item, Submarine sub)
    {
        if (item.Removed || item.Submarine != sub || item.ParentInventory != null || item.IsHidden || IsTracked(item)) { return false; }
        if (item.GetComponent<Barotrauma.Items.Components.Wire>() != null || item.GetComponent<Barotrauma.Items.Components.Door>() != null ||
            item.GetComponent<Barotrauma.Items.Components.DockingPort>() != null) { return false; }
        if (!OutfittingSettings.RemoveAnyItem && !OutfittingDefinitions.Get(item.Prefab).Removable) { return false; }
        return !ForSub(sub).Any(p => p.Original && p.LiveItem == item);
    }

    /// <summary>Marks one of the sub's own items for removal (a Draft until applied). Null if it can't be removed.</summary>
    public static Placement? MarkOriginalForRemoval(Item item, Submarine sub)
    {
        if (!CanRemoveOriginal(item, sub)) { return null; }
        var p = new Placement
        {
            Id = nextId++,
            Item = item.Prefab.Identifier,
            SubName = sub.Info.Name,
            State = State.Draft,
            Original = true,
            LiveItem = item
        };
        SyncFromItem(p, item, sub);
        Edited(p);
        placements.Add(p);
        Version++;
        return p;
    }

    /// <summary>Switches a removed original off: contents dropped on the floor first, then the game's disabled state + our tags.</summary>
    private static void SwitchOff(Item item, int id)
    {
        if (!item.IsDisabled)
        {
            DropContents(item);
            item.SetDisabled(true);
            if (item.body != null) { item.body.Enabled = false; }
        }
        if (!item.HasTag(RemovedTag.ToIdentifier())) { item.AddTag(RemovedTag); }
        if (GetPlacementId(item) != id) { item.AddTag($"{IdTagPrefix}{id}"); }
    }

    private static void DisableOriginal(Placement p, Submarine sub)
    {
        if (p.LiveItem is not { Removed: false } item)
        {
            Forget(p);
            Version++;
            return;
        }
        SwitchOff(item, p.Id);
        p.State = State.Installed;
        Version++;
        SubContentVersion++;
        Plugin.Info($"{Plugin.LogPrefix} Removed {item.Name} (room: {item.CurrentHull?.DisplayName.Value ?? "none"}; can be restored)", Color.LightGreen);
    }

    private static void RestoreOriginal(Placement p)
    {
        if (p.LiveItem is { Removed: false } item)
        {
            item.SetDisabled(false);
            if (item.body != null) { item.body.Enabled = item.ParentInventory == null; }
            item.RemoveTag(RemovedTag.ToIdentifier());
            item.RemoveTag($"{IdTagPrefix}{p.Id}".ToIdentifier());
            Plugin.Info($"{Plugin.LogPrefix} Restored {item.Name}.", Color.LightGreen);
        }
        Forget(p);
        Version++;
        SubContentVersion++;
    }

    /// <summary>
    /// Multiplayer client: the sub's own items follow the server's records (the game doesn't sync the disabled state):
    /// removed ones are switched off, ones that are back are switched on again.
    /// </summary>
    public static void FollowRemovedOriginals(Submarine sub)
    {
        var off = new HashSet<Item>();
        foreach (Placement p in ForSub(sub))
        {
            if (!p.IsSwitchedOff || p.LiveItem is not { Removed: false } item) { continue; }
            off.Add(item);
            if (!item.IsDisabled)
            {
                item.SetDisabled(true);
                if (item.body != null) { item.body.Enabled = false; }
            }
        }
        foreach (Item item in switchedOffHere.ToList())
        {
            if (off.Contains(item)) { continue; }
            switchedOffHere.Remove(item);
            if (item.Removed || !item.IsDisabled) { continue; }
            item.SetDisabled(false);
            if (item.body != null) { item.body.Enabled = item.ParentInventory == null; }
        }
        switchedOffHere.UnionWith(off);
    }

    /// <summary>Client: the sub's items this machine switched off because the server's records said so.</summary>
    private static readonly HashSet<Item> switchedOffHere = new();

    // ── limits (outfitting.limit in the catalogs) ─────────────────────────────

    /// <summary>How many of this item a sub may have (its class's limit, else the default); null = no limit.</summary>
    public static int? LimitOf(Identifier item, Submarine sub) =>
        FindPrefab(item) is { } prefab ? OutfittingDefinitions.Get(prefab).Limits.For(OutfittingBudget.ClassOf(sub)) : null;

    /// <summary>Does this record count against limits? Everything except removals and missing items.</summary>
    private static bool CountsForLimit(Placement p) => !p.Original && p.State is not (State.RemovalDraft or State.PendingRemoval or State.Missing);

    /// <summary>The Outfitting-placed ones of this item that count against its limit.</summary>
    public static int CountForLimit(Identifier item, Submarine sub) =>
        ForSub(sub).Count(p => p.Item == item && CountsForLimit(p));

    // ── limit groups (outfitting.limitgroup, user request 2026-12-27) ────────────────────────────────────────────
    // Items in the same group count together. The group allows as many as the highest limit any of its items has on
    // this sub; each item also keeps its own limit (e.g. large shelf 1, small shelf 3: up to 3 in all, at most 1 large).
    // An item in a group without a limit of its own is held by the group's.

    /// <summary>The item's limit group, if it has one.</summary>
    public static string? LimitGroupOf(Identifier item) =>
        FindPrefab(item) is { } prefab ? OutfittingDefinitions.Get(prefab).LimitGroup : null;

    /// <summary>How many a limit group allows on this sub: the highest limit among its items (null = none of them has one).</summary>
    public static int? GroupLimitOf(string group, Submarine sub)
    {
        int? cap = null;
        foreach (Identifier member in OutfittingDefinitions.LimitGroupMembers(group))
        {
            if (LimitOf(member, sub) is int limit) { cap = Math.Max(cap ?? 0, limit); }
        }
        return cap;
    }

    /// <summary>The Outfitting-placed items of a limit group on this sub that count against its limit.</summary>
    public static int CountForGroup(string group, Submarine sub)
    {
        var members = OutfittingDefinitions.LimitGroupMembers(group);
        return ForSub(sub).Count(p => members.Contains(p.Item) && CountsForLimit(p));
    }

    /// <summary>Does anything limit this item on this sub (its own limit, or its group's)?</summary>
    public static bool IsLimited(Identifier item, Submarine sub) =>
        LimitOf(item, sub) != null || (LimitGroupOf(item) is { } group && GroupLimitOf(group, sub) != null);

    /// <summary>No more of this item can be laid out on this sub: its own limit or its group's is reached (only while the placement rules are on).</summary>
    public static bool LimitReached(Identifier item, Submarine sub)
    {
        if (!OutfittingSettings.RulesEnabled) { return false; }
        if (LimitOf(item, sub) is int max && CountForLimit(item, sub) >= max) { return true; }
        return LimitGroupOf(item) is { } group && GroupLimitOf(group, sub) is int cap && CountForGroup(group, sub) >= cap;
    }

    /// <summary>What the layout has more of than allowed (null = nothing): an item over its own limit, or a limit group over its shared one.</summary>
    public static (string What, int Count, int Max)? OverLimit(Submarine sub)
    {
        foreach (var byItem in ForSub(sub).GroupBy(p => p.Item))
        {
            if (LimitOf(byItem.Key, sub) is int max && CountForLimit(byItem.Key, sub) is int count && count > max)
            {
                return (OutfittingText.Item(byItem.Key), count, max);
            }
        }
        foreach (string group in ForSub(sub).Select(p => LimitGroupOf(p.Item)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (GroupLimitOf(group, sub) is int cap && CountForGroup(group, sub) is int count && count > cap)
            {
                var members = OutfittingDefinitions.LimitGroupMembers(group);
                var items = ForSub(sub).Where(p => members.Contains(p.Item) && CountsForLimit(p)).Select(p => p.Item).Distinct();
                return (OutfittingText.List(items.Select(OutfittingText.Item)), count, cap);
            }
        }
        return null;
    }

    /// <summary>Is this a record without an item in the sub (yet)? Draft, pending, or an edited pending placement.</summary>
    public static bool IsNotInstalledYet(Placement p) =>
        p.State is State.Draft or State.Pending || (p.State == State.ChangeDraft && p.Baseline is { State: State.Pending });

    /// <summary>
    /// Drops a record that has no item in the sub: a draft, a (possibly edited) pending placement — whose payment is
    /// refunded in full, as it was never installed — or a missing item.
    /// </summary>
    public static void Discard(Placement p, Character? recipient)
    {
        if (!(IsNotInstalledYet(p) || p.State == State.Missing) || p.Queued) { return; }
        if (p.State != State.Missing) { RefundPayment(p, recipient); }
        Forget(p);
        Version++;
    }

    public static int CountDraftChanges(Submarine sub) => ForSub(sub).Count(p => p.IsDraftChange);

    /// <summary>
    /// Is this record's item unknown to the game? Item identifiers come from the enabled content packages, so this means
    /// no enabled mod has the item: the mod it came from was switched off or removed (or renamed the item). The sub's
    /// own items never count (they exist, or they wouldn't be on the sub).
    /// </summary>
    public static bool IsUnavailable(Placement p) => !p.Original && FindPrefab(p.Item) == null;

    /// <summary>
    /// Drops records that can't be carried out because their item's mod isn't enabled: drafts, and applied placements
    /// that aren't installed yet (their payment is refunded in full), with any edits of them. An installed item whose
    /// mod is gone stays as Missing, shown as "mod missing": the game drops such items when it loads the sub, but
    /// if the mod comes back before the campaign is saved, the item is still there. Returns how many were dropped.
    /// </summary>
    public static int DropUnavailable(Submarine sub, Character? recipient)
    {
        if (IsMirror) { return 0; }
        int dropped = 0;
        foreach (Placement p in ForSub(sub).ToList())
        {
            if (p.Queued || !IsNotInstalledYet(p) || !IsUnavailable(p)) { continue; }
            RefundPayment(p, recipient);
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: '{p.Item}' taken off the change list: no enabled mod has this item.");
            Forget(p);
            dropped++;
        }
        if (dropped > 0) { Version++; }
        return dropped;
    }

    /// <summary>Throws away the whole layout: drafts are deleted, edits go back to their applied version, removal marks are undone.</summary>
    public static void DiscardDrafts(Submarine sub)
    {
        foreach (Placement p in ForSub(sub).ToList())
        {
            switch (p.State)
            {
                case State.Draft: Forget(p); break;
                case State.ChangeDraft: RevertChanges(p, sub); break;
                case State.RemovalDraft: p.State = State.Installed; break;
            }
        }
        Version++;
    }

    /// <summary>The records Apply would charge for: newly laid-out items (drafts). Edits and removals cost nothing.</summary>
    public static IEnumerable<Placement> ChargedOnApply(Submarine sub) => ForSub(sub).Where(p => p.State == State.Draft && !p.Original);

    /// <summary>
    /// What removing this (installed) item gives back: the "Refundable installs" share of what it cost (marks % and
    /// materials %, rounded down); nothing if refunds are off or it was already counted.
    /// </summary>
    public static OutfittingPayment.Amounts RefundShare(Placement p)
    {
        var a = new OutfittingPayment.Amounts();
        if (!OutfittingSettings.Refunds || p.RefundSettled) { return a; }
        a.Add(p.PaidMarks * OutfittingSettings.RefundMarksPercent / 100,
            p.PaidMaterials.Select(m => (FindPrefab(m.Item), m.Count * OutfittingSettings.RefundMaterialsPercent / 100))
                .Where(m => m.Item1 != null).Select(m => (m.Item1!, m.Item2)));
        return a;
    }

    /// <summary>
    /// What Apply takes and gives back: the new items' prices, minus what the removals in the same Apply refund
    /// (user request 2026-12-23: refund 3 steel, need 4 → pay 1; anything left over comes back as "returns").
    /// </summary>
    public static (OutfittingPayment.Amounts Pay, OutfittingPayment.Amounts Returns) ApplyAmounts(Submarine sub)
    {
        var cost = OutfittingPayment.Amounts.Of(ChargedOnApply(sub).Select(p => OutfittingBudget.PriceOf(p.Item, sub)));
        var credit = new OutfittingPayment.Amounts();
        foreach (Placement p in ForSub(sub).Where(p => p.State == State.RemovalDraft))
        {
            var share = RefundShare(p);
            credit.Add(share.Marks, share.Materials.Select(m => (m.Key, m.Value)));
        }
        return OutfittingPayment.Amounts.Net(cost, credit);
    }

    /// <summary>
    /// Locks the layout in (Apply): checks the budget (if the rules are on) and the payment, takes the marks and materials
    /// for newly laid-out items, then drafts become pending, edits of a pending placement stay pending (with the new
    /// values), edits of an installed item become a pending change, removal marks become pending removals. Carried out
    /// right away unless the campaign says "changes on departure only". Returns false (and why) if it can't be applied.
    /// </summary>
    public static bool ApplyLayout(Submarine sub, Character? payer, out string error)
    {
        // 0. queued items whose mod isn't enabled can't be installed (or priced): taken off first
        DropUnavailable(sub, payer);
        // 1. the hard blocks (only while the placement rules are on): budget, item limits
        error = "";
        if (OutfittingSettings.RulesEnabled && OutfittingBudget.Calculate(sub).Blocked)
        {
            error = OutfittingText.Msg("notice.overbudget");
            return false;
        }
        if (OutfittingSettings.RulesEnabled && OverLimit(sub) is { } over)
        {
            error = OutfittingText.Msg("notice.toomany", ("items", over.What), ("count", over.Count), ("max", over.Max));
            return false;
        }
        // 2. payment: the new items' prices minus what the removals give back; nothing changes if it can't be paid
        var (pay, returns) = ApplyAmounts(sub);
        if (!OutfittingPayment.TryPay(pay, payer, out error)) { return false; }
        foreach (Placement p in ChargedOnApply(sub))
        {
            // the full price is recorded (a later removal refunds its share of that)
            OutfittingPrice price = OutfittingBudget.PriceOf(p.Item, sub);
            p.PaidMarks = price.Marks;
            p.PaidMaterials = price.Materials.Select(m => (m.Item.Identifier, m.Count)).ToList();
        }
        // the removals' refunds were counted against the costs: settled now (and the rest given back)
        foreach (Placement p in ForSub(sub).Where(p => p.State == State.RemovalDraft))
        {
            if (RefundShare(p).IsEmpty) { continue; }
            p.RefundSettled = true;
            p.PaidMarks = 0;
            p.PaidMaterials = new();
        }
        if (!returns.IsEmpty) { OutfittingPayment.Refund(returns.Marks, returns.MaterialList(), payer); }

        // 3. the layout becomes applied (pending), and 4. is carried out now unless it waits for departure
        foreach (Placement p in ForSub(sub))
        {
            p.State = p.State switch
            {
                State.Draft => State.Pending,
                State.ChangeDraft => p.Baseline is { State: State.Pending } ? State.Pending : State.PendingChange,
                State.RemovalDraft => State.PendingRemoval,
                _ => p.State
            };
            if (p.State != State.ChangeDraft) { p.Baseline = null; }
        }
        Version++;
        if (ApplyImmediately) { ApplyChanges(sub, payer); }
        return true;
    }

    private static void RefundPayment(Placement p, Character? recipient)
    {
        if (p.PaidMarks <= 0 && p.PaidMaterials.Count == 0) { return; }
        OutfittingPayment.Refund(p.PaidMarks, p.PaidMaterials, recipient);
        p.PaidMarks = 0;
        p.PaidMaterials = new();
    }

    private static bool HasConfirmedChanges(Submarine sub) =>
        ForSub(sub).Any(p => !p.Queued && p.State is State.Pending or State.PendingChange or State.PendingRemoval);

    /// <summary>
    /// Applies applied changes that are still waiting (e.g. applied before "changes on departure only" was switched
    /// off). Safe to call repeatedly: queued records are skipped.
    /// </summary>
    public static void ApplyLeftoversIfImmediate(Submarine sub)
    {
        if (!IsMirror && ApplyImmediately && HasConfirmedChanges(sub)) { ApplyChanges(sub, recipient: null); }
    }

    // ── reconcile ─────────────────────────────────────────────────────────────

    /// <summary>Matches records of this sub against tagged items in it. Cheap enough to call a few times per second.</summary>
    public static void Reconcile(Submarine sub)
    {
        if (IsMirror || sub.Removed || sub.Info == null) { return; }
        DropUnavailable(sub, recipient: null);
        var tagged = new Dictionary<int, Item>();
        var withoutId = new List<Item>();
        var removedOriginals = new Dictionary<int, Item>();
        bool subHasItems = false;
        foreach (Item item in Item.ItemList)
        {
            if (item.Submarine == sub && !item.Removed) { subHasItems = true; }
            if (item.Removed || item.Submarine != sub) { continue; }
            if (!IsTracked(item))
            {
                if (item.HasTag(RemovedTag.ToIdentifier()) && GetPlacementId(item) is int removedId) { removedOriginals.TryAdd(removedId, item); }
                continue;
            }
            if (GetPlacementId(item) is int id && !tagged.ContainsKey(id)) { tagged[id] = item; }
            else { withoutId.Add(item); }
        }
        // Sub not (fully) loaded: don't conclude anything is missing.
        if (!subHasItems) { return; }

        bool changed = false;
        foreach (Placement p in ForSub(sub).ToList())
        {
            if (p.Original)
            {
                if (ReconcileOriginal(p, sub, removedOriginals)) { changed = true; }
                continue;
            }
            tagged.TryGetValue(p.Id, out Item? byTag);
            tagged.Remove(p.Id);
            // The item this record has is the one, whatever its tags say now. Only without one (after a save / load, or if
            // it was replaced): by its tags, else an untagged item of the same kind standing where the record's item stood;
            // if neither, it's missing.
            Item? item = p.LiveItem is { Removed: false } live && live.Submarine == sub ? live : byTag;
            if (item == null && FindUntaggedAt(p.Item, KnownItemPosition(p), sub) is { } atSpot)
            {
                item = atSpot;
                Plugin.Info($"{Plugin.LogPrefix} Outfitting: found {atSpot.Prefab.Identifier} by its position (its Outfitting tags were gone).", Color.Yellow);
            }
            if (item != null) { EnsureTags(p, item); }
            if (p.LiveItem != item) { p.LiveItem = item; changed = true; }

            if (item == null && p.State is State.PendingRemoval or State.RemovalDraft)
            {
                // it was going to be removed anyway
                Forget(p);
                changed = true;
                continue;
            }

            State newState = p.State switch
            {
                State.Draft => State.Draft,
                State.Pending => item != null ? State.Installed : State.Pending,
                State.RemovalDraft or State.PendingRemoval => p.State,
                // an edited pending placement has no item yet; an edited installed one needs its item
                State.ChangeDraft => item != null || p.Baseline is { State: State.Pending } ? p.State : State.Missing,
                State.PendingChange => item != null ? p.State : State.Missing,
                _ => item != null ? State.Installed : State.Missing
            };
            if (newState != p.State) { p.State = newState; changed = true; }

            if (item != null) { KeepAttached(p, item, sub); }
            // Records that mirror the item follow it (e.g. moved by something else); wanted looks are left alone.
            if (item != null && !p.HasWantedLook && SyncFromItem(p, item, sub)) { changed = true; }
        }

        // Tagged items without a record: adopt them (keep their id if they have one, otherwise give them one).
        foreach (var (id, item) in tagged) { Adopt(item, id, sub); changed = true; }
        foreach (Item item in withoutId) { Adopt(item, null, sub); changed = true; }
        // Switched-off originals without a record (e.g. the record was lost): adopted as removed, so they can be restored.
        foreach (var (id, item) in removedOriginals)
        {
            if (ForSub(sub).Any(p => p.Id == id || p.LiveItem == item)) { continue; }
            AdoptRemovedOriginal(item, id, sub);
            changed = true;
        }

        if (changed) { Version++; }
    }

    /// <summary>Where the record's item should be standing, if that's known (records that mirror their item, or an edit's applied version).</summary>
    private static Vector2? KnownItemPosition(Placement p) => p.State switch
    {
        State.Installed or State.RemovalDraft or State.PendingRemoval or State.Missing => p.SubFilePosition,
        State.ChangeDraft when p.Baseline is { State: State.Installed } b => b.SubFilePosition,
        _ => null
    };

    /// <summary>An item of this kind in the sub, at that sub-file position (within 2 units), that no record has.</summary>
    private static Item? FindUntaggedAt(Identifier identifier, Vector2? subFilePosition, Submarine sub)
    {
        if (subFilePosition is not Vector2 at) { return null; }
        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine != sub || item.Prefab.Identifier != identifier || item.ParentInventory != null) { continue; }
            if (IsTracked(item) || item.HasTag(RemovedTag.ToIdentifier())) { continue; }
            if (Vector2.DistanceSquared(item.Position - sub.HiddenSubPosition, at) > 4f) { continue; }
            if (placements.Any(q => q.LiveItem == item)) { continue; }
            return item;
        }
        return null;
    }

    /// <summary>Gives a placed record's item its tags back (null if there's no such item, or it belongs to another record).</summary>
    /// <summary>
    /// Puts the record's tags back on its item if something removed them (another mod's status effects can replace an
    /// item's tags, e.g. Hungry Europans' fridge). The tags only matter for finding the item again after a save / load.
    /// </summary>
    private static void EnsureTags(Placement p, Item item)
    {
        if (GetPlacementId(item) is int other && other != p.Id) { return; }
        if (!IsTracked(item)) { item.AddTag(PlacedTag); }
        if (GetPlacementId(item) == null) { item.AddTag($"{IdTagPrefix}{p.Id}"); }
    }

    /// <summary>
    /// A record of one of the sub's own items: finds the item (the one it has, else by its tags, else by kind and position),
    /// keeps a removed one switched off, and drops records whose item is gone (or marks a removed one Missing).
    /// </summary>
    private static bool ReconcileOriginal(Placement p, Submarine sub, Dictionary<int, Item> removedOriginals)
    {
        Item? item =
            p.LiveItem is { Removed: false } live && live.Submarine == sub ? live :
            removedOriginals.TryGetValue(p.Id, out Item? byTag) ? byTag :
            FindOriginalAt(p, sub);
        bool changed = false;
        if (p.LiveItem != item) { p.LiveItem = item; changed = true; }
        if (item == null)
        {
            if (p.State is State.Installed) { p.State = State.Missing; return true; }
            if (p.State is State.Missing) { return changed; }
            Forget(p); // marked or being restored, and gone: nothing left to do
            return true;
        }
        if (p.State == State.Missing) { p.State = State.Installed; changed = true; }
        if (p.IsSwitchedOff) { SwitchOff(item, p.Id); }
        return changed;
    }

    /// <summary>The sub's own item a record stands for, found by kind and position (after a save/load, before it was switched off).</summary>
    private static Item? FindOriginalAt(Placement p, Submarine sub)
    {
        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine != sub || item.Prefab.Identifier != p.Item || item.ParentInventory != null || IsTracked(item)) { continue; }
            if (Vector2.DistanceSquared(item.Position - sub.HiddenSubPosition, p.SubFilePosition) > 4f) { continue; }
            if (placements.Any(q => q != p && q.LiveItem == item)) { continue; }
            return item;
        }
        return null;
    }

    private static void AdoptRemovedOriginal(Item item, int id, Submarine sub)
    {
        nextId = Math.Max(nextId, id + 1);
        var p = new Placement
        {
            Id = id,
            Item = item.Prefab.Identifier,
            SubName = sub.Info.Name,
            State = State.Installed,
            Original = true,
            Adopted = true,
            LiveItem = item
        };
        SyncFromItem(p, item, sub);
        placements.Add(p);
        Plugin.Info($"{Plugin.LogPrefix} Outfitting: adopted a removed {item.Prefab.Identifier} without a record (can be restored).", Color.Yellow);
    }

    /// <summary>Copies position / depth / size from the item into the record. Returns whether anything changed.</summary>
    private static bool SyncFromItem(Placement p, Item item, Submarine sub)
    {
        bool changed = false;
        Vector2 filePos = item.Position - sub.HiddenSubPosition;
        if (Vector2.DistanceSquared(filePos, p.SubFilePosition) > 0.01f) { p.SubFilePosition = filePos; changed = true; }
        float depth = item.SpriteDepth;
        if (p.Depth is not float d || Math.Abs(d - depth) > 0.00001f) { p.Depth = depth; changed = true; }
        float factor = item.Scale / item.Prefab.Scale;
        if (Math.Abs(factor - p.ScaleFactor) > 0.0001f) { p.ScaleFactor = factor; changed = true; }
        if (IsColorable(p.Item) && EffectiveColor(p) != item.SpriteColor) { p.SpriteColor = item.SpriteColor; changed = true; }
        if (item.FlippedX != p.FlippedX) { p.FlippedX = item.FlippedX; changed = true; }
        if (CanRotate(p.Item) && !SameAngle(item.Rotation, p.Rotation)) { p.Rotation = item.Rotation; changed = true; }
        return changed;
    }

    private static void Adopt(Item item, int? existingId, Submarine sub)
    {
        int id = existingId ?? nextId++;
        if (existingId == null) { item.AddTag($"{IdTagPrefix}{id}"); }
        nextId = Math.Max(nextId, id + 1);
        var p = new Placement
        {
            Id = id,
            Item = item.Prefab.Identifier,
            SubName = sub.Info.Name,
            State = State.Installed,
            Adopted = true,
            LiveItem = item
        };
        SyncFromItem(p, item, sub);
        p.Links = OutfittingLinks.LiveLinks(p, item, sub); // whatever links it has stay (SyncLive would drop ones the record doesn't list)
        placements.Add(p);
        Plugin.Info($"{Plugin.LogPrefix} Outfitting: adopted untracked tagged item {item.Prefab.Identifier}.", Color.Yellow);
    }

    // ── apply (install + change + remove) ─────────────────────────────────────

    public static void OnRoundStarted(GameSession gameSession)
    {
        if (IsMirror) { return; }
        OutfittingDefinitions.Refresh();
        if (Submarine.MainSub is not { } sub) { return; }
        Reconcile(sub);
        OutfittingLinks.SyncLive(sub);
        bool departed = Level.Loaded is not { Type: LevelData.LevelType.Outpost };
        if (departed) { OutfittingPayment.DeliverPending(sub); } // refunds that didn't fit in an inventory
        if (!departed && !ApplyImmediately) { return; } // apply on departure, not while docked
        if (!HasConfirmedChanges(sub)) { return; }

        Plugin.Info($"{Plugin.LogPrefix} Round started: applying Outfitting changes.", Color.LightGreen);
        ApplyChanges(sub, recipient: null);
    }

    /// <summary>
    /// Spawns applied placements, carries out applied edits and removes items whose removal was applied. Drafts are never
    /// touched. recipient: who gets refunded materials (null: delivered to the sub on departure).
    /// </summary>
    public static void ApplyChanges(Submarine sub, Character? recipient)
    {
        if (IsMirror) { return; }
        if (Entity.Spawner == null)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: no entity spawner (not in a round?).");
            return;
        }
        DropUnavailable(sub, recipient);

        foreach (Placement p in ForSub(sub).ToList())
        {
            switch (p.State)
            {
                case State.Pending when p.Original:
                    DisableOriginal(p, sub);
                    break;
                case State.PendingRemoval when p.Original:
                    RestoreOriginal(p);
                    break;
                case State.Pending:
                    Install(p, sub);
                    break;
                case State.PendingChange:
                    ApplyEdit(p, sub);
                    break;
                case State.PendingRemoval:
                    Remove(p, recipient);
                    break;
            }
        }
    }

    /// <summary>
    /// Gives the item the record's size, layer depth and position. Size first: scaling keeps the item's top-left corner,
    /// so the item is moved to the wanted centre afterwards. Also used by multiplayer clients to match the server.
    /// </summary>
    public static void ApplyLook(Item item, Vector2 subFilePosition, float? depth, float scaleFactor, Color? color, bool flippedX, float rotation, Submarine sub)
    {
        // an item someone carries or put in a container (e.g. an attachable fixture a player detached) is left where it is
        if (item.ParentInventory != null) { return; }
        // mirrored in place (not across the sub), only items the game lets you flip (the game turns the rotation the other way)
        if (item.FlippedX != flippedX && CanFlip(item.Prefab.Identifier)) { item.FlipX(relativeToSub: false); }
        // rotated after mirroring, so the record's rotation is what the item ends up with; contents and lights follow,
        // as the sub editor does it
        if (CanRotate(item.Prefab.Identifier) && item.body == null && !SameAngle(item.Rotation, rotation))
        {
            item.Rotation = rotation;
            item.SetContainedItemPositions();
            foreach (var light in item.GetComponents<Barotrauma.Items.Components.LightComponent>()) { light.SetLightSourceTransform(); }
        }
        // colour only for colourable items (anything else keeps whatever the game gave it)
        if (IsColorable(item.Prefab.Identifier) && (color ?? item.Prefab.SpriteColor) is var c && item.SpriteColor != c) { item.SpriteColor = c; }
        float scale = item.Prefab.Scale * scaleFactor;
        if (Math.Abs(item.Scale - scale) > 0.0001f) { item.Scale = scale; }
        if (depth is float d && Math.Abs(item.SpriteDepth - d) > 0.00001f) { item.SpriteDepth = d; }
        Vector2 delta = subFilePosition + sub.HiddenSubPosition - item.Position;
        if (delta.LengthSquared() > 0.0001f) { item.Move(delta); }
        // an attached item keeps its physics body aside (disabled): keep it with the item, so a later detach drops it here
        if (item.body == null && item.GetComponent<Barotrauma.Items.Components.Holdable>() is { Attached: true, Body: { } stored })
        {
            stored.SetTransformIgnoreContacts(item.SimPosition, 0f);
        }
        item.FindHull();
    }

    /// <summary>
    /// Items the game lets players attach to walls (a Holdable with attachable="true", e.g. Hungry Europans' kitchen counters
    /// or Neurotrauma's operating table) spawn loose and would fall to the floor. They're attached where they're placed, as
    /// the sub editor does, and can't be detached while Outfitting manages them (user request 2026-12-29: a detached one,
    /// or one some mod swaps for a fresh copy on detaching, would drop out of the change list); see LockAttachment.
    /// </summary>
    private static void AttachToWall(Item item)
    {
        if (item.GetComponent<Barotrauma.Items.Components.Holdable>() is not { Attachable: true } holdable || holdable.Attached) { return; }
        // attaching such an item swaps in another one (the game's attach-as items), which Outfitting wouldn't be tracking
        if (!holdable.AttachAsIdentifier.IsEmpty) { return; }
        holdable.AttachToWall();
#if SERVER
        // clients attach their copy when they get this (the game's own attach message)
        if (GameMain.Server != null) { item.CreateServerEvent(holdable); }
#endif
        LockAttachment(item);
    }

    /// <summary>
    /// An attached item Outfitting manages can't be detached (the game's own switch for that, Holdable.TemporarilyDisableDetaching;
    /// not saved, so it's set again every reconcile, and on clients after every sync). Move or remove it in the window instead.
    /// </summary>
    public static void LockAttachment(Item item)
    {
        if (item.GetComponent<Barotrauma.Items.Components.Holdable>() is { Attachable: true, Attached: true, TemporarilyDisableDetaching: false } holdable)
        {
            holdable.TemporarilyDisableDetaching = true;
        }
    }

    /// <summary>
    /// An installed attachable item that came loose (placed before 1.2.4, when Outfitting didn't attach them yet) is
    /// attached again where its record says (not while someone carries it).
    /// </summary>
    private static void KeepAttached(Placement p, Item item, Submarine sub)
    {
        if (p.State == State.Installed && item.ParentInventory == null &&
            item.GetComponent<Barotrauma.Items.Components.Holdable>() is { Attachable: true, Attached: false } holdable && holdable.AttachAsIdentifier.IsEmpty)
        {
            AttachToWall(item);
            ApplyLook(item, p, sub);
        }
        LockAttachment(item);
    }

    private static void ApplyLook(Item item, Placement p, Submarine sub) => ApplyLook(item, p.SubFilePosition, p.Depth, p.ScaleFactor, p.SpriteColor, p.FlippedX, p.Rotation, sub);

    private static void Install(Placement p, Submarine sub)
    {
        if (FindPrefab(p.Item) is not { } prefab)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: item prefab '{p.Item}' not found, skipped.");
            return;
        }
        if (p.Queued) { return; }
        p.Queued = true;
        // State stays Pending until the item actually exists.
        Entity.Spawner.AddItemToSpawnQueue(prefab, ToLocal(p, sub), sub, onSpawned: item =>
        {
            p.Queued = false;
            item.AddTag(PlacedTag);
            item.AddTag($"{IdTagPrefix}{p.Id}");
            // attached before the look: attaching undoes a mirror the item's body had, ApplyLook then mirrors it as wanted
            AttachToWall(item);
            ApplyLook(item, p, sub);
            p.LiveItem = item;
            p.State = State.Installed;
            OutfittingLinks.SyncLive(sub);
            Version++;
            SubContentVersion++;
            Plugin.Info($"{Plugin.LogPrefix} Installed {item.Name} (room: {item.CurrentHull?.DisplayName.Value ?? "none"})", Color.LightGreen);
        });
    }

    private static void ApplyEdit(Placement p, Submarine sub)
    {
        if (p.LiveItem is not { Removed: false } item)
        {
            p.State = State.Missing;
            Version++;
            return;
        }
        ApplyLook(item, p, sub);
        p.State = State.Installed;
        OutfittingLinks.SyncLive(sub);
        Version++;
        SubContentVersion++;
        Plugin.Info($"{Plugin.LogPrefix} Changed {item.Name} (room: {item.CurrentHull?.DisplayName.Value ?? "none"})", Color.LightGreen);
    }

    private static void Remove(Placement p, Character? recipient)
    {
        if (p.LiveItem is not { Removed: false } item)
        {
            Forget(p);
            Version++;
            return;
        }
        if (p.Queued) { return; }
        p.Queued = true;
        DropContents(item);
        Entity.Spawner.AddItemToRemoveQueue(item, onRemoved: _ =>
        {
            // refunds are normally settled at Apply (ApplyAmounts); this is for removals applied before that (older saves)
            var share = RefundShare(p);
            if (!share.IsEmpty) { OutfittingPayment.Refund(share.Marks, share.MaterialList(), recipient); }
            Forget(p);
            Version++;
            SubContentVersion++;
            Plugin.Info($"{Plugin.LogPrefix} Removed {item.Name}.", Color.LightGreen);
        });
    }

    /// <summary>Don't destroy (or lock away) what's stored inside: the contents are dropped on the floor.</summary>
    private static void DropContents(Item item)
    {
        if (item.OwnInventory == null) { return; }
        foreach (Item contained in item.OwnInventory.AllItemsMod.ToList())
        {
            contained.Drop(dropper: null);
        }
    }

    // ── multiplayer mirror (clients) ──────────────────────────────────────────

    /// <summary>Client: replaces the mirror with the server's records (keepLocal: records with an edit of ours in flight).</summary>
    public static void ReplaceFromServer(IEnumerable<Placement> records, Func<int, bool> keepLocalLook)
    {
        var local = placements.ToDictionary(p => p.Id);
        placements.Clear();
        bool contentChanged = false;
        foreach (Placement p in records)
        {
            if (local.TryGetValue(p.Id, out var mine))
            {
                if (keepLocalLook(p.Id) && mine.IsEditable && p.IsEditable)
                {
                    // our edit hasn't reached the server yet: keep what it did (look, and ChangeDraft + baseline)
                    p.SubFilePosition = mine.SubFilePosition;
                    p.Depth = mine.Depth;
                    p.ScaleFactor = mine.ScaleFactor;
                    p.SpriteColor = mine.SpriteColor;
                    p.FlippedX = mine.FlippedX;
                    p.Rotation = mine.Rotation;
                    p.State = mine.State;
                    // links come from the server (they're requests, never local edits)
                    p.Baseline = mine.Baseline is Look mb ? mb with { Links = p.Baseline?.Links ?? p.Links } : null;
                }
                if (mine.State != p.State || mine.LiveItem != p.LiveItem) { contentChanged = true; }
            }
            else if (p.LiveItem != null) { contentChanged = true; }
            placements.Add(p);
        }
        if (local.Keys.Except(placements.Select(p => p.Id)).Any()) { contentChanged = true; }
        Version++;
        if (contentChanged) { SubContentVersion++; }
    }

    // ── save / load (campaign save) ───────────────────────────────────────────

    public static void OnCampaignLoad(CampaignMode mode, Option<XElement> loadElement, CampaignSettings settings)
    {
        placements.Clear();
        nextId = 1;
        Version++;
        OutfittingPayment.ClearPending();
        OutfittingSettings.Load(null); // defaults unless the save has settings
        if (IsMirror) { return; }       // multiplayer client: the server sends everything
        if (!loadElement.TryUnwrap(out XElement? campaignElement)) { return; } // new campaign

        XElement? root = campaignElement.Element(SaveElementName);
        if (root == null) { return; }
        OutfittingSettings.Load(root);
        OutfittingPayment.LoadPending(root);

        nextId = root.GetAttributeInt("nextid", 1);
        foreach (XElement e in root.Elements("Placement"))
        {
            if (!Enum.TryParse(e.GetAttributeString("state", nameof(State.Draft)), out State state)) { state = State.Draft; }
            float depth = e.GetAttributeFloat("depth", float.NaN);
            placements.Add(new Placement
            {
                Id = e.GetAttributeInt("id", 0),
                Item = e.GetAttributeIdentifier("item", Identifier.Empty),
                SubName = e.GetAttributeString("sub", ""),
                SubFilePosition = e.GetAttributeVector2("pos", Vector2.Zero),
                Depth = float.IsNaN(depth) ? null : depth,
                ScaleFactor = e.GetAttributeFloat("scale", 1f),
                Links = e.GetAttributeString("links", ""),
                SpriteColor = e.Attribute("color") != null ? e.GetAttributeColor("color", Color.White) : null,
                FlippedX = e.GetAttributeBool("flippedx", false),
                Rotation = e.GetAttributeFloat("rotation", 0f),
                State = state,
                Adopted = e.GetAttributeBool("adopted", false),
                Original = e.GetAttributeBool("original", false),
                Baseline = LoadBaseline(e),
                PaidMarks = e.GetAttributeInt("paidmarks", 0),
                PaidMaterials = OutfittingPayment.ParseItemList(e.GetAttributeString("paidmaterials", "")),
                RefundSettled = e.GetAttributeBool("refundsettled", false)
            });
        }
        Plugin.Info($"{Plugin.LogPrefix} Outfitting: loaded {placements.Count} placement record(s).", Color.LightBlue);
    }

    private static Look? LoadBaseline(XElement e)
    {
        if (e.Attribute("basestate") == null || !Enum.TryParse(e.GetAttributeString("basestate", ""), out State state)) { return null; }
        float depth = e.GetAttributeFloat("basedepth", float.NaN);
        return new Look(e.GetAttributeVector2("basepos", Vector2.Zero), float.IsNaN(depth) ? null : depth, e.GetAttributeFloat("basescale", 1f), state,
            e.GetAttributeString("baselinks", ""),
            e.Attribute("basecolor") != null ? e.GetAttributeColor("basecolor", Color.White) : null,
            e.GetAttributeBool("baseflippedx", false),
            e.GetAttributeFloat("baserotation", 0f));
    }

    public static void OnCampaignSave(CampaignMode mode, XElement campaignElement)
    {
        if (IsMirror) { return; }
        // No Reconcile here on purpose: saves can happen while the sub's entities are being (un)loaded, which would
        // wrongly mark everything Missing. States are kept current by spawning, the window and round start instead.

        var root = new XElement(SaveElementName, new XAttribute("nextid", nextId));
        root.Add(OutfittingSettings.Save());
        OutfittingPayment.SavePending(root);
        foreach (Placement p in placements)
        {
            var e = new XElement("Placement",
                new XAttribute("id", p.Id),
                new XAttribute("item", p.Item.Value),
                new XAttribute("sub", p.SubName),
                new XAttribute("pos", XMLExtensions.Vector2ToString(p.SubFilePosition)),
                new XAttribute("scale", p.ScaleFactor.ToString("G", CultureInfo.InvariantCulture)),
                new XAttribute("state", p.State.ToString()),
                new XAttribute("adopted", p.Adopted));
            if (p.Baseline is Look b)
            {
                e.Add(new XAttribute("basepos", XMLExtensions.Vector2ToString(b.SubFilePosition)),
                    new XAttribute("basescale", b.ScaleFactor.ToString("G", CultureInfo.InvariantCulture)),
                    new XAttribute("basestate", b.State.ToString()));
                if (!string.IsNullOrEmpty(b.Links)) { e.Add(new XAttribute("baselinks", b.Links)); }
                if (b.SpriteColor is Color bc) { e.Add(new XAttribute("basecolor", bc.ToStringHex())); }
                if (b.FlippedX) { e.Add(new XAttribute("baseflippedx", true)); }
                if (b.Rotation != 0f) { e.Add(new XAttribute("baserotation", b.Rotation.ToString("G", CultureInfo.InvariantCulture))); }
                if (b.Depth is float bd) { e.Add(new XAttribute("basedepth", bd.ToString("G", CultureInfo.InvariantCulture))); }
            }
            if (p.Links.Length > 0) { e.Add(new XAttribute("links", p.Links)); }
            if (p.SpriteColor is Color color) { e.Add(new XAttribute("color", color.ToStringHex())); }
            if (p.FlippedX) { e.Add(new XAttribute("flippedx", true)); }
            if (p.Rotation != 0f) { e.Add(new XAttribute("rotation", p.Rotation.ToString("G", CultureInfo.InvariantCulture))); }
            if (p.Depth is float depth) { e.Add(new XAttribute("depth", depth.ToString("G", CultureInfo.InvariantCulture))); }
            if (p.PaidMarks > 0) { e.Add(new XAttribute("paidmarks", p.PaidMarks)); }
            if (p.PaidMaterials.Count > 0) { e.Add(new XAttribute("paidmaterials", OutfittingPayment.FormatItemList(p.PaidMaterials))); }
            if (p.RefundSettled) { e.Add(new XAttribute("refundsettled", true)); }
            if (p.Original) { e.Add(new XAttribute("original", true)); }
            root.Add(e);
        }
        campaignElement.Add(root);
    }
}
