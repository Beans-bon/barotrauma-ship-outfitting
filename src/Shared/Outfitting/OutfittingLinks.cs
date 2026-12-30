using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Placement = ShipOutfitting.Outfitting.OutfittingLedger.Placement;
using State = ShipOutfitting.Outfitting.OutfittingLedger.State;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Linking placed items to other items (M10, user decisions 2026-12-26), the way the sub editor links them (oxygen
/// generator ↔ vents, fabricator / deconstructor ↔ cabinets). Not wiring.
///
/// What can link: a placed item the game marks linkable="true" (a catalog can say otherwise with outfitting.linkable),
/// to the items the game allows (MapEntityPrefab.IsLinkAllowed: the item's allowedlinks and tags, both ways). Turrets
/// and loaders work too if a catalog makes them placeable. Never: items that link themselves (a Vent component with
/// LinkWithOtherVentsIdOrTag: suit lockers and tank shelves to oxygen generators). The game redoes their links at every
/// round start and drops manual ones; we only do their automatic linking at once when one is installed mid-round.
/// outfitting.linkmax caps an item's links; one at its cap isn't offered any more.
///
/// Only links that involve an Outfitting-placed item are ever changed: the sub's own links stay as they are.
///
/// Storage: each link is stored once, on one record's wanted look (Placement.Links: keys, ';'-separated): the record
/// with the higher id when both ends are placed, otherwise the placed end. Keys: "p:&lt;record id&gt;" for placed items,
/// "i:&lt;identifier&gt;@&lt;x&gt;,&lt;y&gt;" (sub-file position) for the sub's own items. Links follow the change list like position
/// and size: a link change is an edit (ChangeDraft), Apply locks it in, the change is carried out with the others, Revert
/// undoes it. The items' links themselves are saved by the game with the sub. When an item is removed, the game clears
/// its links on both sides; records pointing at a removed record forget it (OutfittingLedger.PruneLinksTo).
///
/// Multiplayer: the game doesn't send link changes made during a round, so clients make their items' links match the
/// records after every sync (SyncLive), as they do with looks.
///
/// A placed storage item linked to a machine also gets the game's "display side by side when linked" (UpdateSideBySide).
/// </summary>
internal static class OutfittingLinks
{
    public const string PlacedPrefix = "p:";
    public const string ItemPrefix = "i:";
    /// <summary>How far (sub-file units) a sub item may be from the position in its key and still match.</summary>
    private const float MatchDistance = 4f;

    // ── link sets ('; '-separated keys, sorted, so equal sets are equal strings) ──

    public static IReadOnlyList<string> Parse(string? links) =>
        string.IsNullOrEmpty(links) ? Array.Empty<string>() : links.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string Format(IEnumerable<string> keys) => string.Join(";", keys.Distinct().OrderBy(k => k, StringComparer.Ordinal));

    public static bool Contains(string? links, string key) => Parse(links).Contains(key);

    public static string Toggle(string links, string key)
    {
        var set = Parse(links).ToList();
        if (!set.Remove(key)) { set.Add(key); }
        return Format(set);
    }

    public static string Without(string links, string key) => Format(Parse(links).Where(k => k != key));

    // ── keys ──────────────────────────────────────────────────────────────────

    public static string KeyOf(Placement p) => PlacedPrefix + p.Id.ToString(CultureInfo.InvariantCulture);

    public static string KeyOf(Item item, Submarine sub)
    {
        if (OutfittingLedger.IsTracked(item) && OutfittingLedger.GetPlacementId(item) is int id) { return PlacedPrefix + id.ToString(CultureInfo.InvariantCulture); }
        Vector2 file = item.Position - sub.HiddenSubPosition;
        return FormattableString.Invariant($"{ItemPrefix}{item.Prefab.Identifier.Value}@{(int)MathF.Round(file.X)},{(int)MathF.Round(file.Y)}");
    }

    public static int? PlacementIdOf(string key) =>
        key.StartsWith(PlacedPrefix, StringComparison.Ordinal) &&
        int.TryParse(key.AsSpan(PlacedPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ? id : null;

    private static bool TryParseItemKey(string key, out Identifier identifier, out Vector2 file)
    {
        identifier = Identifier.Empty;
        file = Vector2.Zero;
        if (!key.StartsWith(ItemPrefix, StringComparison.Ordinal)) { return false; }
        int at = key.LastIndexOf('@');
        if (at <= ItemPrefix.Length) { return false; }
        string[] xy = key[(at + 1)..].Split(',');
        if (xy.Length != 2 ||
            !float.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)) { return false; }
        identifier = key[ItemPrefix.Length..at].ToIdentifier();
        file = new Vector2(x, y);
        return true;
    }

    /// <summary>The live item a key stands for: a record's item, or the sub item of that kind at that spot (null = none).</summary>
    public static Item? Resolve(string key, Submarine sub)
    {
        if (PlacementIdOf(key) is int id) { return OutfittingLedger.Find(id)?.LiveItem is { Removed: false } live ? live : null; }
        if (!TryParseItemKey(key, out Identifier identifier, out Vector2 file)) { return null; }
        Item? best = null;
        float bestDistance = MatchDistance * MatchDistance;
        foreach (Item item in sub.GetItems(alsoFromConnectedSubs: false))
        {
            if (item.Removed || item.Prefab.Identifier != identifier || OutfittingLedger.IsTracked(item)) { continue; }
            float d = Vector2.DistanceSquared(item.Position - sub.HiddenSubPosition, file);
            if (d <= bestDistance) { best = item; bestDistance = d; }
        }
        return best;
    }

    // ── rules ─────────────────────────────────────────────────────────────────

    private static readonly Dictionary<ItemPrefab, Identifier[]> autoLinkCache = new();

    /// <summary>What an item links itself to (its Vent's LinkWithOtherVentsIdOrTag: ids or tags); empty = nothing.</summary>
    public static Identifier[] AutoLinkTargets(ItemPrefab prefab)
    {
        if (autoLinkCache.TryGetValue(prefab, out var cached)) { return cached; }
        string value = "";
        foreach (var element in prefab.ConfigElement.Elements())
        {
            if (!element.Name.LocalName.Equals(nameof(Vent), StringComparison.OrdinalIgnoreCase)) { continue; }
            value = element.GetAttributeString("linkwithotherventsidortag", "");
            if (value.Length > 0) { break; }
        }
        var targets = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToIdentifier()).ToArray();
        autoLinkCache[prefab] = targets;
        return targets;
    }

    /// <summary>The game links it itself (suit lockers, tank shelves, intake vents): left out of manual linking.</summary>
    public static bool IsAutoLinked(ItemPrefab prefab) => AutoLinkTargets(prefab).Length > 0;

    /// <summary>Can a placed one get links in the window? The catalog's outfitting.linkable, else the game's linkable.</summary>
    public static bool CanLink(ItemPrefab prefab) => !IsAutoLinked(prefab) && (OutfittingDefinitions.Get(prefab).Linkable ?? prefab.Linkable);

    /// <summary>The game allows linking these two (either one's allowedlinks names the other or one of its tags).</summary>
    public static bool PairAllowed(ItemPrefab a, ItemPrefab b) => !IsAutoLinked(a) && !IsAutoLinked(b) && a.IsLinkAllowed(b);

    public static int? MaxLinks(ItemPrefab prefab) => OutfittingDefinitions.Get(prefab).LinkMax;

    private static bool IsGone(Placement p) => p.State is State.RemovalDraft or State.PendingRemoval or State.Missing;

    // ── links as the layout has them ──────────────────────────────────────────

    public enum LinkState { Applied, Adding, Removing }

    /// <summary>One link of a record: the other end's key, whether it's applied / added / removed in the layout, and which record stores it.</summary>
    public readonly record struct Partner(string Key, LinkState State, Placement Owner);

    /// <summary>The links Apply has locked in for a record: none for a draft, a ChangeDraft's baseline, else its own.</summary>
    public static string AppliedLinks(Placement p) => p.State switch
    {
        State.Draft => "",
        State.ChangeDraft => p.Baseline?.Links ?? "",
        _ => p.Links
    };

    private static LinkState StateOf(Placement owner, string key)
    {
        bool wanted = !IsGone(owner) && Contains(owner.Links, key);
        bool applied = Contains(AppliedLinks(owner), key);
        return wanted && applied ? LinkState.Applied : wanted ? LinkState.Adding : LinkState.Removing;
    }

    /// <summary>Every link that involves this record, stored on it or on another record.</summary>
    public static List<Partner> PartnersOf(Placement p, Submarine sub)
    {
        var list = new List<Partner>();
        foreach (string key in Parse(p.Links).Union(Parse(AppliedLinks(p))))
        {
            list.Add(new Partner(key, StateOf(p, key), p));
        }
        string self = KeyOf(p);
        foreach (Placement q in OutfittingLedger.PlacedFor(sub))
        {
            if (q == p || !(Contains(q.Links, self) || Contains(AppliedLinks(q), self))) { continue; }
            list.Add(new Partner(KeyOf(q), StateOf(q, self), q));
        }
        return list;
    }

    /// <summary>How many links an item has in the layout (for outfitting.linkmax): records' links + the sub's own links between unplaced items.</summary>
    private static int CountLinks(string key, Item? item, Submarine sub)
    {
        int count = 0;
        foreach (Placement q in OutfittingLedger.PlacedFor(sub))
        {
            if (IsGone(q)) { continue; }
            if (KeyOf(q) == key) { count += Parse(q.Links).Count; }
            else if (Contains(q.Links, key)) { count++; }
        }
        if (PlacementIdOf(key) == null && item != null)
        {
            count += item.linkedTo.OfType<Item>().Count(o => !o.Removed && !OutfittingLedger.IsTracked(o) && PairAllowed(item.Prefab, o.Prefab));
        }
        return count;
    }

    /// <summary>Something a record can link to (or is linked to): a placed record (maybe without an item yet) or a sub item.</summary>
    public readonly record struct Target(string Key, Item? Item, Placement? Record, bool Linked);

    /// <summary>
    /// What this record can link to (and what it's linked to) on its sub: items the game allows it to link with, minus
    /// items marked for removal and items at their outfitting.linkmax. Empty when it can't link at all.
    /// </summary>
    public static List<Target> TargetsFor(Placement p, Submarine sub)
    {
        var result = new List<Target>();
        if (IsGone(p) || OutfittingLedger.FindPrefab(p.Item) is not { } prefab || !CanLink(prefab)) { return result; }

        var linked = PartnersOf(p, sub).Where(l => l.State != LinkState.Removing).Select(l => l.Key).ToHashSet();
        bool full = MaxLinks(prefab) is int max && linked.Count >= max;
        var seen = new HashSet<string> { KeyOf(p) };

        bool Offer(string key, ItemPrefab other, Item? item)
        {
            if (linked.Contains(key)) { return true; }
            if (full) { return false; }
            return MaxLinks(other) is not int otherMax || CountLinks(key, item, sub) < otherMax;
        }

        foreach (Placement q in OutfittingLedger.PlacedFor(sub))
        {
            if (q == p || IsGone(q) || OutfittingLedger.FindPrefab(q.Item) is not { } other || !PairAllowed(prefab, other)) { continue; }
            string key = KeyOf(q);
            seen.Add(key);
            Item? item = q.LiveItem is { Removed: false } live ? live : null;
            if (Offer(key, other, item)) { result.Add(new Target(key, item, q, linked.Contains(key))); }
        }
        foreach (Item item in sub.GetItems(alsoFromConnectedSubs: false))
        {
            if (item.Removed || item.ParentInventory != null || item.IsHidden || OutfittingLedger.IsTracked(item)) { continue; }
            if (!PairAllowed(prefab, item.Prefab)) { continue; }
            string key = KeyOf(item, sub);
            if (!seen.Add(key)) { continue; }
            if (Offer(key, item.Prefab, item)) { result.Add(new Target(key, item, null, linked.Contains(key))); }
        }
        return result;
    }

    // ── the sub's items ───────────────────────────────────────────────────────

    /// <summary>The links that are carried out on the item right now (null = leave its links alone for now).</summary>
    private static string? CarriedOutLinks(Placement p) => p.State switch
    {
        State.Installed or State.RemovalDraft or State.PendingRemoval => p.Links,
        State.ChangeDraft when p.Baseline is { State: State.Installed } b => b.Links,
        _ => null // drafts and pending placements have no item; a pending change carries out its links when it's done
    };

    public static void Link(Item a, Item b)
    {
        if (!a.linkedTo.Contains(b)) { a.linkedTo.Add(b); }
        if (!b.linkedTo.Contains(a)) { b.linkedTo.Add(a); }
    }

    public static void Unlink(Item a, Item b)
    {
        a.linkedTo.Remove(b);
        b.linkedTo.Remove(a);
    }

    /// <summary>
    /// Makes the sub's items carry the links of the records (both ways): links a record stores are added, links it manages
    /// but doesn't store any more are removed. Also does the game's automatic links (suit lockers ↔ oxygen generators) for
    /// placed items at once, which the game itself only does when the sub loads. Safe to call repeatedly: the owner (single
    /// player, server) after installing / changing items and at round start, clients after every sync.
    /// </summary>
    public static void SyncLive(Submarine sub)
    {
        if (sub.Removed || sub.Info == null) { return; }
        var records = OutfittingLedger.PlacedFor(sub).Where(p => p.LiveItem is { Removed: false }).ToList();
        if (records.Count == 0) { return; }

        var items = sub.GetItems(alsoFromConnectedSubs: true);
        var selfLinkers = items.Where(i => !i.Removed && IsAutoLinked(i.Prefab)).ToList();

        foreach (Placement p in records)
        {
            Item item = p.LiveItem!;
            if (CarriedOutLinks(p) is string carriedOut)
            {
                var wanted = Parse(carriedOut).Select(k => Resolve(k, sub)).OfType<Item>().Where(i => i != item).ToHashSet();
                foreach (Item other in item.linkedTo.OfType<Item>().ToList())
                {
                    if (!wanted.Contains(other) && Manages(p, item, other)) { Unlink(item, other); }
                }
                foreach (Item other in wanted) { Link(item, other); }
            }

            // the game's automatic links, now instead of at the next round start
            if (AutoLinkTargets(item.Prefab) is { Length: > 0 } targets)
            {
                foreach (Item other in items)
                {
                    if (other != item && !other.Removed && other.HasIdentifierOrTags(targets)) { Link(item, other); }
                }
            }
            foreach (Item linker in selfLinkers)
            {
                if (linker != item && item.HasIdentifierOrTags(AutoLinkTargets(linker.Prefab))) { Link(linker, item); }
            }

            UpdateSideBySide(item);
        }
    }

    /// <summary>
    /// The game's "Display side by side when linked" (a per-item setting, normally set in the sub editor): the item's window
    /// opens next to the window of the item it's linked to, e.g. a cabinet's inventory next to the deconstructor. On for a
    /// placed storage item while it's linked to something that isn't storage (a fabricator, a deconstructor…), back to the
    /// item's own default otherwise (user request 2026-12-26). Saved with the sub by the game; clients set it themselves.
    /// Only placed items are changed: the sub's own items keep their setting.
    /// </summary>
    private static void UpdateSideBySide(Item item)
    {
        if (!IsStorage(item.Prefab)) { return; }
        bool wanted = item.Prefab.ConfigElement.GetAttributeBool("displaysidebysidewhenlinked", false) ||
                      item.linkedTo.OfType<Item>().Any(o => !o.Removed && !IsStorage(o.Prefab) && PairAllowed(item.Prefab, o.Prefab));
        if (item.DisplaySideBySideWhenLinked != wanted) { item.DisplaySideBySideWhenLinked = wanted; }
    }

    private static bool IsStorage(ItemPrefab prefab) => OutfittingDefinitions.Get(prefab).Features.Contains(OutfittingFeatures.Storage);

    /// <summary>
    /// The links this record stores, as its item has them right now (for a record that goes back to following its item:
    /// a reverted pending change, an adopted item).
    /// </summary>
    public static string LiveLinks(Placement p, Item item, Submarine sub) =>
        Format(item.linkedTo.OfType<Item>().Where(other => Manages(p, item, other)).Select(other => KeyOf(other, sub)));

    /// <summary>Is this link one the record looks after (a link the game allows, stored on this record rather than on the other end's)?</summary>
    private static bool Manages(Placement p, Item item, Item other)
    {
        if (other.Removed || !PairAllowed(item.Prefab, other.Prefab)) { return false; }
        if (OutfittingLedger.IsTracked(other) && OutfittingLedger.GetPlacementId(other) is int otherId) { return otherId < p.Id; }
        return true;
    }
}
