using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ShipOutfitting.Outfitting;

/// <summary>Groups used by the Overlaps display.</summary>
internal enum OverlapGroup { Outfitting, Machines, Storage, Electrical, Decorative, OtherItems, Walls, Background }

/// <summary>Why a planned item can't go where it is.</summary>
internal enum PlacementProblem { None, OverlapsSolid, OutsideHulls }

/// <summary>
/// The area an entity covers on the sub, in sub-local coordinates of the main sub (centre + size), with its layer depth:
/// Z = main sprite, ZMin..ZMax = incl. its always-shown decorative layers. RecordId is set for change-list records (their
/// wanted position/depth/size); Item for live items. Solid: on the solid list (outfitting.solid in the catalogs), or a
/// door while "Keep clear of doors" is on.
/// </summary>
internal readonly record struct Footprint(Vector2 Centre, Vector2 Size, float Z, float ZMin, float ZMax, OverlapGroup Group, bool Solid, float HitboxScale, int? RecordId, Item? Item);

/// <summary>
/// How an item takes part in the rules: its overlap-display group, whether it's solid (others can't overlap it), how it's
/// placed if it's placeable (Mode), and its own hitbox scale (if any). Solid and Mode are independent.
/// </summary>
internal readonly record struct ItemRules(OverlapGroup Group, bool Solid, PlacementMode Mode, float? HitboxScale)
{
    /// <summary>The hitbox scale used for the overlap rule: the item's own, or the campaign setting.</summary>
    public float EffectiveHitboxScale => HitboxScale ?? OutfittingSettings.HitboxScale;
}

