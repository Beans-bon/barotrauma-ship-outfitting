using Barotrauma;
using State = ShipOutfitting.Outfitting.OutfittingLedger.State;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// The structural / amenities budgets of a sub (user decisions 2026-12-01):
///  - Capacity = base + per tier above 1 + per level of the "Outfitting capacity" upgrade (numbers from the budget
///    preset the campaign uses; presets come from the catalogs, see OutfittingBudgetConfig). No class bonuses.
///  - An item's cost depends on the sub's class (OutfittingCostTable: the default list, or the class's own list).
///  - Only items placed with Outfitting count. "Confirmed" = what the sub will have once applied changes are carried out
///    (installed + pending; pending removals and missing items don't count). The layout (drafts, removal marks) is the
///    change on top of that.
///  - Over budget is a hard block for Apply (like the placement rules; the "Placement rules" campaign setting switches it
///    off), but only for a pool the layout adds to, so a sub that's already over (e.g. after switching to a lower tier)
///    can still apply removals.
/// </summary>
internal static class OutfittingBudget
{
    /// <summary>Confirmed = installed + pending; Queued = laid-out drafts; Freed = items marked for removal (not confirmed).</summary>
    public readonly record struct Usage(OutfittingCost Capacity, OutfittingCost Confirmed, OutfittingCost Queued, OutfittingCost Freed)
    {
        public OutfittingCost Layout => Queued - Freed;
        public OutfittingCost Projected => Confirmed + Layout;
        public bool StructuralBlocked => Layout.Structural > 0 && Projected.Structural > Capacity.Structural;
        public bool AmenitiesBlocked => Layout.Amenities > 0 && Projected.Amenities > Capacity.Amenities;
        public bool Blocked => StructuralBlocked || AmenitiesBlocked;

        /// <summary>Would adding this cost on top of the layout go over a budget it uses?</summary>
        public bool WouldExceed(OutfittingCost cost, out bool structural, out bool amenities)
        {
            OutfittingCost after = Projected + cost;
            structural = cost.Structural > 0 && after.Structural > Capacity.Structural;
            amenities = cost.Amenities > 0 && after.Amenities > Capacity.Amenities;
            return structural || amenities;
        }
    }

    public static SubmarineClass ClassOf(Submarine sub) => sub.Info?.SubmarineClass ?? SubmarineClass.Undefined;

    public static int TierOf(Submarine sub) => Math.Max(1, sub.Info?.Tier ?? 1);

    /// <summary>Level of the Outfitting capacity upgrade bought for this sub (0 if none, or not in a campaign).</summary>
    public static int UpgradeLevel(Submarine sub)
    {
        if (GameMain.GameSession?.Campaign?.UpgradeManager is not { } manager) { return 0; }
        if (UpgradePrefab.Find(OutfittingDefinitions.CapacityUpgrade) is not { } prefab ||
            UpgradeCategory.Find(OutfittingDefinitions.CapacityUpgradeCategory) is not { } category) { return 0; }
        try { return manager.GetUpgradeLevel(prefab, category, sub.Info); }
        catch { return 0; }
    }

    /// <summary>The budget preset picked for this campaign: the admin's custom numbers, or a catalog preset (falls back to "standard").</summary>
    public static OutfittingBudgetConfig Preset =>
        OutfittingSettings.BudgetPreset == OutfittingSettings.CustomPresetId ? OutfittingSettings.CustomBudget : OutfittingDefinitions.Preset(OutfittingSettings.BudgetPreset);

    public static OutfittingCost Capacity(Submarine sub)
    {
        OutfittingBudgetConfig cfg = Preset;
        return cfg.Base + cfg.PerTier * (TierOf(sub) - 1) + cfg.PerUpgradeLevel * UpgradeLevel(sub);
    }

    /// <summary>Everything an item costs on this sub (its class's list if it has one, otherwise the default).</summary>
    public static OutfittingPrice PriceOf(Identifier item, Submarine sub) =>
        OutfittingLedger.FindPrefab(item) is { } prefab ? OutfittingDefinitions.Get(prefab).Costs.For(ClassOf(sub)) : OutfittingPrice.Free;

    /// <summary>The budget points an item uses on this sub.</summary>
    public static OutfittingCost CostOf(Identifier item, Submarine sub) => PriceOf(item, sub).Budget;

    public static Usage Calculate(Submarine sub)
    {
        OutfittingCost confirmed = OutfittingCost.Zero, queued = OutfittingCost.Zero, freed = OutfittingCost.Zero;
        foreach (var p in OutfittingLedger.PlacedFor(sub))
        {
            OutfittingCost cost = CostOf(p.Item, sub);
            switch (p.State)
            {
                case State.Installed:
                case State.Pending:
                case State.PendingChange:
                case State.ChangeDraft: // an edit doesn't change the cost
                    confirmed += cost;
                    break;
                case State.RemovalDraft:
                    confirmed += cost;
                    freed += cost;
                    break;
                case State.Draft:
                    queued += cost;
                    break;
                // PendingRemoval (confirmed to go), Missing (gone): don't count
            }
        }
        return new Usage(Capacity(sub), confirmed, queued, freed);
    }
}
