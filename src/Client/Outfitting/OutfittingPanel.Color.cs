using Barotrauma;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Colour for items a catalog marks outfitting.colorable (user request 2026-12-26), modelled on the sub editor:
///  - a "Colour" row in the selection box like SerializableEntityEditor.CreateColorField: a swatch, then R / G / B / A
///    number inputs (0–255);
///  - clicking the swatch opens a picker like SubEditorScreen.CreatePropertyColorPicker: the colour square, H / S / V
///    sliders with number fields, new / old swatches, a hex field, OK / Cancel. Like the vanilla one it keeps the alpha
///    (set with A). Changes preview at once; Cancel puts the old colour back.
/// The colour is the game's sprite colour; a change is an edit like a move (change list, Apply, Revert, Reset).
/// The picker is a frame inside our window rather than a GUIMessageBox: message boxes are drawn below our window
/// (it's added to the GUI with order 1).
/// </summary>
internal sealed partial class OutfittingPanel
{
    private static readonly string[] ColorComponentLabels = { "R", "G", "B", "A" };

    private GUINumberInput[]? colorInputs; // R, G, B, A
    private GUIButton? colorSwatch;
    private GUIFrame? colorDialog;
    private GUIColorPicker? colorPicker;
    private int? colorDialogRecordId;
    /// <summary>The colour when the picker was opened (Cancel / Esc goes back to it).</summary>
    private Color colorDialogOriginal;

