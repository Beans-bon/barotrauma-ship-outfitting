using System.Globalization;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace ShipOutfitting.Outfitting;

/// <summary>Where planned items may go relative to the sub's rooms.</summary>
internal enum HullRule { Off, InsideHulls, SingleHull }

/// <summary>
/// Outfitting campaign settings (Settings → Campaign): stored in the campaign save (inside the &lt;Outfitting&gt;
/// element, see OutfittingLedger). A new campaign starts with the defaults. Only an admin can change them; everyone else
/// sees them read-only (see CanManage). Per-player view settings are separate (OutfittingViewSettings).
///
/// Which items are placeable or solid comes only from the catalogs (OutfittingDefinitions); the per-campaign item lists
/// were removed in M05 (user decision 2026-12-23).
///
/// Multiplayer (M07): the server owns these and sends them to the clients with every sync (OutfittingNet). A client's
/// window changes its copy and the change is sent to the server as a request (LocalChange → OutfittingNet), which only
/// takes it from someone with the ManageCampaign permission.
/// </summary>
internal static class OutfittingSettings
{
    private const string ElementName = "Settings";

    /// <summary>How big other solid items' hitboxes count, in % of their size (user decision 2026-12-23: shown as a size, 90 %, instead of "shrink 10 %").</summary>
    public const int DefaultHitboxSizePercent = 90;
    public const int MinHitboxSizePercent = 50;
    public const HullRule DefaultHullRule = HullRule.InsideHulls;
    public const int MaxBudgetValue = 9999;

    /// <summary>The budget dropdown's extra entry: the admin's own numbers instead of a catalog preset.</summary>
    public static readonly Identifier CustomPresetId = "custom".ToIdentifier();

    /// <summary>false (default) = Apply installs right away; true = applied changes wait until the sub departs.</summary>
    public static bool ApplyOnDeparture { get; private set; }
    /// <summary>true (default) = only admins can press Apply / Discard (multiplayer; in single player you're the admin).</summary>
    public static bool AdminOnlyApply { get; private set; } = true;
    /// <summary>Placement rules (overlap, rooms, budget blocks). Settings → Campaign → "Placement rules" (was a header tick box until M06).</summary>
    public static bool RulesEnabled { get; private set; } = true;
    public static HullRule HullRule { get; private set; } = DefaultHullRule;
    /// <summary>Other solid items' hitboxes count at this % of their size (per axis) when checking overlaps, unless they have their own outfitting.hitbox.</summary>
    public static int HitboxSizePercent { get; private set; } = DefaultHitboxSizePercent;
    /// <summary>A catalog preset id (see OutfittingDefinitions.Presets), or "custom" (then CustomBudget applies).</summary>
    public static Identifier BudgetPreset { get; private set; } = OutfittingBudgetConfig.StandardId;
    public static OutfittingBudgetConfig CustomBudget { get; private set; } = OutfittingBudgetConfig.Standard with { Id = CustomPresetId };
    /// <summary>"Refundable installs": removing an installed item gives back part of what it cost (M09; on by default).</summary>
    public static bool Refunds { get; private set; } = true;
    public const int DefaultRefundMarksPercent = 50, DefaultRefundMaterialsPercent = 100;
    /// <summary>How much of the paid marks / materials a removal gives back, in % (user decision 2026-12-23: 50 / 100). Rounded down.</summary>
    public static int RefundMarksPercent { get; private set; } = DefaultRefundMarksPercent;
    public static int RefundMaterialsPercent { get; private set; } = DefaultRefundMaterialsPercent;
    /// <summary>Doors and hatches count as solid at their full size, so restrictive items keep clear of them (2026-12-23; on by default).</summary>
    public static bool DoorsSolid { get; private set; } = true;
    /// <summary>
    /// "Remove any item": players can remove any of the sub's own items in the window, not just the ones a catalog marks
    /// outfitting.removable (user request 2026-12-29; off by default). Wires, doors and docking ports never.
    /// </summary>
    public static bool RemoveAnyItem { get; private set; }

    /// <summary>Raised by the setters (a change made here, e.g. in the window), not by loading or a server sync.</summary>
    public static event Action? LocalChange;

    /// <summary>Bumped on every change, so caches and UI can refresh.</summary>
    public static int Version { get; private set; }

    public static float HitboxScale => HitboxSizePercent / 100f;

    /// <summary>
    /// Can this player change the campaign settings (and, with AdminOnlyApply, press Apply)? Single player: always.
    /// Multiplayer: the vanilla ManageCampaign permission (the host always has it; it can be given to others).
    /// </summary>
    public static bool CanManage =>
#if CLIENT
        GameMain.Client == null || GameMain.Client.HasPermission(ClientPermissions.ManageCampaign);
#else
        true; // the server checks each request's sender (OutfittingNet)
#endif

