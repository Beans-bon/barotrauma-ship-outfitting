using System.Globalization;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Marks and materials (M09, user decisions 2026-12-23):
///  - Taken at Apply, for the items newly laid out: marks from the campaign bank (shared in multiplayer), materials
///    found the way vanilla upgrades find them (CargoManager.FindAllItemsOnPlayerAndAllowedSubs: the payer's inventory
///    plus the sub's storage), matched by exact identifier. Laying out costs nothing.
///  - Removals in the same Apply count against the cost ("Refundable installs" setting, with its marks / materials %):
///    only the difference is paid; what's left over comes back ("Returns", see OutfittingLedger.ApplyAmounts).
///  - Refunds: marks back to the bank; materials into the recipient's inventory as far as they fit, the rest (or all of
///    them if there's no recipient) delivered to the sub's cargo on departure, like a store purchase.
/// The checks (BillFor) also run on multiplayer clients, read-only, to show the bill and grey out Apply.
/// </summary>
internal static class OutfittingPayment
{
    /// <summary>Materials waiting to be delivered to the sub on departure (saved with the campaign).</summary>
    private static readonly List<(Identifier Item, int Count)> pendingDeliveries = new();

    public static Wallet? Bank => GameMain.GameSession?.Campaign?.Bank;

    /// <summary>Marks + materials (per item prefab): a cost, a credit, what's paid or what comes back.</summary>
    public sealed class Amounts
    {
        public int Marks { get; set; }
        public Dictionary<ItemPrefab, int> Materials { get; } = new();

        public bool IsEmpty => Marks <= 0 && Materials.Values.All(c => c <= 0);

        public void Add(int marks, IEnumerable<(ItemPrefab Item, int Count)> materials)
        {
            Marks += marks;
            foreach (var (item, count) in materials)
            {
                if (count > 0) { Materials[item] = Materials.TryGetValue(item, out int c) ? c + count : count; }
            }
        }

        public List<(Identifier Item, int Count)> MaterialList() =>
            Materials.Where(m => m.Value > 0).Select(m => (m.Key.Identifier, m.Value)).ToList();

        public static Amounts Of(IEnumerable<OutfittingPrice> prices)
        {
            var a = new Amounts();
            foreach (OutfittingPrice price in prices) { a.Add(price.Marks, price.Materials); }
            return a;
        }

        /// <summary>cost − credit, per resource: (what still has to be paid, what's left of the credit).</summary>
        public static (Amounts Pay, Amounts Returns) Net(Amounts cost, Amounts credit)
        {
            var pay = new Amounts { Marks = Math.Max(0, cost.Marks - credit.Marks) };
            var returns = new Amounts { Marks = Math.Max(0, credit.Marks - cost.Marks) };
            foreach (ItemPrefab item in cost.Materials.Keys.Union(credit.Materials.Keys))
            {
                int c = cost.Materials.GetValueOrDefault(item), r = credit.Materials.GetValueOrDefault(item);
                if (c > r) { pay.Materials[item] = c - r; }
                else if (r > c) { returns.Materials[item] = r - c; }
            }
            return (pay, returns);
        }
    }

    /// <summary>Materials the payer can use: their inventory and the sub's storage, as vanilla upgrades do.</summary>
    public static List<Item> AvailableMaterials(Character? payer) =>
        CargoManager.FindAllItemsOnPlayerAndAllowedSubs(payer).Where(i => !i.Removed).ToList();

    /// <summary>One material of a bill: how many are needed and how many the payer can reach.</summary>
    public readonly record struct MaterialNeed(ItemPrefab Item, int Need, int Have)
    {
        public bool Enough => Have >= Need;
    }

    /// <summary>What Apply takes (next to what the payer has) and what it gives back.</summary>
    public sealed record Bill(int Marks, int Balance, IReadOnlyList<MaterialNeed> Materials, int ReturnMarks, IReadOnlyList<(ItemPrefab Item, int Count)> ReturnMaterials)
    {
        public static readonly Bill Empty = new(0, 0, Array.Empty<MaterialNeed>(), 0, Array.Empty<(ItemPrefab, int)>());
        public bool IsFree => Marks == 0 && Materials.Count == 0;
        public bool HasReturns => ReturnMarks > 0 || ReturnMaterials.Count > 0;
        public bool EnoughMarks => Balance >= Marks;
        public bool CanPay => EnoughMarks && Materials.All(m => m.Enough);

        /// <summary>"" if it can be paid, else a short reason ("not enough marks (need 300, have 120)"; an OutfittingText message).</summary>
        public string Problem
        {
            get
            {
                if (Marks > 0 && !EnoughMarks) { return OutfittingText.Msg("reason.notenoughmarks", ("need", Marks), ("have", Balance)); }
                var missing = Materials.Where(m => !m.Enough)
                    .Select(m => OutfittingText.Msg("reason.missingitem", ("count", m.Need - m.Have), ("item", OutfittingText.Item(m.Item.Identifier)))).ToList();
                return missing.Count > 0 ? OutfittingText.Msg("reason.missing", ("items", OutfittingText.List(missing))) : "";
            }
        }
    }

    /// <summary>The bill for these amounts (looks through the sub's items for materials: don't call every frame).</summary>
    public static Bill BillFor(Amounts pay, Amounts returns, Character? payer)
    {
        int balance = pay.Marks > 0 ? Bank?.Balance ?? 0 : 0;
        var needs = new List<MaterialNeed>();
        if (pay.Materials.Count > 0)
        {
            var available = AvailableMaterials(payer);
            needs = pay.Materials.Where(m => m.Value > 0)
                .Select(m => new MaterialNeed(m.Key, m.Value, available.Count(i => i.Prefab == m.Key)))
                .OrderBy(m => m.Item.Name.Value)
                .ToList();
        }
        var back = returns.Materials.Where(m => m.Value > 0).Select(m => (m.Key, m.Value)).OrderBy(m => m.Key.Name.Value).ToList();
        return new Bill(Math.Max(0, pay.Marks), balance, needs, Math.Max(0, returns.Marks), back);
    }