    /// <summary>The selection box's colour row (shaded like the other number rows).</summary>
    private void BuildColorRow(RectTransform slot, bool shaded)
    {
        var background = new GUIFrame(slot, style: null, color: shaded ? Color.Black * 0.22f : Color.Transparent) { CanBeFocused = false };
        var row = new GUILayoutGroup(new RectTransform(new Vector2(0.96f, 0.86f), background.RectTransform, Anchor.Center), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            Stretch = true,
            RelativeSpacing = 0.01f
        };
        const string toolTip = "The item's colour (like the sub editor's sprite colour). Click the swatch for a colour picker.";
        new GUITextBlock(new RectTransform(new Vector2(0.2f, 1f), row.RectTransform), "Colour", font: GUIStyle.Font) { ToolTip = toolTip };

        var swatchBack = new GUIFrame(new RectTransform(new Vector2(0.1f, 1f), row.RectTransform), style: null, color: Color.Black);
        colorSwatch = new GUIButton(new RectTransform(new Vector2(0.85f, 0.85f), swatchBack.RectTransform, Anchor.Center), style: null)
        {
            ToolTip = "Pick a colour",
            OnClicked = (_, _) =>
            {
                if (FindRecord(selectedPlacementId) is { IsEditable: true } p) { OpenColorPicker(p); }
                return true;
            }
        };

        colorInputs = new GUINumberInput[4];
        for (int i = 0; i < 4; i++)
        {
            var element = new GUILayoutGroup(new RectTransform(new Vector2(0.17f, 1f), row.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft)
            {
                Stretch = true
            };
            new GUITextBlock(new RectTransform(new Vector2(0.22f, 1f), element.RectTransform), ColorComponentLabels[i], font: GUIStyle.SmallFont,
                textAlignment: Alignment.Center) { CanBeFocused = false };
            var inputRect = new RectTransform(new Vector2(0.78f, 1f), element.RectTransform);
            float buttonShare = MathHelper.Clamp(GUI.IntScale(14) / (float)Math.Max(1, inputRect.Rect.Width), 0.12f, 0.35f);
            var input = new GUINumberInput(inputRect, NumberType.Int, relativeButtonAreaWidth: buttonShare)
            {
                MinValueInt = 0,
                MaxValueInt = 255,
                ToolTip = toolTip
            };
            input.Font = GUIStyle.SmallFont;
            input.OnValueChanged = _ => OnColorInput();
            colorInputs[i] = input;
        }
        row.Recalculate();
    }

    private void OnColorInput()
    {
        if (syncingInputs || colorInputs == null || sub == null || FindRecord(selectedPlacementId) is not { } p) { return; }
        var color = new Color((byte)colorInputs[0].IntValue, (byte)colorInputs[1].IntValue, (byte)colorInputs[2].IntValue, (byte)colorInputs[3].IntValue);
        OutfittingActions.Edit(p, sub, color: color);
    }

    /// <summary>Puts the record's colour into the swatch and the inputs (not into one being typed in). Called inside SyncSelectionInputs.</summary>
    private void SyncColorInputs(OutfittingLedger.Placement p)
    {
        Color c = OutfittingLedger.EffectiveColor(p);
        if (colorSwatch != null) { colorSwatch.Color = colorSwatch.HoverColor = colorSwatch.PressedColor = colorSwatch.SelectedColor = c; }
        if (colorInputs == null) { return; }
        byte[] values = { c.R, c.G, c.B, c.A };
        for (int i = 0; i < 4; i++)
        {
            if (GUI.KeyboardDispatcher.Subscriber != colorInputs[i].TextBox) { colorInputs[i].IntValue = values[i]; }
        }
    }

    // ── the picker ────────────────────────────────────────────────────────────

    private void OpenColorPicker(OutfittingLedger.Placement p)
    {
        CloseColorPicker();
        if (sub == null) { return; }
        Color original = colorDialogOriginal = OutfittingLedger.EffectiveColor(p);
        colorDialogRecordId = p.Id;

        colorDialog = new GUIFrame(new RectTransform(new Point(GUI.IntScale(620), GUI.IntScale(330)), root.RectTransform, Anchor.Center), style: "GUIFrame")
        {
            Color = Color.White // the style's frame is slightly see-through
        };
        var content = new GUILayoutGroup(new RectTransform(new Vector2(0.92f, 0.86f), colorDialog.RectTransform, Anchor.Center)) { RelativeSpacing = 0.03f };
        new GUITextBlock(new RectTransform(new Vector2(1f, 0.1f), content.RectTransform), $"Colour: {OutfittingLedger.DisplayName(p)}",
            font: GUIStyle.SubHeadingFont, textAlignment: Alignment.TopCenter);

        var colorLayout = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.68f), content.RectTransform), isHorizontal: true) { RelativeSpacing = 0.03f };
        var buttonLayout = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.16f), content.RectTransform), isHorizontal: true, childAnchor: Anchor.BottomLeft)
        {
            RelativeSpacing = 0.1f,
            Stretch = true
        };
        var okButton = new GUIButton(new RectTransform(new Vector2(0.5f, 1f), buttonLayout.RectTransform), TextManager.Get("OK"));
        var cancelButton = new GUIButton(new RectTransform(new Vector2(0.5f, 1f), buttonLayout.RectTransform), TextManager.Get("Cancel"));
        content.Recalculate();
        colorLayout.Recalculate();

        var picker = colorPicker = new GUIColorPicker(new RectTransform(new Point(colorLayout.Rect.Height), colorLayout.RectTransform));
        Vector3 start = ToolBox.RGBToHSV(original);
        picker.SelectedHue = float.IsNaN(start.X) ? 0f : start.X;
        picker.SelectedSaturation = start.Y;
        picker.SelectedValue = start.Z;
        colorLayout.Recalculate();

        var sliders = new GUILayoutGroup(new RectTransform(new Vector2(1f - picker.RectTransform.RelativeSize.X - 0.03f, 1f), colorLayout.RectTransform))
        {
            RelativeSpacing = 0.03f
        };
        (GUIScrollBar Bar, GUINumberInput Field) Slider(string label, string toolTip, float value)
        {
            var layout = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.2f), sliders.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft)
            {
                Stretch = true
            };
            new GUITextBlock(new RectTransform(new Vector2(0.1f, 1f), layout.RectTransform), label, font: GUIStyle.SubHeadingFont) { ToolTip = toolTip };
            var bar = new GUIScrollBar(new RectTransform(new Vector2(0.62f, 1f), layout.RectTransform), barSize: 0.05f, style: "GUISlider") { BarScroll = value };
            var field = new GUINumberInput(new RectTransform(new Vector2(0.28f, 1f), layout.RectTransform), NumberType.Float)
            {
                MinValueFloat = 0f,
                MaxValueFloat = 1f,
                DecimalsToDisplay = 2,
                FloatValue = value
            };
            return (bar, field);
        }
        var (hueBar, hueField) = Slider("H", "Hue", picker.SelectedHue / 360f);
        var (satBar, satField) = Slider("S", "Saturation", picker.SelectedSaturation);
        var (valueBar, valueField) = Slider("V", "Value", picker.SelectedValue);

        var info = new GUILayoutGroup(new RectTransform(new Vector2(1f, 0.3f), sliders.RectTransform), isHorizontal: true, childAnchor: Anchor.CenterLeft)
        {
            Stretch = true,
            RelativeSpacing = 0.05f
        };
        // new colour (top) and the colour before the picker was opened (bottom), as in the vanilla picker
        new GUICustomComponent(new RectTransform(Vector2.One, info.RectTransform, scaleBasis: ScaleBasis.BothHeight), (batch, component) =>
        {
            Rectangle rect = component.Rect;
            var half = new Point(rect.Width, rect.Height / 2);
            GUI.DrawRectangle(batch, new Rectangle(rect.Location, half), Current(), isFilled: true);
            GUI.DrawRectangle(batch, new Rectangle(new Point(rect.Left, rect.Top + half.Y), half), original, isFilled: true);
            GUI.DrawRectangle(batch, rect, Color.Black, isFilled: false);
        });
        var hexBox = new GUITextBox(new RectTransform(new Vector2(0.5f, 0.6f), info.RectTransform), ToHex(original), createPenIcon: false) { OverflowClip = true };

        // keep the picker, sliders, fields and hex in step; each change previews on the item
        bool updating = false;
        void From(Vector3 hsv, object source)
        {
            if (updating) { return; }
            updating = true;
            if (source != hueBar) { hueBar.BarScroll = hsv.X / 360f; satBar.BarScroll = hsv.Y; valueBar.BarScroll = hsv.Z; }
            if (source != hueField) { hueField.FloatValue = hsv.X / 360f; satField.FloatValue = hsv.Y; valueField.FloatValue = hsv.Z; }
            if (source != picker)
            {
                bool hueChanged = !MathUtils.NearlyEqual(picker.SelectedHue, hsv.X);
                picker.SelectedHue = hsv.X;
                picker.SelectedSaturation = hsv.Y;
                picker.SelectedValue = hsv.Z;
                if (hueChanged) { picker.RefreshHue(); }
            }
            if (source != hexBox) { hexBox.Text = ToHex(ToolBoxCore.HSVToRGB(hsv.X, hsv.Y, hsv.Z)); }
            updating = false;
            Preview(sendNow: false);
        }
        Color Current()
        {
            Color c = ToolBoxCore.HSVToRGB(picker.SelectedHue, picker.SelectedSaturation, picker.SelectedValue);
            c.A = original.A;
            return c;
        }
        void Preview(bool sendNow)
        {
            if (sub != null && FindRecord(colorDialogRecordId) is { IsEditable: true } r) { OutfittingActions.Edit(r, sub, color: Current(), sendNow: sendNow); }
        }

        hueBar.OnMoved = satBar.OnMoved = valueBar.OnMoved = (bar, _) =>
        {
            From(new Vector3(hueBar.BarScroll * 360f, satBar.BarScroll, valueBar.BarScroll), hueBar);
            return true;
        };
        hueField.OnValueChanged = satField.OnValueChanged = valueField.OnValueChanged = _ =>
            From(new Vector3(hueField.FloatValue * 360f, satField.FloatValue, valueField.FloatValue), hueField);
        picker.OnColorSelected = (_, _) =>
        {
            From(new Vector3(picker.SelectedHue, picker.SelectedSaturation, picker.SelectedValue), picker);
            return true;
        };
        void FromHex()
        {
            Vector3 hsv = ToolBox.RGBToHSV(XMLExtensions.ParseColor(hexBox.Text, errorMessages: false));
            if (float.IsNaN(hsv.X)) { hsv.X = 0f; }
            From(hsv, hexBox);
        }
        hexBox.OnEnterPressed = (_, _) => { FromHex(); return true; };
        hexBox.OnDeselected += (_, _) => FromHex();

        okButton.OnClicked = (_, _) =>
        {
            Preview(sendNow: true);
            CloseColorPicker();
            return true;
        };
        cancelButton.OnClicked = (_, _) => { CancelColorPicker(); return true; };
    }

    /// <summary>Cancel (the button or Esc): the colour from before the picker was opened, then close.</summary>
    private void CancelColorPicker()
    {
        if (sub != null && FindRecord(colorDialogRecordId) is { IsEditable: true } r)
        {
            OutfittingActions.Edit(r, sub, color: colorDialogOriginal, sendNow: true);
        }
        CloseColorPicker();
    }

    /// <summary>Closes the picker, keeping what it set (selection changed, window closing, OK / Cancel).</summary>
    private void CloseColorPicker()
    {
        colorPicker?.Dispose();
        colorPicker = null;
        if (colorDialog != null) { colorDialog.RectTransform.Parent = null; }
        colorDialog = null;
        colorDialogRecordId = null;
    }

    private static string ToHex(Color color) => $"#{(color.R << 16 | color.G << 8 | color.B):X6}";
}
