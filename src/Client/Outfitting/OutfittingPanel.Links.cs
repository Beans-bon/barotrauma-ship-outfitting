using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using LinkState = ShipOutfitting.Outfitting.OutfittingLinks.LinkState;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Linking in the window (M10, see OutfittingLinks). While a placed item that can link is selected, everything it can
/// link to is shown in lavender (available: dashed outline, faint tint; linked: solid, lighter, filled) and its links are
/// drawn as lines (applied: solid; added in the layout: dashed; removed in the layout: dashed red). Holding Space and clicking an outlined item links or unlinks it (instead of selecting or
/// dragging); the change goes into the change list like a move.
/// </summary>
internal sealed partial class OutfittingPanel
{
    /// <summary>Lavender: not used for anything else in the view. Available targets: dashed; linked ones: solid, filled, lighter.</summary>
    private static readonly Color LinkColor = new Color(175, 140, 255);
    private static readonly Color LinkedColor = new Color(225, 210, 255);
    private static string LinkHint => T("link.hint");

    private List<OutfittingLinks.Target> linkTargets = new();
    private List<OutfittingLinks.Partner> linkPartners = new();
    private (int? Id, int Version, int Content) linkCacheKey;
    private float linkCacheTimer;
    private string? hoveredLinkKey;
    private bool linkMode;
    private GUITextBlock? linkHintText;

    /// <summary>The selected record's targets and links, recomputed when something changes (and a few times a second, for items that move).</summary>
    private void UpdateLinks(float deltaTime, OutfittingLedger.Placement? selected)
    {
        linkCacheTimer -= deltaTime;
        var key = (selected?.Id, OutfittingLedger.Version, OutfittingLedger.SubContentVersion);
        if (key != linkCacheKey || linkCacheTimer <= 0f)
        {
            linkCacheKey = key;
            linkCacheTimer = 0.5f;
            if (selected != null && sub != null)
            {
                linkTargets = OutfittingLinks.TargetsFor(selected, sub);
                linkPartners = OutfittingLinks.PartnersOf(selected, sub);
            }
            else
            {
                linkTargets.Clear();
                linkPartners.Clear();
            }
        }

        linkMode = selected != null && linkTargets.Count > 0 && selectedPlaceable == null && draggingId == null &&
                   PlayerInput.KeyDown(Keys.Space) && GUI.KeyboardDispatcher.Subscriber is not GUITextBox;

        // the target under the mouse (the smallest, if several overlap)
        hoveredLinkKey = null;
        if (hoverLocal is Vector2 mouse)
        {
            float bestArea = float.MaxValue;
            foreach (var t in linkTargets)
            {
                if (TargetRect(t) is not var (centre, size)) { continue; }
                if (Math.Abs(mouse.X - centre.X) > size.X / 2f || Math.Abs(mouse.Y - centre.Y) > size.Y / 2f) { continue; }
                float area = size.X * size.Y;
                if (area < bestArea) { bestArea = area; hoveredLinkKey = t.Key; }
            }
        }
    }

    /// <summary>Space + click on a target: link / unlink it (a click next to the targets does nothing while linking).</summary>
    private void HandleLinkClick(OutfittingLedger.Placement? selected)
    {
        if (!linkMode || selected == null || sub == null || !PlayerInput.PrimaryMouseButtonClicked()) { return; }
        if (hoveredLinkKey is not string key) { return; }
        if (OutfittingLedger.LinkProblem(selected, key, sub) is { Length: > 0 } problem) { Flash(OutfittingText.Show(OutfittingText.Msg("notice.cantlink", ("reason", problem)))); }
        else { OutfittingActions.ToggleLink(selected, key, sub); }
        linkCacheKey = default; // refresh at once
    }

    /// <summary>Where a target is in sub-local space (centre, size).</summary>
    private (Vector2 Centre, Vector2 Size)? TargetRect(OutfittingLinks.Target t)
    {
        if (t.Record is { } q) { return (RecordLocal(q), RecordSize(q)); }
        if (t.Item is { Removed: false } item) { return (item.Position, new Vector2(item.Rect.Width, item.Rect.Height)); }
        return null;
    }

    /// <summary>Where the other end of a link is (sub-local), or null if it can't be found.</summary>
    private Vector2? PartnerLocal(OutfittingLinks.Partner partner)
    {
        foreach (var t in linkTargets)
        {
            if (t.Key == partner.Key && TargetRect(t) is var (centre, _)) { return centre; }
        }
        if (OutfittingLinks.PlacementIdOf(partner.Key) is int id) { return FindRecord(id) is { } q ? RecordLocal(q) : null; }
        return sub != null && OutfittingLinks.Resolve(partner.Key, sub) is { } item ? item.Position : null;
    }

