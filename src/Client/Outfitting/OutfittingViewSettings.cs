using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;

namespace ShipOutfitting.Outfitting;

internal enum UiSize { Small, Medium, Large }

internal enum ViewMode { Live, Texture }

/// <summary>
/// The player's own Outfitting view settings (Settings → View), the same in every campaign and never sent to anyone:
/// view mode, texture size, drawer tile size, change-list text size, the header dropdowns' choices (Display,
/// Overlaps) and whether Outfitting writes log messages to the console. Saved as OutfittingView.xml in
/// &lt;game save folder&gt;/ModData/ShipOutfitting, written whenever something changes.
/// </summary>
internal static class OutfittingViewSettings
{
    private const string FileName = "OutfittingView.xml";
    /// <summary>File format version. 2 (M06): new Display / Overlaps defaults, applied once to older files.</summary>
    private const int FileVersion = 2;

    public static readonly int[] TextureSizes = { 2048, 4096, 8192 };

    // defaults (user decision 2026-12-23): rooms shown, and "Nearby" overlaps for the selected item
    private static readonly string[] DefaultDisplay = { "hulls" };
    private static readonly string[] DefaultOverlaps = { "nearby" };
    // (declared before the properties: static initialisers run in order)

    public static ViewMode ViewMode { get; private set; } = ViewMode.Live;
    public static int TextureSizeIndex { get; private set; } = 1;
    /// <summary>Item drawer tile size. Large = the size before M05.</summary>
    public static UiSize DrawerSize { get; private set; } = UiSize.Medium;
    /// <summary>Change-list text size. Medium = the size before M05.</summary>
    public static UiSize ListTextSize { get; private set; } = UiSize.Medium;
    /// <summary>Selected options of the header's Display / Overlaps dropdowns (their data values as text).</summary>
    public static IReadOnlyList<string> Display { get; private set; } = DefaultDisplay;
    public static IReadOnlyList<string> Overlaps { get; private set; } = DefaultOverlaps;
    /// <summary>Write what Outfitting does to the debug console (Plugin.Info). Off by default (user request 2026-12-27: less console spam).</summary>
    public static bool LogMessages { get; private set; }

    /// <summary>Bumped on every change, so the window can rebuild what depends on it.</summary>
    public static int Version { get; private set; }

    private static string? filePath;

    public static void Load()
    {
        try
        {
            // Same folder the game's ISettingsService would give (<save folder>/ModData/ShipOutfitting), built here instead:
            // asking for that service lists the mod under Settings → Mods, with an empty page since Outfitting registers no settings.
            string folder = Path.Combine(SaveUtil.DefaultSaveFolder, "ModData", "ShipOutfitting");
            Directory.CreateDirectory(folder);
            filePath = Path.Combine(folder, FileName);
            if (!File.Exists(filePath)) { return; }
            XElement e = XDocument.Load(filePath).Root!;
            ViewMode = Enum.TryParse(e.GetAttributeString("viewmode", ""), true, out ViewMode m) ? m : ViewMode.Live;
            TextureSizeIndex = Math.Clamp(e.GetAttributeInt("texturesize", 1), 0, TextureSizes.Length - 1);
            DrawerSize = Enum.TryParse(e.GetAttributeString("drawersize", ""), true, out UiSize d) ? d : UiSize.Medium;
            ListTextSize = Enum.TryParse(e.GetAttributeString("listtextsize", ""), true, out UiSize t) ? t : UiSize.Medium;
            bool current = e.GetAttributeInt("version", 1) >= FileVersion;
            Display = current && e.Attribute("display") is { } d0 ? SplitList(d0.Value) : DefaultDisplay;
            Overlaps = current && e.Attribute("overlaps") is { } o0 ? SplitList(o0.Value) : DefaultOverlaps;
            LogMessages = e.GetAttributeBool("log", false);
            Version++;
        }
        catch (Exception ex)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: couldn't read the view settings ({ex.Message}); using defaults.");
        }
    }

    public static void SetViewMode(ViewMode value) { ViewMode = value; Changed(); }
    public static void SetTextureSizeIndex(int value) { TextureSizeIndex = Math.Clamp(value, 0, TextureSizes.Length - 1); Changed(); }
    public static void SetDrawerSize(UiSize value) { DrawerSize = value; Changed(); }
    public static void SetListTextSize(UiSize value) { ListTextSize = value; Changed(); }
    public static void SetDisplay(IEnumerable<string> values) { Display = values.ToList(); Changed(); }
    public static void SetOverlaps(IEnumerable<string> values) { Overlaps = values.ToList(); Changed(); }
    public static void SetLogMessages(bool value) { LogMessages = value; Changed(); }

    public static void ResetToDefaults()
    {
        ViewMode = ViewMode.Live;
        TextureSizeIndex = 1;
        DrawerSize = UiSize.Medium;
        ListTextSize = UiSize.Medium;
        Display = DefaultDisplay;
        Overlaps = DefaultOverlaps;
        LogMessages = false;
        Changed();
    }

    private static void Changed()
    {
        Version++;
        if (filePath == null) { return; }
        try
        {
            new XDocument(new XElement("OutfittingView",
                new XAttribute("version", FileVersion),
                new XAttribute("viewmode", ViewMode.ToString()),
                new XAttribute("texturesize", TextureSizeIndex),
                new XAttribute("drawersize", DrawerSize.ToString()),
                new XAttribute("listtextsize", ListTextSize.ToString()),
                new XAttribute("display", string.Join(",", Display)),
                new XAttribute("overlaps", string.Join(",", Overlaps)),
                new XAttribute("log", LogMessages))).Save(filePath);
        }
        catch (Exception ex)
        {
            Plugin.Log.AddWarning($"{Plugin.LogPrefix} Outfitting: couldn't save the view settings: {ex.Message}");
        }
    }

    private static IReadOnlyList<string> SplitList(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
