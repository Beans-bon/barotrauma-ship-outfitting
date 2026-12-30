using System.Globalization;
using System.Xml.Linq;
using Barotrauma;

namespace ShipOutfitting.Outfitting;

/// <summary>How a placeable item behaves while being placed.</summary>
public enum PlacementMode { Restrictive, Unrestrictive, Free }

/// <summary>Budget points in the two pools (whole numbers).</summary>
public readonly record struct OutfittingCost(int Structural, int Amenities)
{
    public static readonly OutfittingCost Zero = new(0, 0);
    public bool IsZero => Structural == 0 && Amenities == 0;
    public static OutfittingCost operator +(OutfittingCost a, OutfittingCost b) => new(a.Structural + b.Structural, a.Amenities + b.Amenities);
    public static OutfittingCost operator -(OutfittingCost a, OutfittingCost b) => new(a.Structural - b.Structural, a.Amenities - b.Amenities);
    public static OutfittingCost operator *(OutfittingCost a, int n) => new(a.Structural * n, a.Amenities * n);
    public override string ToString() => $"structural {Structural}, amenities {Amenities}";
}

/// <summary>
/// Everything an item costs: budget points, marks and materials (exact item identifiers with counts). Budget points are
/// checked while laying out; marks and materials are paid at Apply (OutfittingPayment).
/// </summary>
public sealed record OutfittingPrice(OutfittingCost Budget, int Marks, IReadOnlyList<(ItemPrefab Item, int Count)> Materials)
{
    public static readonly OutfittingPrice Free = new(OutfittingCost.Zero, 0, Array.Empty<(ItemPrefab, int)>());

    public bool IsFree => Budget.IsZero && Marks == 0 && Materials.Count == 0;

    public override string ToString()
    {
        if (IsFree) { return "free"; }
        var parts = new List<string>();
        if (Budget.Structural > 0) { parts.Add($"structural {Budget.Structural}"); }
        if (Budget.Amenities > 0) { parts.Add($"amenities {Budget.Amenities}"); }
        if (Marks > 0) { parts.Add($"{Marks} mk"); }
        parts.AddRange(Materials.Select(m => $"{m.Count}× {m.Item.Identifier}"));
        return string.Join(", ", parts);
    }
}

/// <summary>
/// An item's cost: the default (outfitting.cost) plus, per submarine class, a complete replacement
/// (outfitting.cost.scout / .attack / .transport). Overrides are always spelled out in full; an empty list = free
/// (user decision 2026-12-22). No discounts or percentages, so everything stays whole numbers.
/// </summary>
public sealed class OutfittingCostTable
{
    public OutfittingPrice Base { get; private set; } = OutfittingPrice.Free;
    private readonly Dictionary<SubmarineClass, OutfittingPrice> perClass = new();

    public static readonly OutfittingCostTable Free = new();

    /// <summary>The price on a sub of the given class: the class's own list if it has one, otherwise the default.</summary>
    public OutfittingPrice For(SubmarineClass subClass) => perClass.TryGetValue(subClass, out var p) ? p : Base;

    public IEnumerable<(SubmarineClass Class, OutfittingPrice Price)> ClassValues => perClass.Select(kv => (kv.Key, kv.Value));

    /// <summary>A copy with the given lists on top (null = not given, keep what's there).</summary>
    public OutfittingCostTable With(OutfittingPrice? baseCost, IReadOnlyDictionary<SubmarineClass, OutfittingPrice> classCosts)
    {
        var t = new OutfittingCostTable { Base = baseCost ?? Base };
        foreach (var kv in perClass) { t.perClass[kv.Key] = kv.Value; }
        foreach (var kv in classCosts) { t.perClass[kv.Key] = kv.Value; }
        return t;
    }
}

/// <summary>
/// How many of an item a sub may have (outfitting.limit, user request 2026-12-23): a default plus, per submarine class, a
/// replacement (outfitting.limit.scout / .attack / .transport). null = no limit; 0 = not available at all (the item isn't
/// even listed in the drawer). Counts the Outfitting-placed items on the sub (not ones built into the sub).
/// </summary>
public sealed class OutfittingLimitTable
{
    public int? Base { get; private set; }
    private readonly Dictionary<SubmarineClass, int?> perClass = new();

    public static readonly OutfittingLimitTable None = new();

    public int? For(SubmarineClass subClass) => perClass.TryGetValue(subClass, out var l) ? l : Base;

    public bool IsNone => Base == null && perClass.Count == 0;

    public override string ToString() =>
        IsNone ? "no limit" : $"{Base?.ToString(CultureInfo.InvariantCulture) ?? "no limit"}" +
            string.Concat(perClass.Select(kv => $", {kv.Key.ToString().ToLowerInvariant()} {kv.Value?.ToString(CultureInfo.InvariantCulture) ?? "no limit"}"));

    /// <summary>A copy with the given values on top (hasBase false = keep the default).</summary>
    public OutfittingLimitTable With(bool hasBase, int? baseLimit, IReadOnlyDictionary<SubmarineClass, int?> classLimits)
    {
        var t = new OutfittingLimitTable { Base = hasBase ? baseLimit : Base };
        foreach (var kv in perClass) { t.perClass[kv.Key] = kv.Value; }
        foreach (var kv in classLimits) { t.perClass[kv.Key] = kv.Value; }
        return t;
    }
}

