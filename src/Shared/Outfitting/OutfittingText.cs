using System.Globalization;
using System.Text.Json;
using Barotrauma;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Text shown to players, in their language. Every text is a tag "outfitting.&lt;key&gt;" in the mod's text files
/// (content/Texts/&lt;Language&gt;.xml, loaded by the game like its own); a language without the tag falls back to
/// English, as vanilla texts do. Values go into the text as [name] placeholders.
///
/// Texts made on one machine and shown on another (the server's notices, reasons why something can't be done) travel
/// as an encoded message (<see cref="Msg"/>: the key and its values, item names as identifiers) and are put together by
/// <see cref="Show"/> on the player's own machine, so every player reads them in their own language.
/// The game's console / log lines stay English, as vanilla's do.
/// </summary>
public static class OutfittingText
{
    public const string Prefix = "outfitting.";

    // first character of an encoded value: a message, an item (identifier), a list of values
    private const char MsgMark = '\u0001', ItemMark = '\u0002', ListMark = '\u0003';

    /// <summary>The text for outfitting.&lt;key&gt; in the player's language (the tag itself if no file has it).</summary>
    public static string Get(string key)
    {
        string text = TextManager.Get(Prefix + key).Value;
        return text.Length > 0 ? text : Prefix + key;
    }

    /// <summary>The text with its [name] placeholders filled in (values may be encoded, see <see cref="Show"/>).</summary>
    public static string Get(string key, params (string Name, object Value)[] vars) =>
        Fill(Get(key), vars.Select(v => (v.Name, Show(ToText(v.Value)))));

    /// <summary>Whether any loaded text file has outfitting.&lt;key&gt; (for optional texts, e.g. catalog labels).</summary>
    public static bool Has(string key) => TextManager.Get(Prefix + key).Value.Length > 0;

    /// <summary>A text to put together later, maybe on another machine: the key and its values, encoded.</summary>
    public static string Msg(string key, params (string Name, object Value)[] vars)
    {
        var data = new Dictionary<string, string> { [""] = key };
        foreach (var (name, value) in vars) { data[name] = ToText(value); }
        return MsgMark + JsonSerializer.Serialize(data);
    }

    /// <summary>An item as a value: shown as its name in the player's language.</summary>
    public static string Item(Identifier identifier) => ItemMark + identifier.Value;

    /// <summary>Values shown one after another, separated by ", ".</summary>
    public static string List(IEnumerable<string> values) => ListMark + JsonSerializer.Serialize(values.ToArray());

    /// <summary>An encoded text (<see cref="Msg"/>, <see cref="Item"/>, <see cref="List"/>) in this player's language; anything else as it is.</summary>
    public static string Show(string text)
    {
        if (text.Length == 0) { return text; }
        try
        {
            switch (text[0])
            {
                case MsgMark:
                    var data = JsonSerializer.Deserialize<Dictionary<string, string>>(text[1..]);
                    if (data == null || !data.TryGetValue("", out string? key)) { return ""; }
                    return Fill(Get(key), data.Where(kv => kv.Key.Length > 0).Select(kv => (kv.Key, Show(kv.Value))));
                case ItemMark:
                    var id = text[1..].ToIdentifier();
                    return ItemPrefab.Prefabs.TryGet(id, out ItemPrefab? prefab) ? prefab.Name.Value : id.Value;
                case ListMark:
                    var values = JsonSerializer.Deserialize<string[]>(text[1..]) ?? Array.Empty<string>();
                    return string.Join(", ", values.Select(Show));
            }
        }
        catch (JsonException) { /* not ours after all: shown as it is */ }
        return text;
    }

    private static string Fill(string text, IEnumerable<(string Name, string Value)> vars)
    {
        foreach (var (name, value) in vars) { text = text.Replace($"[{name}]", value); }
        return text;
    }

    private static string ToText(object value) => value switch
    {
        string s => s,
        LocalizedString l => l.Value,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