    private void DrawLinks(SpriteBatch spriteBatch, Rectangle view)
    {
        if (FindRecord(selectedPlacementId) is not { } selected || sub == null) { return; }
        if (linkTargets.Count == 0 && linkPartners.Count == 0) { return; }

        // what it can link to: available = dashed lavender + a faint tint, linked = solid, lighter, filled; under the mouse
        // while Space is held: white and thicker
        foreach (var t in linkTargets)
        {
            if (TargetRect(t) is not var (centre, size) || LocalRectToScreen(centre, size) is not Rectangle r) { continue; }
            Rectangle clipped = Rectangle.Intersect(r, view);
            if (clipped.Width <= 0 || clipped.Height <= 0) { continue; }
            bool hovered = linkMode && t.Key == hoveredLinkKey;
            if (t.Linked)
            {
                GUI.DrawRectangle(spriteBatch, clipped, LinkedColor * 0.2f, isFilled: true);
                DrawOutline(spriteBatch, view, r, hovered ? Color.White : LinkedColor, hovered ? 4 : 3);
            }
            else
            {
                GUI.DrawRectangle(spriteBatch, clipped, LinkColor * (linkMode ? 0.14f : 0.08f), isFilled: true);
                if (hovered) { DrawOutline(spriteBatch, view, r, Color.White, 4); }
                else { DrawDashedOutline(spriteBatch, clipped, LinkColor * (linkMode ? 1f : 0.85f), GUI.IntScale(2)); }
            }
        }

        // its links: applied = solid, added in the layout = dashed, removed in the layout = dashed red
        if (LocalToScreen(RecordLocal(selected)) is not Vector2 from) { return; }
        foreach (var partner in linkPartners)
        {
            if (PartnerLocal(partner) is not Vector2 local || LocalToScreen(local) is not Vector2 to) { continue; }
            if (ClipToRect(from, to, view) is not var (a, b)) { continue; }
            switch (partner.State)
            {
                case LinkState.Applied: GUI.DrawLine(spriteBatch, a, b, LinkedColor, width: 2); break;
                case LinkState.Adding: DrawDashedLine(spriteBatch, a, b, LinkedColor, 2); break;
                default: DrawDashedLine(spriteBatch, a, b, BlockedColor * 0.8f, 2); break;
            }
        }

        // what a click would do
        if (linkMode)
        {
            string text = hoveredLinkKey is string key && linkTargets.FirstOrDefault(t => t.Key == key) is { Key: not null } target
                ? (target.Linked ? T("link.click.unlink", ("item", TargetName(target))) : T("link.click.link", ("item", TargetName(target))))
                : T("link.click");
            GUI.DrawString(spriteBatch, PlayerInput.MousePosition + new Vector2(18, 18), text, LinkColor, Color.Black * 0.75f, 3, GUIStyle.SmallFont);
        }
    }

    private static int DashLength => GUI.IntScale(8);
    private static int DashGap => GUI.IntScale(5);

    /// <summary>A dashed rectangle outline drawn inside r (already clipped to the view); dash / gap default to the link targets' density.</summary>
    private static void DrawDashedOutline(SpriteBatch spriteBatch, Rectangle r, Color color, int thickness, int? dash = null, int? gap = null)
    {
        int dashLength = dash ?? DashLength;
        int step = dashLength + (gap ?? DashGap);
        for (int x = r.Left; x < r.Right; x += step)
        {
            int w = Math.Min(dashLength, r.Right - x);
            GUI.DrawRectangle(spriteBatch, new Rectangle(x, r.Top, w, thickness), color, isFilled: true);
            GUI.DrawRectangle(spriteBatch, new Rectangle(x, r.Bottom - thickness, w, thickness), color, isFilled: true);
        }
        for (int y = r.Top; y < r.Bottom; y += step)
        {
            int h = Math.Min(dashLength, r.Bottom - y);
            GUI.DrawRectangle(spriteBatch, new Rectangle(r.Left, y, thickness, h), color, isFilled: true);
            GUI.DrawRectangle(spriteBatch, new Rectangle(r.Right - thickness, y, thickness, h), color, isFilled: true);
        }
    }

    private static void DrawDashedLine(SpriteBatch spriteBatch, Vector2 a, Vector2 b, Color color, int width)
    {
        float length = Vector2.Distance(a, b);
        if (length < 1f) { return; }
        Vector2 dir = (b - a) / length;
        for (float d = 0f; d < length; d += DashLength + DashGap)
        {
            GUI.DrawLine(spriteBatch, a + dir * d, a + dir * Math.Min(d + DashLength, length), color, width: width);
        }
    }

    private static string TargetName(OutfittingLinks.Target t) =>
        t.Record is { } q ? OutfittingLedger.DisplayName(q) : t.Item?.Name ?? "?";

    /// <summary>The part of a line inside a rectangle (Liang–Barsky), or null if none of it is.</summary>
    private static (Vector2, Vector2)? ClipToRect(Vector2 a, Vector2 b, Rectangle rect)
    {
        float t0 = 0f, t1 = 1f;
        Vector2 d = b - a;
        bool Clip(float p, float q)
        {
            if (Math.Abs(p) < 0.0001f) { return q >= 0f; }
            float r = q / p;
            if (p < 0f) { if (r > t1) { return false; } if (r > t0) { t0 = r; } }
            else { if (r < t0) { return false; } if (r < t1) { t1 = r; } }
            return true;
        }
        if (!Clip(-d.X, a.X - rect.Left) || !Clip(d.X, rect.Right - a.X) ||
            !Clip(-d.Y, a.Y - rect.Top) || !Clip(d.Y, rect.Bottom - a.Y)) { return null; }
        return (a + d * t0, a + d * t1);
    }

    /// <summary>The selection box's link line: how many links, and how to link (empty when there's nothing it could link to).</summary>
    private string LinkHintFor(OutfittingLedger.Placement p)
    {
        if (sub == null) { return ""; }
        int count = OutfittingLinks.PartnersOf(p, sub).Count(l => l.State != LinkState.Removing);
        if (count == 0 && OutfittingLinks.TargetsFor(p, sub).Count == 0) { return ""; }
        return $"{(count == 1 ? T("links.one") : T("links.many", ("count", count)))} · {LinkHint}";
    }

    /// <summary>For the change list: " · 2 links" (nothing without links).</summary>
    private string LinkCountText(OutfittingLedger.Placement p)
    {
        if (sub == null) { return ""; }
        int count = OutfittingLinks.PartnersOf(p, sub).Count(l => l.State != LinkState.Removing);
        return count == 0 ? "" : " · " + (count == 1 ? T("links.one") : T("links.many", ("count", count)));
    }
}