    /// <summary>The same check for a request from a multiplayer client (server).</summary>
    public static bool CanManageAs(Client? client) => client == null || client.HasPermission(ClientPermissions.ManageCampaign);
    public static bool CanApplyAs(Client? client) => !AdminOnlyApply || CanManageAs(client);

    public static bool CanApply => !AdminOnlyApply || CanManage;

    public static void SetApplyOnDeparture(bool value) { ApplyOnDeparture = value; Changed(); }
    public static void SetAdminOnlyApply(bool value) { AdminOnlyApply = value; Changed(); }
    public static void SetRulesEnabled(bool value) { RulesEnabled = value; Changed(); }
    public static void SetHullRule(HullRule value) { HullRule = value; Changed(); }
    public static void SetHitboxSizePercent(int value) { HitboxSizePercent = Math.Clamp(value, MinHitboxSizePercent, 100); Changed(); }
    public static void SetBudgetPreset(Identifier value) { BudgetPreset = value; Changed(); }
    public static void SetCustomBudget(OutfittingBudgetConfig value) { CustomBudget = value with { Id = CustomPresetId }; Changed(); }
    public static void SetRefunds(bool value) { Refunds = value; Changed(); }
    public static void SetRefundMarksPercent(int value) { RefundMarksPercent = Math.Clamp(value, 0, 100); Changed(); }
    public static void SetRefundMaterialsPercent(int value) { RefundMaterialsPercent = Math.Clamp(value, 0, 100); Changed(); }
    public static void SetDoorsSolid(bool value) { DoorsSolid = value; Changed(); }
    public static void SetRemoveAnyItem(bool value) { RemoveAnyItem = value; Changed(); }

    private static void Changed()
    {
        Version++;
        LocalChange?.Invoke();
    }

    public static void ResetToDefaults()
    {
        ApplyOnDeparture = false;
        AdminOnlyApply = true;
        RulesEnabled = true;
        HullRule = DefaultHullRule;
        HitboxSizePercent = DefaultHitboxSizePercent;
        BudgetPreset = OutfittingBudgetConfig.StandardId;
        CustomBudget = OutfittingBudgetConfig.Standard with { Id = CustomPresetId };
        Refunds = true;
        RefundMarksPercent = DefaultRefundMarksPercent;
        RefundMaterialsPercent = DefaultRefundMaterialsPercent;
        DoorsSolid = true;
        RemoveAnyItem = false;
        Version++;
    }

    /// <summary>"Reset campaign" in the window: the defaults, sent to the server like any other change.</summary>
    public static void ResetByPlayer()
    {
        ResetToDefaults();
        LocalChange?.Invoke();
    }

    // ── network (OutfittingNet) ───────────────────────────────────────────────

    public static OutfittingSettingsData ToData() => new(
        ApplyOnDeparture, AdminOnlyApply, RulesEnabled, Refunds, RefundMarksPercent, RefundMaterialsPercent, DoorsSolid, (byte)HullRule, HitboxSizePercent, BudgetPreset,
        CustomBudget.Base.Structural, CustomBudget.Base.Amenities, CustomBudget.PerTier.Structural, CustomBudget.PerTier.Amenities,
        CustomBudget.PerUpgradeLevel.Structural, CustomBudget.PerUpgradeLevel.Amenities, RemoveAnyItem);

    /// <summary>Takes settings from the network (a server sync on clients, an admin's request on the server). No LocalChange.</summary>
    public static void FromData(OutfittingSettingsData d)
    {
        if (d == ToData()) { return; } // unchanged: no Version bump (the window rebuilds its drawer on one)
        ApplyOnDeparture = d.ApplyOnDeparture;
        AdminOnlyApply = d.AdminOnlyApply;
        RulesEnabled = d.RulesEnabled;
        Refunds = d.Refunds;
        RefundMarksPercent = Math.Clamp(d.RefundMarksPercent, 0, 100);
        RefundMaterialsPercent = Math.Clamp(d.RefundMaterialsPercent, 0, 100);
        DoorsSolid = d.DoorsSolid;
        RemoveAnyItem = d.RemoveAnyItem;
        HullRule = Enum.IsDefined(typeof(HullRule), (int)d.HullRule) ? (HullRule)d.HullRule : DefaultHullRule;
        HitboxSizePercent = Math.Clamp(d.HitboxSizePercent, MinHitboxSizePercent, 100);
        BudgetPreset = d.BudgetPreset.IsEmpty ? OutfittingBudgetConfig.StandardId : d.BudgetPreset;
        static int C(int v) => Math.Clamp(v, 0, MaxBudgetValue);
        CustomBudget = new OutfittingBudgetConfig(CustomPresetId,
            new OutfittingCost(C(d.CustomBaseStructural), C(d.CustomBaseAmenities)),
            new OutfittingCost(C(d.CustomTierStructural), C(d.CustomTierAmenities)),
            new OutfittingCost(C(d.CustomUpgradeStructural), C(d.CustomUpgradeAmenities)));
        Version++;
    }

