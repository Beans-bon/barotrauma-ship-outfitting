using Barotrauma;
using Barotrauma.Items.Components;

namespace ShipOutfitting.Components;

/// <summary>
/// Outfitting data directly in an item's own XML (for a mod's own items; vanilla and other mods' items are described in
/// a catalog file instead, see ShipOutfitting.Outfitting.OutfittingDefinitions). It takes the same outfitting.*
/// attributes as an &lt;OutfittingRef&gt; (except outfitting.ref) and makes the item placeable (restrictive) unless it
/// says outfitting.placement="none":
///
///   &lt;Outfitting outfitting.placement="restrictive" outfitting.solid="true"
///               outfitting.cost="outfitting.structural:25" outfitting.scale="0.9,1.1" /&gt;
///
/// Purely data: it does nothing at runtime (not active, no HUD, nothing saved). The attributes are read from the prefab
/// XML by OutfittingDefinitions (dotted names can't be [Serialize] properties), so no item instance is needed.
/// Registered in shared code so the server knows the component too (an unknown component in item XML is an error).
/// The XML element name is the class name.
/// </summary>
public class Outfitting : ItemComponent
{
    public Outfitting(Item item, ContentXElement element) : base(item, element)
    {
        IsActive = false;
    }
}
