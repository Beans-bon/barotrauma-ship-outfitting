using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Entry points + lifetime of the Outfitting window. Official hooks only (no Harmony).
///
/// The window is standalone (its own frame on GUI.Canvas, added to the GUI update list via
/// PluginGameModeAddToGUIUpdateListDelegate), NOT part of the campaign screen. That matters because vanilla closes the
/// campaign screen on right-click / Esc (SinglePlayerCampaign.UpdateWhilePaused); a standalone window isn't affected.
///
/// Ways to open it:
///  - "Outfitting" button in the vanilla upgrade screen (closes the campaign screen, opens the window)
///  - console: outfitting_open (a cheat; in multiplayer also needs that command's console permission)
/// Esc closes the window (and is consumed, so the pause menu doesn't open). The window closes at round end.
/// Pattern reference for campaign UI hooks: Home &amp; Harbor DLC LocationShortcutManager.
/// </summary>
internal static class OutfittingUI
{
    private static readonly ISimpleHookService Hooks = PluginServiceProvider.GetService<ISimpleHookService>();

    private static GUIButton? upgradeScreenButton;
    private static GUIComponent? upgradeContainer;
    private static List<GUIButton>? vanillaTabButtons;
    private static OutfittingPanel? window;

    public static bool IsOpen => window != null;

    public static void Init()
    {
        OutfittingViewSettings.Load();
        Plugin.InfoEnabled = static () => OutfittingViewSettings.LogMessages;
        Hooks.RegisterHook<PluginCampaignDrawUIDelegate>(OnCampaignUICreated);
        Hooks.RegisterHook<PluginGameModeAddToGUIUpdateListDelegate>(OnAddToGUIUpdateList);
        Hooks.RegisterHook<PluginOnPreUpdateDelegate>(OnPreUpdate);
        Hooks.RegisterHook<PluginHandleEscapeKeyDelegate>(OnEscape);
        Hooks.RegisterHook<PluginRoundEndedDelegate>(_ => Close());
        // (the change list's round / campaign hooks are registered by OutfittingCore, shared with the server)

        // The one console command (user decision 2026-12-26; the earlier debug / test commands were removed): opens the window
        // anywhere in a campaign, without the shipyard. A cheat ("enablecheats" first; in multiplayer the server's cheats
        // setting counts). In multiplayer the game also only runs a console command for a player the server has given that
        // command's permission (the listen-server host has them all; on a dedicated server: givecommandperm). The server
        // knows the command too for that reason (PluginServer.cs); it runs here, on the client (DoNotRelayToServer).
        Plugin.Log.RegisterCommand(
            command: Plugin.OpenCommand,
            helpMessage: Plugin.OpenCommandHelp,
            flags: CommandFlags.IsCheat | CommandFlags.DoNotRelayToServer,
            onCommandExecuted: _ => Open());

        // Plugin (re)loaded while a campaign UI already exists -> attach right away.
        if (GameMain.GameSession?.Campaign is { CampaignUI: { } existingUI } campaign)
        {
            OnCampaignUICreated(campaign, existingUI);
        }
    }

    public static void Dispose()
    {
        Close();
        if (upgradeScreenButton != null) { upgradeScreenButton.RectTransform.Parent = null; }
        upgradeScreenButton = null;
        upgradeContainer = null;
        vanillaTabButtons = null;
    }

    private static void OnCampaignUICreated(CampaignMode campaign, CampaignUI campaignUI)
    {
        if (upgradeScreenButton != null) { upgradeScreenButton.RectTransform.Parent = null; }
        vanillaTabButtons = null;

        upgradeContainer = campaignUI.GetTabContainer(CampaignMode.InteractionType.Upgrade);
        if (upgradeContainer == null)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Upgrade tab container not found; Outfitting button not added.");
            return;
        }

