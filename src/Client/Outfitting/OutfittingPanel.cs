using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using State = ShipOutfitting.Outfitting.OutfittingLedger.State;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// The Outfitting window: full-screen, standalone (on GUI.Canvas, see OutfittingUI). Shows the current submarine,
/// lets the player lay out items picked from a pull-up item drawer, and manages the change list.
///
/// Workflow: lay out (drafts, yellow; select + drag to move) → Apply → installed right away, or when the sub departs
/// (Settings → Campaign → "Changes on departure only"). Removals and edits of installed items (move, layer depth, size,
/// colour, mirroring, links) work the same way (change → Apply). Per-player view settings: Settings → View
/// (OutfittingViewSettings).
///
/// Mouse: LMB place / select / drag a selected item · RMB back to select mode (or cancel a drag) · wheel zoom ·
/// middle-drag pan · arrow keys nudge the selected item (Shift = 10 units) · Ctrl+N mirrors it · Space + LMB links /
/// unlinks (OutfittingPanel.Links.cs) · Esc closes the colour picker / settings, then the window.
///
/// Files: this one (layout, drawer, change list, selection box, views, input, overlay, settings, tooltip),
/// OutfittingPanel.Links.cs (linking), OutfittingPanel.Color.cs (colour row + picker).
///
/// Views (Settings → View):
///  - Live (default): draws the *live* submarine entities every frame with our own camera transform, using the same
///    public draw calls and pass order as the sub editor (Submarine.DrawBack / DrawPaintedColors / DrawDamageable / DrawFront).
///  - Texture: SubmarinePreview.GenerateTexture of the serialised live sub (one-off render; regenerated when our items change).
/// Hulls are drawn like the vanilla sub preview window (blue room outlines; hovered room red, its name in its top-right corner).
///
/// Spaces:
///  world    = sub-local + sub.Position          (Entity.WorldPosition; drawing uses DrawPosition, the interpolated variant)
///  sub file = sub-local - sub.HiddenSubPosition (what SaveToXElement writes, see Hull.Save)
///  sprites are drawn at (x, -y) of world positions, the camera transform maps that to screen.
/// </summary>
internal sealed partial class OutfittingPanel : IDisposable
{
    private const string FocusOption = "focus", HullsOption = "hulls", BlockersOption = "blockers", NearbyOption = "nearby";

    // player-facing texts (content/Texts, see OutfittingText)
    private static string T(string key) => OutfittingText.Get(key);
    private static string T(string key, params (string Name, object Value)[] vars) => OutfittingText.Get(key, vars);
    private const float NearbyZRange = 0.1f;

    private static readonly Color BackgroundColor = new Color(0.051f, 0.149f, 0.271f, 1.0f); // same as vanilla preview

    private static readonly Color DraftColor = new Color(255, 225, 70);
    private static readonly Color PendingColor = new Color(255, 160, 40);
    private static readonly Color InstalledColor = new Color(80, 220, 120);
    private static readonly Color ChangeDraftColor = new Color(130, 225, 255);
    private static readonly Color ChangeColor = new Color(70, 150, 255);
    private static readonly Color RemovalDraftColor = new Color(255, 150, 220);
    private static readonly Color RemovalColor = new Color(235, 80, 200);
    private static readonly Color MissingColor = new Color(235, 70, 70);
    private static readonly Color BlockedColor = new Color(255, 60, 60);
    private static readonly Color ApplyHighlightColor = new Color(70, 160, 90);
    private Color applyIdleColor, applyIdleHoverColor;
    private bool restoringDropDowns;

    private readonly Action onClose;
    private readonly Submarine? sub;
    private readonly HashSet<Submarine> subsToDraw = new();
    private readonly List<Hull> hulls = new();

    private readonly GUIFrame root;
    private readonly GUIFrame windowFrame;
    private readonly GUIFrame contentHolder;
    private readonly GUICustomComponent overlay;
    private readonly GUITextBlock modeLabel;
    private readonly GUIDropDown displayDropDown;
    private readonly GUIButton drawerToggle;
    private readonly GUIFrame drawer;
    private readonly GUIListBox itemList;
    private readonly GUITextBox drawerFilter;
    private readonly GUILayoutGroup drawerCategoryRow;
    private bool drawerOpen = true;
    private float drawerOpenState = 1f;
    private readonly GUIFrame sideColumn;
    private readonly GUICustomComponent budgetBars;
    private readonly GUITextBlock changeListHeader;
    private readonly GUIListBox changeList;
    private readonly GUILayoutGroup layoutActions;
    private readonly GUIButton applyButton;
    private readonly GUIButton discardButton;
    private readonly GUICustomComponent billRow;
    private readonly GUIFrame selectionDivider;
    private readonly GUIFrame selectionBox;
    private int billLines;
    private Point laidOutSideSize;

    private ViewMode mode;
    private bool showHulls;
    private bool focusTracked;
    private bool showBlockers;

    // overlaps display (with an item selected)
    private readonly GUIDropDown overlapDropDown;
    private readonly HashSet<OverlapGroup> overlapGroups = new();
    private bool overlapNearby;
    private bool ShowOverlaps => overlapGroups.Count > 0 || overlapNearby;

    // placement rules (solid overlap + hulls, see OutfittingSpatial); the "Placement rules" campaign setting switches them off
    private static bool rulesEnabled => OutfittingSettings.RulesEnabled;
    private readonly List<Footprint> footprints = new();
    private readonly HashSet<Hull> hullSet = new();
    private readonly Dictionary<int, PlacementProblem> recordProblems = new();
    private string problemsSignature = "";
    private PlacementProblem hoverProblem;
    private int itemDrawerSettingsVersion = -1;

    // settings panel (per campaign), opened from the header
    private GUIFrame? settingsPanel;

    // budgets (structural / amenities), recalculated every update
    private OutfittingBudget.Usage budget;
    private OutfittingCost hoverCost;
    private bool hoverOverBudget;
    // marks / materials for everything laid out (paid at Apply): refreshed twice a second and when the change list changes
    private OutfittingPayment.Bill applyBill = OutfittingPayment.Bill.Empty;
    private float paymentCheckTimer;
    private int billLedgerVersion = -1;
    private readonly GUITextBlock budgetHeader;

    private string OverBudgetName(OutfittingCost cost)
    {
        budget.WouldExceed(cost, out bool structural, out bool amenities);
        return structural && amenities ? T("budget.both")
            : structural ? T("budget.structural.lower") : T("budget.amenities.lower");
    }
    private string flashMessage = "";
    private float flashTimer;
    private bool disposed;

    private Identifier? selectedPlaceable;
    private int? selectedPlacementId;
    private int? hoveredPlacementId;
    private Vector2? hoverLocal;
    private float infoRefreshTimer, reconcileTimer;
    private int listVersion = -1;

    // selection box: rebuilt when the selected record / its state changes, otherwise its inputs are just kept in sync
    private (int? Id, State? State, bool Queued) selectionBoxKey = (-1, null, false);
    private int selectionInputsVersion = -1;
    private GUINumberInput? depthInput, sizeInput, rotationInput;
    /// <summary>The selection box's Reset button: enabled only while the depth or size differs from the defaults.</summary>
    private GUIButton? resetButton;

    private bool syncingInputs;

    // dragging the selected item
    private int? draggingId;
    private Vector2 dragOffset, dragStartLocal, dragStartFile;
    /// <summary>Where (screen) the selected item was pressed, and whether it has been moved since (a press without moving = a click).</summary>
    private Vector2 dragPressScreen;
    private bool dragMoved;
    /// <summary>Set on the frame a drag ends, so that release doesn't also count as a click on the view.</summary>
    private bool dragEndedThisFrame;

    // arrow-key nudging (key repeat)
    private float nudgeRepeatTimer;

    // live view camera: centre relative to the sub (so it follows the sub if it drifts) + zoom (screen px per world unit)
    private Vector2 liveCamLocal;
    private float liveZoom = 1f, liveMinZoom = 0.05f;
    private bool liveFitted;
    private string liveStatus = "";

    // texture view
    private SubmarinePreview.SubmarineTexture? texture;
    private bool textureRequested;
    private int textureContentVersion = -1;
    private int textureSizeIndex = OutfittingViewSettings.TextureSizeIndex;
    private int viewSettingsVersion = -1;
    private string textureStatus = T("texture.notgenerated");
    private bool textureReady;
    private float textureZoom = 1f;
    private Vector2 texturePan;

    // remove mode (user request 2026-12-29): the trash button at the view's bottom-left switches it on; a click then
    // removes what's under the cursor: an Outfitting-placed item (as its own Remove action would) or one of the sub's
    // own items that may be removed (outfitting.removable in a catalog, or the "Remove any item" campaign setting)
    private static readonly Color OriginalColor = new Color(170, 170, 180);
    private static readonly Color RemoveModeColor = new Color(255, 95, 75);
    private static readonly Color RemovedPreviewColor = new Color(255, 150, 150, 170);
    private readonly GUIButton removeButton;
    private Color removeIdleColor, removeIdleHoverColor;
    private static readonly Color RemoveActiveColor = new Color(150, 45, 50);      // maroon while remove mode is on
    private static readonly Color RemoveActiveHoverColor = new Color(175, 55, 60);
    private bool removeMode;
    private OutfittingLedger.Placement? removeHoverRecord;
    private Item? removeHoverItem;
    private readonly List<Item> removableOriginals = new();
    private float removableRefreshTimer;