/// <summary>
/// Spatial helpers for the Outfitting window: collects footprints of everything on the sub, classifies items into
/// groups, applies the placement rules, and draws item prefabs with all their (unconditional) sprite layers.
///
/// Placement rules (user decisions 2026-12-01), switchable with the "Placement rules" campaign setting. Which rules a planned item
/// follows depends on its placement mode (from its placeable data):
///  - restrictive: may not overlap any *solid* item, and must be inside the sub's rooms.
///  - unrestrictive: must be inside the rooms only.   - free: no rules.
/// Solid = outfitting.solid in the catalogs (ShipOutfitting's own base list + any mod's additions/removals, or an item's
/// own outfitting.* attributes). A placed item is solid only if it's on that list too. The *other* items' hitboxes
/// are shrunk (their own Hitbox entry, else the campaign's hitbox size setting) so things can be nudged close; the item being
/// placed keeps its full size (shrinking both would double the allowance). Items marked for removal don't count.
/// Hulls: any rooms, or one single hull, per setting.
/// </summary>
internal static class OutfittingSpatial
{
    // components that make an item something you pick up / carry rather than a fixture
    private static readonly HashSet<string> CarriedComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        "Pickable", "Holdable", "Wearable", "Throwable", "MeleeWeapon", "RangedWeapon", "RepairTool", "Sprayer", "Propulsion", "IdCard"
    };

    private static readonly Dictionary<ItemPrefab, ItemRules> classification = new();
    private static (int Settings, int Definitions) classificationVersion = (-1, -1);
    private static readonly Dictionary<ItemPrefab, DecorativeSprite[]> unconditionalDecor = new();
    private static readonly Dictionary<ItemPrefab, (float Min, float Max)> layerOffsets = new();

    public static string GroupLabel(OverlapGroup g) => g switch
    {
        OverlapGroup.Outfitting => OutfittingText.Get("overlap.group.outfitting"),
        OverlapGroup.Machines => OutfittingText.Get("overlap.group.machines"),
        OverlapGroup.Storage => OutfittingText.Get("overlap.group.storage"),
        OverlapGroup.Electrical => OutfittingText.Get("overlap.group.electrical"),
        OverlapGroup.Decorative => OutfittingText.Get("overlap.group.decorative"),
        OverlapGroup.OtherItems => OutfittingText.Get("overlap.group.other"),
        OverlapGroup.Walls => OutfittingText.Get("overlap.group.walls"),
        OverlapGroup.Background => OutfittingText.Get("overlap.group.background"),
        _ => g.ToString()
    };

    public static string ProblemText(PlacementProblem problem) => problem switch
    {
        PlacementProblem.OverlapsSolid => OutfittingText.Get("problem.overlaps"),
        PlacementProblem.OutsideHulls => OutfittingSettings.HullRule == HullRule.SingleHull ? OutfittingText.Get("problem.oneroom") : OutfittingText.Get("problem.rooms"),
        _ => ""
    };

    /// <summary>
    /// Group, solid, placement mode and hitbox of an item (cached per prefab; resets when the settings or data change).
    /// The group is only for the Overlaps display (machine category / fixed storage / ...); it has no effect on the rules.
    /// </summary>
    public static ItemRules Classify(ItemPrefab prefab)
    {
        if (classificationVersion != (OutfittingSettings.Version, OutfittingDefinitions.Version))
        {
            classification.Clear();
            classificationVersion = (OutfittingSettings.Version, OutfittingDefinitions.Version);
        }
        if (classification.TryGetValue(prefab, out var c)) { return c; }
        bool machine = prefab.Category.HasFlag(MapEntityCategory.Machine);
        var componentNames = prefab.ConfigElement.Element.Elements().Select(e => e.Name.LocalName).ToList();
        bool storage = !machine &&
            componentNames.Any(n => n.Equals("ItemContainer", StringComparison.OrdinalIgnoreCase)) &&
            !componentNames.Any(CarriedComponents.Contains);
        OverlapGroup group =
            machine ? OverlapGroup.Machines :
            storage ? OverlapGroup.Storage :
            prefab.Category.HasFlag(MapEntityCategory.Electrical) ? OverlapGroup.Electrical :
            prefab.Category.HasFlag(MapEntityCategory.Decorative) ? OverlapGroup.Decorative :
            OverlapGroup.OtherItems;
        OutfittingItemData data = OutfittingDefinitions.Get(prefab);
        // "Keep clear of doors" (campaign setting): doors and hatches (anything with a Door component) are solid at their full
        // size (not shrunk by the hitbox setting), unless the catalogs give them a hitbox of their own
        bool door = OutfittingSettings.DoorsSolid && componentNames.Any(n => n.Equals("Door", StringComparison.OrdinalIgnoreCase));
        c = door && !data.Solid
            ? new ItemRules(group, true, data.Placement, data.HitboxScale ?? 1f)
            : new ItemRules(group, data.Solid, data.Placement, data.HitboxScale ?? (door ? 1f : null));
        classification[prefab] = c;
        return c;
    }

    /// <summary>Depth offsets of the always-shown decorative layers relative to the main sprite (min, max; 0 if none).</summary>
    public static (float Min, float Max) LayerOffsets(ItemPrefab prefab)
    {
        if (layerOffsets.TryGetValue(prefab, out var o)) { return o; }
        float min = 0f, max = 0f;
        if (prefab.Sprite != null)
        {
            foreach (DecorativeSprite ds in UnconditionalDecorativeSprites(prefab))
            {
                float d = ds.Sprite.Depth - prefab.Sprite.Depth;
                min = Math.Min(min, d);
                max = Math.Max(max, d);
            }
        }
        o = (min, max);
        layerOffsets[prefab] = o;
        return o;
    }

    public static bool Overlaps(Vector2 centreA, Vector2 sizeA, Vector2 centreB, Vector2 sizeB) =>
        Math.Abs(centreA.X - centreB.X) * 2f < sizeA.X + sizeB.X &&
        Math.Abs(centreA.Y - centreB.Y) * 2f < sizeA.Y + sizeB.Y;

    private static Footprint Make(Vector2 centre, Vector2 size, float z, ItemPrefab? prefab, OverlapGroup group, bool solid, int? recordId, Item? item)
    {
        var (min, max) = prefab != null ? LayerOffsets(prefab) : (0f, 0f);
        float hitbox = prefab != null ? Classify(prefab).EffectiveHitboxScale : OutfittingSettings.HitboxScale;
        return new Footprint(centre, size, z, z + min, z + max, group, solid, hitbox, recordId, item);
    }

    /// <summary>
    /// Everything on the drawn subs: change-list records (at their wanted look; their live items aren't listed twice),
    /// loose items (not wires, not items inside inventories, not hidden) and, if asked, walls and background structures.
    /// </summary>
    public static void Collect(List<Footprint> into, Submarine sub, HashSet<Submarine> subs,
        IEnumerable<OutfittingLedger.Placement> records, Func<OutfittingLedger.Placement, Vector2> recordLocal,
        Func<OutfittingLedger.Placement, Vector2> recordSize, bool includeStructures)
    {
        into.Clear();
        var recordItems = new HashSet<Item>();
        foreach (var p in records)
        {
            if (p.LiveItem is { } li) { recordItems.Add(li); }
            if (p.State == OutfittingLedger.State.Missing || OutfittingLedger.FindPrefab(p.Item) is not { } prefab) { continue; }
            bool goingAway = p.State is OutfittingLedger.State.RemovalDraft or OutfittingLedger.State.PendingRemoval;
            float z = p.HasWantedLook || p.LiveItem is not { Removed: false } live ? OutfittingLedger.EffectiveDepth(p) : live.SpriteDepth;
            // the sub's own items in the change list are only in the way while they're being restored (removed = gone)
            bool there = p.Original ? goingAway : !goingAway;
            into.Add(Make(recordLocal(p), recordSize(p), z, prefab, OverlapGroup.Outfitting, Classify(prefab).Solid && there, p.Id, p.LiveItem));
        }

        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine == null || !subs.Contains(item.Submarine) || item.ParentInventory != null ||
                item.HiddenInGame || item.IsHidden || item.Sprite == null || recordItems.Contains(item) ||
                item.GetComponent<Barotrauma.Items.Components.Wire>() != null)
            {
                continue;
            }
            ItemRules rules = Classify(item.Prefab);
            into.Add(Make(item.WorldPosition - sub.Position, RotatedBounds(new Vector2(item.Rect.Width, item.Rect.Height), item.RotationRad), item.SpriteDepth, item.Prefab, rules.Group, rules.Solid, null, item));
        }

        if (!includeStructures) { return; }
        foreach (MapEntity e in MapEntity.MapEntityList)
        {
            if (e is not Structure s || s.Removed || s.Submarine == null || !subs.Contains(s.Submarine) || s.HiddenInGame || s.Sprite == null) { continue; }
            into.Add(Make(s.WorldPosition - sub.Position, new Vector2(s.Rect.Width, s.Rect.Height), s.SpriteDepth, null,
                s.HasBody ? OverlapGroup.Walls : OverlapGroup.Background, false, null, null));
        }
    }

    /// <summary>Hitbox of another solid item for the overlap rule (its own outfitting.hitbox, or the campaign's solid hitbox size).</summary>
    public static Vector2 SolidHitbox(Footprint f) => f.Size * f.HitboxScale;

    /// <summary>
    /// Checks the placement rules for an area, by the placed item's mode: free = no rules; restrictive = the solid rule
    /// (other solid items count with their shrunk hitbox, the record itself is skipped) + the hull rule; unrestrictive =
    /// the hull rule only.
    /// </summary>
    public static PlacementProblem Check(Vector2 centre, Vector2 size, PlacementMode selfMode, int? selfRecordId,
        List<Footprint> footprints, Submarine sub, IReadOnlyCollection<Hull> hulls)
    {
        if (selfMode == PlacementMode.Free) { return PlacementProblem.None; }
        if (selfMode == PlacementMode.Restrictive)
        {
            foreach (Footprint f in footprints)
            {
                if (!f.Solid || (selfRecordId != null && f.RecordId == selfRecordId)) { continue; }
                if (Overlaps(centre, size, f.Centre, SolidHitbox(f))) { return PlacementProblem.OverlapsSolid; }
            }
        }
        if (!IsInsideHulls(centre, size, sub, hulls)) { return PlacementProblem.OutsideHulls; }
        return PlacementProblem.None;
    }

    /// <summary>
    /// Hull rule: the centre and the four corners (pulled in a few units, so items flush with a wall still count as
    /// inside) must be in the sub's hulls; with "single hull", all in the same one.
    /// </summary>
    public static bool IsInsideHulls(Vector2 centre, Vector2 size, Submarine sub, IReadOnlyCollection<Hull> hulls)
    {
        HullRule rule = OutfittingSettings.HullRule;
        if (rule == HullRule.Off) { return true; }
        const float inset = 4f;
        Vector2 half = new Vector2(Math.Max(0f, size.X / 2f - inset), Math.Max(0f, size.Y / 2f - inset));
        Hull? first = null;
        foreach (Vector2 offset in new[] { Vector2.Zero, new Vector2(-half.X, -half.Y), new Vector2(half.X, -half.Y), new Vector2(-half.X, half.Y), half })
        {
            Hull? hull = Hull.FindHull(centre + offset + sub.Position, first, useWorldCoordinates: true);
            if (hull == null || !hulls.Contains(hull)) { return false; }
            first ??= hull;
            if (rule == HullRule.SingleHull && hull != first) { return false; }
        }
        return true;
    }

    /// <summary>
    /// Decorative sprites that are always shown (no "is active" conditions like condition or open/closed state), so a
    /// preview doesn't show layers the real item wouldn't. The conditions aren't public, so they're read from the
    /// prefab's XML (same order as prefab.DecorativeSprites); if that doesn't line up, no extra layers are drawn.
    /// </summary>
    public static DecorativeSprite[] UnconditionalDecorativeSprites(ItemPrefab prefab)
    {
        if (unconditionalDecor.TryGetValue(prefab, out var cached)) { return cached; }
        var elements = prefab.ConfigElement.Element.Elements()
            .Where(e => e.Name.LocalName.Equals("DecorativeSprite", StringComparison.OrdinalIgnoreCase)).ToList();
        DecorativeSprite[] result = Array.Empty<DecorativeSprite>();
        if (elements.Count == prefab.DecorativeSprites.Length)
        {
            result = prefab.DecorativeSprites
                .Where((ds, i) => ds.Sprite != null && !elements[i].Elements().Any(IsConditionalElement))
                .ToArray();
        }
        unconditionalDecor[prefab] = result;
        return result;

        static bool IsConditionalElement(XElement e) =>
            e.Name.LocalName.Equals("conditional", StringComparison.OrdinalIgnoreCase) ||
            e.Name.LocalName.Equals("isactiveconditional", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Size of the box that holds a w × h rectangle turned by the given angle (rule checks stay axis-aligned).</summary>
    public static Vector2 RotatedBounds(Vector2 size, float rotationRad)
    {
        if (Math.Abs(rotationRad) < 0.0001f) { return size; }
        float c = Math.Abs(MathF.Cos(rotationRad)), s = Math.Abs(MathF.Sin(rotationRad));
        return new Vector2(size.X * c + size.Y * s, size.X * s + size.Y * c);
    }

    /// <summary>
    /// Draws a prefab's main sprite plus its unconditional decorative sprites (same placement maths as the vanilla
    /// submarine preview). <paramref name="drawPos"/> is in draw space: either screen pixels, or world units with Y flipped
    /// (x, -y) inside a camera-transformed batch. <paramref name="unitsToDraw"/> converts world units to draw units
    /// (1 in a world batch, pixels-per-unit on screen). <paramref name="baseDepth"/> = layer depth of the main sprite;
    /// decorative sprites keep their depth relative to it, as in game. <paramref name="rotationRad"/> = the item's rotation
    /// (Item.RotationRad: clockwise on screen); decorative layers turn around the item's centre like vanilla's
    /// Item.DrawDecorativeSprites.
    /// </summary>
    public static void DrawPrefabLayers(SpriteBatch spriteBatch, ItemPrefab prefab, Vector2 drawPos, float unitsToDraw,
        float itemScale, Color color, float? baseDepth, bool flipX = false, float rotationRad = 0f)
    {
        if (prefab.Sprite is not { } sprite) { return; }
        float scale = itemScale * unitsToDraw;
        // mirrored like the game does it (Item.FlipX): the sprites flip, decorative layers' offsets mirror
        SpriteEffects flip = flipX ? SpriteEffects.FlipHorizontally : SpriteEffects.None;

        // In a depth-sorted batch the depths order the layers. Without one (screen-space ghosts in a deferred batch) the
        // layers are drawn back to front here instead.
        IEnumerable<DecorativeSprite> decor = UnconditionalDecorativeSprites(prefab);
        if (baseDepth == null) { decor = decor.OrderByDescending(ds => ds.Sprite.Depth); }
        bool mainDrawn = false;
        foreach (DecorativeSprite ds in decor)
        {
            if (baseDepth == null && !mainDrawn && ds.Sprite.Depth < sprite.Depth) { DrawMain(); }
            float offsetState = 0f, rotationState = 0f, scaleState = 0f;
            // y-up offset, turned the way vanilla does it (it passes -RotationRad, negated again when mirrored)
            Vector2 offset = ds.GetOffset(ref offsetState, Vector2.Zero, flipX ? rotationRad : -rotationRad) * scale;
            if (flipX) { offset.X = -offset.X; }
            float rotation = rotationRad + ds.GetRotation(ref rotationState, 0f);
            Vector2 dsScale = ds.GetScale(ref scaleState, 0f) * scale;
            float? depth = baseDepth is float d ? Math.Min(d + (ds.Sprite.Depth - sprite.Depth), 0.999f) : null;
            ds.Sprite.Draw(spriteBatch, drawPos + new Vector2(offset.X, -offset.Y), color, ds.Sprite.Origin, rotation, dsScale,
                sprite.effects ^ ds.Sprite.effects ^ flip, depth);
        }
        if (!mainDrawn) { DrawMain(); }

        void DrawMain()
        {
            mainDrawn = true;
            sprite.Draw(spriteBatch, drawPos, color, sprite.Origin, rotationRad, scale, sprite.effects ^ flip, baseDepth);
        }
    }
}