    /// <summary>Takes the marks and materials (server / single player). False (and why) if they can't all be paid.</summary>
    public static bool TryPay(Amounts pay, Character? payer, out string error)
    {
        error = BillFor(pay, new Amounts(), payer).Problem;
        if (error.Length > 0) { error = OutfittingText.Msg("notice.cantapply", ("reason", error)); return false; }
        if (pay.Marks > 0) { Bank?.Deduct(pay.Marks); }
        if (pay.Materials.Count > 0)
        {
            var available = AvailableMaterials(payer);
            foreach (var (prefab, count) in pay.Materials)
            {
                foreach (Item item in available.Where(i => i.Prefab == prefab).Take(count))
                {
                    Entity.Spawner?.AddItemToRemoveQueue(item);
                }
            }
            if (GameMain.NetworkMember != null && payer?.Inventory != null) { payer.Inventory.CreateNetworkEvent(); }
        }
        if (!pay.IsEmpty)
        {
            Plugin.Log.NewMessage($"{Plugin.LogPrefix} Outfitting: paid {pay.Marks} mk" +
                string.Concat(pay.Materials.Select(m => $", {m.Value}× {m.Key.Identifier}")), Color.LightGreen);
        }
        return true;
    }

    /// <summary>Gives marks back to the bank and materials to the recipient (whatever doesn't fit: to the sub on departure).</summary>
    public static void Refund(int marks, IEnumerable<(Identifier Item, int Count)> materials, Character? recipient)
    {
        if (GameMain.NetworkMember is { IsClient: true }) { return; }
        if (marks > 0) { Bank?.Give(marks); }
        foreach (var (id, count) in materials)
        {
            if (count <= 0 || ItemPrefab.Find(string.Empty, id) is not { } prefab) { continue; }
            int toInventory = 0;
            if (recipient is { Removed: false, IsDead: false, Inventory: { } inventory } && Entity.Spawner != null)
            {
                toInventory = Math.Min(count, inventory.HowManyCanBePut(prefab));
                for (int i = 0; i < toInventory; i++) { Entity.Spawner.AddItemToSpawnQueue(prefab, inventory); }
            }
            if (count - toInventory > 0) { AddPending(id, count - toInventory); }
        }
        // already under way (a removal carried out on departure): deliver now, not on the next departure
        if (pendingDeliveries.Count > 0 && Level.Loaded is { Type: not LevelData.LevelType.Outpost } && Submarine.MainSub is { } sub)
        {
            DeliverPending(sub);
        }
        if (marks > 0 || materials.Any())
        {
            Plugin.Log.NewMessage($"{Plugin.LogPrefix} Outfitting: refunded {marks} mk" +
                string.Concat(materials.Select(m => $", {m.Count}× {m.Item}")), Color.LightGreen);
        }
    }

    private static void AddPending(Identifier id, int count)
    {
        int i = pendingDeliveries.FindIndex(p => p.Item == id);
        if (i >= 0) { pendingDeliveries[i] = (id, pendingDeliveries[i].Count + count); }
        else { pendingDeliveries.Add((id, count)); }
    }

    /// <summary>On departure: refunded materials that didn't fit in an inventory go to the sub's cargo, like store purchases.</summary>
    public static void DeliverPending(Submarine sub)
    {
        if (pendingDeliveries.Count == 0 || GameMain.NetworkMember is { IsClient: true }) { return; }
        if (GameMain.GameSession?.Campaign?.CargoManager is not { } cargo) { return; }
        var items = pendingDeliveries
            .Select(p => (Prefab: ItemPrefab.Find(string.Empty, p.Item), p.Count))
            .Where(p => p.Prefab != null)
            .Select(p => new PurchasedItem(p.Prefab!, p.Count, buyerCharacterInfoId: 0))
            .ToList();
        CargoManager.DeliverItemsToSub(items, sub, cargo);
        Plugin.Log.NewMessage($"{Plugin.LogPrefix} Outfitting: delivered refunded materials to the sub: " +
            string.Join(", ", pendingDeliveries.Select(p => $"{p.Count}× {p.Item}")), Color.LightGreen);
        pendingDeliveries.Clear();
    }

    // ── save / load ───────────────────────────────────────────────────────────

    public static void ClearPending() => pendingDeliveries.Clear();

    public static void LoadPending(XElement root)
    {
        pendingDeliveries.Clear();
        pendingDeliveries.AddRange(ParseItemList(root.GetAttributeString("pendingdeliveries", "")));
    }

    public static void SavePending(XElement root)
    {
        if (pendingDeliveries.Count > 0) { root.Add(new XAttribute("pendingdeliveries", FormatItemList(pendingDeliveries))); }
    }

    /// <summary>"steel:2;plastic:3" ↔ list (the same pair format as the catalogs' cost lists).</summary>
    public static List<(Identifier Item, int Count)> ParseItemList(string text)
    {
        var list = new List<(Identifier, int)>();
        foreach (string pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] kv = pair.Split(':', StringSplitOptions.TrimEntries);
            if (kv.Length == 2 && int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n > 0)
            {
                list.Add((kv[0].ToIdentifier(), n));
            }
        }
        return list;
    }

    public static string FormatItemList(IEnumerable<(Identifier Item, int Count)> list) =>
        string.Join(";", list.Select(p => $"{p.Item}:{p.Count.ToString(CultureInfo.InvariantCulture)}"));
}