    // ── campaign save ─────────────────────────────────────────────────────────

    public static void Load(XElement? outfittingElement)
    {
        ResetToDefaults();
        if (outfittingElement?.Element(ElementName) is not { } e) { return; }
        ApplyOnDeparture = e.GetAttributeBool("applyondeparture", false);
        AdminOnlyApply = e.GetAttributeBool("adminonlyapply", true);
        Refunds = e.GetAttributeBool("refunds", true);
        RefundMarksPercent = Math.Clamp(e.GetAttributeInt("refundmarkspercent", DefaultRefundMarksPercent), 0, 100);
        RefundMaterialsPercent = Math.Clamp(e.GetAttributeInt("refundmaterialspercent", DefaultRefundMaterialsPercent), 0, 100);
        DoorsSolid = e.GetAttributeBool("doorssolid", true);
        RemoveAnyItem = e.GetAttributeBool("removeany", false);
        RulesEnabled = e.GetAttributeBool("rules", true);
        HullRule = Enum.TryParse(e.GetAttributeString("hullrule", DefaultHullRule.ToString()), ignoreCase: true, out HullRule rule) ? rule : DefaultHullRule;
        // older saves (M05 and before) stored the shrink instead: size = 100 − shrink
        int size = e.Attribute("hitboxsizepercent") != null ? e.GetAttributeInt("hitboxsizepercent", DefaultHitboxSizePercent)
            : e.Attribute("hitboxshrinkpercent") != null ? 100 - e.GetAttributeInt("hitboxshrinkpercent", 10)
            : DefaultHitboxSizePercent;
        HitboxSizePercent = Math.Clamp(size, MinHitboxSizePercent, 100);
        BudgetPreset = e.GetAttributeIdentifier("budgetpreset", OutfittingBudgetConfig.StandardId);
        CustomBudget = new OutfittingBudgetConfig(CustomPresetId,
            ReadCost(e, "custombase", OutfittingBudgetConfig.Standard.Base),
            ReadCost(e, "customtier", OutfittingBudgetConfig.Standard.PerTier),
            ReadCost(e, "customupgrade", OutfittingBudgetConfig.Standard.PerUpgradeLevel));
        // older saves: "applyimmediately" (M04 and before, default false = at next launch) and the item lists are ignored
        Version++;
    }

    public static XElement Save() => new(ElementName,
        new XAttribute("applyondeparture", ApplyOnDeparture),
        new XAttribute("adminonlyapply", AdminOnlyApply),
        new XAttribute("refunds", Refunds),
        new XAttribute("refundmarkspercent", RefundMarksPercent.ToString(CultureInfo.InvariantCulture)),
        new XAttribute("refundmaterialspercent", RefundMaterialsPercent.ToString(CultureInfo.InvariantCulture)),
        new XAttribute("doorssolid", DoorsSolid),
        new XAttribute("removeany", RemoveAnyItem),
        new XAttribute("rules", RulesEnabled),
        new XAttribute("hullrule", HullRule.ToString()),
        new XAttribute("hitboxsizepercent", HitboxSizePercent.ToString(CultureInfo.InvariantCulture)),
        new XAttribute("budgetpreset", BudgetPreset.Value),
        new XAttribute("custombase", WriteCost(CustomBudget.Base)),
        new XAttribute("customtier", WriteCost(CustomBudget.PerTier)),
        new XAttribute("customupgrade", WriteCost(CustomBudget.PerUpgradeLevel)));

    private static OutfittingCost ReadCost(XElement e, string name, OutfittingCost fallback)
    {
        int[] v = e.GetAttributeIntArray(name, Array.Empty<int>()) ?? Array.Empty<int>();
        return v.Length == 2 ? new OutfittingCost(Math.Clamp(v[0], 0, MaxBudgetValue), Math.Clamp(v[1], 0, MaxBudgetValue)) : fallback;
    }

    private static string WriteCost(OutfittingCost c) =>
        $"{c.Structural.ToString(CultureInfo.InvariantCulture)},{c.Amenities.ToString(CultureInfo.InvariantCulture)}";
}