    public OutfittingPanel(Action onClose)
    {
        this.onClose = onClose;
        sub = Submarine.MainSub;
        if (sub != null)
        {
            subsToDraw.Add(sub);
            foreach (Submarine s in sub.GetConnectedSubs())
            {
                if (s.TeamID == sub.TeamID && s.Info is { IsOutpost: false }) { subsToDraw.Add(s); }
            }
            hulls.AddRange(Hull.HullList.Where(h => h.Submarine != null && subsToDraw.Contains(h.Submarine)));
            hullSet.UnionWith(hulls);
            OutfittingLedger.Reconcile(sub);
            OutfittingActions.RequestSync(); // multiplayer: the latest change list from the server
        }

        // full screen: a blocker over everything (absorbs clicks), then the window frame
        root = new GUIFrame(new RectTransform(Vector2.One, GUI.Canvas, Anchor.Center), style: "GUIBackgroundBlocker");
        // vanilla framed window style (opaque, textured border); not draggable
        var frame = windowFrame = new GUIFrame(new RectTransform(new Vector2(0.97f, 0.95f), root.RectTransform, Anchor.Center), style: "GUIFrame");

        // ── header ────────────────────────────────────────────────────────────
        var header = new GUILayoutGroup(
            new RectTransform(new Vector2(0.95f, 0.05f), frame.RectTransform, Anchor.TopCenter) { RelativeOffset = new Vector2(0f, 0.025f) },
            isHorizontal: true, childAnchor: Anchor.CenterLeft) { RelativeSpacing = 0.008f };

        new GUITextBlock(new RectTransform(new Vector2(0.12f, 1f), header.RectTransform), T("title"), font: GUIStyle.LargeFont);
        displayDropDown = new GUIDropDown(new RectTransform(new Vector2(0.1f, 1f), header.RectTransform), T("display"), elementCount: 3, selectMultiple: true);
        displayDropDown.AddItem(T("display.focus"), FocusOption, T("display.focus.tooltip"));
        displayDropDown.AddItem(T("display.hulls"), HullsOption, T("display.hulls.tooltip"));
        displayDropDown.AddItem(T("display.solid"), BlockersOption, T("display.solid.tooltip"));
        displayDropDown.AfterSelected = (_, _) =>
        {
            var selected = displayDropDown.SelectedDataMultiple.ToList();
            focusTracked = selected.Contains(FocusOption);
            showHulls = selected.Contains(HullsOption);
            showBlockers = selected.Contains(BlockersOption);
            displayDropDown.Text = T("display");
            if (!restoringDropDowns) { OutfittingViewSettings.SetDisplay(selected.Select(o => o.ToString() ?? "")); }
            return true;
        };

        overlapDropDown = new GUIDropDown(new RectTransform(new Vector2(0.1f, 1f), header.RectTransform), T("overlaps"),
            elementCount: Enum.GetValues<OverlapGroup>().Length + 1, selectMultiple: true)
        {
            ToolTip = T("overlaps.tooltip")
        };
        foreach (OverlapGroup g in Enum.GetValues<OverlapGroup>())
        {
            overlapDropDown.AddItem(OutfittingSpatial.GroupLabel(g), g, T("overlaps.group.tooltip", ("group", OutfittingSpatial.GroupLabel(g))));
        }
        overlapDropDown.AddItem(T("overlaps.nearby"), NearbyOption,
            T("overlaps.nearby.tooltip", ("range", NearbyZRange)));
        overlapDropDown.AfterSelected = (_, _) =>
        {
            var selected = overlapDropDown.SelectedDataMultiple.ToList();
            overlapGroups.Clear();
            foreach (object o in selected) { if (o is OverlapGroup g) { overlapGroups.Add(g); } }
            overlapNearby = selected.Contains(NearbyOption);
            overlapDropDown.Text = T("overlaps");
            if (!restoringDropDowns) { OutfittingViewSettings.SetOverlaps(selected.Select(o => o.ToString() ?? "")); }
            return true;
        };
        RestoreHeaderDropDowns();

        modeLabel = new GUITextBlock(new RectTransform(new Vector2(0.2f, 1f), header.RectTransform), "", font: GUIStyle.SmallFont, textAlignment: Alignment.CenterLeft, wrap: true)
        {
            ToolTip = T("mode.tooltip")
        };
        var closeButton = new GUIButton(new RectTransform(new Vector2(0.07f, 1f), header.RectTransform), TextManager.Get("close"))
        {
            IgnoreLayoutGroups = true,
            OnClicked = (_, _) => { this.onClose(); return true; }
        };
        closeButton.RectTransform.SetPosition(Anchor.CenterRight);
        // settings behind a gear, next to Close (user feedback 2026-12-23)
        int gearSize = (int)(header.Rect.Height * 0.75f);
        new GUIButton(new RectTransform(new Point(gearSize, gearSize), header.RectTransform, Anchor.CenterRight)
            { AbsoluteOffset = new Point(closeButton.Rect.Width + GUI.IntScale(12), 0) }, style: "GUIButtonSettings")
        {
            IgnoreLayoutGroups = true,
            ToolTip = T("settings.tooltip"),
            OnClicked = (_, _) => { ToggleSettingsPanel(); return true; }
        };

        // ── view area (content below, overlay on top, item drawer on top of that) ──
        var viewArea = new GUIFrame(
            new RectTransform(new Vector2(0.73f, 0.89f), frame.RectTransform, Anchor.BottomLeft) { RelativeOffset = new Vector2(0.015f, 0.02f) },
            style: null); // no inner frame: its light border clashed with the drawer (user feedback 2026-12-23)
        contentHolder = new GUIFrame(new RectTransform(Vector2.One, viewArea.RectTransform, Anchor.Center), style: null);
        overlay = new GUICustomComponent(new RectTransform(Vector2.One, viewArea.RectTransform, Anchor.Center), DrawOverlay, UpdateOverlay)
        {
            CanBeFocused = true
        };

        // item drawer, like the sub editor's item menu (SubEditorScreen): a plain frame across the whole bottom of the view,
        // fixed height, filter box + category buttons on top, then the items grouped by category (a header and a grid of
        // square tiles per group, like the sub editor's categorised list), scrolling down
        // drawn clipped to the view (start / end markers around it), so it slides out of the view's bottom edge, not the screen's
        new GUICustomComponent(new RectTransform(Vector2.One, viewArea.RectTransform), (sb, c) => BeginClip(sb, c.Rect)) { CanBeFocused = false };
        // the frame spills a few pixels past the view's sides and bottom (user feedback 2026-12-23): the clip cuts that off,
        // so its rounded corners and border sit outside the view and there's no gap at the edges; contents stay in view
        drawer = new GUIFrame(new RectTransform(new Point(viewArea.Rect.Width + 2 * DrawerSpill, DrawerHeight + DrawerSpill), viewArea.RectTransform, Anchor.BottomCenter, isFixedSize: true)
        {
            AbsoluteOffset = new Point(0, -DrawerSpill)
        });
        var drawerPadded = new GUILayoutGroup(new RectTransform(new Point((int)(viewArea.Rect.Width * 0.985f), (int)(DrawerHeight * 0.9f)), drawer.RectTransform, Anchor.TopCenter, isFixedSize: true)
        {
            AbsoluteOffset = new Point(0, (int)(DrawerHeight * 0.05f))
        }, childAnchor: Anchor.TopCenter)
        {
            AbsoluteSpacing = GUI.IntScale(6) // explicit sizes below (no Stretch: it would scale the fixed-height filter row too)
        };
        int topHeight = TextPx(34), gap = GUI.IntScale(8);
        var drawerTop = new GUILayoutGroup(new RectTransform(new Point(drawerPadded.Rect.Width, topHeight), drawerPadded.RectTransform, isFixedSize: true), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            AbsoluteSpacing = gap
        };
        string hint = T("drawer.hint");
        // user feedback 2026-12-26: the whole row a touch to the right, "Filter" and its box further apart
        int leadWidth = GUI.IntScale(10);
        int labelGap = GUI.IntScale(10);
        string filterLabel = T("drawer.filter");
        int labelWidth = (int)GUIStyle.SubHeadingFont.MeasureString(AsDrawn(GUIStyle.SubHeadingFont, filterLabel)).X + GUI.IntScale(4);
        int filterWidth = GUI.IntScale(260);
        int hintWidth = (int)GUIStyle.SmallFont.MeasureString(hint).X + GUI.IntScale(10);
        int spacerWidth = GUI.IntScale(16);
        int categoriesWidth = Math.Max(GUI.IntScale(100), drawerTop.Rect.Width - leadWidth - labelWidth - labelGap - filterWidth - spacerWidth - hintWidth - 6 * gap);
        new GUIFrame(new RectTransform(new Point(leadWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false };
        // the text block's default padding pushed the word right, into the box: no padding, the row's spacing is the gap
        new GUITextBlock(new RectTransform(new Point(labelWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), filterLabel, font: GUIStyle.SubHeadingFont)
        {
            Padding = Vector4.Zero
        };
        new GUIFrame(new RectTransform(new Point(labelGap, topHeight), drawerTop.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false };
        drawerFilter = new GUITextBox(new RectTransform(new Point(filterWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), font: GUIStyle.Font, createClearButton: true)
        {
            OverflowClip = true,
            ToolTip = T("drawer.filter.tooltip")
        };
        drawerFilter.OnTextChanged += (_, _) => { ApplyDrawerFilter(); return true; };
        new GUIFrame(new RectTransform(new Point(spacerWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), style: null);
        drawerCategoryRow = new GUILayoutGroup(new RectTransform(new Point(categoriesWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            AbsoluteSpacing = GUI.IntScale(4)
        };
        new GUITextBlock(new RectTransform(new Point(hintWidth, topHeight), drawerTop.RectTransform, isFixedSize: true), hint,
            textColor: Color.Gray, font: GUIStyle.SmallFont, textAlignment: Alignment.CenterRight) { CanBeFocused = false };
        int listHeight = drawerPadded.Rect.Height - topHeight - GUI.IntScale(6);
        // the frame and the list are slightly see-through in vanilla (noisy over the sub): fully opaque frame, and a solid
        // backing behind the list (placed under it after the layout, inset so the list's rounded corners stay clean)
        drawer.Color = drawer.HoverColor = drawer.SelectedColor = drawer.PressedColor = Color.White;
        var listBacking = new GUIFrame(new RectTransform(new Point(drawerPadded.Rect.Width - 2 * BackingInset, Math.Max(GUI.IntScale(40), listHeight) - 2 * BackingInset),
            drawerPadded.RectTransform, isFixedSize: true), style: null, color: DrawerBackingColor) { CanBeFocused = false, IgnoreLayoutGroups = true };
        itemList = new GUIListBox(new RectTransform(new Point(drawerPadded.Rect.Width, Math.Max(GUI.IntScale(40), listHeight)), drawerPadded.RectTransform, isFixedSize: true))
        {
            Spacing = GUI.IntScale(6),
            KeepSpaceForScrollBar = true, // the rows have a fixed width: don't let the content narrow when the bar shows up
            PlaySoundOnSelect = false,    // the cards are buttons (their own click sound); the rows themselves aren't selectable
            HoverCursor = CursorState.Default // the hand only over a card, not anywhere in the list
        };
        itemList.Content.ClampMouseRectToParent = true;
        drawerPadded.Recalculate();
        listBacking.RectTransform.AbsoluteOffset = new Point(itemList.Rect.X - drawerPadded.Rect.X + BackingInset, itemList.Rect.Y - drawerPadded.Rect.Y + BackingInset);
        new GUICustomComponent(new RectTransform(Vector2.One, viewArea.RectTransform), (sb, _) => EndClip(sb)) { CanBeFocused = false };

        // same toggle as the sub editor's item menu: the arrow button sits exactly on the drawer's top edge
        drawerToggle = new GUIButton(new RectTransform(new Point((int)(viewArea.Rect.Width * 0.15f), GUI.IntScale(26)), viewArea.RectTransform, Anchor.BottomCenter, Pivot.BottomCenter),
            style: "UIToggleButtonVertical")
        {
            ToolTip = TextManager.Get("items"),
            OnClicked = (_, _) => { drawerOpen = !drawerOpen; return true; }
        };
        // trash button: the view's bottom-right corner, riding on the drawer's top edge like the toggle (user requests
        // 2026-12-29/30): the same button art as Close / Apply (GUIButtonFreeScale = GUIButton without its fixed height),
        // a bit taller than wide, with the trash icon from our sheet; maroon while remove mode is on
        removeButton = new GUIButton(new RectTransform(new Point(GUI.IntScale(40), GUI.IntScale(44)), viewArea.RectTransform, Anchor.BottomRight, Pivot.BottomRight, isFixedSize: true),
            style: "GUIButtonFreeScale")
        {
            ToolTip = T("removemode.tooltip"),
            OnClicked = (_, _) => { SetRemoveMode(!removeMode); return true; }
        };
        removeIdleColor = removeButton.Color;
        removeIdleHoverColor = removeButton.HoverColor;
        new GUICustomComponent(new RectTransform(Vector2.One, removeButton.RectTransform), (sb, c) => DrawTrashIcon(sb, c.Rect)) { CanBeFocused = false };
        RebuildItemDrawer();
        UpdateDrawerSlide(1f);

        // ── side column (pixel layout, see LayoutSide): budget and change list from the top; Apply / Discard, the bill and
        // the selected item's box stacked up from the bottom; the change list takes whatever is left in between ──
        sideColumn = new GUIFrame(
            new RectTransform(new Vector2(0.235f, 0.89f), frame.RectTransform, Anchor.BottomRight) { RelativeOffset = new Vector2(0.015f, 0.02f) },
            style: null) { CanBeFocused = false };
        int sideWidth = sideColumn.Rect.Width;
        RectTransform SideSlot() => new(new Point(sideWidth, GUI.IntScale(20)), sideColumn.RectTransform, Anchor.TopLeft, isFixedSize: true);

        budgetHeader = new GUITextBlock(SideSlot(), T("budget"), font: GUIStyle.SubHeadingFont);
        budgetBars = new GUICustomComponent(SideSlot(), DrawBudget) { CanBeFocused = false };
        changeListHeader = new GUITextBlock(SideSlot(), T("changelist"), font: GUIStyle.SubHeadingFont);
        changeList = new GUIListBox(SideSlot())
        {
            AllowArrowKeyScroll = false, // arrow keys nudge the selected item instead
            OnSelected = (_, obj) =>
            {
                if (!syncingListSelection && obj is int id) { SelectPlacement(id, focusCamera: true); }
                return true;
            }
        };

        layoutActions = new GUILayoutGroup(SideSlot(), isHorizontal: true) { Stretch = true, RelativeSpacing = 0.02f };
        applyButton = new GUIButton(new RectTransform(new Vector2(0.55f, 1f), layoutActions.RectTransform), T("apply"))
        {
            OnClicked = (_, _) =>
            {
                if (sub != null && OutfittingSettings.CanApply && BlockedLayoutCount() == 0 && !BudgetBlocksApply && RefreshBill().CanPay &&
                    !OutfittingActions.Apply(sub, out string error))
                {
                    Flash(OutfittingText.Show(error));
                }
                return true;
            }
        };
        // longer words in other languages: the button texts shrink to fit instead of spilling out
        applyButton.TextBlock.AutoScaleHorizontal = true;
        applyIdleColor = applyButton.Color;
        applyIdleHoverColor = applyButton.HoverColor;
        discardButton = new GUIButton(new RectTransform(new Vector2(0.45f, 1f), layoutActions.RectTransform), T("discard"))
        {
            OnClicked = (_, _) => { if (sub != null && OutfittingSettings.CanApply) { OutfittingActions.DiscardAll(sub); } return true; }
        };
        discardButton.TextBlock.AutoScaleHorizontal = true;
        // what Apply takes (marks + materials), under the buttons
        billRow = new GUICustomComponent(SideSlot(), DrawBill) { CanBeFocused = true };

        selectionDivider = new GUIFrame(SideSlot(), style: "HorizontalLine") { CanBeFocused = false };
        selectionBox = new GUIFrame(SideSlot(), style: null) { CanBeFocused = false };
        RebuildSelectionBox(); // also lays out the column

        // custom item tooltip (drawer tiles), drawn above everything else in the window
        new GUICustomComponent(new RectTransform(Vector2.One, root.RectTransform), DrawItemTooltip) { CanBeFocused = false };

        ApplyViewSettings();
        RefreshActions();
    }

    public void AddToGUIUpdateList(int order)
    {
        if (!disposed) { root.AddToGUIUpdateList(order: order); }
    }

    private bool escWasDown;

    /// <summary>
    /// Barotrauma.DebugConsole is an internal class, so its public static IsOpen property is read via reflection (looked
    /// up once). Reading only, no private members. If it can't be found, the console is treated as closed.
    /// </summary>
    private static readonly System.Reflection.PropertyInfo? DebugConsoleIsOpen =
        typeof(GameMain).Assembly.GetType("Barotrauma.DebugConsole")?.GetProperty("IsOpen",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

    private static bool IsDebugConsoleOpen() => DebugConsoleIsOpen?.GetValue(null) is true;

    /// <summary>
    /// Keeps keyboard focus on the window, so hotkeys and the crew command menu (which only react when nothing has keyboard
    /// focus) stay quiet while the window is open. A list box is a valid keyboard subscriber.
    /// </summary>
    public void HoldKeyboardFocus()
    {
        if (disposed) { return; }

        // Vanilla's Esc handling (GameMain.Update) only clears keyboard focus if something holds it, and stops there. So
        // focus must be let go on the frame Esc is pressed, for Esc to reach PluginHandleEscapeKeyDelegate (closes the
        // window). This runs in the pre-update hook, which is *before* PlayerInput.Update, so PlayerInput.KeyHit still
        // has last frame's state here; read the keyboard directly instead (the same source PlayerInput.Update reads).
        bool escDown = Keyboard.GetState().IsKeyDown(Keys.Escape);
        bool escPressed = escDown && !escWasDown;
        escWasDown = escDown;

        // the console needs the keyboard (typing, backspace, Esc closes it)
        if (escPressed || IsDebugConsoleOpen())
        {
            if (GUI.KeyboardDispatcher.Subscriber == changeList) { GUI.KeyboardDispatcher.Subscriber = null; }
            return;
        }
        if (GUI.KeyboardDispatcher.Subscriber is GUITextBox) { return; } // don't steal focus from text input
        GUI.KeyboardDispatcher.Subscriber = changeList;
    }

    private void RefreshActions()
    {
        int others = OutfittingActions.Online ? OutfittingPresence.Active.Count() : 0;
        modeLabel.Text = (OutfittingLedger.ApplyImmediately ? T("mode.immediate") : T("mode.departure")) +
                         (OutfittingSettings.CanApply ? "" : " · " + T("mode.adminonly")) +
                         (others > 0 ? " · " + (others == 1 ? T("mode.others.one") : T("mode.others.many", ("count", others))) : "");
        int drafts = sub == null ? 0 : OutfittingLedger.CountDraftChanges(sub);
        int blockedDrafts = BlockedLayoutCount();
        bool canApply = OutfittingSettings.CanApply;
        string payment = drafts > 0 ? OutfittingText.Show(applyBill.Problem) : "";
        var overLimit = rulesEnabled && sub != null ? OutfittingLedger.OverLimit(sub) : null;
        applyButton.Text = drafts > 0 ? T("apply.count", ("count", drafts)) : T("apply");
        applyButton.Enabled = canApply && drafts > 0 && blockedDrafts == 0 && !BudgetBlocksApply && payment.Length == 0 && overLimit == null;
        applyButton.ToolTip =
            !canApply ? T("apply.tooltip.adminonly") :
            drafts == 0 ? T("apply.tooltip.nothing") :
            blockedDrafts > 0 ? T("apply.tooltip.blocked", ("count", blockedDrafts)) :
            BudgetBlocksApply ? T("apply.tooltip.overbudget", ("budget", budget.StructuralBlocked ? T("budget.structural.lower") : T("budget.amenities.lower"))) :
            payment.Length > 0 ? T("apply.tooltip.cantpay", ("reason", payment)) :
            overLimit is { } over ? T("apply.tooltip.toomany", ("items", over.What), ("count", over.Count), ("max", over.Max)) :
            OutfittingLedger.ApplyImmediately ? T("apply.tooltip.immediate") :
            T("apply.tooltip.departure");
        // highlighted while there's something that can be applied, normal (greyed out) otherwise
        bool highlight = applyButton.Enabled;
        applyButton.Color = highlight ? ApplyHighlightColor : applyIdleColor;
        applyButton.HoverColor = highlight ? Color.Lerp(ApplyHighlightColor, Color.White, 0.25f) : applyIdleHoverColor;
        billRow.ToolTip = BillToolTip();
        int lines = BillLineCount(billRow.Rect);
        if (lines != billLines) { billLines = lines; LayoutSide(); }
        discardButton.Enabled = canApply && drafts > 0;
        discardButton.ToolTip = canApply ? T("discard.tooltip") : T("discard.tooltip.adminonly");
    }

    // ── marks / materials (the bill under Apply, the cost line in the change list) ──

    /// <summary>Marks and materials (paid at Apply): the cost line in the change list, the accent strip and the bill.</summary>
    private static readonly Color CostColor = new Color(240, 195, 110);

    private readonly record struct CostPart(Sprite? Icon, string Text, Color Color, string Name);

    private static int BillLineHeight => (int)(GUIStyle.Font.LineHeight * 1.3f);
    private static string BillLabel => T("bill.costs");
    private static string ReturnsLabel => T("bill.returns");

    /// <summary>"120 mk" and "Marks", as the game writes them in the player's language.</summary>
    private static string Marks(int amount) => TextManager.FormatCurrency(amount).Value;
    private static string MarksName => TextManager.Get("credit").Value;

    /// <summary>What comes back (removals with "Refundable installs"): green, with a plus.</summary>
    private static readonly Color ReturnColor = new Color(120, 220, 130);

    /// <summary>An item's price as parts: "120 mk", then an icon + "×2" per material.</summary>
    private static List<CostPart> PriceParts(OutfittingPrice price)
    {
        var parts = new List<CostPart>();
        if (price.Marks > 0) { parts.Add(new(null, Marks(price.Marks), CostColor, MarksName)); }
        foreach (var (item, count) in price.Materials)
        {
            parts.Add(new(item.InventoryIcon ?? item.Sprite, $"×{count}", Color.White, item.Name.Value));
        }
        return parts;
    }

    /// <summary>What comes back as parts: "+60 mk", then an icon + "+2" per material.</summary>
    private static List<CostPart> ReturnParts(int marks, IEnumerable<(ItemPrefab Item, int Count)> materials)
    {
        var parts = new List<CostPart>();
        if (marks > 0) { parts.Add(new(null, "+" + Marks(marks), ReturnColor, MarksName)); }
        foreach (var (item, count) in materials.Where(m => m.Count > 0))
        {
            parts.Add(new(item.InventoryIcon ?? item.Sprite, $"+{count}", ReturnColor, item.Name.Value));
        }
        return parts;
    }

    private static List<CostPart> ReturnParts(OutfittingPayment.Amounts a) => ReturnParts(a.Marks, a.Materials.Select(m => (m.Key, m.Value)));

    /// <summary>What Apply still has to take: red where there isn't enough ("have/need").</summary>
    private List<CostPart> BillParts()
    {
        var parts = new List<CostPart>();
        if (applyBill.Marks > 0)
        {
            parts.Add(new(null, Marks(applyBill.Marks), applyBill.EnoughMarks ? CostColor : BlockedColor, MarksName));
        }
        foreach (var m in applyBill.Materials)
        {
            parts.Add(new(m.Item.InventoryIcon ?? m.Item.Sprite, m.Enough ? $"×{m.Need}" : $"{m.Have}/{m.Need}", m.Enough ? Color.White : BlockedColor, m.Item.Name.Value));
        }
        return parts;
    }

    /// <summary>The bill's rows: the costs (if anything is to pay) and the returns (if anything comes back). Nothing at all = no rows.</summary>
    private List<(string Label, List<CostPart> Parts)> BillRows()
    {
        var rows = new List<(string, List<CostPart>)>();
        if (!applyBill.IsFree) { rows.Add((BillLabel, BillParts())); }
        if (applyBill.HasReturns) { rows.Add((ReturnsLabel, ReturnParts(applyBill.ReturnMarks, applyBill.ReturnMaterials))); }
        return rows;
    }

    private string BillToolTip()
    {
        var lines = new List<string>();
        if (!applyBill.IsFree)
        {
            lines.Add(T("bill.costs.tooltip"));
            if (applyBill.Marks > 0) { lines.Add("   " + T("bill.marks.line", ("name", MarksName), ("amount", applyBill.Marks), ("bank", applyBill.Balance))); }
            lines.AddRange(applyBill.Materials.Select(m => "   " + T("bill.material.line", ("item", m.Item.Name), ("need", m.Need), ("have", m.Have))));
        }
        if (applyBill.HasReturns)
        {
            lines.Add(T("bill.returns.tooltip", ("marks", OutfittingSettings.RefundMarksPercent), ("materials", OutfittingSettings.RefundMaterialsPercent)));
        }
        return string.Join("\n", lines);
    }

    /// <summary>Where a bill row's parts go: right of the widest label, so the rows line up.</summary>
    private static Rectangle BillArea(Rectangle row)
    {
        int labelWidth = (int)Math.Max(GUIStyle.SmallFont.MeasureString(BillLabel).X, GUIStyle.SmallFont.MeasureString(ReturnsLabel).X) + GUI.IntScale(12);
        return new Rectangle(row.X + labelWidth, row.Y, Math.Max(GUI.IntScale(40), row.Width - labelWidth), row.Height);
    }

    /// <summary>Lines the bill takes at this width (0 = nothing to pay and nothing coming back).</summary>
    private int BillLineCount(Rectangle row) => BillRows().Sum(r => Math.Max(1, CostLines(r.Parts, BillArea(row))));

    private void DrawBill(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed || sub == null) { return; }
        Rectangle r = component.Rect;
        int y = r.Y;
        foreach (var (label, parts) in BillRows())
        {
            Rectangle area = BillArea(r);
            area.Y = y;
            int lines = Math.Max(1, CostLines(parts, area));
            GUI.DrawString(spriteBatch, new Vector2(r.X, y + (BillLineHeight - GUIStyle.SmallFont.LineHeight) / 2f), label,
                label == ReturnsLabel ? ReturnColor * 0.8f : Color.Gray, font: GUIStyle.SmallFont);
            DrawCostParts(spriteBatch, area, parts, GUIStyle.Font, BillLineHeight);
            y += lines * BillLineHeight;
        }
    }

    /// <summary>How many lines the parts take in this area (they wrap like words).</summary>
    private static int CostLines(List<CostPart> parts, Rectangle area) => FlowCostParts(null, area, parts, GUIStyle.Font, BillLineHeight);

    private static void DrawCostParts(SpriteBatch spriteBatch, Rectangle area, List<CostPart> parts, GUIFont font, int? lineHeight = null) =>
        FlowCostParts(spriteBatch, area, parts, font, lineHeight ?? area.Height);

    /// <summary>Lays out (and draws, given a sprite batch) the parts left to right, wrapping; returns the number of lines.</summary>
    private static int FlowCostParts(SpriteBatch? spriteBatch, Rectangle area, List<CostPart> parts, GUIFont font, int lineHeight)
    {
        if (parts.Count == 0) { return 0; }
        int gap = GUI.IntScale(12), iconGap = GUI.IntScale(3);
        float iconSize = Math.Min(lineHeight * 0.9f, font.LineHeight * 1.2f);
        float x = area.X, y = area.Y;
        int lines = 1;
        foreach (CostPart part in parts)
        {
            Vector2 textSize = font.MeasureString(part.Text);
            float width = (part.Icon != null ? iconSize + iconGap : 0f) + textSize.X;
            if (x > area.X && x + width > area.Right)
            {
                x = area.X;
                y += lineHeight;
                lines++;
            }
            if (spriteBatch != null)
            {
                float centreY = y + lineHeight / 2f;
                if (part.Icon is { } icon)
                {
                    float scale = iconSize / Math.Max(icon.SourceRect.Width, icon.SourceRect.Height);
                    icon.Draw(spriteBatch, new Vector2(x + iconSize / 2f, centreY), Color.White,
                        new Vector2(icon.SourceRect.Width, icon.SourceRect.Height) / 2f, 0f, scale);
                    x += iconSize + iconGap;
                }
                GUI.DrawString(spriteBatch, new Vector2(x, centreY - textSize.Y / 2f), part.Text, part.Color, font: font);
                x += textSize.X + gap;
            }
            else
            {
                x += width + gap;
            }
        }
        return lines;
    }

    // ── budget ────────────────────────────────────────────────────────────────

    private static readonly Color StructuralColor = new Color(40, 90, 170);   // dark blue
    private static readonly Color AmenitiesColor = new Color(95, 55, 135);     // dark purple
    private static readonly Color DesiredColor = new Color(190, 190, 190);    // light grey: the item about to be placed

    public static string StructuralName => T("budget.structural");
    public static string AmenitiesName => T("budget.amenities");

    /// <summary>
    /// What Apply will take for the newly laid-out items (marks from the bank, materials from the player's inventory and the
    /// sub's storage), next to what's there. Laying out is never blocked by it, only Apply; the server / ledger checks again
    /// when applying.
    /// </summary>
    private OutfittingPayment.Bill RefreshBill()
    {
        paymentCheckTimer = 0.5f;
        billLedgerVersion = OutfittingLedger.Version;
        if (sub == null) { return applyBill = OutfittingPayment.Bill.Empty; }
        // new items' costs minus what the removals in the same Apply give back
        var (pay, returns) = OutfittingLedger.ApplyAmounts(sub);
        applyBill = pay.IsEmpty && returns.IsEmpty
            ? OutfittingPayment.Bill.Empty
            : OutfittingPayment.BillFor(pay, returns, Character.Controlled);
        return applyBill;
    }

    /// <summary>Budget is a hard block for Apply while the rules are on (see OutfittingBudget).</summary>
    private bool BudgetBlocksApply => rulesEnabled && budget.Blocked;

    /// <summary>
    /// The two budget bars, close together: structural (label + numbers above it) and amenities (label + numbers below it).
    /// Each bar in three stages: full colour = used by installed / confirmed items, lighter = queued by the layout,
    /// light grey = the item selected for placing (red if it doesn't fit). The white tick marks the capacity; anything
    /// past it is red. Items marked for removal aren't in the bar any more (shown as "-x" in the numbers).
    /// </summary>
    private void DrawBudget(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed || sub == null) { return; }
        Rectangle r = component.Rect;
        GUIFont font = GUIStyle.SmallFont;
        int lineH = (int)font.LineHeight;
        int barH = Math.Max(6, (r.Height - 2 * lineH - 6) / 2);
        var barTop = new Rectangle(r.X, r.Y + lineH + 2, r.Width, barH);
        var barBottom = new Rectangle(r.X, barTop.Bottom + 2, r.Width, barH);

        Pool(barTop, new Vector2(r.X, r.Y), StructuralName, StructuralColor,
            budget.Capacity.Structural, budget.Confirmed.Structural - budget.Freed.Structural, budget.Queued.Structural, budget.Freed.Structural, hoverCost.Structural);
        Pool(barBottom, new Vector2(r.X, barBottom.Bottom + 2), AmenitiesName, AmenitiesColor,
            budget.Capacity.Amenities, budget.Confirmed.Amenities - budget.Freed.Amenities, budget.Queued.Amenities, budget.Freed.Amenities, hoverCost.Amenities);

        void Pool(Rectangle bar, Vector2 textPos, string label, Color color, int capacity, int used, int queued, int freed, int desired)
        {
            int total = used + queued + desired;
            bool over = (queued > 0 || desired > 0) && total > capacity;
            float scale = bar.Width / (float)Math.Max(1, Math.Max(capacity, total));

            GUI.DrawRectangle(spriteBatch, bar, Color.Black * 0.55f, isFilled: true);
            int x = bar.X;
            Segment(used, color);
            Segment(queued, Color.Lerp(color, Color.White, 0.4f));
            Segment(desired, used + queued + desired > capacity ? BlockedColor * 0.85f : DesiredColor * 0.8f);
            // anything past the capacity: red overlay
            int capX = bar.X + (int)(capacity * scale);
            if (x > capX) { GUI.DrawRectangle(spriteBatch, new Rectangle(capX, bar.Y, x - capX, bar.Height), BlockedColor * 0.5f, isFilled: true); }
            GUI.DrawLine(spriteBatch, new Vector2(capX, bar.Y - 1), new Vector2(capX, bar.Bottom + 1), Color.White * 0.8f, width: 2);

            // label left, numbers right (outside the bar)
            GUI.DrawString(spriteBatch, textPos, label, Color.LightGray * 0.9f, font: font);
            string numbers = $"{used}" +
                             (queued > 0 ? $" +{queued}" : "") +
                             (freed > 0 ? $" -{freed}" : "") +
                             (desired > 0 ? $" (+{desired})" : "") +
                             $" / {capacity}";
            Vector2 size = font.MeasureString(numbers);
            GUI.DrawString(spriteBatch, new Vector2(bar.Right - size.X, textPos.Y), numbers, over ? BlockedColor : Color.LightGray * 0.9f, font: font);

            void Segment(int amount, Color c)
            {
                int w = (int)(Math.Max(0, amount) * scale);
                if (w <= 0) { return; }
                GUI.DrawRectangle(spriteBatch, new Rectangle(x, bar.Y, Math.Min(w, bar.Right - x), bar.Height), c, isFilled: true);
                x += w;
            }
        }
    }

    // ── text sizes (1.2.0) ────────────────────────────────────────────────────

    /// <summary>
    /// A height that holds text: scaled like the rest of the window, times the game's Text Scale setting (Settings →
    /// Graphics, 75–125 %). The game sizes its fonts by that setting, so rows grow with the text in them; the window's own
    /// text size choices (change list, drawer) still apply on top.
    /// </summary>
    private static int TextPx(float px) => GUI.IntScale(px * GameSettings.CurrentConfig.Graphics.TextScale);

    /// <summary>
    /// The text as the font draws it. Some fonts force upper case when drawn (the heading font does: item names in the
    /// tooltip and selection box), but MeasureString measures the text as given, so measure this instead.
    /// </summary>
    private static string AsDrawn(GUIFont font, string text) => font.ForceUpperCase ? text.ToUpperInvariant() : text;

    // ── item drawer ───────────────────────────────────────────────────────────

    /// <summary>Height of a group header in the drawer list (name + a line under it).</summary>
    private static int GroupHeaderHeight => TextPx(30);

    /// <summary>How far the solid backing behind the item list is inset from the list's edges (keeps its rounded corners clean).</summary>
    private static int BackingInset => GUI.IntScale(3);
    private static readonly Color DrawerBackingColor = new Color(14, 20, 22);

    /// <summary>How far the drawer frame reaches past the view's sides and bottom (clipped away).</summary>
    private static int DrawerSpill => GUI.IntScale(8);

    /// <summary>Drawer height in pixels: fixed, so a group header and one row of Large tiles fit without scrolling.</summary>
    private static int DrawerHeight => TextPx(34) + GUI.IntScale(6) + GroupHeaderHeight + TileSize(UiSize.Large) + GUI.IntScale(48); // + frame, padding, list inset

    private Rectangle clipRestore;

    /// <summary>Limits drawing to the given area (up to EndClip), the same way vanilla's GUICustomComponent clips.</summary>
    private void BeginClip(SpriteBatch spriteBatch, Rectangle area)
    {
        clipRestore = spriteBatch.GraphicsDevice.ScissorRectangle;
        spriteBatch.End();
        spriteBatch.GraphicsDevice.ScissorRectangle = Rectangle.Intersect(clipRestore, area);
        spriteBatch.Begin(SpriteSortMode.Deferred, samplerState: GUI.SamplerState, rasterizerState: GameMain.ScissorTestEnable);
    }

    private void EndClip(SpriteBatch spriteBatch)
    {
        spriteBatch.End();
        spriteBatch.GraphicsDevice.ScissorRectangle = clipRestore;
        spriteBatch.Begin(SpriteSortMode.Deferred, samplerState: GUI.SamplerState, rasterizerState: GameMain.ScissorTestEnable);
    }

    /// <summary>Drawer tile size (Settings → View → Item drawer size). The drawer itself stays the same height.</summary>
    private static int TileSize(UiSize size) => GUI.IntScale(size switch { UiSize.Small => 72, UiSize.Large => 136, _ => 100 });

    /// <summary>
    /// The icon style of a drawer filter button: vanilla groups use their own CategoryButton.* icon; a catalog label uses
    /// the icon its &lt;OutfittingLabel&gt; entry names (a vanilla UI style), otherwise the Misc icon.
    /// </summary>
    private static string GroupIconStyle(string group) => "CategoryButton." + group;

    /// <summary>A vanilla group's name as the game shows it in the player's language (sub editor categories).</summary>
    private static string GroupName(string group) =>
        TextManager.Get("MapEntityCategory." + group) is { Loaded: true } name ? name.Value : group;

    /// <summary>
    /// A filter label's name in the player's language: outfitting.label.&lt;name&gt; if a text file has it (the built-in
    /// Storage / Functional / Decorative do; a catalog's own labels can add theirs), else the name as the catalog wrote it.
    /// </summary>
    private static string LabelName(string label)
    {
        string key = "label." + label.ToLowerInvariant();
        return OutfittingText.Has(key) ? T(key) : label;
    }

    private static string LabelIconStyle(string label) =>
        OutfittingDefinitions.LabelIcon(label) is { } style && GUIStyle.GetComponentStyle(style) != null ? style : "CategoryButton.Misc";

    /// <summary>A drawer card, like the sub editor's: a square button with the icon, name, and the deal tag if cheaper here.</summary>
    private void AddItemTile(GUIComponent row, ItemPrefab prefab, int x)
    {
        int size = TileSize(OutfittingViewSettings.DrawerSize);
        Identifier id = prefab.Identifier;
        // fixed size: an element with a pixel size otherwise rescales with its parent
        var tile = new GUIButton(new RectTransform(new Point(size, size), row.RectTransform, isFixedSize: true) { AbsoluteOffset = new Point(x, 0) },
            "", style: "GUITextBox")
        {
            UserData = id, // tooltip: drawn by DrawItemTooltip
            Selected = selectedPlaceable == id,
            ClampMouseRectToParent = true, // a card half scrolled out of the list only reacts where it's visible
            OnClicked = (_, _) => { SelectPlaceable(id); return true; }
        };
        // The GUITextBox style has a fixed <Size height="…"> (it's meant for one-line text boxes), which vanilla applies as
        // the element's min = max height: the card came out text-box high. Lift that from the button and its frame and
        // size the card again, as the sub editor does for its item cards.
        tile.Frame.RectTransform.MinSize = Point.Zero;
        tile.Frame.RectTransform.MaxSize = RectTransform.MaxPoint;
        tile.RectTransform.MinSize = new Point(size, size);
        tile.RectTransform.MaxSize = new Point(size, size);
        tile.RectTransform.Resize(new Point(size, size));
        var padded = new GUILayoutGroup(new RectTransform(new Vector2(0.84f, 0.84f), tile.RectTransform, Anchor.Center), childAnchor: Anchor.TopCenter)
        {
            Stretch = true,
            RelativeSpacing = 0.03f,
            CanBeFocused = false
        };
        Sprite? icon = prefab.InventoryIcon ?? prefab.Sprite;
        if (icon != null)
        {
            new GUIImage(new RectTransform(new Vector2(1f, OutfittingViewSettings.DrawerSize == UiSize.Small ? 1f : 0.75f), padded.RectTransform, Anchor.TopCenter), icon, scaleToFit: true)
            {
                CanBeFocused = false,
                Color = prefab.InventoryIcon != null ? prefab.InventoryIconColor : prefab.SpriteColor
            };
        }
        if (OutfittingViewSettings.DrawerSize != UiSize.Small)
        {
            var name = new GUITextBlock(new RectTransform(new Vector2(1f, 0.25f), padded.RectTransform, Anchor.BottomCenter), prefab.Name,
                font: GUIStyle.SmallFont, textAlignment: Alignment.Center) { CanBeFocused = false };
            name.Text = ToolBox.LimitString(name.Text, name.Font, padded.Rect.Width);
        }
        if (sub != null && OutfittingLedger.LimitReached(id, sub))
        {
            // at its limit on this sub: dimmed, with a lock (the tooltip says how many)
            foreach (GUIImage image in padded.GetAllChildren<GUIImage>()) { image.Color *= 0.45f; }
            int lockSize = Math.Max(GUI.IntScale(16), size / 4);
            new GUIImage(new RectTransform(new Point(lockSize, lockSize), tile.RectTransform, Anchor.TopLeft, isFixedSize: true) { AbsoluteOffset = new Point(GUI.IntScale(4)) },
                "LockIcon", scaleToFit: true) { CanBeFocused = false };
        }
        if (sub != null && IsDeal(prefab))
        {
            new GUIImage(new RectTransform(new Vector2(0.42f, 0.25f), tile.RectTransform, Anchor.TopRight) { AbsoluteOffset = new Point(GUI.IntScale(3)) },
                "StoreDealIcon", scaleToFit: true) { CanBeFocused = false };
        }
    }

    /// <summary>Is the item cheaper on this sub's class than normally (any part of its price lower)?</summary>
    private bool IsDeal(ItemPrefab prefab)
    {
        if (sub == null) { return false; }
        OutfittingCostTable costs = OutfittingDefinitions.Get(prefab).Costs;
        OutfittingPrice a = costs.For(OutfittingBudget.ClassOf(sub)), n = costs.Base;
        if (ReferenceEquals(a, n)) { return false; }
        return a.Budget.Structural < n.Budget.Structural || a.Budget.Amenities < n.Budget.Amenities || a.Marks < n.Marks ||
               n.Materials.Any(m => a.Materials.FirstOrDefault(x => x.Item == m.Item).Count < m.Count);
    }

    /// <summary>Slides the drawer up / down like the sub editor's item menu; the toggle stays on its top edge.</summary>
    private void UpdateDrawerSlide(float deltaTime)
    {
        drawerOpenState = drawerOpen ? Math.Min(drawerOpenState + deltaTime * 5f, 1f) : Math.Max(drawerOpenState - deltaTime * 5f, 0f);
        int height = drawer.Rect.Height;
        drawer.RectTransform.ScreenSpaceOffset = new Point(0, (int)(height * (1f - drawerOpenState)));
        drawer.Visible = drawerOpenState > 0f;
        // on the drawer's visible top edge (the frame's bottom spill is below the view)
        drawerToggle.RectTransform.AbsoluteOffset = new Point(0, (int)((height - DrawerSpill) * drawerOpenState));
        removeButton.RectTransform.AbsoluteOffset = new Point(GUI.IntScale(12), (int)((height - DrawerSpill) * drawerOpenState) + GUI.IntScale(10));
        removeButton.Color = removeMode ? RemoveActiveColor : removeIdleColor;
        removeButton.HoverColor = removeMode ? RemoveActiveHoverColor : removeIdleHoverColor;
        foreach (GUIComponent child in drawerToggle.Children)
        {
            // the style's arrow points up: open = flipped (points down, "close it"), closed = points up ("pull it up")
            child.SpriteEffects = drawerOpen ? SpriteEffects.FlipVertically : SpriteEffects.None;
        }
    }

    /// <summary>Changes when the settings or the Outfitting definitions change (the drawer's contents depend on both).</summary>
    private static int DrawerVersion => OutfittingSettings.Version * 100003 + OutfittingDefinitions.Version;

    private List<ItemPrefab> drawerPrefabs = new();
    private List<Identifier> limitedPrefabs = new();
    private string limitSignature = "";

    /// <summary>Which limited items are at their limit (the cards' locks): rebuilt when it changes.</summary>
    private string LimitSignature() =>
        sub == null ? "" : string.Join(",", limitedPrefabs.Where(id => OutfittingLedger.LimitReached(id, sub)));

    private void UpdateLimitLocks()
    {
        if (sub == null || limitedPrefabs.Count == 0) { return; }
        string signature = LimitSignature();
        if (signature == limitSignature) { return; }
        limitSignature = signature;
        if (selectedPlaceable is Identifier id && OutfittingLedger.LimitReached(id, sub)) { BackToSelectMode(); }
        ApplyDrawerFilter(keepScroll: true);
    }
    private string? drawerFilterKey;   // null = all; a vanilla group or a label
    private bool drawerFilterIsLabel;

    /// <summary>
    /// Fills the drawer's filter buttons: All, the vanilla groups that have placeable items (their category icons), then,
    /// a little apart, the catalogs' labels (outfitting.labels; icons from &lt;OutfittingLabel&gt;). Then lays out the cards.
    /// </summary>
    private void RebuildItemDrawer()
    {
        itemDrawerSettingsVersion = DrawerVersion;
        drawerPrefabs = OutfittingLedger.Placeables.Select(OutfittingLedger.FindPrefab).OfType<ItemPrefab>()
            .Where(p => !(rulesEnabled && sub != null && OutfittingLedger.LimitOf(p.Identifier, sub) == 0)) // limit 0: not available here
            .ToList();
        limitedPrefabs = sub == null ? new() : drawerPrefabs.Where(p => OutfittingLedger.IsLimited(p.Identifier, sub)).Select(p => p.Identifier).ToList();
        limitSignature = LimitSignature();
        if (selectedPlaceable is Identifier k && drawerPrefabs.All(p => p.Identifier != k)) { selectedPlaceable = null; }

        var groups = DrawerGroups(drawerPrefabs);
        // our filters: the features (Storage / Functional / Decorative, in that order) that occur, then the catalogs' labels
        var present = drawerPrefabs.SelectMany(p => OutfittingDefinitions.Get(p).FilterLabels).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = OutfittingFeatures.All.Where(present.Contains)
            .Concat(present.Where(l => !OutfittingFeatures.All.Contains(l, StringComparer.OrdinalIgnoreCase)).OrderBy(l => l, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (drawerFilterKey != null && !(drawerFilterIsLabel ? labels : groups).Contains(drawerFilterKey, StringComparer.OrdinalIgnoreCase)) { drawerFilterKey = null; }

        drawerCategoryRow.ClearChildren();
        int h = drawerCategoryRow.Rect.Height;
        AddFilterButton(null, false, "CategoryButton.All", TextManager.Get("MapEntityCategory.All").Value);
        foreach (string group in groups) { AddFilterButton(group, false, GroupIconStyle(group), GroupName(group)); }
        if (labels.Count > 0)
        {
            // a divider between vanilla's filters and ours (user feedback 2026-12-26)
            int dividerWidth = GUI.IntScale(18);
            var divider = new GUIFrame(new RectTransform(new Point(dividerWidth, h), drawerCategoryRow.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false };
            new GUIFrame(new RectTransform(new Point(GUI.IntScale(2), (int)(h * 0.8f)), divider.RectTransform, Anchor.Center, isFixedSize: true), style: "VerticalLine")
            {
                CanBeFocused = false,
                Color = new Color(169, 212, 187) * 0.6f
            };
        }
        foreach (string label in labels) { AddFilterButton(label, true, LabelIconStyle(label), LabelName(label)); } // tooltip: just the name, like vanilla's (user, 2026-12-26)
        drawerCategoryRow.Recalculate();

        ApplyDrawerFilter();

        void AddFilterButton(string? key, bool isLabel, string style, string toolTip)
        {
            // vanilla's category icons and ours (OutfittingIcon.*, same 64 × 64 cells with a margin, own colours)
            bool vanillaIcon = style.StartsWith("CategoryButton.", StringComparison.Ordinal) || style.StartsWith("OutfittingIcon.", StringComparison.Ordinal);
            // other UI styles fill the whole square (vanilla's category icons have a margin): draw them smaller, centred
            GUIComponent holder = vanillaIcon ? drawerCategoryRow
                : new GUIFrame(new RectTransform(new Point(h, h), drawerCategoryRow.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false };
            int size = vanillaIcon ? h : (int)(h * 0.72f);
            var button = new GUIButton(new RectTransform(new Point(size, size), holder.RectTransform, vanillaIcon ? Anchor.TopLeft : Anchor.Center, isFixedSize: true), "", style: style)
            {
                UserData = (key, isLabel),
                ToolTip = toolTip
            };
            if (!vanillaIcon)
            {
                // other UI styles (e.g. a star) have no hover / selected colours: use the category buttons' ones
                button.Color = new Color(169, 212, 187);
                button.HoverColor = new Color(220, 220, 220);
                button.SelectedColor = Color.White;
                button.PressedColor = new Color(100, 100, 100);
            }
            button.Selected = IsCurrent(key, isLabel);
            button.OnClicked = (_, _) =>
            {
                drawerFilterKey = key;
                drawerFilterIsLabel = isLabel;
                foreach (GUIButton other in drawerCategoryRow.GetAllChildren<GUIButton>())
                {
                    if (other.UserData is ValueTuple<string?, bool> t) { other.Selected = IsCurrent(t.Item1, t.Item2); }
                }
                ApplyDrawerFilter();
                return true;
            };
        }

        bool IsCurrent(string? key, bool isLabel) =>
            key == null ? drawerFilterKey == null : drawerFilterIsLabel == isLabel && string.Equals(key, drawerFilterKey, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The vanilla groups the items fall into, in vanilla's category order.</summary>
    private static List<string> DrawerGroups(IEnumerable<ItemPrefab> prefabs)
    {
        var present = prefabs.Select(OutfittingItemData.Group).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Enum.GetNames<MapEntityCategory>().Where(present.Contains).ToList();
    }

    /// <summary>
    /// Lays out the cards that pass the filter button and the filter text: per vanilla group a header (name + line), then
    /// rows of square cards. Everything is a fixed-size row in one plain vertical list (nested grid lists resize their
    /// content only on their next update, which cut the cards short).
    /// </summary>
    private void ApplyDrawerFilter(bool keepScroll = false)
    {
        float scroll = itemList.BarScroll;
        string text = drawerFilter.Text.Trim();
        int width = itemList.Content.Rect.Width;
        int tileSize = TileSize(OutfittingViewSettings.DrawerSize);
        int gap = GUI.IntScale(6);
        int perRow = Math.Max(1, (width + gap) / (tileSize + gap));

        itemList.Content.ClearChildren();
        foreach (string group in DrawerGroups(drawerPrefabs))
        {
            var items = drawerPrefabs
                .Where(p => OutfittingItemData.Group(p).Equals(group, StringComparison.OrdinalIgnoreCase) && Passes(p))
                .OrderBy(p => p.Name.Value, StringComparer.OrdinalIgnoreCase).ToList();
            if (items.Count == 0) { continue; }

            var header = new GUIFrame(new RectTransform(new Point(width, GroupHeaderHeight), itemList.Content.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false };
            new GUITextBlock(new RectTransform(new Point(width, GroupHeaderHeight - GUI.IntScale(6)), header.RectTransform, isFixedSize: true) { AbsoluteOffset = new Point(GUI.IntScale(4), 0) },
                GroupName(group), textColor: Color.LightGray, font: GUIStyle.SubHeadingFont, textAlignment: Alignment.BottomLeft) { CanBeFocused = false };
            new GUIFrame(new RectTransform(new Point(width, GUI.IntScale(4)), header.RectTransform, isFixedSize: true) { AbsoluteOffset = new Point(0, GroupHeaderHeight - GUI.IntScale(5)) },
                style: "HorizontalLine") { CanBeFocused = false };

            for (int start = 0; start < items.Count; start += perRow)
            {
                var row = new GUIFrame(new RectTransform(new Point(width, tileSize), itemList.Content.RectTransform, isFixedSize: true), style: null)
                {
                    CanBeFocused = false,
                    ClampMouseRectToParent = true
                };
                for (int i = start; i < Math.Min(start + perRow, items.Count); i++) { AddItemTile(row, items[i], (i - start) * (tileSize + gap)); }
            }
        }
        itemList.RecalculateChildren();
        itemList.UpdateScrollBarSize();
        itemList.BarScroll = keepScroll ? scroll : 0f;

        bool Passes(ItemPrefab prefab)
        {
            var labels = OutfittingDefinitions.Get(prefab).FilterLabels.ToList();
            string group = OutfittingItemData.Group(prefab);
            bool inFilter = drawerFilterKey == null ||
                            (drawerFilterIsLabel ? labels.Contains(drawerFilterKey, StringComparer.OrdinalIgnoreCase)
                                                 : group.Equals(drawerFilterKey, StringComparison.OrdinalIgnoreCase));
            bool matches = text.Length == 0 ||
                           prefab.Name.Value.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                           prefab.Identifier.Value.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                           group.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                           GroupName(group).Contains(text, StringComparison.OrdinalIgnoreCase) ||
                           labels.Any(l => l.Contains(text, StringComparison.OrdinalIgnoreCase) || LabelName(l).Contains(text, StringComparison.OrdinalIgnoreCase));
            return inFilter && matches;
        }
    }

    private void SelectPlaceable(Identifier? id)
    {
        if (id is Identifier wanted && sub != null && OutfittingLedger.LimitReached(wanted, sub))
        {
            Flash(OutfittingText.Show(OutfittingText.Msg("notice.limitreached", ("item", OutfittingText.Item(wanted)))));
            return;
        }
        if (id != null) { removeMode = false; }
        selectedPlaceable = id;
        foreach (GUIButton tile in itemList.Content.GetAllChildren<GUIButton>())
        {
            tile.Selected = id != null && tile.UserData is Identifier tileId && tileId == id;
        }
    }

    private void BackToSelectMode() => SelectPlaceable(null);

    // ── change list + selection ───────────────────────────────────────────────

    private IEnumerable<OutfittingLedger.Placement> Records => sub == null ? Enumerable.Empty<OutfittingLedger.Placement>() : OutfittingLedger.ForSub(sub);

    /// <summary>The change list highlights the selected record (or nothing), whichever way it was selected.</summary>
    private void SyncListSelection()
    {
        if (Equals(changeList.SelectedData, selectedPlacementId)) { return; }
        syncingListSelection = true;
        try
        {
            if (selectedPlacementId is int id && changeList.Content.Children.Any(c => Equals(c.UserData, id))) { changeList.Select(id, GUIListBox.Force.Yes); }
            else { changeList.Deselect(); }
        }
        finally { syncingListSelection = false; }
    }

    private OutfittingLedger.Placement? FindRecord(int? id) => id == null ? null : Records.FirstOrDefault(r => r.Id == id);

    private static Color StateColor(State state) => state switch
    {
        State.Draft => DraftColor,
        State.Pending => PendingColor,
        State.Installed => InstalledColor,
        State.ChangeDraft => ChangeDraftColor,
        State.PendingChange => ChangeColor,
        State.RemovalDraft => RemovalDraftColor,
        State.PendingRemoval => RemovalColor,
        _ => MissingColor
    };

    /// <summary>The sub's own items in the change list are greyed out, tinted by what happens to them (going / coming back).</summary>
    private static Color StateColor(OutfittingLedger.Placement p) => !p.Original || p.State == State.Missing ? StateColor(p.State) : p.State switch
    {
        State.Draft => RemovalDraftColor,
        State.Pending => RemovalColor,
        State.RemovalDraft or State.PendingRemoval => Color.Lerp(OriginalColor, InstalledColor, 0.45f),
        _ => OriginalColor
    };

    private static string StateText(OutfittingLedger.Placement p) => !p.Original
        ? p.State == State.Missing && OutfittingLedger.IsUnavailable(p) ? T("state.unavailable") : StateText(p.State)
        : p.State switch
    {
        State.Draft => T("state.original.draft"),
        State.Pending => OutfittingLedger.ApplyImmediately ? T("state.original.removing") : T("state.original.pending"),
        State.Installed => T("state.original.removed"),
        State.RemovalDraft => T("state.original.restoredraft"),
        State.PendingRemoval => OutfittingLedger.ApplyImmediately ? T("state.original.restoring") : T("state.original.pendingrestore"),
        _ => T("state.missing")
    };

    private static string StateText(State state) => state switch
    {
        State.Draft => T("state.draft"),
        State.Pending => OutfittingLedger.ApplyImmediately ? T("state.installing") : T("state.pending"),
        State.Installed => T("state.installed"),
        State.ChangeDraft => T("state.changedraft"),
        State.PendingChange => OutfittingLedger.ApplyImmediately ? T("state.changing") : T("state.pendingchange"),
        State.RemovalDraft => T("state.removaldraft"),
        State.PendingRemoval => OutfittingLedger.ApplyImmediately ? T("state.removing") : T("state.pendingremoval"),
        _ => T("state.missing")
    };

    /// <summary>
    /// Layer depth ("Z level") the record stands for: its sprite plus decorative sprites (drawn relative to the main
    /// sprite, as in game), shown as a single value or min–max, plus the size if it isn't 100%.
    /// </summary>
    private static string LookText(OutfittingLedger.Placement p)
    {
        ItemPrefab? prefab = OutfittingLedger.FindPrefab(p.Item);
        float depth = OutfittingLedger.EffectiveDepth(p);
        float min = depth, max = depth;
        if (prefab?.Sprite != null)
        {
            foreach (DecorativeSprite ds in prefab.DecorativeSprites)
            {
                if (ds.Sprite == null) { continue; }
                float d = depth + (ds.Sprite.Depth - prefab.Sprite.Depth);
                min = Math.Min(min, d);
                max = Math.Max(max, d);
            }
        }
        string text = MathUtils.NearlyEqual(min, max) ? $"Z {depth:0.###}" : $"Z {min:0.###}–{max:0.###}";
        if (Math.Abs(p.ScaleFactor - 1f) > 0.001f) { text += $" · {p.ScaleFactor * 100f:0}%"; }
        return text;
    }

    /// <summary>
    /// Two-line entries:  name ............ room
    ///                    status ........ Z level
    /// </summary>
    private void RebuildChangeList()
    {
        listVersion = OutfittingLedger.Version;
        changeList.Content.ClearChildren();
        if (sub == null) { return; }

        int width = changeList.Content.Rect.Width;
        (int height, GUIFont nameFont, GUIFont detailFont) = OutfittingViewSettings.ListTextSize switch
        {
            UiSize.Small => (TextPx(36), GUIStyle.SmallFont, GUIStyle.SmallFont),
            UiSize.Large => (TextPx(60), GUIStyle.SubHeadingFont, GUIStyle.Font),
            _ => (TextPx(46), GUIStyle.Font, GUIStyle.SmallFont)
        };
        foreach (var p in Records.OrderBy(p => p.Id))
        {
            Color color = StateColor(p);
            // a third line with an accent strip: what a laid-out item costs (amber, paid at Apply), or what removing an item
            // gives back ("Refundable installs", green)
            bool returns = p.State == State.RemovalDraft && !p.Original;
            List<CostPart> costParts =
                p.State == State.Draft && !p.Original ? PriceParts(OutfittingBudget.PriceOf(p.Item, sub)) :
                returns ? ReturnParts(OutfittingLedger.RefundShare(p)) : new();
            int costHeight = costParts.Count > 0 ? (int)(detailFont.LineHeight * 1.25f) : 0;
            int margin = (int)(height * 0.05f);
            var entry = new GUIFrame(new RectTransform(new Point(width, height + costHeight), changeList.Content.RectTransform, isFixedSize: true), style: "CrewListBackground") // same look as the vanilla crew list entries
            {
                UserData = p.Id
            };
            if (p.Original)
            {
                // the sub's own items: greyed out, so they don't read as Outfitting items (user request 2026-12-29)
                entry.Color *= 0.55f;
                entry.HoverColor *= 0.7f;
            }
            var padded = new GUIFrame(new RectTransform(new Point((int)(width * 0.96f), height - 2 * margin), entry.RectTransform, Anchor.TopCenter, isFixedSize: true)
                { AbsoluteOffset = new Point(0, margin) }, style: null) { CanBeFocused = false };
            if (costHeight > 0)
            {
                new GUIFrame(new RectTransform(new Point(GUI.IntScale(3), height + costHeight - 2 * margin), entry.RectTransform, Anchor.CenterLeft, isFixedSize: true),
                    style: null, color: returns ? ReturnColor : CostColor) { CanBeFocused = false };
                GUIFont costFont = detailFont;
                new GUICustomComponent(new RectTransform(new Point((int)(width * 0.96f), costHeight), entry.RectTransform, Anchor.BottomCenter, isFixedSize: true)
                    { AbsoluteOffset = new Point(0, margin) }, (sb, c) => DrawCostParts(sb, c.Rect, costParts, costFont)) { CanBeFocused = false };
            }

            AddCell(padded, Anchor.TopLeft, OutfittingLedger.DisplayName(p), p.Original ? OriginalColor : Color.White, Alignment.CenterLeft, nameFont);
            AddCell(padded, Anchor.TopRight, HullName(RecordLocal(p) + sub.Position), Color.LightGray, Alignment.CenterRight, detailFont);
            PlacementProblem problem = RecordProblem(p);
            bool blocked = problem != PlacementProblem.None;
            string blockedText = problem == PlacementProblem.OutsideHulls ? T("blocked.outside") : T("blocked.overlaps");
            string status = StateText(p) +
                (OutfittingActions.Online && p.IsDraftChange && p.LastEditor.Length > 0 ? $" · {OutfittingPresence.ShortName(p.LastEditor)}" : "");
            AddCell(padded, Anchor.BottomLeft, blocked ? $"{status} · {blockedText}" : status,
                blocked ? BlockedColor : color, Alignment.CenterLeft, detailFont);
            AddCell(padded, Anchor.BottomRight, p.Original ? T("changelist.original") : LookText(p) + LinkCountText(p), Color.LightGray, Alignment.CenterRight, detailFont);
        }
        if (!Records.Any())
        {
            new GUITextBlock(new RectTransform(new Point(width, TextPx(30)), changeList.Content.RectTransform),
                T("changelist.empty"), textColor: Color.Gray, font: GUIStyle.SmallFont) { CanBeFocused = false };
        }
        SyncListSelection();

        static void AddCell(GUIComponent parent, Anchor anchor, string text, Color color, Alignment alignment, GUIFont font)
        {
            new GUITextBlock(new RectTransform(new Vector2(1f, 0.5f), parent.RectTransform, anchor), text, textColor: color, font: font, textAlignment: alignment)
            {
                CanBeFocused = false
            };
        }
    }

    private static (int? Id, State? State, bool Queued) SelectionKey(OutfittingLedger.Placement? p) =>
        p == null ? (null, null, false) : (p.Id, p.State, p.Queued);

    // selection box rows (pixels): compact, like the settings rows
    private static int SelTitleHeight => TextPx(36);
    private static int SelRowHeight => TextPx(40);
    private static int SelGap => GUI.IntScale(6);
    private static string MoveHint => T("hint.move");
    /// <summary>Mirror key, as in the sub editor (Ctrl+N flips horizontally there; user request 2026-12-26: a key, not a tick box).</summary>
    private static string MirrorHint => " · " + T("hint.mirror");

    /// <summary>
    /// Height kept for the selection box whatever is selected (title, actions, depth, size, rotation, colour, the move and
    /// link hint lines), so the change list above doesn't jump when the selection changes.
    /// </summary>
    private static int SelectionBoxHeight =>
        SelTitleHeight + SelGap + SelRowHeight + SelGap + 4 * SelRowHeight + SelGap + 2 * ((int)GUIStyle.SmallFont.LineHeight + GUI.IntScale(2));

    /// <summary>
    /// Shows the selected record, the actions that fit its state, and (if it can be edited) its layer depth and size as
    /// number inputs with +/- buttons, its colour (colourable items, OutfittingPanel.Color.cs) and the hint lines. Rows have fixed pixel heights and are stacked from the top of the box (the box itself
    /// sits at the bottom of the column, under a divider). Rebuilt only when the selection or its state changes, so the
    /// inputs survive while being used; value changes are pushed into them by <see cref="SyncSelectionInputs"/>.
    /// </summary>
    private void RebuildSelectionBox()
    {
        OutfittingLedger.Placement? p = FindRecord(selectedPlacementId);
        selectionBoxKey = SelectionKey(p);
        selectionInputsVersion = OutfittingLedger.Version;
        selectionBox.ClearChildren();
        depthInput = null;
        sizeInput = null;
        rotationInput = null;
        resetButton = null;
        linkHintText = null;
        colorInputs = null;
        colorSwatch = null;
        if (colorDialogRecordId != null && colorDialogRecordId != p?.Id) { CloseColorPicker(); }
        LayoutSide();

        int width = selectionBox.Rect.Width;
        int y = 0, shadedRows = 0;

        if (p == null || sub == null)
        {
            new GUITextBlock(Slot(SelTitleHeight), T("selection.none"), textColor: Color.Gray, font: GUIStyle.SmallFont);
            return;
        }

        // title: name (left), state (right, in its colour)
        // (an invisible frame: every RectTransform in the GUI tree needs a component, or AddToGUIUpdateList crashes)
        var title = new GUIFrame(Slot(SelTitleHeight), style: null) { CanBeFocused = false }.RectTransform;
        string state = StateText(p);
        int stateWidth = (int)GUIStyle.SmallFont.MeasureString(state).X + GUI.IntScale(4);
        new GUITextBlock(new RectTransform(new Point(stateWidth, SelTitleHeight), title, Anchor.CenterRight, isFixedSize: true), state,
            textColor: StateColor(p), font: GUIStyle.SmallFont, textAlignment: Alignment.CenterRight) { CanBeFocused = false };
        string name = OutfittingLedger.DisplayName(p);
        int nameWidth = Math.Max(GUI.IntScale(40), width - stateWidth - GUI.IntScale(8));
        new GUITextBlock(new RectTransform(new Point(nameWidth, SelTitleHeight), title, Anchor.CenterLeft, isFixedSize: true),
            ToolBox.LimitString(AsDrawn(GUIStyle.SubHeadingFont, name), GUIStyle.SubHeadingFont, nameWidth), font: GUIStyle.SubHeadingFont, textAlignment: Alignment.CenterLeft)
        {
            ToolTip = name
        };
        y += SelGap;

        var actions = new List<(string Kind, string Label, string ToolTip, Action Action)>();
        string keepProblem = p.State is State.RemovalDraft or State.PendingRemoval ? OutfittingLedger.CancelRemovalProblem(p, sub) : "";
        bool canUndoApplied = OutfittingSettings.CanApply; // undoing applied (paid / waiting) changes is the appliers' call
        if (p.Original)
        {
            // one of the sub's own items: removing it switches it off, restoring switches it back on (nothing paid or refunded)
            switch (p.State)
            {
                case State.Draft:
                case State.Pending when !p.Queued && canUndoApplied:
                    actions.Add(("", T("action.original.keep"), T("action.original.keep.tooltip"), () => OutfittingActions.Discard(p)));
                    break;
                case State.Installed:
                    actions.Add(("", T("action.original.restore"), T("action.original.restore.tooltip"), () => OutfittingActions.MarkForRemoval(p, sub)));
                    break;
                case State.RemovalDraft:
                case State.PendingRemoval when !p.Queued && canUndoApplied:
                    actions.Add(("keep", T("action.original.keepremoved"), T("action.original.keepremoved.tooltip"), () => OutfittingActions.CancelRemoval(p, sub)));
                    break;
                case State.Missing when canUndoApplied:
                    actions.Add(("", T("action.forget"), T("action.forget.tooltip"), () => OutfittingActions.Discard(p)));
                    break;
            }
        }
        else switch (p.State)
        {
            case State.Draft:
                actions.Add(("", T("action.removefromlayout"), T("action.removefromlayout.tooltip"), () => OutfittingActions.Discard(p)));
                break;
            case State.Pending when !p.Queued && canUndoApplied:
                actions.Add(("", T("action.cancelplacement"), T("action.cancelplacement.tooltip"), () => OutfittingActions.Discard(p)));
                break;
            case State.Installed:
                actions.Add(("", T("action.markforremoval"), T("action.markforremoval.tooltip"), () => OutfittingActions.MarkForRemoval(p, sub)));
                break;
            case State.ChangeDraft when OutfittingLedger.IsNotInstalledYet(p):
                actions.Add(("", T("action.revert"), T("action.revert.tooltip.notinstalled"), () => OutfittingActions.RevertChanges(p, sub)));
                if (canUndoApplied) { actions.Add(("", T("action.cancelplacement"), T("action.cancelplacement.tooltip"), () => OutfittingActions.Discard(p))); }
                break;
            case State.ChangeDraft:
            case State.PendingChange when canUndoApplied:
                actions.Add(("", T("action.revert"), T("action.revert.tooltip"), () => OutfittingActions.RevertChanges(p, sub)));
                actions.Add(("", T("action.markforremoval"), T("action.markforremoval.tooltip.changed"), () => OutfittingActions.MarkForRemoval(p, sub)));
                break;
            case State.RemovalDraft:
                actions.Add(("keep", T("action.keep"), T("action.keep.tooltip"), () => OutfittingActions.CancelRemoval(p, sub)));
                break;
            case State.PendingRemoval when !p.Queued && canUndoApplied:
                actions.Add(("keep", T("action.keep.pending"), T("action.keep.tooltip"), () => OutfittingActions.CancelRemoval(p, sub)));
                break;
            case State.Missing when canUndoApplied:
                actions.Add(("", T("action.forget"), T("action.forget.tooltip"), () => OutfittingActions.Discard(p)));
                break;
        }
        if (p.IsEditable)
        {
            actions.Add(("reset", TextManager.Get("reset").Value, "", () => OutfittingActions.ResetLook(p, sub))); // tooltip: SyncSelectionInputs
        }
        if (actions.Count > 0)
        {
            var row = new GUILayoutGroup(Slot(SelRowHeight), isHorizontal: true) { Stretch = true, RelativeSpacing = 0.02f };
            foreach (var (kind, label, toolTip, action) in actions)
            {
                // the "free scale" variant: GUIButtonSmall has a fixed height per resolution, which squashed the text
                bool blocked = kind == "keep" && keepProblem.Length > 0;
                var button = new GUIButton(new RectTransform(new Vector2(1f / actions.Count, 1f), row.RectTransform), label, style: "GUIButtonSmallFreeScale")
                {
                    ToolTip = blocked ? OutfittingText.Show(OutfittingText.Msg("notice.cantkeep", ("reason", keepProblem))) : toolTip,
                    Enabled = !blocked,
                    OnClicked = (_, _) => { action(); return true; }
                };
                button.TextBlock.AutoScaleHorizontal = true;
                if (kind == "reset") { resetButton = button; } // enabled by SyncSelectionInputs
            }
            row.Recalculate();
            y += SelGap;
        }

        if (p.Original)
        {
            new GUITextBlock(Slot(TextPx(64)), T("selection.original.hint"), textColor: Color.Gray, font: GUIStyle.SmallFont, wrap: true) { CanBeFocused = false };
            return;
        }
        if (!p.IsEditable) { return; }

        depthInput = AddNumberRow(T("depth"), NumberType.Float,
            T("depth.tooltip", ("min", OutfittingLedger.MinDepth), ("max", OutfittingLedger.MaxDepth)));
        depthInput.MinValueFloat = OutfittingLedger.MinDepth;
        depthInput.MaxValueFloat = OutfittingLedger.MaxDepth;
        depthInput.DecimalsToDisplay = 3;
        depthInput.ValueStep = 0.001f;

        OutfittingScaleRange range = OutfittingLedger.ScaleRange(p.Item);
        sizeInput = AddNumberRow(T("size"), NumberType.Int, range.IsFixed
            ? T("size.tooltip.fixed", ("size", Pct(range.Min)))
            : T("size.tooltip", ("min", Pct(range.Min)), ("max", Pct(range.Max))));
        sizeInput.MinValueInt = (int)Math.Round(range.Min * 100f);
        sizeInput.MaxValueInt = (int)Math.Round(range.Max * 100f);
        sizeInput.Enabled = !range.IsFixed;
        if (OutfittingLedger.CanRotate(p.Item))
        {
            // as the sub editor's Rotation field (Item.Rotation: degrees, 3 decimals, ±180, 0.1 per click)
            rotationInput = AddNumberRow(TextManager.Get("sp.item.rotation.name").Value, NumberType.Float, T("rotation.tooltip"));
            rotationInput.MinValueFloat = -180f;
            rotationInput.MaxValueFloat = 180f;
            rotationInput.DecimalsToDisplay = 3;
            rotationInput.ValueStep = 0.1f;
        }
        if (OutfittingLedger.IsColorable(p.Item)) { BuildColorRow(Slot(SelRowHeight), shadedRows++ % 2 == 0); }

        SyncSelectionInputs(p);
        depthInput.OnValueChanged = input =>
        {
            if (!syncingInputs && FindRecord(selectedPlacementId) is { } r && sub != null) { OutfittingActions.Edit(r, sub, depth: input.FloatValue); }
        };
        sizeInput.OnValueChanged = input =>
        {
            if (!syncingInputs && FindRecord(selectedPlacementId) is { } r && sub != null) { OutfittingActions.Edit(r, sub, scaleFactor: input.IntValue / 100f); }
        };
        if (rotationInput != null)
        {
            rotationInput.OnValueChanged = input =>
            {
                if (!syncingInputs && FindRecord(selectedPlacementId) is { } r && sub != null) { OutfittingActions.Edit(r, sub, rotation: input.FloatValue); }
            };
        }

        y += SelGap;
        bool canFlip = OutfittingLedger.CanFlip(p.Item);
        new GUITextBlock(Slot((int)GUIStyle.SmallFont.LineHeight + GUI.IntScale(2)), canFlip ? MoveHint + MirrorHint : MoveHint,
            textColor: Color.Gray, font: GUIStyle.SmallFont)
        {
            ToolTip = T("hint.controls") + " · " +
                      (canFlip ? T("hint.controls.mirror") + " · " : "") + T("hint.controls.view")
        };
        linkHintText = new GUITextBlock(Slot((int)GUIStyle.SmallFont.LineHeight + GUI.IntScale(2)), LinkHintFor(p), textColor: LinkColor, font: GUIStyle.SmallFont)
        {
            CanBeFocused = false
        };

        // the next row of the box, at the current height
        RectTransform Slot(int height)
        {
            var rt = new RectTransform(new Point(width, height), selectionBox.RectTransform, Anchor.TopLeft, isFixedSize: true) { AbsoluteOffset = new Point(0, y) };
            y += height;
            return rt;
        }

        // a label + number input row, shaded every other row like the settings list
        GUINumberInput AddNumberRow(string label, NumberType type, string toolTip)
        {
            var background = new GUIFrame(Slot(SelRowHeight), style: null, color: shadedRows++ % 2 == 0 ? Color.Black * 0.22f : Color.Transparent) { CanBeFocused = false };
            var row = new GUILayoutGroup(new RectTransform(new Vector2(0.96f, 0.86f), background.RectTransform, Anchor.Center), isHorizontal: true, childAnchor: Anchor.CenterLeft)
            {
                Stretch = true
            };
            new GUITextBlock(new RectTransform(new Vector2(0.55f, 1f), row.RectTransform), label, font: GUIStyle.Font) { ToolTip = toolTip, AutoScaleHorizontal = true };
            var inputRect = new RectTransform(new Vector2(0.45f, 1f), row.RectTransform);
            // the +/- buttons as a slim column (vanilla sizes them from the row height, which looked oversized here)
            float buttonShare = MathHelper.Clamp(GUI.IntScale(20) / (float)Math.Max(1, inputRect.Rect.Width), 0.08f, 0.25f);
            var input = new GUINumberInput(inputRect, type, relativeButtonAreaWidth: buttonShare) { ToolTip = toolTip };
            input.Font = GUIStyle.Font;
            row.Recalculate();
            return input;
        }
    }

    /// <summary>
    /// Pixel layout of the side column: budget + change list header from the top; from the bottom up the selection box
    /// (fixed height), a divider, the bill and the Apply / Discard row; the change list gets the rest. Run on build and
    /// whenever the column's size or the bill's line count changes.
    /// </summary>
    private void LayoutSide()
    {
        laidOutSideSize = sideColumn.Rect.Size;
        int w = sideColumn.Rect.Width, h = sideColumn.Rect.Height;
        int gap = GUI.IntScale(6);
        int headerH = Math.Max((int)(h * 0.035f), (int)GUIStyle.SubHeadingFont.LineHeight + GUI.IntScale(4));

        int top = 0;
        Place(budgetHeader, ref top, headerH, 0);
        Place(budgetBars, ref top, Math.Max((int)(h * 0.085f), GUI.IntScale(60)), gap);
        Place(changeListHeader, ref top, headerH, 0);

        int bottom = h;
        PlaceUp(selectionBox, ref bottom, SelectionBoxHeight, 0);
        PlaceUp(selectionDivider, ref bottom, GUI.IntScale(4), gap);
        if (billLines > 0) { PlaceUp(billRow, ref bottom, BillLineHeight * billLines, gap); }
        else { Set(billRow, bottom, 0); } // nothing to pay or give back: no row
        PlaceUp(layoutActions, ref bottom, Math.Max((int)(h * 0.05f), TextPx(36)), GUI.IntScale(4));

        Set(changeList, top, Math.Max(GUI.IntScale(60), bottom - gap - top));
        layoutActions.Recalculate();

        void Place(GUIComponent c, ref int y, int height, int after) { Set(c, y, height); y += height + after; }
        void PlaceUp(GUIComponent c, ref int y, int height, int above) { y -= height; Set(c, y, height); y -= above; }
        void Set(GUIComponent c, int y, int height)
        {
            c.RectTransform.NonScaledSize = new Point(w, height);
            c.RectTransform.AbsoluteOffset = new Point(0, y);
        }
    }

    /// <summary>Puts the record's current values into the inputs (unless the player is typing in one).</summary>
    private void SyncSelectionInputs(OutfittingLedger.Placement? p)
    {
        selectionInputsVersion = OutfittingLedger.Version;
        if (p == null) { return; }
        if (resetButton != null)
        {
            bool atDefaults = OutfittingLedger.HasDefaultLook(p);
            var parts = new List<string> { T("reset.part.depth"), T("reset.part.size") };
            if (OutfittingLedger.CanRotate(p.Item)) { parts.Add(T("reset.part.rotation")); }
            if (OutfittingLedger.IsColorable(p.Item)) { parts.Add(T("reset.part.colour")); }
            resetButton.Enabled = !atDefaults;
            resetButton.ToolTip = T(atDefaults ? "reset.tooltip.atdefaults" : "reset.tooltip", ("what", string.Join(", ", parts)));
        }
        if (linkHintText != null) { linkHintText.Text = LinkHintFor(p); }
        syncingInputs = true;
        try
        {
            if (depthInput != null && GUI.KeyboardDispatcher.Subscriber != depthInput.TextBox)
            {
                depthInput.FloatValue = OutfittingLedger.EffectiveDepth(p);
            }
            if (sizeInput != null && GUI.KeyboardDispatcher.Subscriber != sizeInput.TextBox)
            {
                sizeInput.IntValue = (int)Math.Round(p.ScaleFactor * 100f);
            }
            if (rotationInput != null && GUI.KeyboardDispatcher.Subscriber != rotationInput.TextBox)
            {
                rotationInput.FloatValue = p.Rotation;
            }
            SyncColorInputs(p);
        }
        finally
        {
            syncingInputs = false;
        }
    }

    /// <summary>Where the record is: the live item for installed/removal states, the wanted position otherwise.</summary>
    private Vector2 RecordLocal(OutfittingLedger.Placement p) =>
        !p.HasWantedLook && p.LiveItem is { Removed: false } item ? item.Position : OutfittingLedger.ToLocal(p, sub!);

    /// <summary>The record's box: its size, widened to hold the item when it's turned.</summary>
    private Vector2 RecordSize(OutfittingLedger.Placement p) =>
        !p.HasWantedLook && p.LiveItem is { Removed: false } item
            ? OutfittingSpatial.RotatedBounds(new Vector2(item.Rect.Width, item.Rect.Height), item.RotationRad)
        : OutfittingLedger.FindPrefab(p.Item) is { } prefab
            ? OutfittingSpatial.RotatedBounds(prefab.Size * prefab.Scale * p.ScaleFactor, RotationRad(p))
        : new Vector2(40);

    /// <summary>The record's rotation for drawing, in radians (0 for items that can't be rotated).</summary>
    private static float RotationRad(OutfittingLedger.Placement p) =>
        OutfittingLedger.CanRotate(p.Item) ? MathHelper.ToRadians(p.Rotation) : 0f;

    private bool syncingListSelection;

    private void SelectPlacement(int? id, bool focusCamera)
    {
        selectedPlacementId = id;
        SyncListSelection();
        if (!focusCamera || FindRecord(id) is not { } p) { return; }
        if (mode == ViewMode.Live && liveFitted) { liveCamLocal = RecordLocal(p); } // camera centre is stored sub-relative
    }

    /// <summary>
    /// The record under the cursor. Where several overlap, the one drawn in front wins (lower layer depth), and at the
    /// same depth the newer one (higher id), as the player sees it (user request 2026-12-27; it used to prefer the
    /// selected record, so a selected sign hid a label placed on top of it).
    /// </summary>
    /// <summary>Is the point inside the record's box?</summary>
    private bool IsUnder(OutfittingLedger.Placement p, Vector2 local)
    {
        Vector2 size = RecordSize(p);
        Vector2 centre = RecordLocal(p);
        return Math.Abs(local.X - centre.X) <= size.X / 2f && Math.Abs(local.Y - centre.Y) <= size.Y / 2f;
    }

    private OutfittingLedger.Placement? FindPlacementAt(Vector2 local)
    {
        OutfittingLedger.Placement? found = null;
        float foundDepth = 0f;
        foreach (var p in Records)
        {
            if (p.Original || !IsUnder(p, local)) { continue; }
            float depth = OutfittingLedger.EffectiveDepth(p);
            bool inFront = found == null || depth < foundDepth - 0.00001f ||
                           (Math.Abs(depth - foundDepth) <= 0.00001f && p.Id > found.Id);
            if (inFront) { found = p; foundDepth = depth; }
        }
        return found;
    }

    // ── modes ─────────────────────────────────────────────────────────────────

    private void SetMode(ViewMode newMode)
    {
        mode = newMode;
        contentHolder.ClearChildren();
        if (sub == null) { return; }

        switch (mode)
        {
            case ViewMode.Live:
                new GUICustomComponent(new RectTransform(Vector2.One, contentHolder.RectTransform), DrawLive);
                break;
            case ViewMode.Texture:
                new GUICustomComponent(new RectTransform(Vector2.One, contentHolder.RectTransform), DrawTexture);
                RequestTexture();
                break;
        }
    }

    // ── mapping (dispatch) ────────────────────────────────────────────────────

    private Vector2? ScreenToLocal(Vector2 screen) => mode switch
    {
        ViewMode.Live => LiveScreenToLocal(screen),
        ViewMode.Texture => TextureScreenToLocal(screen),
        _ => null
    };

    private Vector2? LocalToScreen(Vector2 local) => mode switch
    {
        ViewMode.Live => LiveLocalToScreen(local),
        ViewMode.Texture => TextureLocalToScreen(local),
        _ => null
    };

    /// <summary>Screen pixels per world unit at the given position (mode-agnostic, used to scale ghost sprites).</summary>
    private float PixelsPerUnit(Vector2 local) =>
        LocalToScreen(local) is Vector2 a && LocalToScreen(local + Vector2.UnitX) is Vector2 b ? Vector2.Distance(a, b) : 0f;

    /// <summary>Screen rectangle of a sub-local rectangle given by its centre and size.</summary>
    private Rectangle? LocalRectToScreen(Vector2 centre, Vector2 size)
    {
        if (LocalToScreen(centre - new Vector2(size.X, -size.Y) / 2f) is not Vector2 tl ||
            LocalToScreen(centre + new Vector2(size.X, -size.Y) / 2f) is not Vector2 br) { return null; }
        return new Rectangle((int)tl.X, (int)tl.Y, (int)(br.X - tl.X), (int)(br.Y - tl.Y));
    }

    /// <summary>Screen rectangle of a world rectangle (X left, Y top, world y-up).</summary>
    private Rectangle? WorldRectToScreen(Rectangle wr)
    {
        if (sub == null) { return null; }
        if (LocalToScreen(new Vector2(wr.X, wr.Y) - sub.Position) is not Vector2 tl ||
            LocalToScreen(new Vector2(wr.Right, wr.Y - wr.Height) - sub.Position) is not Vector2 br) { return null; }
        return new Rectangle((int)tl.X, (int)tl.Y, (int)(br.X - tl.X), (int)(br.Y - tl.Y));
    }

    // ── live view ─────────────────────────────────────────────────────────────

    private void FitLive(Rectangle view)
    {
        if (sub == null || view.Width <= 0 || view.Height <= 0) { return; }
        Rectangle r = sub.GetDockedBorders(allowDifferentTeam: false); // relative to the sub, Y = top
        if (r.Width <= 0 || r.Height <= 0) { return; }
        Vector2 centreWorld = new Vector2(r.X + r.Width / 2f, r.Y - r.Height / 2f) + sub.WorldPosition;
        liveCamLocal = centreWorld - sub.DrawPosition;
        liveZoom = Math.Min(view.Width / (float)r.Width, view.Height / (float)r.Height) * 0.92f;
        liveMinZoom = liveZoom * 0.5f;
        liveFitted = true;
    }

    private Vector2 LiveCamWorld => sub!.DrawPosition + liveCamLocal;

    private Matrix LiveTransform(Rectangle view)
    {
        Vector2 cam = LiveCamWorld;
        Vector2 vc = view.Center.ToVector2();
        // sprites are drawn at (x, -y): screen = ((x - cam.X) * z + vc.X, (cam.Y - y) * z + vc.Y)
        return Matrix.CreateTranslation(-cam.X, cam.Y, 0f) * Matrix.CreateScale(liveZoom, liveZoom, 1f) * Matrix.CreateTranslation(vc.X, vc.Y, 0f);
    }

    private Vector2 LiveWorldToScreen(Vector2 world)
    {
        Vector2 cam = LiveCamWorld;
        Vector2 vc = overlay.Rect.Center.ToVector2();
        return new Vector2((world.X - cam.X) * liveZoom + vc.X, (cam.Y - world.Y) * liveZoom + vc.Y);
    }

    private Vector2 LiveScreenToWorld(Vector2 screen)
    {
        Vector2 cam = LiveCamWorld;
        Vector2 vc = overlay.Rect.Center.ToVector2();
        return new Vector2((screen.X - vc.X) / liveZoom + cam.X, cam.Y - (screen.Y - vc.Y) / liveZoom);
    }

    private Vector2? LiveScreenToLocal(Vector2 screen) => sub == null || !liveFitted ? null : LiveScreenToWorld(screen) - sub.DrawPosition;
    private Vector2? LiveLocalToScreen(Vector2 local) => sub == null || !liveFitted ? null : LiveWorldToScreen(local + sub.DrawPosition);

    private bool IsDrawnEntity(MapEntity e) =>
        (e is Structure || e is Item) &&
        e.Submarine != null && subsToDraw.Contains(e.Submarine) &&
        !e.IsHidden;

    private void DrawLive(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed || sub == null) { return; }
        Rectangle view = component.Rect;
        if (!liveFitted) { FitLive(view); }
        GUI.DrawRectangle(spriteBatch, view, BackgroundColor, isFilled: true);
        if (!liveFitted) { return; }

        GraphicsDevice gd = spriteBatch.GraphicsDevice;
        Rectangle prevScissor = gd.ScissorRectangle;
        RasterizerState prevRasterizer = gd.RasterizerState;
        bool prevShowLinks = MapEntity.ShowLinks;
        Matrix transform = LiveTransform(view);
        bool batchOpen = false;

        // Installed items with unconfirmed/pending edits are hidden; their wanted look is drawn instead (DrawWantedLooks).
        var hiddenItems = new HashSet<Item>();
        foreach (var p in Records)
        {
            if (p.State is State.ChangeDraft or State.PendingChange && p.LiveItem is { } live) { hiddenItems.Add(live); }
            // the sub's own items in the change list: a removed (switched off) one is just gone, a ghost while selected (below);
            // one only marked for removal is still drawn, with the removal marks on top (DrawChangeListMarkers)
            if (p.Original && p.IsSwitchedOff && p.LiveItem is { } own) { hiddenItems.Add(own); }
        }
        bool Drawn(MapEntity e) => IsDrawnEntity(e) && !(e is Item i && hiddenItems.Contains(i));

        // Same pass order as SubEditorScreen.Draw. editing: true = iterate all entities instead of the main camera's
        // culled visible set; the predicate limits it to our sub's walls/items.
        // MapEntity.ShowLinks is the sub editor's "show links" toggle; switched off only while we draw.
        spriteBatch.End();
        gd.ScissorRectangle = Rectangle.Intersect(prevScissor, view);
        MapEntity.ShowLinks = false;
        try
        {
            Begin(transform);
            Submarine.DrawBack(spriteBatch, true, e => Drawn(e) && e is Structure s && (e.SpriteDepth >= 0.9f || s.Prefab.BackgroundSprite != null));
            End();

            Begin(transform);
            Submarine.DrawBack(spriteBatch, true, e => Drawn(e) && (e is not Structure || e.SpriteDepth < 0.9f));
            DrawWantedLooks(spriteBatch, back: true); // same batch as the game's "back" items, so they sort by depth with them
            Submarine.DrawPaintedColors(spriteBatch, true, e => e.Submarine != null && subsToDraw.Contains(e.Submarine), 0.8f);
            End();

            Begin(transform);
            Submarine.DrawDamageable(spriteBatch, null, true, Drawn);
            End();

            Begin(transform);
            Submarine.DrawFront(spriteBatch, true, Drawn);
            DrawWantedLooks(spriteBatch, back: false);
            End();

            // the sub's own switched-off items in the change list: the selected / hovered one as a faded red ghost (what was
            // there), ones being restored as a faded ghost
            Begin(transform);
            foreach (var p in Records)
            {
                if (!p.Original || !p.IsSwitchedOff || p.LiveItem is not { Removed: false } own) { continue; }
                bool shown = p.Id == selectedPlacementId || p.Id == hoveredPlacementId;
                bool restoring = p.State is State.RemovalDraft or State.PendingRemoval;
                if (!shown && !restoring) { continue; }
                Color tint = shown ? RemovedPreviewColor : Color.White * 0.6f;
                if (own.DrawBelowWater) { own.Draw(spriteBatch, true, true, overrideColor: tint); }
                if (own.DrawOverWater) { own.Draw(spriteBatch, true, false, overrideColor: tint); }
            }
            End();

            if (focusTracked)
            {
                // dim everything, then draw our items again on top
                spriteBatch.Begin(SpriteSortMode.Deferred, rasterizerState: GameMain.ScissorTestEnable);
                batchOpen = true;
                GUI.DrawRectangle(spriteBatch, view, Color.Black * 0.65f, isFilled: true);
                End();

                Begin(transform);
                foreach (var p in Records)
                {
                    if (p.Original || p.LiveItem is not { Removed: false } item || hiddenItems.Contains(item)) { continue; }
                    if (item.DrawBelowWater) { item.Draw(spriteBatch, true, true); }
                    if (item.DrawOverWater) { item.Draw(spriteBatch, true, false); }
                }
                DrawWantedLooks(spriteBatch, back: true);
                DrawWantedLooks(spriteBatch, back: false);
                End();
            }
            liveStatus = "";
        }
        catch (Exception e)
        {
            liveStatus = T("view.drawerror", ("error", e.Message));
            if (batchOpen) { spriteBatch.End(); batchOpen = false; }
        }
        finally
        {
            MapEntity.ShowLinks = prevShowLinks;
            gd.ScissorRectangle = prevScissor;
            spriteBatch.Begin(SpriteSortMode.Deferred, samplerState: GUI.SamplerState, rasterizerState: prevRasterizer);
        }

        void Begin(Matrix m)
        {
            spriteBatch.Begin(SpriteSortMode.BackToFront, BlendState.NonPremultiplied, rasterizerState: GameMain.ScissorTestEnable, transformMatrix: m);
            batchOpen = true;
        }
        void End()
        {
            spriteBatch.End();
            batchOpen = false;
        }
    }

    /// <summary>
    /// Live view: draws drafts, pending placements and edited items as they will look (position, layer depth, size),
    /// inside the same depth-sorted batch as the sub's items, so the layering shows like in game. The game draws items
    /// deeper than 0.5 in the "back" pass and the rest in the "front" pass; this follows the same split.
    /// Draws the main sprite and the decorative sprites that are always shown (layers that depend on the item's state,
    /// and contained items, aren't drawn).
    /// </summary>
    private void DrawWantedLooks(SpriteBatch spriteBatch, bool back)
    {
        if (sub == null) { return; }
        foreach (var p in Records)
        {
            if (!p.HasWantedLook || OutfittingLedger.FindPrefab(p.Item) is not { Sprite: not null } prefab) { continue; }
            float depth = OutfittingLedger.EffectiveDepth(p);
            if (depth > 0.5f != back) { continue; }
            Vector2 world = OutfittingLedger.ToLocal(p, sub) + sub.DrawPosition;
            // the selected one fully opaque, so its layering against the sub's items reads clearly
            float alpha = p.Id == draggingId ? 0.7f : p.Id == selectedPlacementId ? 1f : 0.85f;
            Color color = OutfittingLedger.IsColorable(p.Item) ? OutfittingLedger.EffectiveColor(p) : Color.White;
            OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, new Vector2(world.X, -world.Y), 1f, prefab.Scale * p.ScaleFactor,
                new Color(color, (byte)(color.A * alpha)), depth, p.FlippedX, RotationRad(p));
        }
    }

    // ── texture view ──────────────────────────────────────────────────────────


    private void InvalidateTexture()
    {
        texture?.Texture2D.Dispose();
        texture = null;
        textureRequested = false;
        textureStatus = T("texture.notgenerated");
        textureReady = false;
        if (mode == ViewMode.Texture) { RequestTexture(); }
    }

    private void RequestTexture()
    {
        if (textureRequested || sub == null) { return; }
        textureRequested = true;
        textureContentVersion = OutfittingLedger.SubContentVersion;
        textureStatus = T("texture.generating");
        textureReady = false;
        var timer = Stopwatch.StartNew();

        int maxSize = OutfittingViewSettings.TextureSizes[textureSizeIndex];
        Rectangle borders = sub.Borders;
        float aspect = borders.Height > 0 ? borders.Width / (float)borders.Height : 1f;
        Point size = aspect >= 1f
            ? new Point(maxSize, Math.Max(1, (int)(maxSize / aspect)))
            : new Point(Math.Max(1, (int)(maxSize * aspect)), maxSize);
        int requestedSizeIndex = textureSizeIndex;
        int requestedContentVersion = textureContentVersion;

        try
        {
            SubmarineInfo info = new SubmarineInfo(sub); // serialises the live sub (SaveToXElement)
            MatchInGameDrawOrder(info.SubmarineElement);
            SubmarinePreview.GenerateTexture(info, _ => false, size, result =>
            {
                if (disposed || requestedSizeIndex != textureSizeIndex || requestedContentVersion != textureContentVersion)
                {
                    result.Texture2D.Dispose();
                    return;
                }
                texture?.Texture2D.Dispose();
                texture = result;
                textureStatus = T("texture.ready", ("ms", timer.ElapsedMilliseconds), ("width", size.X), ("height", size.Y));
                textureReady = true;
            });
        }
        catch (Exception e)
        {
            textureStatus = T("texture.failed", ("width", size.X), ("height", size.Y), ("error", e.Message));
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: texture generation failed ({size.X}×{size.Y}): {e.Message}");
        }
    }

    /// <summary>
    /// Fixes the texture view's draw order. The preview renderer sorts items by the saved "spritedepth" only, so items with
    /// the same depth come out in an arbitrary order. In game, ties are broken by a tiny offset from the texture and the
    /// entity ID (MapEntity.GetDrawDepth). This writes each item's in-game draw depth into our throwaway copy of the sub
    /// (never into the real sub or a save), so the texture sorts like the game.
    /// </summary>
    private static void MatchInGameDrawOrder(XElement subElement)
    {
        var drop = new List<XElement>();
        foreach (XElement e in subElement.Elements())
        {
            if (!e.Name.LocalName.Equals("Item", StringComparison.OrdinalIgnoreCase)) { continue; }
            int id = e.GetAttributeInt("ID", -1);
            if (id is < 0 or > ushort.MaxValue || Entity.FindEntityByID((ushort)id) is not Item item) { continue; }
            // removed (switched off) items aren't drawn, as in the live view
            if (item.IsHidden) { drop.Add(e); continue; }
            e.SetAttributeValue("spritedepth", item.GetDrawDepth().ToString("G", CultureInfo.InvariantCulture));
        }
        foreach (XElement e in drop) { e.Remove(); }
    }

    // SubmarinePreview renders sprites at (x, -y) of sub-file coords; its camera is centred on P with zoom Z.
    private bool TryGetTextureCamera(out Vector2 center, out float zoom, out Point texSize)
    {
        center = default; zoom = 1f; texSize = default;
        if (texture == null) { return false; }
        texSize = new Point(texture.Texture2D.Width, texture.Texture2D.Height);
        var (min, max) = texture.Bounds;
        center = (min + max) * new Vector2(0.5f, -0.5f);
        Vector2 span = max - min;
        float scaledSpan = Math.Max(span.X / texSize.X, span.Y / texSize.Y);
        if (scaledSpan <= 0f) { return false; }
        zoom = Math.Min(1f / scaledSpan, 2f); // Camera.MaxZoom default is 2
        return true;
    }

    private RectangleF GetTextureDestRect(Rectangle view, Point texSize)
    {
        float fit = Math.Min(view.Width / (float)texSize.X, view.Height / (float)texSize.Y);
        float scale = fit * textureZoom;
        Vector2 size = new Vector2(texSize.X, texSize.Y) * scale;
        Vector2 topLeft = view.Center.ToVector2() + texturePan - size / 2f;
        return new RectangleF(topLeft.X, topLeft.Y, size.X, size.Y);
    }

    private Vector2? TextureScreenToLocal(Vector2 screen)
    {
        if (sub == null || !TryGetTextureCamera(out Vector2 p, out float z, out Point tex)) { return null; }
        RectangleF dest = GetTextureDestRect(overlay.Rect, tex);
        float s = dest.Width / tex.X;
        Vector2 t = (screen - new Vector2(dest.X, dest.Y)) / s;
        Vector2 file = new Vector2((t.X - tex.X / 2f) / z + p.X, p.Y - (t.Y - tex.Y / 2f) / z);
        return file + sub.HiddenSubPosition;
    }

    private Vector2? TextureLocalToScreen(Vector2 local)
    {
        if (sub == null || !TryGetTextureCamera(out Vector2 p, out float z, out Point tex)) { return null; }
        RectangleF dest = GetTextureDestRect(overlay.Rect, tex);
        float s = dest.Width / tex.X;
        Vector2 file = local - sub.HiddenSubPosition;
        Vector2 t = new Vector2((file.X - p.X) * z + tex.X / 2f, (p.Y - file.Y) * z + tex.Y / 2f);
        return new Vector2(dest.X, dest.Y) + t * s;
    }

    private void DrawTexture(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed) { return; }
        Rectangle view = component.Rect;
        GUI.DrawRectangle(spriteBatch, view, BackgroundColor, isFilled: true);
        if (texture == null || !TryGetTextureCamera(out _, out _, out Point tex))
        {
            GUI.DrawString(spriteBatch, view.Center.ToVector2() - new Vector2(100, 10), T("texture.status", ("status", textureStatus)), Color.White, Color.Black * 0.6f, 4);
            return;
        }

        RectangleF dest = GetTextureDestRect(view, tex);
        float s = dest.Width / tex.X;
        float left = Math.Max(dest.X, view.Left), top = Math.Max(dest.Y, view.Top);
        float right = Math.Min(dest.X + dest.Width, view.Right), bottom = Math.Min(dest.Y + dest.Height, view.Bottom);
        if (right <= left || bottom <= top) { return; }

        var visible = new Rectangle((int)left, (int)top, (int)(right - left), (int)(bottom - top));
        var source = new Rectangle(
            (int)((visible.X - dest.X) / s), (int)((visible.Y - dest.Y) / s),
            Math.Max(1, (int)(visible.Width / s)), Math.Max(1, (int)(visible.Height / s)));
        spriteBatch.Draw(texture.Texture2D, visible, source, Color.White);
    }

    // ── input + overlay ───────────────────────────────────────────────────────

    /// <summary>
    /// The window's per-frame update (the overlay's update callback), in this order:
    ///  1. keep data current: reconcile the change list with the sub (twice a second), apply view-setting changes, slide
    ///     the drawer, rebuild the change list / selection box when the ledger changed, refresh budget and bill;
    ///  2. multiplayer bookkeeping: send queued edits (OutfittingActions.Update), recheck the placement rules;
    ///  3. what's under the mouse: the hovered position / record, the rule problem for the item being placed, the link target;
    ///  4. continuous input: dragging, arrow-key nudging, Ctrl+N mirroring, our presence for the other players;
    ///  5. clicks on the view (only while the mouse is over it): right-click = cancel drag / stop placing; left = link
    ///     (Space held) / grab the selected item / place / select; then zoom and pan;
    ///  6. a few times a second: re-lay out the side column if its size changed, tooltips, the Apply button state.
    /// </summary>
    private void UpdateOverlay(float deltaTime, GUICustomComponent component)
    {
        if (disposed) { return; }

        reconcileTimer -= deltaTime;
        if (reconcileTimer <= 0f && sub != null)
        {
            reconcileTimer = 0.5f;
            OutfittingLedger.Reconcile(sub);
            OutfittingLedger.ApplyLeftoversIfImmediate(sub);
        }
        if (viewSettingsVersion != OutfittingViewSettings.Version) { ApplyViewSettings(); }
        UpdateDrawerSlide(deltaTime);
        if (listVersion != OutfittingLedger.Version) { RebuildChangeList(); RefreshActions(); }
        OutfittingLedger.Placement? selected = FindRecord(selectedPlacementId);
        if (selectionBoxKey != SelectionKey(selected)) { RebuildSelectionBox(); }
        else if (selectionInputsVersion != OutfittingLedger.Version) { SyncSelectionInputs(selected); }
        // Shift = ×10 on the +/- buttons (they step by ValueStep)
        bool shift = PlayerInput.IsShiftDown();
        if (depthInput != null) { depthInput.ValueStep = shift ? 0.01f : 0.001f; }
        if (sizeInput != null) { sizeInput.ValueStep = shift ? 10f : 1f; }
        if (rotationInput != null) { rotationInput.ValueStep = shift ? 1f : 0.1f; }
        if (mode == ViewMode.Texture && textureContentVersion != OutfittingLedger.SubContentVersion) { InvalidateTexture(); }
        if (flashTimer > 0f) { flashTimer -= deltaTime; }

        if (sub != null)
        {
            budget = OutfittingBudget.Calculate(sub);
            // the item selected for placing: shown in the budget bars (light grey), and blocked if it doesn't fit
            hoverCost = selectedPlaceable is Identifier pid ? OutfittingBudget.CostOf(pid, sub) : OutfittingCost.Zero;
            hoverOverBudget = rulesEnabled && budget.WouldExceed(hoverCost, out _, out _);
            // not every frame: it looks through the sub's items
            paymentCheckTimer -= deltaTime;
            if (paymentCheckTimer <= 0f || billLedgerVersion != OutfittingLedger.Version) { RefreshBill(); }
            if (OutfittingActions.TakeArrivedDraft(sub) is { } arrived) { SelectPlacement(arrived.Id, focusCamera: false); }
        }
        OutfittingActions.Update();
        UpdateBlocking();

        bool mouseOver = GUI.MouseOn == component;
        Vector2 mouse = PlayerInput.MousePosition;
        Vector2? mouseLocal = ScreenToLocal(mouse);
        hoverLocal = mouseOver ? mouseLocal : null;
        hoveredPlacementId = hoverLocal is Vector2 hl ? FindPlacementAt(hl)?.Id : null;
        hoverProblem = rulesEnabled && sub != null && hoverLocal is Vector2 hb && selectedPlaceable is Identifier hid &&
            OutfittingLedger.FindPrefab(hid) is { } hoverPrefab
            ? OutfittingSpatial.Check(hb, hoverPrefab.Size * hoverPrefab.Scale * OutfittingDefinitions.Get(hoverPrefab).Scale.Default,
                OutfittingSpatial.Classify(hoverPrefab).Mode, null, footprints, sub, hullSet)
            : PlacementProblem.None;

        // hovering an entry in the change list also highlights it in the view
        if (hoveredPlacementId == null && GUI.MouseOn is { UserData: int listId } hoveredEntry && changeList.Content.IsParentOf(hoveredEntry))
        {
            hoveredPlacementId = listId;
        }

        if (removeMode) { UpdateRemoveTarget(deltaTime); }
        UpdateLinks(deltaTime, selected);
        UpdateDragging(mouseLocal);
        UpdateNudge(deltaTime);
        UpdateMirrorKey();
        SendPresence();

        if (mouseOver)
        {
            if (PlayerInput.SecondaryMouseButtonClicked())
            {
                if (draggingId != null) { CancelDrag(); }
                else if (removeMode) { SetRemoveMode(false); }
                else { BackToSelectMode(); }
            }

            if (removeMode)
            {
                if (PlayerInput.PrimaryMouseButtonClicked()) { RemoveUnderCursor(); }
            }
            else if (linkMode)
            {
                // Space held with a linkable item selected: clicks link / unlink instead of selecting or dragging
                HandleLinkClick(selected);
            }
            else if (draggingId == null && selectedPlaceable == null && PlayerInput.PrimaryMouseButtonDown() &&
                hoveredPlacementId is int heldId && OutfittingPresence.IsHeldByOther(heldId, out string holder))
            {
                Flash(T("notice.heldbyother", ("player", OutfittingPresence.ShortName(holder))));
            }
            else if (draggingId == null && selectedPlaceable == null && PlayerInput.PrimaryMouseButtonDown() &&
                FindRecord(selectedPlacementId) is { IsEditable: true } grabbed && hoverLocal is Vector2 grab && IsUnder(grabbed, grab))
            {
                // select first, then drag: pressing on the already-selected item picks it up, even where another item is
                // in front of it (user request 2026-12-27: select one behind from the change list, then move it). If it's
                // released without moving, that was a click: UpdateDragging selects what's in front there instead.
                // (a draft just moves; an installed item gets an unconfirmed change)
                draggingId = grabbed.Id;
                dragStartLocal = RecordLocal(grabbed);
                dragStartFile = grabbed.SubFilePosition;
                dragOffset = dragStartLocal - grab;
                dragPressScreen = mouse;
                dragMoved = false;
            }
            else if (draggingId == null && !dragEndedThisFrame && PlayerInput.PrimaryMouseButtonClicked() && hoverLocal is Vector2 p)
            {
                if (selectedPlaceable is Identifier id && sub != null)
                {
                    if (OutfittingLedger.LimitReached(id, sub))
                    {
                        Flash(OutfittingText.Show(OutfittingText.Msg("notice.limitreached", ("item", OutfittingText.Item(id)))));
                    }
                    else if (hoverProblem != PlacementProblem.None)
                    {
                        Flash(T("notice.cantplace", ("reason", OutfittingSpatial.ProblemText(hoverProblem))));
                    }
                    else if (hoverOverBudget)
                    {
                        Flash(T("notice.notenoughbudget", ("budget", OverBudgetName(hoverCost))));
                    }
                    else if (OutfittingActions.AddDraft(id, p, sub) is { } record)
                    {
                        SelectPlacement(record.Id, focusCamera: false);
                    }
                }
                else
                {
                    SelectPlacement(hoveredPlacementId, focusCamera: false);
                }
            }

            int wheel = PlayerInput.ScrollWheelSpeed;
            float zoomStep = wheel > 0 ? 1.15f : wheel < 0 ? 1f / 1.15f : 1f;

            if (mode == ViewMode.Live && liveFitted && sub != null)
            {
                if (wheel != 0)
                {
                    // keep the world point under the mouse fixed while zooming
                    Vector2 before = LiveScreenToWorld(mouse);
                    liveZoom = MathHelper.Clamp(liveZoom * zoomStep, liveMinZoom, 4f);
                    Vector2 after = LiveScreenToWorld(mouse);
                    liveCamLocal += before - after;
                }
                if (PlayerInput.MidButtonHeld())
                {
                    Vector2 d = PlayerInput.MouseSpeed;
                    liveCamLocal += new Vector2(-d.X, d.Y) / liveZoom;
                }
            }
            else if (mode == ViewMode.Texture)
            {
                if (wheel != 0)
                {
                    float newZoom = MathHelper.Clamp(textureZoom * zoomStep, 0.5f, 8f);
                    Vector2 fromCenter = mouse - component.Rect.Center.ToVector2() - texturePan;
                    texturePan -= fromCenter * (newZoom / textureZoom - 1f);
                    textureZoom = newZoom;
                }
                if (PlayerInput.MidButtonHeld()) { texturePan += PlayerInput.MouseSpeed; }
            }
        }

        infoRefreshTimer -= deltaTime;
        if (infoRefreshTimer <= 0f)
        {
            infoRefreshTimer = 0.1f;
            if (sideColumn.Rect.Size != laidOutSideSize) { LayoutSide(); RebuildChangeList(); RebuildSelectionBox(); }
            if (sub != null)
            {
                SubmarineClass cls = OutfittingBudget.ClassOf(sub);
                budgetHeader.ToolTip = T("budget.tooltip", ("class", cls == SubmarineClass.Undefined ? T("budget.noclass") : TextManager.GetWithVariable("submarineclass.classsuffixformat", "[type]", TextManager.Get($"submarineclass.{cls}")).Value), ("tier", OutfittingBudget.TierOf(sub)), ("level", OutfittingBudget.UpgradeLevel(sub))) + "\n" +
                                       T("budget.tooltip.bars");
            }
            RefreshActions();
        }
    }

    // ── remove mode ───────────────────────────────────────────────────────────

    private void SetRemoveMode(bool on)
    {
        if (on && sub == null) { return; }
        removeMode = on;
        removeHoverRecord = null;
        removeHoverItem = null;
        if (!on) { return; }
        if (selectedPlaceable != null) { SelectPlaceable(null); }
        if (draggingId != null) { CancelDrag(); }
        removableRefreshTimer = 0f;
    }

    /// <summary>Can remove mode remove this Outfitting record? The same rules as its own Remove / Cancel actions.</summary>
    private static bool CanRemoveRecord(OutfittingLedger.Placement p) =>
        !p.Original && !p.Queued && p.State switch
        {
            State.Draft or State.Installed => true,
            State.ChangeDraft => !OutfittingLedger.IsNotInstalledYet(p) || OutfittingSettings.CanApply,
            State.Pending or State.PendingChange => OutfittingSettings.CanApply,
            _ => false
        };

    private static Vector2 ItemBounds(Item item) =>
        OutfittingSpatial.RotatedBounds(new Vector2(item.Rect.Width, item.Rect.Height), item.RotationRad);

    private static bool IsUnderItem(Item item, Vector2 local)
    {
        Vector2 size = ItemBounds(item);
        return Math.Abs(local.X - item.Position.X) <= size.X / 2f && Math.Abs(local.Y - item.Position.Y) <= size.Y / 2f;
    }

    /// <summary>What a click would remove: the front-most removable record or removable item of the sub under the cursor.</summary>
    private void UpdateRemoveTarget(float deltaTime)
    {
        removeHoverRecord = null;
        removeHoverItem = null;
        if (sub == null) { return; }
        removableRefreshTimer -= deltaTime;
        if (removableRefreshTimer <= 0f)
        {
            // not every frame: it looks through the sub's items
            removableRefreshTimer = 0.5f;
            removableOriginals.Clear();
            foreach (Item item in Item.ItemList)
            {
                if (item.Submarine == sub && OutfittingLedger.CanRemoveOriginal(item, sub)) { removableOriginals.Add(item); }
            }
        }
        if (hoverLocal is not Vector2 local) { return; }
        float best = float.MaxValue;
        foreach (var p in Records)
        {
            if (!CanRemoveRecord(p) || !IsUnder(p, local)) { continue; }
            float depth = OutfittingLedger.EffectiveDepth(p);
            if (removeHoverRecord == null || depth < best - 0.00001f || (Math.Abs(depth - best) <= 0.00001f && p.Id > removeHoverRecord.Id))
            {
                removeHoverRecord = p;
                best = depth;
            }
        }
        foreach (Item item in removableOriginals)
        {
            if (item.Removed || !IsUnderItem(item, local)) { continue; }
            float depth = item.GetDrawDepth();
            if (depth < best - 0.00001f)
            {
                removeHoverItem = item;
                removeHoverRecord = null;
                best = depth;
            }
        }
    }

    private void RemoveUnderCursor()
    {
        if (sub == null) { return; }
        if (removeHoverRecord is { } p)
        {
            if (OutfittingLedger.IsNotInstalledYet(p)) { OutfittingActions.Discard(p); }
            else { OutfittingActions.MarkForRemoval(p, sub); }
        }
        else if (removeHoverItem is { } item && OutfittingLedger.CanRemoveOriginal(item, sub))
        {
            OutfittingActions.RemoveOriginal(item, sub);
        }
        else
        {
            Flash(T("removemode.nothing"));
        }
        removableRefreshTimer = 0f;
    }

    /// <summary>
    /// Remove mode: what can be removed is tinted red with an outline (the solid areas aren't shown meanwhile, so the two
    /// don't mix up), the target under the cursor stronger, with its name by the pointer.
    /// </summary>
    private void DrawRemoveMode(SpriteBatch spriteBatch, Rectangle view)
    {
        foreach (Item item in removableOriginals)
        {
            if (item.Removed || item == removeHoverItem) { continue; }
            if (LocalRectToScreen(item.Position, ItemBounds(item)) is not Rectangle r) { continue; }
            Rectangle fill = Rectangle.Intersect(r, view);
            if (fill.Width > 0 && fill.Height > 0) { GUI.DrawRectangle(spriteBatch, fill, RemoveModeColor * 0.14f, isFilled: true); }
            DrawOutline(spriteBatch, view, r, RemoveModeColor * 0.75f, 2);
        }
        string? name = null;
        Rectangle? target = null;
        if (removeHoverRecord is { } p)
        {
            target = LocalRectToScreen(RecordLocal(p), RecordSize(p));
            name = OutfittingLedger.DisplayName(p);
        }
        else if (removeHoverItem is { Removed: false } item)
        {
            target = LocalRectToScreen(item.Position, ItemBounds(item));
            name = item.Name;
        }
        if (target is Rectangle t)
        {
            Rectangle fill = Rectangle.Intersect(t, view);
            if (fill.Width > 0 && fill.Height > 0) { GUI.DrawRectangle(spriteBatch, fill, RemoveModeColor * 0.3f, isFilled: true); }
            DrawOutline(spriteBatch, view, t, RemoveModeColor, 4);
        }
        if (hoverLocal != null)
        {
            // a small trash can beside the pointer (not replacing it), then what a click would remove (nothing when there's nothing)
            int icon = GUI.IntScale(22); // the sheet's 32 × 32 cell, art fills about 20 × 23 of it
            Vector2 at = PlayerInput.MousePosition + new Vector2(GUI.IntScale(6), GUI.IntScale(20)); // under the pointer's tail
            bool drawn = DrawStyleSprite(spriteBatch, "OutfittingCursor.Trash", new Rectangle((int)at.X, (int)at.Y, icon, icon), Color.White);
            if (name != null)
            {
                Vector2 textAt = drawn ? at + new Vector2(icon + GUI.IntScale(6), (icon - GUIStyle.SmallFont.LineHeight) / 2f) : at;
                GUI.DrawString(spriteBatch, textAt, T("removemode.cursor", ("item", name)), RemoveModeColor, Color.Black * 0.75f, 3, GUIStyle.SmallFont);
            }
        }
    }

    /// <summary>A style's sprite drawn into a rectangle (keeps its aspect ratio), tinted; false if the style isn't there.</summary>
    private static bool DrawStyleSprite(SpriteBatch spriteBatch, string styleName, Rectangle rect, Color color)
    {
        if (GUIStyle.GetComponentStyle(styleName) is not { } style ||
            !style.Sprites.TryGetValue(GUIComponent.ComponentState.None, out var sprites) || sprites.Count == 0) { return false; }
        foreach (UISprite sprite in sprites) { sprite.Draw(spriteBatch, rect, color); }
        return true;
    }

    /// <summary>
    /// The trash button's icon from our sheet: the dark one on the light button (idle), the light one, slightly tinted, on
    /// the maroon button while remove mode is on. If the styles are missing, a trash can drawn with lines.
    /// </summary>
    private void DrawTrashIcon(SpriteBatch spriteBatch, Rectangle rect)
    {
        bool hover = GUI.MouseOn == removeButton;
        Color color = removeMode ? (hover ? new Color(255, 245, 235) : new Color(235, 225, 210)) : Color.White;
        int iconSize = (int)(Math.Min(rect.Width, rect.Height) * 0.7f);
        var iconRect = new Rectangle(rect.Center.X - iconSize / 2, rect.Center.Y - iconSize / 2, iconSize, iconSize);
        if (DrawStyleSprite(spriteBatch, removeMode ? "OutfittingIcon.Trash" : "OutfittingIcon.TrashDark", iconRect, color)) { return; }
        float s = Math.Min(rect.Width, rect.Height) * 0.62f;
        Vector2 c = rect.Center.ToVector2();
        float w = Math.Max(2f, s / 11f);
        float lidY = c.Y - s * 0.3f, bodyTop = lidY + w * 1.6f, bottom = c.Y + s * 0.45f;
        // handle + lid
        GUI.DrawRectangle(spriteBatch, new Vector2(c.X - s * 0.14f, lidY - s * 0.14f), new Vector2(s * 0.28f, s * 0.14f), color, isFilled: false, thickness: w * 0.8f);
        GUI.DrawRectangle(spriteBatch, new Vector2(c.X - s * 0.44f, lidY), new Vector2(s * 0.88f, w), color, isFilled: true);
        // can
        Vector2 tl = new(c.X - s * 0.34f, bodyTop), tr = new(c.X + s * 0.34f, bodyTop), bl = new(c.X - s * 0.26f, bottom), br = new(c.X + s * 0.26f, bottom);
        GUI.DrawLine(spriteBatch, tl, bl, color, width: w);
        GUI.DrawLine(spriteBatch, tr, br, color, width: w);
        GUI.DrawLine(spriteBatch, bl - new Vector2(w / 2f, 0f), br + new Vector2(w / 2f, 0f), color, width: w);
        // ribs
        for (int i = -1; i <= 1; i++)
        {
            float x = c.X + i * s * 0.13f;
            GUI.DrawLine(spriteBatch, new Vector2(x, bodyTop + s * 0.1f), new Vector2(x, bottom - s * 0.1f), color, width: w * 0.8f);
        }
    }

    private void UpdateDragging(Vector2? mouseLocal)
    {
        dragEndedThisFrame = false;
        if (draggingId is not int id || sub == null) { return; }
        if (FindRecord(id) is not { IsEditable: true } p)
        {
            draggingId = null;
            return;
        }
        OutfittingPresence.LocalDraggingId = id;
        // it only starts moving once the mouse has gone a few pixels, so a click doesn't nudge it
        if (!dragMoved && Vector2.Distance(PlayerInput.MousePosition, dragPressScreen) > GUI.IntScale(4)) { dragMoved = true; }
        if (dragMoved && mouseLocal is Vector2 m) { OutfittingActions.Edit(p, sub, localPosition: m + dragOffset); }
        if (!PlayerInput.PrimaryMouseButtonHeld() && !dragMoved)
        {
            // pressed and released without moving: a click, which picks what's in front there (if anything)
            draggingId = null;
            OutfittingPresence.LocalDraggingId = null;
            dragEndedThisFrame = true;
            if (hoveredPlacementId is int front) { SelectPlacement(front, focusCamera: false); }
            return;
        }
        if (!PlayerInput.PrimaryMouseButtonHeld())
        {
            dragEndedThisFrame = true;
            // dropped: on a blocker it goes back to where it was picked up
            if (rulesEnabled && RecordProblemAt(p, RecordLocal(p)) is var dropProblem and not PlacementProblem.None)
            {
                OutfittingActions.RestoreAfterCancelledDrag(p, dragStartFile);
                Flash(T("notice.cantdrop", ("reason", OutfittingSpatial.ProblemText(dropProblem))));
            }
            else
            {
                OutfittingActions.Edit(p, sub, sendNow: true); // the final position, right away
            }
            draggingId = null;
            OutfittingPresence.LocalDraggingId = null;
        }
    }

    public void Flash(string message)
    {
        flashMessage = message;
        flashTimer = 2.5f;
    }

    private static bool IsRestrictive(OutfittingLedger.Placement p) => ModeOf(p) == PlacementMode.Restrictive;

    private static PlacementMode ModeOf(OutfittingLedger.Placement p) =>
        OutfittingLedger.FindPrefab(p.Item) is { } prefab ? OutfittingSpatial.Classify(prefab).Mode : PlacementMode.Unrestrictive;

    /// <summary>Which placement rule (if any) the record would break at the given position.</summary>
    private PlacementProblem RecordProblemAt(OutfittingLedger.Placement p, Vector2 local) =>
        sub == null ? PlacementProblem.None : OutfittingSpatial.Check(local, RecordSize(p), ModeOf(p), p.Id, footprints, sub, hullSet);

    /// <summary>The rule the record currently breaks (None if rules are off or it's fine).</summary>
    private PlacementProblem RecordProblem(OutfittingLedger.Placement p) =>
        rulesEnabled && recordProblems.TryGetValue(p.Id, out var problem) ? problem : PlacementProblem.None;

    /// <summary>Laid-out (not applied) items that break a placement rule; Apply is disabled while there are any.</summary>
    private int BlockedLayoutCount() =>
        Records.Count(p => p.State is State.Draft or State.ChangeDraft && RecordProblem(p) != PlacementProblem.None);

    /// <summary>
    /// Re-collects the footprints of everything on the sub (cheap: one pass over the item list; walls/background only
    /// when the Overlaps display needs them) and works out which planned items break a placement rule.
    /// Also rebuilds the item drawer if the placeables setting changed.
    /// </summary>
    private void UpdateBlocking()
    {
        if (sub == null) { return; }
        if (itemDrawerSettingsVersion != DrawerVersion) { RebuildItemDrawer(); RebuildChangeList(); RefreshActions(); }
        UpdateLimitLocks();

        bool structures = overlapNearby || overlapGroups.Contains(OverlapGroup.Walls) || overlapGroups.Contains(OverlapGroup.Background);
        OutfittingSpatial.Collect(footprints, sub, subsToDraw, Records, RecordLocal, RecordSize, structures);

        recordProblems.Clear();
        foreach (var p in Records)
        {
            if (!p.HasWantedLook) { continue; }
            PlacementProblem problem = RecordProblemAt(p, RecordLocal(p));
            if (problem != PlacementProblem.None) { recordProblems[p.Id] = problem; }
        }
        string signature = $"{rulesEnabled}:{string.Join(",", recordProblems.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))}";
        if (signature != problemsSignature)
        {
            problemsSignature = signature;
            RebuildChangeList();
            RefreshActions();
        }
    }

    private void CancelDrag()
    {
        if (draggingId is int id && FindRecord(id) is { } p) { OutfittingActions.RestoreAfterCancelledDrag(p, dragStartFile); }
        draggingId = null;
        OutfittingPresence.LocalDraggingId = null;
    }

    private static readonly Keys[] ArrowKeys = { Keys.Left, Keys.Right, Keys.Up, Keys.Down };

    /// <summary>
    /// Arrow keys nudge the selected item by 1 unit (Shift: 10), with key repeat when held. Works anywhere in the window
    /// except while typing in a text/number field.
    /// </summary>
    private void UpdateNudge(float deltaTime)
    {
        if (sub == null || draggingId != null || GUI.KeyboardDispatcher.Subscriber is GUITextBox) { return; }
        if (FindRecord(selectedPlacementId) is not { IsEditable: true } p) { return; }

        Vector2 dir = Vector2.Zero;
        if (PlayerInput.KeyDown(Keys.Left)) { dir.X -= 1f; }
        if (PlayerInput.KeyDown(Keys.Right)) { dir.X += 1f; }
        if (PlayerInput.KeyDown(Keys.Up)) { dir.Y += 1f; }   // sub-local Y points up
        if (PlayerInput.KeyDown(Keys.Down)) { dir.Y -= 1f; }
        if (dir == Vector2.Zero) { nudgeRepeatTimer = 0f; return; }

        if (ArrowKeys.Any(PlayerInput.KeyHit))
        {
            nudgeRepeatTimer = 0.35f; // delay before repeating
        }
        else
        {
            nudgeRepeatTimer -= deltaTime;
            if (nudgeRepeatTimer > 0f) { return; }
            nudgeRepeatTimer = 0.04f; // repeat rate
        }
        float step = PlayerInput.IsShiftDown() ? 10f : 1f;
        Vector2 current = RecordLocal(p), target = current + dir * step;
        // can't nudge onto a blocker, but an item that's already blocked can always be nudged (to get it out)
        if (rulesEnabled && RecordProblemAt(p, target) is var nudgeProblem and not PlacementProblem.None &&
            RecordProblemAt(p, current) == PlacementProblem.None)
        {
            Flash(T("notice.cantmove", ("reason", OutfittingSpatial.ProblemText(nudgeProblem))));
            return;
        }
        OutfittingActions.Edit(p, sub, localPosition: target);
    }

    /// <summary>Ctrl+N mirrors the selected item (the sub editor's key for flipping horizontally), not while typing.</summary>
    private void UpdateMirrorKey()
    {
        if (sub == null || draggingId != null || GUI.KeyboardDispatcher.Subscriber is GUITextBox) { return; }
        if (!PlayerInput.IsCtrlDown() || !PlayerInput.KeyHit(Keys.N)) { return; }
        if (FindRecord(selectedPlacementId) is not { IsEditable: true } p) { return; }
        if (!OutfittingLedger.CanFlip(p.Item)) { Flash(T("notice.cantmirror")); return; }
        OutfittingActions.Edit(p, sub, flippedX: !p.FlippedX, sendNow: true);
    }

    private void DrawOverlay(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed) { return; }
        Rectangle view = component.Rect;

        if (sub == null)
        {
            GUI.DrawString(spriteBatch, view.Center.ToVector2() - new Vector2(120, 10), T("view.nosub"), Color.Red, Color.Black, 4);
            return;
        }

        if (showHulls) { DrawHullsPreviewStyle(spriteBatch, view); }

        // solid hitboxes: while placing or dragging a restrictive item (when they matter), or always via Display → Solid areas
        bool placingRestrictive = selectedPlaceable is Identifier placing && OutfittingLedger.FindPrefab(placing) is { } placingPrefab &&
                                  OutfittingSpatial.Classify(placingPrefab).Mode == PlacementMode.Restrictive;
        bool draggingRestrictive = FindRecord(draggingId) is { } dragged && IsRestrictive(dragged);
        if (rulesEnabled && !removeMode && (showBlockers || placingRestrictive || draggingRestrictive)) { DrawBlockingAreas(spriteBatch, view); }

        DrawChangeListMarkers(spriteBatch, view);
        DrawLinks(spriteBatch, view);
        DrawOthers(spriteBatch, view);

        if (hoverLocal is Vector2 hover && draggingId == null && selectedPlaceable is Identifier id && OutfittingLedger.FindPrefab(id) is { } prefab)
        {
            bool limitReached = OutfittingLedger.LimitReached(id, sub);
            bool bad = hoverProblem != PlacementProblem.None || hoverOverBudget || limitReached;
            float startScale = OutfittingDefinitions.Get(prefab).Scale.Default;
            DrawPrefabGhost(spriteBatch, view, prefab, hover, bad ? BlockedColor * 0.55f : Color.White * 0.45f, startScale);
            if (LocalRectToScreen(hover, prefab.Size * prefab.Scale * startScale) is Rectangle r) { DrawOutline(spriteBatch, view, r, bad ? BlockedColor : Color.White, bad ? 2 : 1); }

            // at the cursor only when it can't be placed there, and why (the costs are in the drawer tooltip)
            var reasons = new List<string>();
            if (hoverProblem != PlacementProblem.None) { reasons.Add(T("cursor.cantplace", ("reason", OutfittingSpatial.ProblemText(hoverProblem)))); }
            if (hoverOverBudget) { reasons.Add(T("cursor.notenoughbudget", ("budget", OverBudgetName(hoverCost)))); }
            if (limitReached) { reasons.Add(T("cursor.limitreached")); }
            if (reasons.Count > 0)
            {
                GUI.DrawString(spriteBatch, PlayerInput.MousePosition + new Vector2(18, 18), string.Join("\n", reasons),
                    BlockedColor, Color.Black * 0.75f, 3, GUIStyle.SmallFont);
            }
        }

        if (removeMode) { DrawRemoveMode(spriteBatch, view); }

        // last, so the overlap keywords are on top of everything else
        if (ShowOverlaps) { DrawOverlaps(spriteBatch, view); }

        if (ViewStatus() is { Length: > 0 } status)
        {
            GUI.DrawString(spriteBatch, new Vector2(view.X + GUI.IntScale(10), view.Y + GUI.IntScale(10)), status, Color.LightGray, Color.Black * 0.6f, 4, GUIStyle.SmallFont);
        }

        if (flashTimer > 0f && flashMessage.Length > 0)
        {
            Vector2 size = GUIStyle.Font.MeasureString(flashMessage);
            GUI.DrawString(spriteBatch, new Vector2(view.Center.X - size.X / 2f, view.Top + GUI.IntScale(12)), flashMessage,
                BlockedColor * Math.Min(1f, flashTimer), Color.Black * (0.75f * Math.Min(1f, flashTimer)), 6, GUIStyle.Font);
        }
    }

    /// <summary>Solid items' hitboxes (shrunk, i.e. the area that actually blocks): red tint + thin outline.</summary>
    private void DrawBlockingAreas(SpriteBatch spriteBatch, Rectangle view)
    {
        foreach (Footprint f in footprints)
        {
            if (!f.Solid || (f.RecordId != null && f.RecordId == draggingId)) { continue; }
            if (LocalRectToScreen(f.Centre, OutfittingSpatial.SolidHitbox(f)) is not Rectangle r) { continue; }
            Rectangle clipped = Rectangle.Intersect(r, view);
            if (clipped.Width <= 0 || clipped.Height <= 0) { continue; }
            GUI.DrawRectangle(spriteBatch, clipped, BlockedColor * 0.12f, isFilled: true);
            GUI.DrawRectangle(spriteBatch, clipped, BlockedColor * 0.45f, isFilled: false, thickness: 1);
        }
    }

    /// <summary>
    /// Outlines everything in the change list. Drafts/pending show a ghost of the item; removals are struck through,
    /// missing items crossed out. The name is only shown for the hovered/selected entry to keep the view clean.
    /// </summary>
    private void DrawChangeListMarkers(SpriteBatch spriteBatch, Rectangle view)
    {
        foreach (var p in Records)
        {
            bool emphasised = p.Id == selectedPlacementId || p.Id == hoveredPlacementId || p.Id == draggingId;
            // the sub's own items: marked / being restored ones are marked like any change; a removed one is just gone (unless selected / hovered)
            if (p.Original && !emphasised && p.State is State.Installed or State.Missing) { continue; }
            Color color = StateColor(p);
            Vector2 local = RecordLocal(p);

            // live view draws wanted looks depth-sorted inside the sub (DrawWantedLooks); the texture can't, so ghost on top
            if (mode == ViewMode.Texture && p.HasWantedLook && OutfittingLedger.FindPrefab(p.Item) is { } prefab)
            {
                DrawPrefabGhost(spriteBatch, view, prefab, local, Color.White * (p.Id == draggingId ? 0.8f : 0.6f), p.ScaleFactor, p.FlippedX,
                    RotationRad(p));
            }

            // edited item: blueprint of where it is now (or its last confirmed spot) + thin outline + a line to where it will be
            if (OldLook(p) is var (oldLocal, oldScale, oldFlip, oldRotation) && OutfittingLedger.FindPrefab(p.Item) is { } oldPrefab &&
                LocalRectToScreen(oldLocal, OutfittingSpatial.RotatedBounds(oldPrefab.Size * oldPrefab.Scale * oldScale, oldRotation)) is Rectangle from &&
                LocalToScreen(local) is Vector2 to)
            {
                DrawBlueprintGhost(spriteBatch, view, oldPrefab, oldLocal, oldScale, oldFlip, oldRotation);
                DrawOutline(spriteBatch, view, from, color * 0.5f, 1);
                if (view.Contains(from.Center) && view.Contains(to)) { GUI.DrawLine(spriteBatch, from.Center.ToVector2(), to, color * 0.6f, width: 1); }
            }

            if (LocalRectToScreen(local, RecordSize(p)) is not Rectangle r) { continue; }
            bool selected = p.Id == selectedPlacementId;
            if (selected)
            {
                // the selected item: only a dashed outline in its state colour whose dashes slowly travel round it ("marching
                // ants", user request 2026-12-26), so it's clear what's selected
                DrawMarchingOutline(spriteBatch, view, r, color, Math.Max(3, GUI.IntScale(3)));
            }
            else
            {
                DrawOutline(spriteBatch, view, r, color, emphasised ? 4 : 2);
            }
            if (RecordProblem(p) != PlacementProblem.None)
            {
                // breaks a rule: a red outline around it
                Rectangle outer = r;
                int inflate = GUI.IntScale(4);
                outer.Inflate(inflate, inflate);
                DrawOutline(spriteBatch, view, outer, BlockedColor, 2);
            }

            if (view.Contains(r.Center))
            {
                if (p.State == State.Missing)
                {
                    GUI.DrawLine(spriteBatch, new Vector2(r.Left, r.Top), new Vector2(r.Right, r.Bottom), color, width: 3);
                    GUI.DrawLine(spriteBatch, new Vector2(r.Right, r.Top), new Vector2(r.Left, r.Bottom), color, width: 3);
                }
                else if (p.Original ? p.State is State.Draft or State.Pending or State.Installed : p.State is State.RemovalDraft or State.PendingRemoval)
                {
                    GUI.DrawLine(spriteBatch, new Vector2(r.Left, r.Bottom), new Vector2(r.Right, r.Top), color, width: 3);
                }
            }

            if (emphasised)
            {
                Vector2 labelPos = new Vector2(r.Left, r.Top - GUI.IntScale(18));
                if (view.Contains(labelPos))
                {
                    GUI.DrawString(spriteBatch, labelPos, OutfittingLedger.DisplayName(p), color, Color.Black * 0.7f, 2, GUIStyle.SmallFont);
                }
            }
        }
    }

    /// <summary>
    /// Rooms drawn like the vanilla submarine preview window (SubmarinePreview.RenderSubmarine): blue outlines, the hovered
    /// room (incl. its linked hulls) red and thicker with its name in its top-right corner. Doors aren't marked.
    /// Drawn in screen space so it looks the same in both views and at any zoom.
    /// </summary>
    private void DrawHullsPreviewStyle(SpriteBatch spriteBatch, Rectangle view)
    {
        HashSet<Hull> hoveredGroup = new();
        if (hoverLocal is Vector2 h && Hull.FindHull(h + sub!.Position) is { } hoveredHull && hulls.Contains(hoveredHull))
        {
            var stack = new Stack<Hull>();
            stack.Push(hoveredHull);
            while (stack.Count > 0)
            {
                Hull current = stack.Pop();
                if (!hoveredGroup.Add(current)) { continue; }
                foreach (MapEntity linked in current.linkedTo)
                {
                    if (linked is Hull linkedHull && !hoveredGroup.Contains(linkedHull)) { stack.Push(linkedHull); }
                }
            }
        }

        foreach (Hull hull in hulls)
        {
            if (WorldRectToScreen(hull.WorldRect) is not Rectangle r) { continue; }
            bool hovered = hoveredGroup.Contains(hull);
            DrawOutline(spriteBatch, view, r, hovered ? Color.Red : Color.Blue, hovered ? 4 : 2);
        }

        // (doors are no longer filled green: too much for a rooms display, user feedback 2026-12-23)

        // the hovered room's name in its top-right corner (not at the mouse: that covered what you're pointing at)
        if (hoveredGroup.Count > 0 && hoverLocal is Vector2 hl && Hull.FindHull(hl + sub!.Position) is { } named)
        {
            Rectangle? area = null;
            foreach (Hull hull in hoveredGroup)
            {
                if (WorldRectToScreen(hull.WorldRect) is Rectangle r) { area = area is Rectangle a ? Rectangle.Union(a, r) : r; }
            }
            if (area is Rectangle room)
            {
                string name = named.DisplayName.Value;
                Vector2 size = GUIStyle.SmallFont.MeasureString(name);
                var pos = new Vector2(room.Right - size.X - GUI.IntScale(10), room.Y + GUI.IntScale(6));
                pos.X = Math.Clamp(pos.X, view.X + 4, Math.Max(view.X + 4, view.Right - size.X - 8));
                pos.Y = Math.Clamp(pos.Y, view.Y + 4, Math.Max(view.Y + 4, view.Bottom - size.Y - 8));
                GUI.DrawString(spriteBatch, pos, name, Color.White, Color.Black * 0.75f, 4, GUIStyle.SmallFont);
            }
        }
    }

    private static readonly Color OverlapFrontColor = new Color(255, 255, 255);
    private static readonly Color OverlapBehindColor = new Color(150, 150, 150);
    private static readonly Color OverlapSameColor = new Color(255, 120, 60);
    private const int MaxOverlapsShown = 60;

    /// <summary>
    /// Overlaps display (dropdown in the header): with an item selected, marks everything it overlaps that's in a ticked
    /// group, or (Nearby layer) anything within ±0.1 Z of it whatever its group, incl. walls and background. Each gets
    /// corner marks and a keyword label: its Z and whether it's drawn in front of (lower Z), behind (higher Z) or at the same
    /// Z as the selected item. Same Z = the in-game order comes down to a tiny texture/ID offset (unpredictable for items
    /// not spawned yet), so it's worth nudging one of them.
    /// Labels are drawn on top of everything and never overlap each other: they're laid out deepest first (so where labels
    /// would collide, the one for the item further back sits higher) and drawn deepest last (on top).
    /// </summary>
    private void DrawOverlaps(SpriteBatch spriteBatch, Rectangle view)
    {
        if (sub == null || FindRecord(selectedPlacementId) is not { } selected) { return; }
        if (footprints.FirstOrDefault(f => f.RecordId == selected.Id) is not { RecordId: not null } self) { return; }

        const float sameTolerance = 0.0005f;
        var entries = new List<(float Z, string Text, Color Color, Rectangle Rect)>();
        foreach (Footprint f in footprints)
        {
            if (f.RecordId == selected.Id) { continue; }
            // distance between the two items' layer ranges (0 if they overlap)
            float zGap = Math.Max(0f, Math.Max(f.ZMin - self.ZMax, self.ZMin - f.ZMax));
            bool wanted = overlapGroups.Contains(f.Group) || (overlapNearby && zGap <= NearbyZRange + 0.0001f);
            if (!wanted || !OutfittingSpatial.Overlaps(self.Centre, self.Size, f.Centre, f.Size)) { continue; }
            if (LocalRectToScreen(f.Centre, f.Size) is not Rectangle r) { continue; }

            // "same Z" also when one sits between the other's layers (e.g. something at 0.83 in a locker whose frame is 0.82 and back 0.84)
            bool same = zGap < sameTolerance;
            bool inFront = f.ZMax < self.ZMin;
            Color color = same ? OverlapSameColor : inFront ? OverlapFrontColor : OverlapBehindColor;
            string z = MathUtils.NearlyEqual(f.ZMin, f.ZMax) ? $"Z {f.Z:0.###}" : $"Z {f.ZMin:0.###}–{f.ZMax:0.###}";
            entries.Add((f.Z, $"{z} · {(same ? T("overlap.samez") : inFront ? T("overlap.infront") : T("overlap.behind"))}", color, r));
            if (entries.Count >= MaxOverlapsShown) { break; }
        }
        // (the selected item's own Z isn't labelled here: it's in the side panel, and it would push the other labels around)

        foreach (var e in entries) { DrawCorners(spriteBatch, view, e.Rect, e.Color * 0.8f); }

        // lay out labels deepest first, nudging down past labels already placed
        GUIFont font = GUIStyle.SmallFont;
        int pad = 2, gap = GUI.IntScale(2);
        var placed = new List<(float Z, string Text, Color Color, Vector2 Pos)>();
        var taken = new List<Rectangle>();
        foreach (var e in entries.OrderByDescending(e => e.Z))
        {
            Vector2 size = font.MeasureString(e.Text);
            var box = new Rectangle(e.Rect.Left + GUI.IntScale(3), e.Rect.Top + GUI.IntScale(3), (int)size.X + pad * 2, (int)size.Y + pad * 2);
            box.X = Math.Clamp(box.X, view.Left, Math.Max(view.Left, view.Right - box.Width));
            box.Y = Math.Clamp(box.Y, view.Top, Math.Max(view.Top, view.Bottom - box.Height));
            for (int tries = 0; tries < 20 && taken.Any(t => t.Intersects(box)); tries++) { box.Y += box.Height + gap; }
            taken.Add(box);
            placed.Add((e.Z, e.Text, e.Color, new Vector2(box.X + pad, box.Y + pad)));
        }
        foreach (var l in placed.OrderBy(l => l.Z)) // deepest drawn last = on top
        {
            if (!view.Contains(l.Pos)) { continue; }
            GUI.DrawString(spriteBatch, l.Pos, l.Text, l.Color, Color.Black * 0.8f, pad, font);
        }
    }

    /// <summary>Corner marks instead of a full outline (less in the way of the sprites underneath).</summary>
    private static void DrawCorners(SpriteBatch spriteBatch, Rectangle view, Rectangle r, Color color)
    {
        int len = Math.Clamp(Math.Min(r.Width, r.Height) / 4, GUI.IntScale(4), GUI.IntScale(14));
        void Corner(Vector2 c, Vector2 dx, Vector2 dy)
        {
            if (!view.Contains(c)) { return; }
            GUI.DrawLine(spriteBatch, c, c + dx * len, color, width: 2);
            GUI.DrawLine(spriteBatch, c, c + dy * len, color, width: 2);
        }
        Corner(new Vector2(r.Left, r.Top), Vector2.UnitX, Vector2.UnitY);
        Corner(new Vector2(r.Right, r.Top), -Vector2.UnitX, Vector2.UnitY);
        Corner(new Vector2(r.Left, r.Bottom), Vector2.UnitX, -Vector2.UnitY);
        Corner(new Vector2(r.Right, r.Bottom), -Vector2.UnitX, -Vector2.UnitY);
    }

    private static void DrawOutline(SpriteBatch spriteBatch, Rectangle view, Rectangle r, Color color, int thickness)
    {
        Rectangle clipped = Rectangle.Intersect(r, view);
        if (clipped.Width <= 0 || clipped.Height <= 0) { return; }
        GUI.DrawRectangle(spriteBatch, clipped, color, isFilled: false, thickness: thickness);
    }

    /// <summary>
    /// A dashed outline (inside r) whose dashes travel slowly clockwise round the rectangle. The perimeter is walked as one
    /// line (top left → right, right side down, bottom right → left, left side up); each dash is cut at the corners into
    /// pieces along the edges, and every piece is clipped to the view.
    /// </summary>
    private static void DrawMarchingOutline(SpriteBatch spriteBatch, Rectangle view, Rectangle r, Color color, int thickness)
    {
        if (r.Width <= 0 || r.Height <= 0) { return; }
        float dash = GUI.IntScale(10), gap = GUI.IntScale(8), speed = GUI.IntScale(18); // speed: pixels per second
        float step = dash + gap;
        float perimeter = 2f * (r.Width + r.Height);
        float phase = (float)(Timing.TotalTime * speed % step);
        // dashes start at phase, phase + step, …; the one cut at the top-left corner (where the walk starts and ends) is just
        // shorter there, which isn't noticeable while they move
        for (float start = phase - step; start < perimeter; start += step)
        {
            float from = Math.Max(0f, start), to = Math.Min(perimeter, start + dash);
            if (to > from) { DrawPerimeterSpan(from, to); }
        }

        // one stretch of the perimeter, split at the corners
        void DrawPerimeterSpan(float from, float to)
        {
            float w = r.Width, h = r.Height;
            Edge(0f, w, (a, b) => new Rectangle(r.Left + (int)a, r.Top, (int)(b - a), thickness));                       // top
            Edge(w, w + h, (a, b) => new Rectangle(r.Right - thickness, r.Top + (int)a, thickness, (int)(b - a)));       // right
            Edge(w + h, 2 * w + h, (a, b) => new Rectangle(r.Right - (int)b, r.Bottom - thickness, (int)(b - a), thickness)); // bottom
            Edge(2 * w + h, perimeter, (a, b) => new Rectangle(r.Left, r.Bottom - (int)b, thickness, (int)(b - a)));     // left

            // the part of [from, to] on the edge that runs from edgeStart to edgeEnd along the perimeter, as a rectangle
            void Edge(float edgeStart, float edgeEnd, Func<float, float, Rectangle> piece)
            {
                float a = Math.Max(from, edgeStart), b = Math.Min(to, edgeEnd);
                if (b <= a) { return; }
                Rectangle clipped = Rectangle.Intersect(piece(a - edgeStart, b - edgeStart), view);
                if (clipped.Width > 0 && clipped.Height > 0) { GUI.DrawRectangle(spriteBatch, clipped, color, isFilled: true); }
            }
        }
    }

    /// <summary>
    /// Where an edited record is "now": the live item for an installed one (edited or with a confirmed change waiting),
    /// the last confirmed spot for an edited pending placement. Null if it isn't being changed.
    /// </summary>
    private (Vector2 Local, float ScaleFactor, bool FlippedX, float RotationRad)? OldLook(OutfittingLedger.Placement p)
    {
        if (p.State is not (State.ChangeDraft or State.PendingChange) || sub == null) { return null; }
        bool rotatable = OutfittingLedger.CanRotate(p.Item);
        if (p.LiveItem is { Removed: false } live)
        {
            return (live.Position, live.Scale / live.Prefab.Scale, live.FlippedX, rotatable ? live.RotationRad : 0f);
        }
        if (p.Baseline is { } b)
        {
            return (b.SubFilePosition + sub.HiddenSubPosition, b.ScaleFactor, b.FlippedX, rotatable ? MathHelper.ToRadians(b.Rotation) : 0f);
        }
        return null;
    }

    /// <summary>
    /// The "old" position of an item being moved, drawn so it clearly isn't the current one, in the current ghost style
    /// (GhostStyles.Current).
    /// </summary>
    private void DrawBlueprintGhost(SpriteBatch spriteBatch, Rectangle view, ItemPrefab prefab, Vector2 local, float scaleFactor,
        bool flipX, float rotationRad)
    {
        if (LocalToScreen(local) is not Vector2 screen || !view.Contains(screen)) { return; }
        float ppu = PixelsPerUnit(local);
        if (ppu <= 0f) { return; }
        GhostStyles.Draw(spriteBatch, GhostStyles.Current, prefab, screen, ppu, prefab.Scale * scaleFactor, flipX, rotationRad);
    }

    private void DrawPrefabGhost(SpriteBatch spriteBatch, Rectangle view, ItemPrefab prefab, Vector2 local, Color color, float scaleFactor = 1f,
        bool flipX = false, float rotationRad = 0f)
    {
        if (LocalToScreen(local) is not Vector2 screen || !view.Contains(screen)) { return; }
        float ppu = PixelsPerUnit(local);
        if (ppu <= 0f) { return; }
        OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, screen, ppu, prefab.Scale * scaleFactor, color, baseDepth: null, flipX, rotationRad);
    }

    // ── other players (multiplayer, M08) ─────────────────────────────────────

    /// <summary>Tells the others (through the server) where our cursor is and what we're placing / dragging.</summary>
    private void SendPresence()
    {
        if (!OutfittingActions.Online || sub == null) { return; }
        Vector2 hidden = sub.HiddenSubPosition;
        bool placing = draggingId == null && selectedPlaceable is Identifier && hoverLocal is Vector2;
        Identifier placingItem = placing ? selectedPlaceable!.Value : Identifier.Empty;
        OutfittingPresence.Update(new OutfittingPresenceData(
            Open: true,
            HasCursor: hoverLocal.HasValue,
            Cursor: hoverLocal is Vector2 c ? c - hidden : Vector2.Zero,
            Placing: placingItem,
            PlacingPosition: placing ? hoverLocal!.Value - hidden : Vector2.Zero,
            PlacingScale: placing ? OutfittingLedger.ScaleRange(placingItem).Default : 1f,
            DraggingId: draggingId ?? 0));
    }

    private static readonly Color[] PlayerColors =
    {
        new(90, 210, 255), new(255, 170, 70), new(170, 255, 120), new(255, 110, 200), new(200, 160, 255), new(255, 235, 110)
    };

    private static Color PlayerColor(byte sessionId) => PlayerColors[sessionId % PlayerColors.Length];

    /// <summary>
    /// The other players in the window: a dot with their (shortened) name at their cursor, the item they're about to
    /// place as a tinted ghost with their name on it, and a box with their name around a record they're dragging.
    /// </summary>
    private void DrawOthers(SpriteBatch spriteBatch, Rectangle view)
    {
        if (!OutfittingActions.Online || sub == null) { return; }
        Vector2 hidden = sub.HiddenSubPosition;
        foreach (var other in OutfittingPresence.Active)
        {
            Color color = PlayerColor(other.SessionId);
            string name = OutfittingPresence.ShortName(other.Name);
            var d = other.Data;
            bool nameOnBox = false; // placing / dragging: the name goes on the item's box only; the cursor keeps just its dot

            if (!d.Placing.IsEmpty && OutfittingLedger.FindPrefab(d.Placing) is { } prefab)
            {
                Vector2 local = d.PlacingPosition + hidden;
                DrawPrefabGhost(spriteBatch, view, prefab, local, color * 0.4f, d.PlacingScale);
                if (LocalRectToScreen(local, prefab.Size * prefab.Scale * d.PlacingScale) is Rectangle r)
                {
                    DrawOutline(spriteBatch, view, r, color, 2);
                    DrawNameTag(spriteBatch, view, new Vector2(r.X, r.Y), name, color);
                    nameOnBox = true;
                }
            }
            if (d.DraggingId != 0 && FindRecord(d.DraggingId) is { } held && LocalRectToScreen(RecordLocal(held), RecordSize(held)) is Rectangle hr)
            {
                DrawOutline(spriteBatch, view, hr, color, 2);
                DrawNameTag(spriteBatch, view, new Vector2(hr.X, hr.Y), T("presence.moving", ("player", name)), color);
                nameOnBox = true;
            }
            if (d.HasCursor && LocalToScreen(d.Cursor + hidden) is Vector2 cursor && view.Contains(cursor))
            {
                int dot = GUI.IntScale(8);
                GUI.DrawRectangle(spriteBatch, new Rectangle((int)cursor.X - dot / 2, (int)cursor.Y - dot / 2, dot, dot), color, isFilled: true);
                GUI.DrawRectangle(spriteBatch, new Rectangle((int)cursor.X - dot / 2 - 1, (int)cursor.Y - dot / 2 - 1, dot + 2, dot + 2), Color.Black * 0.8f);
                if (!nameOnBox) { GUI.DrawString(spriteBatch, cursor + new Vector2(dot, -dot * 2), name, color, Color.Black * 0.6f, 2, GUIStyle.SmallFont); }
            }
        }
    }

    private static void DrawNameTag(SpriteBatch spriteBatch, Rectangle view, Vector2 topLeft, string text, Color color)
    {
        Vector2 size = GUIStyle.SmallFont.MeasureString(text);
        var pos = new Vector2(topLeft.X, topLeft.Y - size.Y - GUI.IntScale(6));
        pos.X = Math.Clamp(pos.X, view.X + 2, Math.Max(view.X + 2, view.Right - size.X - 6));
        pos.Y = Math.Clamp(pos.Y, view.Y + 2, Math.Max(view.Y + 2, view.Bottom - size.Y - 6));
        GUI.DrawString(spriteBatch, pos, text, color, Color.Black * 0.7f, 3, GUIStyle.SmallFont);
    }

    // ── settings panel (View: per player · Campaign: admin) ───────────────────

    private void ToggleSettingsPanel()
    {
        if (settingsPanel != null) { CloseSettingsPanel(); }
        else { OpenSettingsPanel(); }
    }

    /// <summary>Closes an open sub-panel: the colour picker (Cancel: the old colour back), else the settings. Returns false if none was open (Esc then closes the window).</summary>
    public bool CloseSubPanel()
    {
        if (colorDialog != null) { CancelColorPicker(); return true; }
        if (settingsPanel == null) { return false; }
        CloseSettingsPanel();
        return true;
    }

    private void CloseSettingsPanel()
    {
        if (settingsPanel != null) { settingsPanel.RectTransform.Parent = null; }
        settingsPanel = null;
        settingsList = null; // a fresh open starts at the top; OpenSettingsPanel keeps the scroll when it rebuilds itself
    }

    /// <summary>
    /// One scrolling list, as a panel on top of the window (user feedback 2026-12-23: no columns; section titles carry
    /// their own note; every other row slightly darker for easier reading). Values apply right away.
    ///  - View (top): this player's own settings (OutfittingViewSettings), the same in every campaign, saved at once.
    ///  - Campaign (below): this campaign's settings (OutfittingSettings), stored in the campaign save the next time the
    ///    game saves. Only an admin can change them (OutfittingSettings.CanManage); everyone else sees them read-only.
    /// </summary>
    private void OpenSettingsPanel()
    {
        float keepScroll = settingsList?.BarScroll ?? 0f;
        CloseSettingsPanel();
        var panel = settingsPanel = new GUIFrame(new RectTransform(new Vector2(0.42f, 0.8f), windowFrame.RectTransform, Anchor.Center), style: "GUIFrame");
        var outer = new GUILayoutGroup(new RectTransform(new Vector2(0.92f, 0.92f), panel.RectTransform, Anchor.Center)) { RelativeSpacing = 0.015f };

        new GUITextBlock(new RectTransform(new Vector2(1f, 0.06f), outer.RectTransform), T("settings.title"), font: GUIStyle.LargeFont);
        var list = settingsList = new GUIListBox(new RectTransform(new Vector2(1f, 0.85f), outer.RectTransform), style: null) { Spacing = 0 };

        // ── View (this player) ──
        AddHeading(list, T("settings.view"), T("settings.view.note"), Color.Gray);
        bool texture = OutfittingViewSettings.ViewMode == ViewMode.Texture;
        AddSwitchRow(list, T("settings.textureview"),
            T("settings.textureview.tooltip"),
            texture, on => { OutfittingViewSettings.SetViewMode(on ? ViewMode.Texture : ViewMode.Live); OpenSettingsPanel(); }, enabled: true, adminOnly: false);
        if (texture)
        {
            AddDropDownRow(list, T("settings.textureresolution"),
                T("settings.textureresolution.tooltip"),
                OutfittingViewSettings.TextureSizes.Select(t => t.ToString(CultureInfo.InvariantCulture)).ToArray(), OutfittingViewSettings.TextureSizeIndex,
                OutfittingViewSettings.SetTextureSizeIndex);
        }
        AddDropDownRow(list, T("settings.itemsize"), T("settings.itemsize.tooltip"),
            SizeNames, (int)OutfittingViewSettings.DrawerSize, index => OutfittingViewSettings.SetDrawerSize((UiSize)index));
        AddDropDownRow(list, T("settings.listtext"), T("settings.listtext.tooltip"),
            SizeNames, (int)OutfittingViewSettings.ListTextSize, index => OutfittingViewSettings.SetListTextSize((UiSize)index));
        AddSwitchRow(list, T("settings.log"), T("settings.log.tooltip"),
            OutfittingViewSettings.LogMessages, OutfittingViewSettings.SetLogMessages, enabled: true, adminOnly: false);

        // ── Campaign (admin) ──
        bool canManage = OutfittingSettings.CanManage;
        AddHeading(list, T("settings.campaign"),
            canManage ? T("settings.campaign.note") : T("settings.campaign.note.readonly"),
            canManage ? Color.Gray : Color.Orange);
        AddSwitchRow(list, T("settings.rules"),
            T("settings.rules.tooltip"),
            OutfittingSettings.RulesEnabled, OutfittingSettings.SetRulesEnabled, canManage);
        AddSwitchRow(list, T("settings.departure"),
            T("settings.departure.tooltip"),
            OutfittingSettings.ApplyOnDeparture, OutfittingSettings.SetApplyOnDeparture, canManage);
        AddSwitchRow(list, T("settings.adminonly"),
            T("settings.adminonly.tooltip"),
            OutfittingSettings.AdminOnlyApply, OutfittingSettings.SetAdminOnlyApply, canManage);
        AddSwitchRow(list, T("settings.doors"),
            T("settings.doors.tooltip"),
            OutfittingSettings.DoorsSolid, OutfittingSettings.SetDoorsSolid, canManage);
        AddSwitchRow(list, T("settings.removeany"),
            T("settings.removeany.tooltip"),
            OutfittingSettings.RemoveAnyItem, OutfittingSettings.SetRemoveAnyItem, canManage);
        AddSwitchRow(list, T("settings.refunds"),
            T("settings.refunds.tooltip"),
            OutfittingSettings.Refunds, on => { OutfittingSettings.SetRefunds(on); OpenSettingsPanel(); }, canManage);
        if (OutfittingSettings.Refunds)
        {
            AddPercentRow(list, "   " + T("settings.refundmarks"), T("settings.refundmarks.tooltip"),
                OutfittingSettings.RefundMarksPercent, OutfittingSettings.SetRefundMarksPercent, canManage);
            AddPercentRow(list, "   " + T("settings.refundmaterials"), T("settings.refundmaterials.tooltip"),
                OutfittingSettings.RefundMaterialsPercent, OutfittingSettings.SetRefundMaterialsPercent, canManage);
        }
        AddDropDownRow(list, T("settings.area"),
            T("settings.area.tooltip"),
            new[] { T("settings.area.anywhere"), T("settings.area.rooms"), T("settings.area.oneroom") }, (int)OutfittingSettings.HullRule,
            index => OutfittingSettings.SetHullRule((HullRule)index)).Enabled = canManage;

        string hitboxTip = T("settings.hitbox.tooltip");
        var hitboxRow = AddRow(list);
        new GUITextBlock(new RectTransform(new Vector2(0.55f, 1f), hitboxRow.RectTransform), T("settings.hitbox"), font: GUIStyle.SmallFont) { ToolTip = hitboxTip, AutoScaleHorizontal = true };
        new GUINumberInput(new RectTransform(new Vector2(0.45f, 1f), hitboxRow.RectTransform), NumberType.Int)
        {
            MinValueInt = OutfittingSettings.MinHitboxSizePercent,
            MaxValueInt = 100,
            IntValue = OutfittingSettings.HitboxSizePercent,
            ToolTip = hitboxTip,
            Enabled = canManage,
            OnValueChanged = input => { if (OutfittingSettings.CanManage) { OutfittingSettings.SetHitboxSizePercent(input.IntValue); } }
        };

        // budget: a catalog preset (its numbers summarised underneath) or custom numbers
        var presets = OutfittingDefinitions.Presets;
        bool custom = OutfittingSettings.BudgetPreset == OutfittingSettings.CustomPresetId;
        int presetIndex = custom ? presets.Count : Math.Max(0, presets.ToList().FindIndex(p => p.Id == OutfittingBudget.Preset.Id));
        AddDropDownRow(list, T("budget"), T("settings.budget.tooltip"),
            presets.Select(PresetName).Append(T("settings.budget.custom")).ToArray(), presetIndex,
            index =>
            {
                if (!OutfittingSettings.CanManage) { return; }
                if (index >= presets.Count)
                {
                    // start the custom numbers from the preset that was in use
                    if (OutfittingSettings.BudgetPreset != OutfittingSettings.CustomPresetId) { OutfittingSettings.SetCustomBudget(OutfittingBudget.Preset); }
                    OutfittingSettings.SetBudgetPreset(OutfittingSettings.CustomPresetId);
                }
                else { OutfittingSettings.SetBudgetPreset(presets[index].Id); }
                OpenSettingsPanel(); // show the new summary / the custom fields
            }).Enabled = canManage;
        if (custom)
        {
            var b = OutfittingSettings.CustomBudget;
            AddBudgetRow(list, T("settings.budget.capacity"), b.Base, v => OutfittingSettings.SetCustomBudget(OutfittingSettings.CustomBudget with { Base = v }), canManage);
            AddBudgetRow(list, T("settings.budget.pertier"), b.PerTier, v => OutfittingSettings.SetCustomBudget(OutfittingSettings.CustomBudget with { PerTier = v }), canManage);
            AddBudgetRow(list, T("settings.budget.perupgrade"), b.PerUpgradeLevel, v => OutfittingSettings.SetCustomBudget(OutfittingSettings.CustomBudget with { PerUpgradeLevel = v }), canManage);
        }
        else
        {
            var p = OutfittingBudget.Preset;
            AddBudgetSummary(list, T("settings.budget.capacity"), p.Base);
            AddBudgetSummary(list, T("settings.budget.pertier"), p.PerTier);
            AddBudgetSummary(list, T("settings.budget.perupgrade"), p.PerUpgradeLevel);
        }

        list.RecalculateChildren();
        list.UpdateScrollBarSize();
        list.BarScroll = keepScroll;

        // ── buttons ──
        var buttons = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.06f), outer.RectTransform), isHorizontal: true) { Stretch = true, RelativeSpacing = 0.03f };
        new GUIButton(new RectTransform(new Vector2(0.33f, 1f), buttons.RectTransform), T("settings.resetview"))
        {
            ToolTip = T("settings.resetview.tooltip"),
            OnClicked = (_, _) => { OutfittingViewSettings.ResetToDefaults(); RestoreHeaderDropDowns(); OpenSettingsPanel(); return true; }
        };
        new GUIButton(new RectTransform(new Vector2(0.33f, 1f), buttons.RectTransform), T("settings.resetcampaign"))
        {
            ToolTip = T("settings.resetcampaign.tooltip"),
            Enabled = canManage,
            OnClicked = (_, _) => { if (OutfittingSettings.CanManage) { OutfittingSettings.ResetByPlayer(); } OpenSettingsPanel(); return true; }
        };
        new GUIButton(new RectTransform(new Vector2(0.33f, 1f), buttons.RectTransform), TextManager.Get("close"))
        {
            OnClicked = (_, _) => { CloseSettingsPanel(); return true; }
        };
    }

    private GUIListBox? settingsList;
    private int settingsRowIndex;

    private static string[] SizeNames => new[] { T("size.small"), T("size.medium"), T("size.large") };

    /// <summary>A budget preset's name: outfitting.preset.&lt;id&gt; if a text file has it, else its id with a capital.</summary>
    private static string PresetName(OutfittingBudgetConfig preset)
    {
        string key = "preset." + preset.Id.Value.ToLowerInvariant();
        return OutfittingText.Has(key) ? T(key) : preset.DisplayName;
    }

    private static int SettingsRowHeight => TextPx(34);

    /// <summary>
    /// A full-width setting row: every other one slightly darker (like a spreadsheet), content laid out left to right
    /// with a small inset.
    /// </summary>
    private GUILayoutGroup AddRow(GUIListBox list, int? height = null)
    {
        bool odd = settingsRowIndex++ % 2 == 1;
        var background = new GUIFrame(new RectTransform(new Point(list.Content.Rect.Width, height ?? SettingsRowHeight), list.Content.RectTransform, isFixedSize: true),
            style: null, color: odd ? Color.Black * 0.22f : Color.Transparent) { CanBeFocused = false };
        return new GUILayoutGroup(new RectTransform(new Vector2(0.96f, 0.86f), background.RectTransform, Anchor.Center),
            isHorizontal: true, childAnchor: Anchor.CenterLeft) { Stretch = true, RelativeSpacing = 0.02f };
    }

    /// <summary>A section title with its note on the same line, a thin line under it; restarts the row shading.</summary>
    private void AddHeading(GUIListBox list, string title, string note, Color noteColor)
    {
        int width = list.Content.Rect.Width;
        if (list.Content.CountChildren > 0) { new GUIFrame(new RectTransform(new Point(width, GUI.IntScale(14)), list.Content.RectTransform, isFixedSize: true), style: null) { CanBeFocused = false }; }
        int rowHeight = TextPx(34);
        var row = new GUILayoutGroup(new RectTransform(new Point(width, rowHeight), list.Content.RectTransform, isFixedSize: true), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            AbsoluteSpacing = GUI.IntScale(10),
            CanBeFocused = false
        };
        int titleWidth = (int)GUIStyle.SubHeadingFont.MeasureString(AsDrawn(GUIStyle.SubHeadingFont, title)).X + GUI.IntScale(4);
        new GUITextBlock(new RectTransform(new Point(titleWidth, rowHeight), row.RectTransform, isFixedSize: true), title,
            font: GUIStyle.SubHeadingFont, textAlignment: Alignment.CenterLeft) { CanBeFocused = false };
        // the note centred on the title's line, nudged down a touch so the smaller text sits on about the same baseline
        new GUITextBlock(new RectTransform(new Point(width - titleWidth - GUI.IntScale(10), rowHeight), row.RectTransform, isFixedSize: true) { AbsoluteOffset = new Point(0, GUI.IntScale(2)) },
            note, textColor: noteColor, font: GUIStyle.SmallFont, textAlignment: Alignment.CenterLeft) { CanBeFocused = false };
        new GUIFrame(new RectTransform(new Point(width, GUI.IntScale(4)), list.Content.RectTransform, isFixedSize: true), style: "HorizontalLine") { CanBeFocused = false };
        settingsRowIndex = 0;
    }

    private GUIDropDown AddDropDownRow(GUIListBox list, string label, string toolTip, string[] options, int selected, Action<int> onChanged)
    {
        var row = AddRow(list);
        new GUITextBlock(new RectTransform(new Vector2(0.55f, 1f), row.RectTransform), label, font: GUIStyle.SmallFont) { ToolTip = toolTip, AutoScaleHorizontal = true };
        var dropDown = new GUIDropDown(new RectTransform(new Vector2(0.45f, 1f), row.RectTransform), elementCount: options.Length) { ToolTip = toolTip };
        for (int i = 0; i < options.Length; i++) { dropDown.AddItem(options[i], i); }
        dropDown.Select(selected);
        dropDown.OnSelected = (_, obj) => { if (obj is int index) { onChanged(index); } return true; };
        return dropDown;
    }

    /// <summary>An on/off setting as a vanilla switch (SwitchHorizontal, like the sonar's), label on the left.</summary>
    private void AddSwitchRow(GUIListBox list, string label, string toolTip, bool value, Action<bool> onChanged, bool enabled, bool adminOnly = true)
    {
        var row = AddRow(list);
        new GUITextBlock(new RectTransform(new Vector2(0.8f, 1f), row.RectTransform), label, font: GUIStyle.SmallFont) { ToolTip = toolTip, AutoScaleHorizontal = true };
        new GUIButton(new RectTransform(new Vector2(0.2f, 1f), row.RectTransform), string.Empty, style: "SwitchHorizontal")
        {
            Selected = value,
            ToolTip = toolTip,
            Enabled = enabled,
            OnClicked = (button, _) =>
            {
                if (adminOnly && !OutfittingSettings.CanManage) { return true; }
                button.Selected = !button.Selected;
                onChanged(button.Selected);
                return true;
            }
        };
    }

    /// <summary>A label + 0–100 number input row (admin only).</summary>
    private void AddPercentRow(GUIListBox list, string label, string toolTip, int value, Action<int> onChanged, bool enabled)
    {
        var row = AddRow(list);
        new GUITextBlock(new RectTransform(new Vector2(0.55f, 1f), row.RectTransform), label, font: GUIStyle.SmallFont) { ToolTip = toolTip, AutoScaleHorizontal = true };
        new GUINumberInput(new RectTransform(new Vector2(0.45f, 1f), row.RectTransform), NumberType.Int)
        {
            MinValueInt = 0,
            MaxValueInt = 100,
            IntValue = value,
            ToolTip = toolTip,
            Enabled = enabled,
            OnValueChanged = input => { if (OutfittingSettings.CanManage) { onChanged(input.IntValue); } }
        };
    }

    /// <summary>A custom budget row: label, structural, amenities.</summary>
    private void AddBudgetRow(GUIListBox list, string label, OutfittingCost value, Action<OutfittingCost> onChanged, bool enabled)
    {
        var row = AddRow(list);
        new GUITextBlock(new RectTransform(new Vector2(0.45f, 1f), row.RectTransform), label, font: GUIStyle.SmallFont)
        {
            ToolTip = T("settings.budget.custom.tooltip", ("structural", StructuralName), ("amenities", AmenitiesName))
        };
        GUINumberInput? structural = null, amenities = null;
        structural = Input(value.Structural, StructuralName);
        amenities = Input(value.Amenities, AmenitiesName);

        GUINumberInput Input(int v, string name) => new(new RectTransform(new Vector2(0.27f, 1f), row.RectTransform), NumberType.Int)
        {
            MinValueInt = 0,
            MaxValueInt = OutfittingSettings.MaxBudgetValue,
            IntValue = v,
            ToolTip = $"{label}: {name}",
            Enabled = enabled,
            OnValueChanged = _ =>
            {
                if (OutfittingSettings.CanManage && structural != null && amenities != null)
                {
                    onChanged(new OutfittingCost(structural.IntValue, amenities.IntValue));
                }
            }
        };
    }

    /// <summary>The selected preset's numbers, read-only, in the budget colours (structural / amenities).</summary>
    private void AddBudgetSummary(GUIListBox list, string label, OutfittingCost value)
    {
        var row = AddRow(list, GUI.IntScale(26));
        new GUITextBlock(new RectTransform(new Vector2(0.45f, 1f), row.RectTransform), "   " + label, textColor: Color.Gray, font: GUIStyle.SmallFont);
        new GUITextBlock(new RectTransform(new Vector2(0.27f, 1f), row.RectTransform), $"{value.Structural}", textColor: Color.Lerp(StructuralColor, Color.White, 0.5f),
            font: GUIStyle.SmallFont, textAlignment: Alignment.Center) { ToolTip = StructuralName };
        new GUITextBlock(new RectTransform(new Vector2(0.27f, 1f), row.RectTransform), $"{value.Amenities}", textColor: Color.Lerp(AmenitiesColor, Color.White, 0.5f),
            font: GUIStyle.SmallFont, textAlignment: Alignment.Center) { ToolTip = AmenitiesName };
    }

    // ── view settings (per player) ────────────────────────────────────────────

    /// <summary>Puts the saved Display / Overlaps choices into the header dropdowns (without saving them back).</summary>
    private void RestoreHeaderDropDowns()
    {
        restoringDropDowns = true;
        try
        {
            Restore(displayDropDown, OutfittingViewSettings.Display);
            Restore(overlapDropDown, OutfittingViewSettings.Overlaps);
        }
        finally { restoringDropDowns = false; }

        // set the tick boxes directly: vanilla's multi-select SelectItem can only tick, never untick
        static void Restore(GUIDropDown dropDown, IReadOnlyList<string> wanted)
        {
            foreach (GUIComponent child in dropDown.ListBox.Content.Children)
            {
                if (child.GetChild<GUITickBox>() is not { } tickBox) { continue; }
                bool want = child.UserData != null && wanted.Contains(child.UserData.ToString());
                if (tickBox.Selected != want) { tickBox.Selected = want; } // runs the dropdown's OnSelected → AfterSelected
            }
            // also when nothing changed, so the window's flags match
            dropDown.AfterSelected?.Invoke(dropDown, null);
        }
    }

    /// <summary>Applies the player's view settings: view mode, texture size, drawer tile size, change-list text size.</summary>
    private void ApplyViewSettings()
    {
        viewSettingsVersion = OutfittingViewSettings.Version;

        RebuildItemDrawer(); // tile size
        listVersion = -1; // change list text size

        if (textureSizeIndex != OutfittingViewSettings.TextureSizeIndex)
        {
            textureSizeIndex = OutfittingViewSettings.TextureSizeIndex;
            InvalidateTexture();
        }
        if (mode != OutfittingViewSettings.ViewMode || contentHolder.CountChildren == 0) { SetMode(OutfittingViewSettings.ViewMode); }
    }

    // ── item tooltip (drawer tiles) ───────────────────────────────────────────

    private readonly record struct TipSegment(string Text, Color Color, bool Strike = false);
    private sealed record TipRow(GUIFont Font, Sprite? Icon, List<TipSegment> Segments);

    /// <summary>
    /// The drawer tiles' tooltip (user decisions 2026-12-22):
    ///  - normal: name, Structural / Amenities cost on this sub, marks, then count + icon per material;
    ///  - while the interaction-label key is held (vanilla ShowInteractionLabels, Left Alt by default): also the item's
    ///    description in small text, placement and size range, colour / linking, and class prices next to the normal price
    ///    crossed out.
    /// </summary>
    private void DrawItemTooltip(SpriteBatch spriteBatch, GUICustomComponent component)
    {
        if (disposed || sub == null || settingsPanel != null || drawerOpenState < 1f) { return; }
        GUIComponent? tile = GUI.MouseOn;
        while (tile != null && tile.UserData is not Identifier) { tile = tile.Parent; }
        if (tile?.UserData is not Identifier id || OutfittingLedger.FindPrefab(id) is not { } prefab) { return; }

        bool details = PlayerInput.KeyDown(InputType.ShowInteractionLabels);
        OutfittingItemData data = OutfittingDefinitions.Get(prefab);
        OutfittingPrice actual = data.Costs.For(OutfittingBudget.ClassOf(sub));
        OutfittingPrice normal = data.Costs.For(SubmarineClass.Undefined);
        float maxWidth = GUI.IntScale(340);

        var rows = new List<TipRow> { new(GUIStyle.SubHeadingFont, null, new() { new(prefab.Name.Value, Color.White) }) };
        // the catalog's own description first (outfitting.description: a text tag from a Texts file, or the text itself), else the item's
        string description = data.Description is { } own
            ? (TextManager.Get(own).Value is { Length: > 0 } translated ? translated : own)
            : prefab.Description.Value;
        if (details && !string.IsNullOrWhiteSpace(description))
        {
            foreach (string line in GUIStyle.SmallFont.WrapText(description, maxWidth).Split('\n'))
            {
                rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(line, Color.LightGray * 0.9f) }));
            }
        }

        AddPrice(StructuralName, actual.Budget.Structural, normal.Budget.Structural, StructuralColor);
        AddPrice(AmenitiesName, actual.Budget.Amenities, normal.Budget.Amenities, AmenitiesColor);
        AddPrice(MarksName, actual.Marks, normal.Marks, GUIStyle.Yellow);
        foreach (var (material, count) in actual.Materials.Concat(normal.Materials.Where(n => actual.Materials.All(a => a.Item != n.Item)).Select(n => (n.Item, 0))))
        {
            int n = normal.Materials.FirstOrDefault(m => m.Item == material).Count;
            var segments = new List<TipSegment>();
            if (details && n != count) { segments.Add(new($"×{n}", Color.Gray, Strike: true)); }
            segments.Add(new($"×{count}", PriceColor(count, n)));
            if (details) { segments.Add(new(material.Name.Value, Color.LightGray)); }
            rows.Add(new TipRow(GUIStyle.Font, material.InventoryIcon ?? material.Sprite, segments));
        }
        if (actual.IsFree && normal.IsFree) { rows.Add(new TipRow(GUIStyle.Font, null, new() { new(T("tip.free"), Color.LightGray) })); }
        if (rulesEnabled && OutfittingLedger.LimitOf(id, sub) is int max)
        {
            int have = OutfittingLedger.CountForLimit(id, sub);
            rows.Add(new TipRow(GUIStyle.Font, null, have >= max
                ? new() { new(T("tip.limitreached", ("count", have), ("max", max)), GUIStyle.Orange) }
                : new() { new(T("tip.limited", ("count", have), ("max", max)), Color.LightGray) }));
        }
        string? limitGroup = OutfittingLedger.LimitGroupOf(id);
        if (rulesEnabled && limitGroup != null && OutfittingLedger.GroupLimitOf(limitGroup, sub) is int cap)
        {
            int have = OutfittingLedger.CountForGroup(limitGroup, sub);
            rows.Add(new TipRow(GUIStyle.Font, null, have >= cap
                ? new() { new(T("tip.sharedlimitreached", ("count", have), ("max", cap)), GUIStyle.Orange) }
                : new() { new(T("tip.sharedlimit", ("count", have), ("max", cap)), Color.LightGray) }));
        }

        if (details)
        {
            string placement = data.Placement switch
            {
                PlacementMode.Restrictive => T("tip.restrictive"),
                PlacementMode.Unrestrictive => T("tip.unrestrictive"),
                _ => T("tip.free.placement")
            };
            rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(placement, Color.Gray) }));
            if (data.Scale != OutfittingScaleRange.Standard)
            {
                string size = data.Scale.IsFixed ? T("tip.size.fixed", ("size", Pct(data.Scale.Min))) : T("tip.size", ("min", Pct(data.Scale.Min)), ("max", Pct(data.Scale.Max)));
                rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(size, Color.Gray) }));
            }
            var extras = new List<string>();
            if (OutfittingLedger.CanRotate(prefab.Identifier)) { extras.Add(T("tip.rotatable")); }
            if (data.Colorable) { extras.Add(T("tip.colorable")); }
            if (OutfittingLinks.CanLink(prefab)) { extras.Add(T("tip.linkable")); }
            foreach (string extra in extras) { rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(extra, Color.Gray) })); }
            if (rulesEnabled && limitGroup != null && OutfittingLedger.GroupLimitOf(limitGroup, sub) != null)
            {
                string others = string.Join(", ", OutfittingDefinitions.LimitGroupMembers(limitGroup).Where(m => m != id)
                    .Select(m => OutfittingLedger.FindPrefab(m)?.Name.Value ?? m.Value).Distinct().OrderBy(n => n));
                if (others.Length > 0)
                {
                    foreach (string line in GUIStyle.SmallFont.WrapText(T("tip.sharedwith", ("items", others)), maxWidth).Split('\n'))
                    {
                        rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(line, Color.Gray) }));
                    }
                }
            }
            if (actual.Marks > 0 || actual.Materials.Count > 0)
            {
                rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(T("tip.paidatapply"), Color.Gray) }));
            }
        }
        else
        {
            string key = GameSettings.CurrentConfig.KeyMap.KeyBindText(InputType.ShowInteractionLabels).Value;
            rows.Add(new TipRow(GUIStyle.SmallFont, null, new() { new(T("tip.holdfordetails", ("key", $"[{key}]")), Color.Gray * 0.8f) }));
        }

        // measure
        int pad = GUI.IntScale(8), gap = GUI.IntScale(6);
        float iconSize = GUIStyle.Font.MeasureString("Xg").Y * 1.1f;
        float width = 0f, height = 0f;
        var rowSizes = new List<Vector2>();
        foreach (TipRow row in rows)
        {
            float w = row.Icon != null ? iconSize + gap : 0f, h = row.Icon != null ? iconSize : 0f;
            foreach (TipSegment seg in row.Segments)
            {
                Vector2 m = row.Font.MeasureString(AsDrawn(row.Font, seg.Text));
                w += m.X + gap;
                h = Math.Max(h, m.Y);
            }
            rowSizes.Add(new Vector2(w, h));
            width = Math.Max(width, w);
            height += h;
        }

        // place above the cursor (the drawer is at the bottom), kept on screen
        Vector2 mouse = PlayerInput.MousePosition;
        var rect = new Rectangle((int)(mouse.X + GUI.IntScale(16)), (int)(mouse.Y - height - pad * 2 - GUI.IntScale(8)), (int)width + pad * 2, (int)height + pad * 2);
        rect.X = Math.Clamp(rect.X, 0, Math.Max(0, GameMain.GraphicsWidth - rect.Width));
        rect.Y = Math.Clamp(rect.Y, 0, Math.Max(0, GameMain.GraphicsHeight - rect.Height));

        if (GUIStyle.GetComponentStyle("GUIToolTip") is { } style && style.Sprites.TryGetValue(GUIComponent.ComponentState.None, out var sprites))
        {
            foreach (UISprite s in sprites) { s.Draw(spriteBatch, rect, style.Color); }
        }
        else
        {
            GUI.DrawRectangle(spriteBatch, rect, Color.Black * 0.9f, isFilled: true);
            GUI.DrawRectangle(spriteBatch, rect, Color.Gray * 0.6f);
        }

        float y = rect.Y + pad;
        for (int i = 0; i < rows.Count; i++)
        {
            TipRow row = rows[i];
            float rowHeight = rowSizes[i].Y;
            float x = rect.X + pad;
            if (row.Icon is { } icon)
            {
                float scale = iconSize / Math.Max(icon.SourceRect.Width, icon.SourceRect.Height);
                icon.Draw(spriteBatch, new Vector2(x + iconSize / 2f, y + rowHeight / 2f), Color.White,
                    new Vector2(icon.SourceRect.Width, icon.SourceRect.Height) / 2f, 0f, scale);
                x += iconSize + gap;
            }
            foreach (TipSegment seg in row.Segments)
            {
                Vector2 m = row.Font.MeasureString(AsDrawn(row.Font, seg.Text));
                var pos = new Vector2(x, y + (rowHeight - m.Y) / 2f);
                GUI.DrawString(spriteBatch, pos, seg.Text, seg.Color, font: row.Font);
                if (seg.Strike)
                {
                    GUI.DrawLine(spriteBatch, new Vector2(pos.X - 1, pos.Y + m.Y * 0.55f), new Vector2(pos.X + m.X + 1, pos.Y + m.Y * 0.55f), seg.Color, width: 2);
                }
                x += m.X + gap;
            }
            y += rowHeight;
        }

        void AddPrice(string name, int a, int n, Color nameColor)
        {
            if (a == 0 && n == 0) { return; }
            var segments = new List<TipSegment> { new(name, Color.Lerp(nameColor, Color.White, 0.5f)) };
            if (details && a != n) { segments.Add(new(n.ToString(CultureInfo.InvariantCulture), Color.Gray, Strike: true)); }
            segments.Add(new(a.ToString(CultureInfo.InvariantCulture), PriceColor(a, n)));
            rows.Add(new TipRow(GUIStyle.Font, null, segments));
        }

        // a class price differs from the normal one: green if cheaper, orange if dearer
        static Color PriceColor(int a, int n) => a < n ? GUIStyle.Green : a > n ? GUIStyle.Orange : Color.White;
    }

    /// <summary>A size factor as a whole percentage, for the texts ("0.8" → "80").</summary>
    private static string Pct(float factor) => (factor * 100f).ToString("0", CultureInfo.InvariantCulture);

    /// <summary>A problem or work in progress with the view (draw error, texture not ready); "" when all is well.</summary>
    private string ViewStatus() =>
        mode == ViewMode.Live ? liveStatus
        : textureReady ? "" : T("texture.status", ("status", textureStatus));

    private static string HullName(Vector2 world) =>
        Hull.FindHull(world) is { } hull ? hull.DisplayName.Value : T("room.outside");

    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        CloseColorPicker();
        if (GUI.KeyboardDispatcher.Subscriber == changeList) { GUI.KeyboardDispatcher.Subscriber = null; }
        root.RectTransform.Parent = null;
        texture?.Texture2D.Dispose();
        texture = null;
    }
}
