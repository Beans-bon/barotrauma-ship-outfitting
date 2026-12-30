# Ship Outfitting

A library mod for Barotrauma (1.15.x, C# plugin) that adds a ship outfitting system: crews add game objects to their
submarine in a balanced, restrictive way, with budgets, costs and placement rules. It comes with sample content only;
which items can be placed comes from catalog files in other mods.

## Adding items

Items are made placeable by a catalog: any XML file in your mod whose root element is `<OutfittingCatalog>`, listed in
your `filelist.xml` as an `<Other>` file. The file name doesn't matter:

```xml
<Other file="%ModDir%/OutfittingCatalog.xml" />
```

Every element and attribute, with example values:

```xml
<?xml version="1.0" encoding="utf-8"?>
<OutfittingCatalog>

  <!-- Budget preset. The campaign admin picks one in the Outfitting settings. -->
  <OutfittingBudget outfitting.preset="standard"
                    outfitting.capacity="outfitting.structural:150;outfitting.amenities:100"
                    outfitting.tierbonus="outfitting.structural:25;outfitting.amenities:25"
                    outfitting.upgradebonus="outfitting.structural:50;outfitting.amenities:15" />

  <!-- Icon of a drawer filter label (used by outfitting.labels below). -->
  <OutfittingLabel outfitting.name="Furniture" outfitting.icon="CategoryButton.Misc" />

  <!-- An item reference. -->
  <OutfittingRef outfitting.ref="steelcabinet,mediumsteelcabinet"
                 outfitting.placement="restrictive"
                 outfitting.cost="outfitting.structural:35;outfitting.marks:200;steel:2"
                 outfitting.cost.scout="outfitting.structural:25;outfitting.marks:200;steel:2"
                 outfitting.cost.attack="outfitting.structural:35"
                 outfitting.cost.transport=""
                 outfitting.limit="2"
                 outfitting.limit.scout="1"
                 outfitting.limitgroup="cabinets"
                 outfitting.scale="0.8,1.2,1"
                 outfitting.solid="true"
                 outfitting.hitbox="0.85"
                 outfitting.features="storage"
                 outfitting.labels="Furniture"
                 outfitting.colorable="false"
                 outfitting.rotatable="false"
                 outfitting.linkable="true"
                 outfitting.linkmax="1"
                 outfitting.removable="false"
                 outfitting.description="A cabinet bolted to the floor." />

</OutfittingCatalog>
```

**`<OutfittingBudget>`**: each sub has two budget pools, `outfitting.structural` and `outfitting.amenities`.
Capacity = `capacity` + `tierbonus` × (sub tier − 1) + `upgradebonus` × (level of the *Outfitting capacity* upgrade).
The upgrade has 5 levels; levels 4–5 need a tier 3 sub (or a talent that lets lower tiers upgrade as tier 3).
The library defines the presets `tight`, `standard` and `generous`. Using one of those ids changes only the values
given; a new id adds a preset.

**`<OutfittingLabel>`**: `outfitting.icon` is the name of a UI style (vanilla, or `OutfittingIcon.Storage` /
`.Functional` / `.Decorative` from this mod). A label without one gets the Misc icon. Its name is shown as written, or
translated if a text file has `outfitting.label.<name>` (see Languages).

**`<OutfittingRef>`**:

| Attribute | Meaning | Default |
|---|---|---|
| `outfitting.ref` | Exact item identifiers, comma-separated. No tags, no wildcards. | required |
| `outfitting.placement` | `restrictive`: can't overlap solid items, must be inside the sub's rooms. `unrestrictive`: inside rooms only. `free`: no rules. `none`: not placeable. | not placeable (the entry only describes the item) |
| `outfitting.cost` | `key:amount` pairs separated by `;`. Keys: `outfitting.structural` / `outfitting.amenities` (budget points), `outfitting.marks`, or any item identifier (a material). Marks and materials are paid on Apply. | free |
| `outfitting.cost.scout` / `.attack` / `.transport` | Replaces `outfitting.cost` completely on subs of that class. Empty = free. | `outfitting.cost` |
| `outfitting.limit` | How many Outfitting-placed copies a sub may have. `0` = not listed, `none` = no limit. | `none` |
| `outfitting.limit.scout` / `.attack` / `.transport` | Replaces `outfitting.limit` on subs of that class. | `outfitting.limit` |
| `outfitting.limitgroup` | Shared limit: items with the same group name (any text) count together. The group allows as many as the highest limit among its items; each item still keeps its own limit. An item in a group without a limit of its own is held by the group's. Example: a large shelf with limit 1 and a small shelf with limit 3 in one group allow 3 in all, at most 1 of them large. | none |
| `outfitting.scale` | Resize range: `1` (fixed), `min,max` (starts at the average) or `min,max,default`. | `0.8,1.2,1` |
| `outfitting.solid` | Restrictive placements can't overlap this item. | `false` |
| `outfitting.hitbox` | How much of the item's size counts when solid (above 0, up to 4). | the campaign's setting (90 %) |
| `outfitting.features` | Drawer filters: `storage`, `functional`, both, or `decorative`. | worked out from the item's components |
| `outfitting.labels` | Extra drawer filter labels, comma-separated. | none |
| `outfitting.colorable` | Players can pick the item's colour. | `false` |
| `outfitting.rotatable` | Players can rotate the item, like the sub editor's Rotation field. Meant for decorations; leave it off for lockers, chairs and other items people use. Only works for items without a physics body that the game lets you rotate in the sub editor. | `false` |
| `outfitting.linkable` | Players can link the placed item to other items (what it links to follows the game's own link rules). | the item's `linkable` |
| `outfitting.linkmax` | How many links it can have. | no limit |
| `outfitting.removable` | Players may remove this item where it's one of the sub's own items (not placed with Outfitting). Removing switches it off (contents dropped first); it stays in the change list and can be restored. Nothing is paid or refunded. The campaign setting *Remove any item* allows every item except wires, doors and docking ports. | `false` |
| `outfitting.description` | Replaces the item's description in the drawer tooltip: the text itself, or a text tag from a text file (see Languages). | the item's own |

Instead of a catalog entry, your own items can carry the same attributes (without `outfitting.ref`) directly on their
`<Item>` element; the game ignores attributes it doesn't know:

```xml
<Item identifier="mycabinet" ... outfitting.placement="restrictive" outfitting.cost="outfitting.structural:25">
```

For each item, its own attributes come first, then catalogs in mod load order; the last value given for an attribute
wins. Unknown items, attributes and bad values are listed in the game log (F3) when the catalogs load.

Items that can be attached to walls (Holdable `attachable="true"`) are attached where they're placed and can't be
detached with tools while Outfitting manages them; removing them in the Outfitting window is the way to take them off.

(1.0.0 also had an `<Outfitting ... />` element inside `<Item>`. It was removed in 1.1.0; leftover ones are listed in
the game log, and the game reports them as an unknown component.)

## Languages

All texts are in `content/Content/Texts/`: English, plus Russian and Simplified Chinese as machine-made drafts
(corrections welcome). They're ordinary game text files, so the game picks the player's language and falls back to
English for anything missing. The window's texts are tags `outfitting.<key>`; the sample items and the upgrade use the
game's own `EntityName.*` / `UpgradeName.*` tags.

To add a language, copy `English.xml`, translate it, set `language` to the game's name for that language and list it in
`filelist.xml` as `<Text file="%ModDir%/Content/Texts/<File>.xml" />`. A separate translation mod works the same way.
Keep the `[name]` parts: the mod fills them in. Catalog texts can be translated too: label names via
`outfitting.label.<name>`, and `outfitting.description` can name any text tag.

## Building

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The game's reference assemblies and the other
packages are downloaded from NuGet during the build; the game itself isn't needed.

```
dotnet build ShipOutfitting.sln                   # debug
cd tools/PluginToolbox && dotnet run -- --build    # release
```

Both put the finished mod in `out/ShipOutfitting/`, ready to copy into the game's `LocalMods` folder:

```
out/ShipOutfitting/
  filelist.xml, PluginInfo.xml      content package definition; tells the game which dll to load per platform
  Content/                          catalog, sample items, UI style, upgrade, sprite sheet, texts (from content/)
  Windows/Client/  Windows/Server/  ShipOutfittingClient.dll / ShipOutfittingServer.dll (+ .deps.json, .pdb)
  Linux/Client/    Linux/Server/
  Mac/Client/      Mac/Server/
```

To build straight into the game, copy `build/UserBuildData.props.example` to `build/UserBuildData.props` and set
`ModDeployDir` to the `LocalMods` folder.

| Folder | What |
|---|---|
| `src/Shared` | Code in both dlls (placement records, settings, budgets, payment, networking, catalog reading). |
| `src/Client` | Client-only code (the Outfitting window). |
| `src/Server` | Server-only code. |
| `content/` | Copied into the mod folder as is. |
| `build/` | Project files: one per dll and platform, the shared settings they import (`Shared.props`, `Client.props`, `Server.props`), the content copy step, and `BuildData.props` (mod name, repository link, output folder). |
| `tools/PluginToolbox` | Release builder (all platforms, Release configuration). |

## Credits

Build setup adapted from [BaseBaroPlugin](https://github.com/FakeFishGames/BaseBaroPlugin), FakeFish's official plugin
template. The sample graffiti items draw the game's own graffiti art by reference; no game assets are included.

## License

[MIT](LICENSE): use, change and share it freely, including in your own mods, as long as the copyright notice (credit)
stays with it. This doesn't cover the game's art that the sample items reference.