/// <summary>
/// The sizes players may give an item in the window, relative to its normal size (outfitting.scale, user decision
/// 2026-12-23): "1" = fixed; "0.8,1.2" = min,max, starting at the average; "0.8,1.2,0.9" = min,max,default.
/// </summary>
public readonly record struct OutfittingScaleRange(float Min, float Max, float Default)
{
    public static readonly OutfittingScaleRange Standard = new(0.8f, 1.2f, 1f);
    public const float Lowest = 0.1f, Highest = 5f;

    public bool IsFixed => Max - Min < 0.0001f;
    public float Clamp(float value) => Math.Clamp(value, Min, Max);
    public override string ToString() => IsFixed ? $"{Min:0.##}" : $"{Min:0.##}–{Max:0.##} (starts at {Default:0.##})";
}

/// <summary>
/// Outfitting data for one item, combined from all sources.
/// Solid / HitboxScale: how the item counts when *other* items are placed (can it be overlapped?).
/// Placeable / Placement / Costs / Scale: whether the item can be placed, which rules it follows while being placed, what
/// it costs and how far it can be resized. Solid and placeable are independent (user decision 2026-12-01).
/// </summary>
public readonly record struct OutfittingItemData(bool Solid, float? HitboxScale, bool Placeable, PlacementMode Placement,
    OutfittingCostTable Costs, OutfittingScaleRange Scale, string PlaceableSource, IReadOnlyList<string> Labels, string? Description,
    OutfittingLimitTable Limits, IReadOnlyList<string> Features, bool? Linkable, int? LinkMax, bool Colorable, string? LimitGroup, bool Rotatable,
    bool Removable)
{
    /// <summary>The drawer filters an item is under: its features (Storage / Functional / Decorative) and its catalog labels.</summary>
    public IEnumerable<string> FilterLabels
    {
        get
        {
            var features = Features;
            return features.Concat(Labels.Where(l => !features.Contains(l, StringComparer.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// The drawer group the item is listed under: its first vanilla category (MapEntityCategory, in vanilla's order), or
    /// Misc. Always vanilla (user decision 2026-12-23); the catalogs' own labels only add filters (see Labels).
    /// </summary>
    public static string Group(ItemPrefab prefab) =>
        Enum.GetValues<MapEntityCategory>().Where(c => c != MapEntityCategory.None && prefab.Category.HasFlag(c))
            .Select(c => c.ToString()).DefaultIfEmpty(nameof(MapEntityCategory.Misc)).First();
}

/// <summary>
/// One budget preset: capacity = Base + PerTier × (tier − 1) + PerUpgradeLevel × (level of the "Outfitting capacity"
/// upgrade). The admin picks the preset per campaign; the catalog defines the numbers.
/// </summary>
public sealed record OutfittingBudgetConfig(Identifier Id, OutfittingCost Base, OutfittingCost PerTier, OutfittingCost PerUpgradeLevel)
{
    public static readonly Identifier StandardId = "standard".ToIdentifier();
    public static readonly OutfittingBudgetConfig Standard = new(StandardId, new OutfittingCost(150, 100), new OutfittingCost(25, 25), new OutfittingCost(50, 15));

    /// <summary>"standard" → "Standard".</summary>
    public string DisplayName => Id.IsEmpty ? "?" : char.ToUpperInvariant(Id.Value[0]) + Id.Value[1..];
}

/// <summary>
/// The Outfitting catalog: which items can be placed, what they cost, which are solid; plus the budget presets.
/// Nothing is overridden or added to any item. Naming (user decisions 2026-12-22): everything starts with Outfitting /
/// outfitting.; items are referenced by exact identifier only (no tags, no wildcards).
///
/// Catalog files: any enabled content package can list an XML file as an "Other" file in its filelist
/// (&lt;Other file="%ModDir%/OutfittingCatalog.xml" /&gt;) with an &lt;OutfittingCatalog&gt; root:
///
///   &lt;OutfittingRef outfitting.ref="securesteelcabinet,steelcabinet"   exact identifiers, comma-separated
///                  outfitting.placement="restrictive"   restrictive | unrestrictive | free | none (none = not placeable)
///                  outfitting.solid="true"              restrictive placements can't overlap it (default false)
///                  outfitting.hitbox="0.85"             how much of its size counts when solid (above 0, up to 4; above 1
///                                                       = bigger than the item, e.g. small interactables; default: the
///                                                       campaign's solid hitbox size setting)
///                  outfitting.labels="Furniture"        extra drawer filter labels (comma-separated), across the vanilla
///                                                       groups (the features below are filters already); shown
///                                                       translated if a text file has outfitting.label.<name>
///                  outfitting.features="storage,functional"  replaces the automatic features (see OutfittingFeatures):
///                                                       storage and/or functional; "decorative" or "" = neither
///                  outfitting.description="…"           shown in the drawer tooltip instead of the item's own description
///                                                       (the text, or a text tag from a Texts file)
///                  outfitting.scale="0.9,1.1"           resize range: "1" fixed, "min,max" (starts at the average),
///                                                       "min,max,default"; default 0.8–1.2 starting at 1
///                  outfitting.cost="outfitting.structural:50;outfitting.marks:300;steel:2"
///                  outfitting.cost.transport="outfitting.structural:35;outfitting.marks:300;steel:2"
///                  outfitting.limit="2"                 how many a sub may have (Outfitting-placed ones); 0 = not
///                                                       available (not listed); "none" = no limit (the default)
///                  outfitting.limit.transport="1"       per class (scout, attack, transport): replaces outfitting.limit
///                  outfitting.limitgroup="cabinets"     shared limit (1.2.0): items with the same group name (any text,
///                                                       case ignored) count together. The group allows as many as the
///                                                       highest limit among its placeable items; each item still keeps
///                                                       its own limit. An item in a group without a limit of its own is
///                                                       held by the group's. "" = no group
///                  outfitting.linkable="false"          whether a placed one can be linked in the window (default: what the
///                                                       game says, linkable="true" in the item's XML); what it can link to
///                                                       always follows the game's own allowedlinks (see OutfittingLinks)
///                  outfitting.linkmax="1"               how many links it can have (default: no limit); an item at its
///                                                       maximum isn't offered as a link target any more
///                  outfitting.colorable="true"          players can pick its colour in the window (the game's sprite
///                                                       colour, as in the sub editor); default false
///                  outfitting.rotatable="true"          players can rotate it (the game's item rotation, as in the sub
///                                                       editor; only for items the game lets you rotate there: its
///                                                       allowrotatingineditor, default true, and no moving physics
///                                                       body); default false, meant for decorations: lockers, chairs
///                                                       and the like are better left upright
///                  outfitting.removable="true" /&gt;     players can remove the sub's own copies of it (ones Outfitting
///                                                       didn't place, e.g. the bunks a sub came with). Removed items are
///                                                       switched off (the game's disabled state: invisible, inert, kept
///                                                       in the save) and can be restored from the change list; nothing
///                                                       is refunded. Default false; the "Remove any item" campaign
///                                                       setting allows it for every item
///
///   &lt;OutfittingLabel outfitting.name="Storage" outfitting.icon="GUIStarIconBright" /&gt;
///                     a label's filter-button icon: the name of a vanilla UI style (e.g. CategoryButton.Misc); a label
///                     without one (or with an unknown style) uses the vanilla Misc icon
///
///   &lt;OutfittingBudget outfitting.preset="standard"
///                     outfitting.capacity="outfitting.structural:150;outfitting.amenities:100"
///                     outfitting.tierbonus="outfitting.structural:50;outfitting.amenities:25"
///                     outfitting.upgradebonus="outfitting.structural:25;outfitting.amenities:15" /&gt;
///
/// Cost lists: key:amount pairs separated by ';'. Reserved keys outfitting.structural / outfitting.amenities (budget
/// points) and outfitting.marks; any other key is an exact item identifier (a material). An empty list = free.
/// outfitting.cost.&lt;class&gt; (scout, attack, transport) replaces outfitting.cost completely on subs of that class.
/// An entry with a placement other than none makes the item placeable; an entry without one only describes it.
///
/// Item XML (optional, 1.1.0): a mod's own item can carry the same attributes (except outfitting.ref) directly on its
/// &lt;Item&gt; element; the game ignores attributes it doesn't know. Same rule as a catalog entry: placeable only with an
/// outfitting.placement. (The &lt;Outfitting/&gt; item component of 1.0.0 was removed: Lua can't add item components, and
/// the catalog does the same job. A leftover one is reported in the game log.)
///
/// Order: the item's own attributes first, then the catalogs in content package load order (and file order); for each
/// item, the last matching entry wins, attribute by attribute (an entry only changes what it specifies). References to
/// items that don't exist (mod not enabled), unknown attributes and bad values are skipped and listed in the game log
/// (F3 console) whenever the catalogs are (re)loaded.
/// </summary>
public static class OutfittingDefinitions
{
    public const string RootName = "OutfittingCatalog";
    public const string RefName = "OutfittingRef";
    public const string BudgetName = "OutfittingBudget";
    public const string LabelName = "OutfittingLabel";
    /// <summary>The item component of 1.0.0 (removed in 1.1.0), only looked for to point leftovers at the new way.</summary>
    private const string RemovedComponentName = "Outfitting";

    public const string Prefix = "outfitting.";
    /// <summary>outfitting.hitbox can go above 1 (bigger than the item, for small interactables like valves).</summary>
    public const float MaxHitbox = 4f;
    public static readonly Identifier StructuralKey = "outfitting.structural".ToIdentifier();
    public static readonly Identifier AmenitiesKey = "outfitting.amenities".ToIdentifier();
    public static readonly Identifier MarksKey = "outfitting.marks".ToIdentifier();

    /// <summary>The "Outfitting capacity" upgrade (defined in ShipOutfitting's own upgrade file).</summary>
    public static readonly Identifier CapacityUpgrade = "outfitting_capacity".ToIdentifier();
    public static readonly Identifier CapacityUpgradeCategory = "outfitting".ToIdentifier();

    /// <summary>Elements and root of the old format (before M04), reported so leftovers are easy to find.</summary>
    private static readonly HashSet<string> OldElementNames = new(StringComparer.OrdinalIgnoreCase)
        { "Placeable", "NotPlaceable", "Solid", "NotSolid", "Hitbox", "Budget", "TierBonus", "UpgradeBonus" };
    private const string OldRootName = "ShipOutfitting";

    /// <summary>The attributes of one &lt;OutfittingRef&gt; or one item's &lt;Item&gt; element, parsed once (null = not given).</summary>
    private sealed class Attributes
    {
        public HashSet<Identifier> Items = new();
        public bool? Placeable;
        public PlacementMode? Placement;
        public bool? Solid;
        public float? Hitbox;
        public List<string>? Labels;
        public string? Description;
        public OutfittingScaleRange? Scale;
        public OutfittingPrice? Cost;
        public Dictionary<SubmarineClass, OutfittingPrice> ClassCosts = new();
        public List<string>? Features;
        public bool HasLimit;
        public int? Limit;
        public Dictionary<SubmarineClass, int?> ClassLimits = new();
        public bool? Linkable;
        public bool HasLinkMax;
        public int? LinkMax;
        public bool? Colorable;
        public bool? Rotatable;
        public bool? Removable;
        public string? LimitGroup; // "" = explicitly none
        public string Source = "";
    }

    /// <summary>Bumped whenever the data is reloaded, so caches can reset.</summary>
    public static int Version { get; private set; }

    private static readonly List<OutfittingBudgetConfig> presets = new() { OutfittingBudgetConfig.Standard };

    /// <summary>Budget presets in catalog order (at least "standard").</summary>
    public static IReadOnlyList<OutfittingBudgetConfig> Presets => presets;

    /// <summary>The preset with this id, else "standard", else the first one.</summary>
    public static OutfittingBudgetConfig Preset(Identifier id) =>
        presets.FirstOrDefault(p => p.Id == id) ?? presets.FirstOrDefault(p => p.Id == OutfittingBudgetConfig.StandardId) ?? presets[0];

    private static readonly Dictionary<string, string> labelIcons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icon (a vanilla UI style name) a catalog gave a drawer label, if any.</summary>
    public static string? LabelIcon(string label) => labelIcons.TryGetValue(label, out string? icon) ? icon : null;

    private static readonly List<Attributes> entries = new();
    private static readonly Dictionary<ItemPrefab, Attributes> itemAttributes = new();
    private static readonly Dictionary<ItemPrefab, OutfittingItemData> resolved = new();
    private static readonly List<string> skipped = new();
    private static string signature = "";

    public static IReadOnlyList<string> Skipped => skipped;

    /// <summary>Reloads the catalogs if the enabled content packages changed (or if forced). Cheap otherwise.</summary>
    public static void Refresh(bool force = false)
    {
        var files = ContentPackageManager.EnabledPackages.All
            .SelectMany(p => p.ActiveFiles.OfType<OtherFile>()) // ActiveFiles: includes <FileGroup>s whose conditionals are met (e.g. DLC-only files)
            .ToList();
        string newSignature = $"{ItemPrefab.Prefabs.Count()}|{string.Join("|", files.Select(f => f.Path.Value))}";
        if (!force && newSignature == signature) { return; }
        signature = newSignature;

        entries.Clear();
        itemAttributes.Clear();
        resolved.Clear();
        skipped.Clear();
        presets.Clear();
        presets.Add(OutfittingBudgetConfig.Standard);
        labelIcons.Clear();
        int fileCount = 0;

        // items' own outfitting.* attributes on their <Item> element
        foreach (ItemPrefab prefab in ItemPrefab.Prefabs)
        {
            XElement item = prefab.ConfigElement.Element;
            string where = $"{prefab.ContentPackage?.Name ?? "?"}: item '{prefab.Identifier}'";
            foreach (XElement e in item.Elements())
            {
                string name = e.Name.LocalName;
                if (name.Equals(RemovedComponentName, StringComparison.OrdinalIgnoreCase) || name.Equals(OldRootName, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add($"{where}: the <{name}> component was removed in 1.1.0, not read. Move its outfitting.* attributes " +
                                $"onto the <Item> element, or into an <{RefName}> in a catalog.");
                }
            }
            if (!item.Attributes().Any(a => a.Name.LocalName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))) { continue; }
            var attributes = ParseAttributes(item, where, onItem: true);
            attributes.Source = prefab.ContentPackage?.Name ?? "item XML";
            itemAttributes[prefab] = attributes;
        }

        // catalog files
        foreach (OtherFile file in files)
        {
            XDocument? doc = null;
            try { doc = XMLExtensions.TryLoadXml(file.Path); }
            catch (Exception e) { Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: couldn't read {file.Path.Value}: {e.Message}"); }
            if (doc?.Root is not { } root) { continue; }
            string source = file.ContentPackage?.Name ?? file.Path.Value;
            if (root.Name.LocalName.Equals(OldRootName, StringComparison.OrdinalIgnoreCase))
            {
                skipped.Add($"{source}: old format file (root <{OldRootName}>), not read. Convert it to <{RootName}> / <{RefName}>.");
                continue;
            }
            if (!root.Name.LocalName.Equals(RootName, StringComparison.OrdinalIgnoreCase)) { continue; }
            fileCount++;

            foreach (XElement e in root.Elements())
            {
                string name = e.Name.LocalName;
                if (name.Equals(BudgetName, StringComparison.OrdinalIgnoreCase)) { ReadBudget(e, source); continue; }
                if (name.Equals(LabelName, StringComparison.OrdinalIgnoreCase)) { ReadLabel(e, source); continue; }
                if (!name.Equals(RefName, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(OldElementNames.Contains(name)
                        ? $"{source}: old format entry <{name}>, use <{RefName}> / <{BudgetName}>"
                        : $"{source}: unknown entry <{name}>");
                    continue;
                }

                var attributes = ParseAttributes(e, $"{source}: <{RefName}>", onItem: false);
                attributes.Source = source;
                if (attributes.Items.Count > 0) { entries.Add(attributes); }
            }
        }
        Version++;

        // what was left out, for catalog authors (the debug commands were removed, user decision 2026-12-26). A plain message,
        // not a warning: a compatibility catalog naming another mod's items is normal while that mod isn't enabled.
        Plugin.Info($"{Plugin.LogPrefix} Outfitting: {fileCount} catalog file(s), {entries.Count} entries, {itemAttributes.Count} item(s) with outfitting.* attributes" +
            (skipped.Count > 0 ? $", {skipped.Count} skipped:" : "."), Microsoft.Xna.Framework.Color.LightGray);
        foreach (string s in skipped) { Plugin.Info($"{Plugin.LogPrefix}   skipped: {s}", Microsoft.Xna.Framework.Color.LightGray); }
    }

    /// <summary>The combined Outfitting data for an item (not solid, not placeable, free if nothing mentions it).</summary>
    public static OutfittingItemData Get(ItemPrefab prefab)
    {
        if (resolved.TryGetValue(prefab, out var cached)) { return cached; }

        bool solid = false, placeable = false;
        float? hitbox = null;
        PlacementMode placement = PlacementMode.Restrictive;
        OutfittingCostTable costs = OutfittingCostTable.Free;
        OutfittingScaleRange scale = OutfittingScaleRange.Standard;
        string placeableSource = "";
        IReadOnlyList<string> labels = Array.Empty<string>();
        string? description = null;
        OutfittingLimitTable limits = OutfittingLimitTable.None;
        IReadOnlyList<string>? features = null;
        bool? linkable = null;
        int? linkMax = null;
        bool colorable = false;
        bool rotatable = false;
        bool removable = false;
        string? limitGroup = null;

        void Apply(Attributes a)
        {
            if (a.Placeable is bool p) { placeable = p; placeableSource = a.Source; }
            if (a.Placement is PlacementMode m) { placement = m; }
            if (a.Solid is bool s) { solid = s; }
            if (a.Hitbox is float h) { hitbox = h; }
            if (a.Scale is OutfittingScaleRange r) { scale = r; }
            if (a.Labels != null) { labels = a.Labels; }
            if (a.Description != null) { description = a.Description.Length > 0 ? a.Description : null; }
            if (a.Cost != null || a.ClassCosts.Count > 0) { costs = costs.With(a.Cost, a.ClassCosts); }
            if (a.HasLimit || a.ClassLimits.Count > 0) { limits = limits.With(a.HasLimit, a.Limit, a.ClassLimits); }
            if (a.Features != null) { features = a.Features; }
            if (a.Linkable is bool l) { linkable = l; }
            if (a.HasLinkMax) { linkMax = a.LinkMax; }
            if (a.Colorable is bool c) { colorable = c; }
            if (a.Rotatable is bool rot) { rotatable = rot; }
            if (a.Removable is bool rem) { removable = rem; }
            if (a.LimitGroup != null) { limitGroup = a.LimitGroup.Length > 0 ? a.LimitGroup : null; }
        }

        if (itemAttributes.TryGetValue(prefab, out var own)) { Apply(own); }
        foreach (Attributes entry in entries)
        {
            if (entry.Items.Contains(prefab.Identifier)) { Apply(entry); }
        }

        var data = new OutfittingItemData(solid, hitbox, placeable, placement, costs, scale, placeableSource, labels, description, limits,
            OutfittingFeatures.Resolve(features ?? OutfittingFeatures.Detect(prefab)), linkable, linkMax, colorable, limitGroup, rotatable, removable);
        resolved[prefab] = data;
        return data;
    }

    /// <summary>All placeable items from the enabled content packages, by name.</summary>
    public static IEnumerable<ItemPrefab> PlaceablePrefabs() =>
        ItemPrefab.Prefabs.Where(p => Get(p).Placeable).OrderBy(p => p.Name.Value, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, HashSet<Identifier>>? limitGroups;
    private static int limitGroupsVersion = -1;

    /// <summary>The placeable items in a limit group (outfitting.limitgroup, case ignored); empty if there are none.</summary>
    public static IReadOnlyCollection<Identifier> LimitGroupMembers(string group)
    {
        if (limitGroups == null || limitGroupsVersion != Version)
        {
            limitGroups = new(StringComparer.OrdinalIgnoreCase);
            foreach (ItemPrefab p in ItemPrefab.Prefabs)
            {
                OutfittingItemData data = Get(p);
                if (!data.Placeable || data.LimitGroup is not { } name) { continue; }
                if (!limitGroups.TryGetValue(name, out var members)) { limitGroups[name] = members = new(); }
                members.Add(p.Identifier);
            }
            limitGroupsVersion = Version;
        }
        return limitGroups.TryGetValue(group, out var found) ? found : Array.Empty<Identifier>();
    }

    /// <summary>All items on the solid list (for debugging).</summary>
    public static IEnumerable<ItemPrefab> SolidPrefabs() =>
        ItemPrefab.Prefabs.Where(p => Get(p).Solid).OrderBy(p => p.Identifier.Value, StringComparer.OrdinalIgnoreCase);

    // ── parsing ───────────────────────────────────────────────────────────────

    /// <param name="onItem">true: an &lt;Item&gt; element (its other attributes are the game's; no outfitting.ref).</param>
    private static Attributes ParseAttributes(XElement e, string where, bool onItem)
    {
        var a = new Attributes();
        foreach (XAttribute attribute in e.Attributes())
        {
            string name = attribute.Name.LocalName.ToLowerInvariant();
            string value = attribute.Value.Trim();
            if (!name.StartsWith(Prefix))
            {
                // an <Item> carries the game's own attributes; a reference has nothing else
                if (!onItem) { skipped.Add($"{where}: unknown attribute '{attribute.Name.LocalName}' (all attributes start with '{Prefix}')"); }
                continue;
            }
            switch (name)
            {
                case "outfitting.ref" when !onItem:
                    foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        Identifier id = part.ToIdentifier();
                        if (ItemPrefab.Prefabs.ContainsKey(id)) { a.Items.Add(id); }
                        else { skipped.Add($"{where}: item '{id}' not found"); }
                    }
                    break;
                case "outfitting.placement":
                    if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) { a.Placeable = false; }
                    else if (Enum.TryParse(value, ignoreCase: true, out PlacementMode mode)) { a.Placeable = true; a.Placement = mode; }
                    else { skipped.Add($"{where}: outfitting.placement '{value}' isn't restrictive, unrestrictive, free or none"); }
                    break;
                case "outfitting.solid":
                    if (bool.TryParse(value, out bool solid)) { a.Solid = solid; }
                    else { skipped.Add($"{where}: outfitting.solid '{value}' isn't true or false"); }
                    break;
                case "outfitting.hitbox":
                    if (TryFloat(value, out float h) && h > 0f && h <= MaxHitbox) { a.Hitbox = h; }
                    else { skipped.Add($"{where}: outfitting.hitbox '{value}' isn't a number above 0 and up to {MaxHitbox}"); }
                    break;
                case "outfitting.description":
                    a.Description = value;
                    break;
                case "outfitting.labels":
                    a.Labels = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    break;
                case "outfitting.scale":
                    if (ParseScale(value) is { } range) { a.Scale = range; }
                    else { skipped.Add($"{where}: outfitting.scale '{value}' isn't \"size\", \"min,max\" or \"min,max,default\" ({OutfittingScaleRange.Lowest}–{OutfittingScaleRange.Highest}, min ≤ default ≤ max)"); }
                    break;
                case "outfitting.cost":
                    a.Cost = ParsePrice(value, $"{where} outfitting.cost");
                    break;
                case "outfitting.features":
                    var list = new List<string>();
                    foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (OutfittingFeatures.Parse(part) is { } feature) { list.Add(feature); }
                        else { skipped.Add($"{where}: outfitting.features '{part}' isn't storage, functional or decorative"); }
                    }
                    a.Features = list;
                    break;
                case "outfitting.linkable":
                    if (bool.TryParse(value, out bool linkable)) { a.Linkable = linkable; }
                    else { skipped.Add($"{where}: outfitting.linkable '{value}' isn't true or false"); }
                    break;
                case "outfitting.colorable":
                    if (bool.TryParse(value, out bool colorable)) { a.Colorable = colorable; }
                    else { skipped.Add($"{where}: outfitting.colorable '{value}' isn't true or false"); }
                    break;
                case "outfitting.rotatable":
                    if (bool.TryParse(value, out bool rotatable)) { a.Rotatable = rotatable; }
                    else { skipped.Add($"{where}: outfitting.rotatable '{value}' isn't true or false"); }
                    break;
                case "outfitting.removable":
                    if (bool.TryParse(value, out bool removable)) { a.Removable = removable; }
                    else { skipped.Add($"{where}: outfitting.removable '{value}' isn't true or false"); }
                    break;
                case "outfitting.linkmax":
                    if (ParseLimit(value, out int? linkMax)) { a.HasLinkMax = true; a.LinkMax = linkMax; }
                    else { skipped.Add($"{where}: outfitting.linkmax '{value}' isn't a whole number (0 or more) or none"); }
                    break;
                case "outfitting.limitgroup":
                    a.LimitGroup = value;
                    break;
                case "outfitting.limit":
                    if (ParseLimit(value, out int? limit)) { a.HasLimit = true; a.Limit = limit; }
                    else { skipped.Add($"{where}: outfitting.limit '{value}' isn't a whole number (0 or more) or none"); }
                    break;
                default:
                    if (name.StartsWith("outfitting.limit.") &&
                        Enum.TryParse(name["outfitting.limit.".Length..], ignoreCase: true, out SubmarineClass limitClass) && limitClass != SubmarineClass.Undefined)
                    {
                        if (ParseLimit(value, out int? classLimit)) { a.ClassLimits[limitClass] = classLimit; }
                        else { skipped.Add($"{where}: {attribute.Name.LocalName} '{value}' isn't a whole number (0 or more) or none"); }
                        break;
                    }
                    if (name.StartsWith("outfitting.cost.") &&
                        Enum.TryParse(name["outfitting.cost.".Length..], ignoreCase: true, out SubmarineClass cls) && cls != SubmarineClass.Undefined)
                    {
                        a.ClassCosts[cls] = ParsePrice(value, $"{where} {attribute.Name.LocalName}");
                    }
                    else
                    {
                        skipped.Add($"{where}: unknown attribute '{attribute.Name.LocalName}'");
                    }
                    break;
            }
        }
        return a;
    }

    /// <summary>"outfitting.structural:50;outfitting.marks:300;steel:2" → price. Bad pairs are skipped (and listed).</summary>
    private static OutfittingPrice ParsePrice(string text, string where)
    {
        int structural = 0, amenities = 0, marks = 0;
        var materials = new List<(ItemPrefab, int)>();
        foreach (var (key, amount) in ParsePairs(text, where))
        {
            if (key == StructuralKey) { structural = amount; }
            else if (key == AmenitiesKey) { amenities = amount; }
            else if (key == MarksKey) { marks = amount; }
            else if (key.Value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) { skipped.Add($"{where}: unknown cost key '{key}'"); }
            else if (ItemPrefab.Prefabs.TryGet(key, out ItemPrefab? material) && material != null)
            {
                int i = materials.FindIndex(m => m.Item1 == material);
                if (i >= 0) { materials[i] = (material, amount); } else { materials.Add((material, amount)); }
            }
            else { skipped.Add($"{where}: material '{key}' not found (left out of the cost)"); }
        }
        materials.RemoveAll(m => m.Item2 <= 0);
        return new OutfittingPrice(new OutfittingCost(structural, amenities), marks, materials);
    }

    /// <summary>Budget numbers: only the structural / amenities keys mean anything here.</summary>
    private static OutfittingCost? ParseBudgetCost(XElement e, string attribute, string where)
    {
        if (e.Attribute(attribute) is not { } a) { return null; }
        int structural = 0, amenities = 0;
        foreach (var (key, amount) in ParsePairs(a.Value, $"{where} {attribute}"))
        {
            if (key == StructuralKey) { structural = amount; }
            else if (key == AmenitiesKey) { amenities = amount; }
            else { skipped.Add($"{where} {attribute}: '{key}' means nothing in a budget (only {StructuralKey} / {AmenitiesKey})"); }
        }
        return new OutfittingCost(structural, amenities);
    }

    private static IEnumerable<(Identifier Key, int Amount)> ParsePairs(string text, string where)
    {
        foreach (string pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] kv = pair.Split(':', StringSplitOptions.TrimEntries);
            if (kv.Length == 2 && kv[0].Length > 0 &&
                int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amount) && amount >= 0)
            {
                yield return (kv[0].ToIdentifier(), amount);
            }
            else
            {
                skipped.Add($"{where}: '{pair}' isn't key:amount (a whole number, 0 or more)");
            }
        }
    }

    /// <summary>&lt;OutfittingBudget outfitting.preset="…"&gt;: later entries for the same preset change only what they give.</summary>
    private static void ReadBudget(XElement e, string source)
    {
        string where = $"{source}: <{BudgetName}>";
        foreach (XAttribute attribute in e.Attributes())
        {
            string n = attribute.Name.LocalName.ToLowerInvariant();
            if (n is not ("outfitting.preset" or "outfitting.capacity" or "outfitting.tierbonus" or "outfitting.upgradebonus"))
            {
                skipped.Add($"{where}: unknown attribute '{attribute.Name.LocalName}'");
            }
        }
        Identifier id = e.GetAttributeIdentifier("outfitting.preset", OutfittingBudgetConfig.StandardId);
        int index = presets.FindIndex(p => p.Id == id);
        var preset = index >= 0 ? presets[index] : OutfittingBudgetConfig.Standard with { Id = id };
        preset = preset with
        {
            Base = ParseBudgetCost(e, "outfitting.capacity", where) ?? preset.Base,
            PerTier = ParseBudgetCost(e, "outfitting.tierbonus", where) ?? preset.PerTier,
            PerUpgradeLevel = ParseBudgetCost(e, "outfitting.upgradebonus", where) ?? preset.PerUpgradeLevel
        };
        if (index >= 0) { presets[index] = preset; } else { presets.Add(preset); }
    }

    /// <summary>&lt;OutfittingLabel outfitting.name="…" outfitting.icon="…"&gt;: a drawer label's icon (last one wins).</summary>
    private static void ReadLabel(XElement e, string source)
    {
        string where = $"{source}: <{LabelName}>";
        foreach (XAttribute attribute in e.Attributes())
        {
            string n = attribute.Name.LocalName.ToLowerInvariant();
            if (n is not ("outfitting.name" or "outfitting.icon")) { skipped.Add($"{where}: unknown attribute '{attribute.Name.LocalName}'"); }
        }
        string name = e.GetAttributeString("outfitting.name", "").Trim();
        string icon = e.GetAttributeString("outfitting.icon", "").Trim();
        if (name.Length == 0) { skipped.Add($"{where}: needs outfitting.name"); return; }
        if (icon.Length > 0) { labelIcons[name] = icon; }
    }

    private static OutfittingScaleRange? ParseScale(string text)
    {
        var values = new List<float>();
        foreach (string part in text.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!TryFloat(part, out float v) || v < OutfittingScaleRange.Lowest || v > OutfittingScaleRange.Highest) { return null; }
            values.Add(v);
        }
        switch (values.Count)
        {
            case 1: return new OutfittingScaleRange(values[0], values[0], values[0]);
            case 2 when values[0] <= values[1]: return new OutfittingScaleRange(values[0], values[1], (values[0] + values[1]) / 2f);
            case 3 when values[0] <= values[1] && values[2] >= values[0] && values[2] <= values[1]: return new OutfittingScaleRange(values[0], values[1], values[2]);
            default: return null;
        }
    }

    /// <summary>"3" → 3; "none" or "" → no limit.</summary>
    private static bool ParseLimit(string text, out int? limit)
    {
        limit = null;
        if (text.Length == 0 || text.Equals("none", StringComparison.OrdinalIgnoreCase)) { return true; }
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0) { limit = n; return true; }
        return false;
    }

    private static bool TryFloat(string s, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
}

/// <summary>
/// What an item offers, for the drawer's own filters (user decision 2026-12-26): Storage (it has an inventory to keep things
/// in), Functional (it does something: power, wiring, machinery), Decorative (neither). An item can be Storage and
/// Functional (a diving suit locker charges suits); Decorative only when it's neither. Seats and beds count as Decorative
/// (sitting / lying isn't a feature). Read from the item's components; a catalog can replace it (outfitting.features).
/// </summary>
public static class OutfittingFeatures
{
    public const string Storage = "Storage", Functional = "Functional", Decorative = "Decorative";
    public static readonly string[] All = { Storage, Functional, Decorative };

    // machines whose inventory is part of the machine (input / output / fuel), not storage
    private static readonly HashSet<string> MachineContainers = new(StringComparer.OrdinalIgnoreCase)
        { "Fabricator", "Deconstructor", "Reactor", "OxygenGenerator", "Planter", "Turret", "Engine", "Sonar", "Steering" };
    // functional without being powered components themselves
    private static readonly HashSet<string> FunctionalComponents = new(StringComparer.OrdinalIgnoreCase)
        { "ConnectionPanel", "Vent", "Door", "Planter", "Ladder" };
    private static readonly Dictionary<string, bool> poweredCache = new(StringComparer.OrdinalIgnoreCase);

    public static string? Parse(string text) =>
        All.FirstOrDefault(f => f.Equals(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>The features in the fixed order; Decorative when there's neither Storage nor Functional.</summary>
    public static IReadOnlyList<string> Resolve(IEnumerable<string> found)
    {
        var set = new HashSet<string>(found, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        if (set.Contains(Storage)) { result.Add(Storage); }
        if (set.Contains(Functional)) { result.Add(Functional); }
        if (result.Count == 0) { result.Add(Decorative); }
        return result;
    }

    /// <summary>From the item's components: an inventory (not a machine's) = Storage; power, wiring or a machine = Functional.</summary>
    public static IEnumerable<string> Detect(ItemPrefab prefab)
    {
        var names = prefab.ConfigElement.Element.Elements().Select(e => e.Name.LocalName).ToList();
        if (names.Any(n => n.Equals("ItemContainer", StringComparison.OrdinalIgnoreCase)) && !names.Any(MachineContainers.Contains))
        {
            yield return Storage;
        }
        if (names.Any(n => FunctionalComponents.Contains(n) || IsPowered(n))) { yield return Functional; }
    }

    /// <summary>Is this component a powered one (Powered or derived: pumps, engines, lights, batteries, fabricators…)?</summary>
    private static bool IsPowered(string componentName)
    {
        if (poweredCache.TryGetValue(componentName, out bool powered)) { return powered; }
        Type? type = typeof(Barotrauma.Items.Components.Powered).Assembly
            .GetType($"Barotrauma.Items.Components.{componentName}", throwOnError: false, ignoreCase: true);
        powered = type != null && typeof(Barotrauma.Items.Components.Powered).IsAssignableFrom(type);
        poweredCache[componentName] = powered;
        return powered;
    }
}