        // Fallback position (top centre) until it can be lined up with the vanilla tab row, see AlignUpgradeScreenButton.
        // An image button in the status monitor buttons' style (user pick 2026-12-26): our own style (OutfittingStyle.xml, a
        // UIStyle file in the library, with the user's art), or vanilla's hull status button if ours isn't loaded.
        string style = GUIStyle.GetComponentStyle(ButtonStyle) != null ? ButtonStyle : FallbackButtonStyle;
        upgradeScreenButton = new GUIButton(
            new RectTransform(new Vector2(0.06f, 0.04f), upgradeContainer.RectTransform, Anchor.TopCenter) { RelativeOffset = new Vector2(0f, 0.015f) },
            "", style: style)
        {
            IgnoreLayoutGroups = true,
            ToolTip = OutfittingText.Get("button.tooltip"),
            OnClicked = (_, _) =>
            {
                campaign.ShowCampaignUI = false;
                Open();
                return true;
            }
        };
        upgradeScreenButton.OnAddedToGUIUpdateList = _ => AlignUpgradeScreenButton();
    }

    private const string ButtonStyle = "OutfittingButton", FallbackButtonStyle = "StatusMonitorButton.HullStatus";

    /// <summary>The button art's width / height (the status monitor buttons are 102 × 48), so it isn't stretched.</summary>
    private static float ButtonAspect()
    {
        var style = GUIStyle.GetComponentStyle(ButtonStyle) ?? GUIStyle.GetComponentStyle(FallbackButtonStyle);
        if (style != null && style.Sprites.TryGetValue(GUIComponent.ComponentState.None, out var sprites) && sprites.FirstOrDefault()?.Sprite is { } sprite &&
            sprite.SourceRect.Height > 0)
        {
            return sprite.SourceRect.Width / (float)sprite.SourceRect.Height;
        }
        return 102f / 48f;
    }

    /// <summary>
    /// Puts our button on the same row as the vanilla Upgrades | Customize | Maintenance tabs, as high as they are (width
    /// from the art's aspect ratio), with a gap after
    /// the last one so it reads as a separate thing. The tab buttons are found by their UserData type name ("UpgradeTab",
    /// a private enum in UpgradeStore) - no private member access. If they can't be found the button stays at the fallback.
    /// Runs every frame the button is shown (cheap), because the tabs' layout is only final after the GUI has updated.
    /// </summary>
    private static void AlignUpgradeScreenButton()
    {
        if (upgradeScreenButton == null || upgradeContainer == null) { return; }
        vanillaTabButtons ??= upgradeContainer.GetAllChildren<GUIButton>()
            .Where(b => b.UserData?.GetType().Name == "UpgradeTab")
            .ToList();
        if (vanillaTabButtons.Count == 0) { return; }

        GUIButton last = vanillaTabButtons.OrderBy(b => b.Rect.Right).Last();
        if (last.Rect.Width <= 0) { return; }

        RectTransform rt = upgradeScreenButton.RectTransform;
        if (rt.Anchor != Anchor.TopLeft) { rt.SetPosition(Anchor.TopLeft); }
        // the fallback position's relative offset would otherwise be added on top of the absolute one
        if (rt.RelativeOffset != Vector2.Zero) { rt.RelativeOffset = Vector2.Zero; }
        Point size = new Point((int)(last.Rect.Height * ButtonAspect()), last.Rect.Height);
        Point offset = new Point(last.Rect.Right + GUI.IntScale(30) - upgradeContainer.Rect.X, last.Rect.Y - upgradeContainer.Rect.Y);
        if (rt.NonScaledSize != size) { rt.NonScaledSize = size; }
        if (rt.AbsoluteOffset != offset) { rt.AbsoluteOffset = offset; }
    }

    /// <summary>
    /// Keeps the window "focused" like a vanilla full-screen menu, re-applied before every update (the game resets these):
    ///  - Character.DisableControls: no character movement/aiming.
    ///  - CharacterHUD.HideHUD: the character's inventory, equipped-item panels and health window aren't drawn
    ///    (it switches itself off 0.1 s after the last set, so the HUD comes back on its own when the window closes).
    ///  - Inventory.Locked: the (hidden) inventory slots can't be hovered or clicked. The game sets this again whenever it
    ///    draws the inventory, so it's back to normal once the window is closed.
    ///  - keyboard focus on the window, so hotkeys / the crew command menu (middle mouse) don't react.
    /// </summary>
    private static void OnPreUpdate(float deltaTime)
    {
        OutfittingNet.ClientTick(deltaTime); // multiplayer: items that arrived after their sync

        if (window == null) { return; }
        Character.DisableControls = true;
        CharacterHUD.HideHUD = true;
        if (Character.Controlled?.Inventory is { } inventory) { inventory.Locked = true; }
        window.HoldKeyboardFocus();
    }

    // order 1: on top of the character HUD's GUI parts (added to the list after the game mode), still under the debug
    // console (also order 1, but added later).
    private static void OnAddToGUIUpdateList(GameMode mode) => window?.AddToGUIUpdateList(order: 1);

    private static bool OnEscape()
    {
        if (window == null) { return false; }
        if (!window.CloseSubPanel()) { Close(); } // Esc first closes the colour picker / settings panel, then the window
        return true;
    }

    public static void Open()
    {
        if (GameMain.GameSession?.Campaign == null)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting only works in a campaign.");
            return;
        }
        if (Submarine.MainSub == null)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: no submarine loaded.");
            return;
        }
        Close();
        OutfittingDefinitions.Refresh(); // picks up mods enabled/disabled since last time (cheap if nothing changed)
        window = new OutfittingPanel(onClose: Close);
    }

    /// <summary>A message from the server (e.g. why Apply failed): shown in the window, or in the console if it's closed.</summary>
    public static void ShowNotice(string text)
    {
        if (window != null) { window.Flash(text); }
        else { Plugin.Log.NewMessage($"{Plugin.LogPrefix} Outfitting: {text}", Color.Orange); }
    }

    public static void Close()
    {
        if (window != null) { OutfittingPresence.SendClosed(); }
        window?.Dispose();
        window = null;
    }
}
