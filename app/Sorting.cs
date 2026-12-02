using System.Text.RegularExpressions;

namespace AssetShelf;

/// <summary>What a pack is and what an asset is for, worked out when the library is read: from classes, names, folders
/// and the store's words. Rules and word lists only, nothing learned and nothing asked of a service, so it gives the
/// same answer on any library. It fills <see cref="Pack.Type"/>, <see cref="Pack.Style"/>, <see cref="Pack.Theme"/>,
/// <see cref="Pack.Systems"/> and an item's <see cref="Item.Views"/>, <see cref="Item.Features"/>,
/// <see cref="Item.Action"/> and <see cref="Item.Skeleton"/>.</summary>
// ponytail: matched on names. A feature built under an unusual name is missed and a few matches are wrong; the lists
// below are the place to widen it. A model's view comes from its pack's type, not from the model itself.
public static partial class Sorting
{
    public sealed record View(string Key, string Label, string Tip);

    /// <summary>The views, in the order they are listed. An asset can be in several (a widget is interface and logic).</summary>
    public static readonly View[] Views =
    [
        new("icons", "Icons", "Icon pictures only: images whose name or folder says icon, and the images of icon packs."),
        new("interface", "Interface pieces", "Buttons, frames, bars, cursors and ready-made widgets."),
        new("logic", "Code and systems", "Blueprints, widgets, tables, structures and inputs, without each pack's demo character and showcase."),
        new("characters", "Characters and creatures", "Rigged models."),
        new("animations", "Animations", "Clips, by what they are for and by the skeleton they play on."),
        new("weapons", "Weapons and armour", "Models from packs of things a character holds or wears."),
        new("buildings", "Buildings and environments", "Models from building kits and whole scenes."),
        new("props", "Props", "Models from packs of loose objects."),
        new("nature", "Nature", "Trees, rocks, plants and terrain."),
        new("effects", "Effects", "Particle effects."),
        new("materials", "Materials and textures", "Materials, and pictures that are neither icons nor interface pieces."),
        new("sounds", "Sounds and music", "Sound effects, music and voice lines."),
    ];

    public static readonly string[] Styles = ["Stylized", "Low poly", "Realistic", "Pixel or 2D"];
    public static readonly string[] Themes = ["Fantasy or medieval", "Sci-fi", "Modern", "Horror"];

    /// <summary>Pack types whose use does not depend much on a project's look: judged "Maybe" unless their style is wrong.</summary>
    public static readonly HashSet<string> NeutralTypes = ["Code and systems", "Editor tools", "Animations", "Effects", "Sounds and music", "Materials and textures"];

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static (string, Regex)[] Table(params (string Label, string Words)[] rows) => [.. rows.Select(r => (r.Label, new Regex(r.Words, Opt)))];

    /// <summary>Game features, found in the names of logic assets and their folder.</summary>
    public static readonly (string Label, Regex Rx)[] Features = Table(
        ("Interaction (use, pick up)", "interact|usable|pickup|pick_up|lootable"),
        ("Doors, chests, levers", "door|chest|lever|switch|gate|trapdoor"),
        ("Inventory and loot", "inventory|loot|itemslot|item_slot|equipment|backpack|hotbar|container"),
        ("Crafting", "craft|recipe|workbench"),
        ("Building and placement", "buildsystem|build_system|buildmode|placement|snap|construction|buildable|buildpart"),
        ("Gathering (trees, rocks)", "harvest|gather|mining|mineable|choppable|chop|resourcenode|resource_node|treecut|_tree|_mine"),
        ("Combat (melee, hits)", "combat|damage|hitbox|melee|attack|combo|parry|block|dodge|stagger|hitreact"),
        ("Abilities and spells", "spell|ability|cooldown|mana|skill|buff|statuseffect"),
        ("Ranged (bow, projectiles)", "projectile|arrow|bow|ranged|aim"),
        ("AI and enemies", "aicontroller|ai_|_ai|bt_|behavior|blackboard|enemy|npc|spawner|patrol|perception"),
        ("Quests and dialogue", "quest|dialog|objective|conversation"),
        ("Save and load", "savegame|save_game|saveload|savesystem|checkpoint|save"),
        ("HUD and menus", "hud|mainmenu|pausemenu|menu|tooltip|healthbar|actionbar|settings|options"),
        ("Minimap, map, compass", "minimap|worldmap|compass|mapmarker"),
        ("Mounts and vehicles", "mount|rideable|ride|vehicle|horse"),
        ("Trading and currency", "shop|vendor|trade|merchant|currency|store"),
        ("Reputation and factions", "reputation|faction"),
        ("Stealth", "stealth|sneak|backstab"),
        ("Lock-on and camera", "lockon|lock_on|targeting|targetlock|cameramanager|camerashake"),
        ("Locomotion (climb, swim)", "climb|swim|vault|parkour|locomotion|traversal|ledge|glide"),
        ("Weather and time of day", "weather|daynight|day_night|timeofday|time_of_day|season"),
        ("Multiplayer", "replicat|session|lobby|multiplayer|online"),
        ("Character creation", "customiz|charactercreat|character_creat|creator|modularcharacter|appearance"),
        ("Stats, levels, talents", "attribute|stat_|stats|levelup|experience|talent|skilltree|skill_tree"),
        ("Footsteps and surfaces", "footstep|surfacetype"),
        ("Triggers and events", "trigger|eventzone|event_zone|volume"));

    /// <summary>What an animation clip is for, from its name; the first that fits wins, "Other" when none does.</summary>
    public static readonly (string Label, Regex Rx)[] Actions = Table(
        ("Work (mine, chop, craft)", "pick_?axe|mining|mine(?![a-z])|chop|hammer|dig(?![a-z])|digging|harvest|gather|work(?![a-z])|craft|forge|smith|lumber|saw(?![a-z])|fishing|farm"),
        ("Attack", "attack|slash|swing|strike|punch|kick|shoot|fire(?![a-z])|cast|combo|stab|thrust|smash|melee|spell|throw|bow"),
        ("Defend (block, dodge)", "block|parry|dodge|roll|evade|guard"),
        ("Hit and death", "death|die(?![a-z])|dead|dying|hit|react|damage|stagger|knock|stun|flinch"),
        ("Jump and fall", "jump|fall|land|inair|in_air"),
        ("Swim, climb, mount", "swim|climb|mount|ride|ladder|vault|crouch|sneak"),
        ("Move (walk, run)", "walk|run|jog|sprint|loco|strafe|turn|step|move|fwd|bwd"),
        ("Emote and talk", "emote|wave|dance|talk|cheer|salute|laugh|cry|sit|bow(?![a-z])|clap|point|greet|gesture"),
        ("Equip", "equip|sheath|draw|holster|reload"),
        ("Idle", "idle|stand|breath|pose|rest"));

    private static readonly HashSet<string> Logic = new(StringComparer.Ordinal)
    {
        "Blueprint", "WidgetBlueprint", "UserDefinedStruct", "UserDefinedEnum", "DataTable", "BehaviorTree", "BlackboardData", "AnimBlueprint", "InputAction",
        "InputMappingContext", "DataAsset", "PrimaryDataAsset", "BlueprintFunctionLibrary", "BlueprintInterface", "CurveTable", "StateTree",
        "GameplayAbilityBlueprint", "EditorUtilityWidgetBlueprint", "EditorUtilityBlueprint",
    };

    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".tga", ".psd", ".webp", ".svg"];

    [GeneratedRegex("thirdperson|firstperson|mannequin|manny|quinn|demo|overview|showcase|example|sample|gamemode|turntable|display", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Demo();

    [GeneratedRegex(@"icon|ico_|_ico\b|/icons?/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IconRx();

    [GeneratedRegex("/ui/|/gui/|/hud/|/widgets?/|button|btn_|panel|frame|window|slot|cursor|scrollbar|progressbar|checkbox|slider|tooltip", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UiRx();

    // the store's category (its first part) -> our type
    private static readonly Dictionary<string, string> ByCategory = new(StringComparer.OrdinalIgnoreCase)
    {
        ["characters-creatures"] = "Characters and creatures", ["weapons-combat"] = "Weapons", ["clothing-accessories"] = "Clothing and armour",
        ["nature-plants"] = "Nature", ["nature-terrain"] = "Nature", ["buildings-architecture"] = "Buildings", ["building-human-made"] = "Buildings",
        ["environments"] = "Environments", ["worlds"] = "Environments", ["objects-decor"] = "Props", ["furniture-fixtures"] = "Props", ["food-drink"] = "Props",
        ["electronics-technology"] = "Props", ["shaders"] = "Materials and textures", ["textures"] = "Materials and textures", ["damage-grunge"] = "Materials and textures",
        ["vehicles-transportation"] = "Vehicles", ["vehicles"] = "Vehicles", ["spells-combat"] = "Effects", ["fire-explosions"] = "Effects", ["weather"] = "Effects",
        ["transition"] = "Effects", ["gestures"] = "Animations", ["locomotion-gaits"] = "Animations", ["animations"] = "Animations", ["combat"] = "Animations",
        ["sound-effects"] = "Sounds and music", ["music"] = "Sounds and music", ["icons"] = "Icons", ["gui-kit"] = "Interface pieces", ["widgets"] = "Interface pieces",
        ["gameplay-features"] = "Code and systems", ["game-mechanics"] = "Code and systems", ["procedural-systems"] = "Code and systems",
        ["artificial-intelligence"] = "Code and systems", ["network-multiplayer"] = "Code and systems", ["rpg"] = "Code and systems", ["skills"] = "Code and systems",
        ["engine-tools"] = "Editor tools", ["tools"] = "Editor tools",
    };

    // words in a pack's title -> type, for packs with no useful store category; in this order
    private static readonly (string Type, Regex Rx)[] ByTitle = Table(
        ("Icons", @"\bicons?\b"),
        ("Interface pieces", @"\b(g?ui|hud|interface|cursors?|menu|buttons?)\b"),
        ("Sounds and music", @"\b(sounds?|sfx|music|audio|voice)\b"),
        ("2D sprites and tiles", @"\b(pixel|sprites?|tileset|2d|tiles)\b"),
        ("Effects", @"\b(vfx|fx|particles?|niagara|spells?|explosions?)\b"),
        ("Animations", @"\b(animations?|anims?|motions?|mocap|poses)\b"),
        ("Weapons", @"\b(weapons?|swords?|axes?|bows?|shields?|staff|dagger|hammer|spear)\b"),
        ("Characters and creatures", @"\b(character|creature|monster|npc|warrior|knight|orc|goblin|dragon|animal|basemesh|human|dwarf|elf|skeleton|zombie)s?\b"),
        ("Clothing and armour", @"\b(armou?r|outfit|clothing|helmet|costume)s?\b"),
        ("Buildings", @"\b(building|house|castle|village|tavern|modular|dungeon|ruins?|temple)s?\b"),
        ("Nature", @"\b(tree|forest|nature|rock|foliage|plant|grass|flower|vegetation|cliff|mountain|bush)s?\b"),
        ("Materials and textures", @"\b(materials?|textures?|shaders?|pbr|substance)\b"),
        ("Vehicles", @"\b(car|vehicle|ship|boat)s?\b"),
        ("Props", @"\b(props?|furniture|barrel|crate)\b"),
        ("Environments", @"\b(environment|level|scene|city|town|world)s?\b"));

    private static readonly (string Style, Regex Rx)[] StyleWords = Table(
        ("Pixel or 2D", @"pixel|2d\b|sprite"),
        ("Low poly", @"low[ -]?poly|lowpoly|polygon"),
        ("Stylized", @"styli[sz]ed|hand[ -]?paint|toon|cartoon|cute|anime"),
        ("Realistic", @"realistic|photoreal|scan|metahuman|photogram|\b[48]k\b"));

    private static readonly (string Theme, Regex Rx)[] ThemeWords = Table(
        ("Fantasy or medieval", "fantasy|medieval|viking|rpg|dungeon|magic|knight|orc|dragon|tavern|castle|sword|nordic|norse|celtic|pirate|dwarf|elf|wizard|rune"),
        ("Sci-fi", @"sci[ -]?fi|scifi|cyber|space|robot|futur|mech\b|alien"),
        ("Modern", @"modern|city|urban|\bcars?\b|office|apartment|military|\bgun|rifle|kitchen|restaurant|residential"),
        ("Horror", "horror|zombie|haunted|graveyard"));

    // which pack types put their models in which view
    private static readonly Dictionary<string, string> ModelView = new()
    {
        ["Weapons"] = "weapons", ["Clothing and armour"] = "weapons", ["Buildings"] = "buildings", ["Environments"] = "buildings",
        ["Nature"] = "nature", ["Props"] = "props", ["Vehicles"] = "props",
    };

    /// <summary>Sorts one pack and its assets. Safe to call on a pack with no index: its type then comes from the store's words alone.</summary>
    public static void Sort(Pack pack, List<Item> items)
    {
        int icons = 0, uiPictures = 0, pictures = 0, widgets = 0, logic = 0, models = 0, rigged = 0, clips = 0, effects = 0, sounds = 0;
        var features = new int[Features.Length];
        foreach (Item i in items)
        {
            string path = i.Path;
            bool picture = i.Kind == "Texture" || i.Class == "PaperSprite" || (i.Raw && Pictures.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
            if (picture)
            {
                pictures++;
                if (IconRx().IsMatch(path))
                {
                    icons++;
                    i.Views.Add("icons");
                }
                else if (UiRx().IsMatch(path))
                {
                    uiPictures++;
                    i.Views.Add("interface");
                }
                else
                {
                    i.Views.Add("materials");
                }
            }
            else if (Logic.Contains(i.Class))
            {
                if (i.Class == "WidgetBlueprint")
                {
                    widgets++;
                    i.Views.Add("interface");
                }

                if (!Demo().IsMatch(path))
                {
                    logic++;
                    i.Views.Add("logic");
                    string folder = FolderOf(path);
                    for (int f = 0; f < Features.Length; f++)
                    {
                        if (Features[f].Rx.IsMatch(i.Name) || Features[f].Rx.IsMatch(folder))
                        {
                            i.Features.Add(Features[f].Label);
                            features[f]++;
                        }
                    }
                }
            }
            else if (i.Class is "AnimSequence" or "AnimMontage")
            {
                clips++;
                i.Views.Add("animations");
                i.Action = Actions.FirstOrDefault(a => a.Rx.IsMatch(i.Name)).Label ?? "Other";
                i.Skeleton = SkeletonName(i);
            }
            else if (i.Kind == "Character")
            {
                rigged++;
                i.Views.Add("characters");
            }
            else if (i.Kind == "Mesh")
            {
                models++;
            }
            else if (i.Kind == "VFX")
            {
                effects++;
                i.Views.Add("effects");
            }
            else if (i.Kind == "Sound")
            {
                sounds++;
                i.Views.Add("sounds");
            }
            else if (i.Kind == "Material")
            {
                i.Views.Add("materials");
            }
        }

        // ---- the pack: its type from the store's category, its title and what it mostly holds
        string title = pack.Title, cat = pack.Category.Split('/')[0];
        var types = new List<string>();
        void Add(string t)
        {
            if (!types.Contains(t))
            {
                types.Add(t);
            }
        }

        for (int f = 0; f < Features.Length; f++)
        {
            if (features[f] >= 3)
            {
                pack.Systems.Add(Features[f].Label);
            }
        }

        string? byCat = ByCategory.GetValueOrDefault(cat);
        if (byCat is "Code and systems" or "Editor tools" || (logic >= 15 && pack.Systems.Count >= 2))
        {
            Add(byCat == "Editor tools" ? byCat : "Code and systems");
        }

        if (byCat == "Icons" || (icons >= 10 && icons * 2 >= pictures) || ByTitle[0].Rx.IsMatch(title))
        {
            Add("Icons");
        }

        if (byCat == "Interface pieces" || ByTitle[1].Rx.IsMatch(title) || (widgets >= 5 && models == 0) || (uiPictures >= 20 && uiPictures * 2 >= pictures))
        {
            Add("Interface pieces");
        }

        if (byCat is not null)
        {
            Add(byCat);
        }

        foreach (var (type, rx) in ByTitle.Skip(2))
        {
            if ((byCat is null || types.Count == 0) && rx.IsMatch(title))
            {
                Add(type);
            }
        }

        int n = items.Count;
        if (n > 0 && sounds * 2 > n)
        {
            Add("Sounds and music");
        }

        if (effects >= 5 && effects * 10 >= n)
        {
            Add("Effects");
        }

        if (clips >= 20 && clips * 3 >= n)
        {
            Add("Animations");
        }

        if (rigged >= 1 && rigged * 20 >= Math.Max(models, 1) && !types.Contains("Nature"))
        {
            Add("Characters and creatures");
        }

        if (types.Count == 0)
        {
            Add(models > 0 ? "Props" : pictures > 0 || items.Any(i => i.Kind == "Material") ? "Materials and textures" : "Unsorted");
        }

        pack.Type = types[0];
        pack.Also.AddRange(types.Skip(1));
        string words = $"{title} {string.Join(' ', pack.Tags)} {(pack.Description.Length > 600 ? pack.Description[..600] : pack.Description)}";
        pack.Style = StyleWords.FirstOrDefault(s => s.Rx.IsMatch(words)).Style ?? "";
        pack.Theme = ThemeWords.FirstOrDefault(s => s.Rx.IsMatch(words)).Theme ?? "";

        // ---- back onto the assets: a model's view from its pack's type, every picture of an icon pack is an icon, and the words to search by
        string? modelView = types.Select(t => ModelView.GetValueOrDefault(t)).FirstOrDefault(v => v is not null);
        foreach (Item i in items)
        {
            if (i.Kind == "Mesh")
            {
                i.Views.Add(modelView ?? "props");
            }

            if (pack.Type == "Icons" && i.Views.Remove("materials"))
            {
                i.Views.Add("icons");
            }

            if (i.Views.Count > 0 || i.Features.Count > 0)
            {
                i.SearchText += " " + string.Join(' ', i.Features.Append(i.Action).Append(i.Skeleton).Concat(i.Views.Select(LabelOf))).ToLowerInvariant();
            }
        }
    }

    public static string LabelOf(string view) => Views.FirstOrDefault(v => v.Key == view)?.Label ?? view;

    private static string FolderOf(string path)
    {
        int end = path.LastIndexOf('/');
        int start = end > 0 ? path.LastIndexOf('/', end - 1) : -1;
        return end > 0 ? path[(start + 1)..end] : "";
    }

    // the registry value looks like /Script/Engine.Skeleton'/Game/X/SK_Y.SK_Y'
    private static string SkeletonName(Item i)
    {
        if (!i.Info.TryGetValue("Skeleton", out string? s) || s.Length == 0)
        {
            return "";
        }

        string name = s.TrimEnd('\'');
        return name[(Math.Max(name.LastIndexOf('.'), name.LastIndexOf('/')) + 1)..];
    }

    // ---- searching: a word also finds the other words of its group ----

    /// <summary>Words that mean the same for finding assets, one group per line. A user's own groups are read from
    /// words.txt beside the settings, in the same form, and are added to these.</summary>
    private static readonly string[] BuiltInGroups =
    [
        "pickaxe, pick axe, mining, mine, miner, dig, quarry",
        "chop, woodcut, woodchop, lumber, lumberjack, hatchet, felling",
        "gather, harvest, forage, collect, pickup",
        "sword, blade, sabre, saber, katana, rapier, longsword",
        "axe, hatchet, cleaver",
        "bow, longbow, crossbow, archery, archer",
        "shield, buckler",
        "staff, wand, rod, scepter, sceptre",
        "spear, lance, pike, halberd, polearm, glaive",
        "hammer, mallet, maul, mace",
        "knife, dagger, dirk",
        "armor, armour, plate, cuirass, breastplate",
        "helmet, helm, headgear",
        "chest, crate, coffer, trunk, lootbox",
        "barrel, cask, keg",
        "door, gate, portal, doorway",
        "fence, palisade, railing",
        "house, hut, cottage, cabin, shack, hovel",
        "tavern, inn, pub",
        "castle, fortress, keep, stronghold, citadel",
        "tree, oak, pine, birch, spruce, fir, willow",
        "rock, stone, boulder, pebble, cliff",
        "bush, shrub, hedge",
        "grass, meadow, turf",
        "flower, blossom, bloom",
        "mushroom, fungus, toadstool",
        "fire, flame, blaze, burning, campfire, bonfire, torch",
        "smoke, fog, mist, haze",
        "water, river, lake, ocean, sea, wave",
        "explosion, blast, burst",
        "spell, magic, arcane, sorcery",
        "heal, healing, cure, restore",
        "lightning, thunder, electric, shock",
        "ice, frost, frozen, snow",
        "monster, creature, beast",
        "undead, skeleton, zombie, ghoul",
        "horse, mount, steed",
        "deer, stag, elk",
        "wolf, hound, dog",
        "walk, stroll, pace",
        "run, sprint, jog, dash",
        "jump, leap, hop",
        "attack, strike, slash, swing, hit",
        "die, death, dying, dead",
        "idle, stand, rest, breathing",
        "button, btn",
        "icon, ico, glyph",
        "frame, border, panel, window",
        "bar, healthbar, progressbar, gauge, meter",
        "inventory, bag, backpack, satchel",
        "coin, gold, currency, money",
        "potion, elixir, flask, vial",
        "food, meal, bread, meat",
        "table, desk, bench",
        "chair, stool, seat, throne",
        "bed, cot, bunk",
        "lamp, lantern, candle, light",
        "boat, ship, raft, canoe",
        "cart, wagon, carriage",
        "bridge, walkway, pier, dock",
        "wall, rampart",
        "roof, rooftop, thatch, shingle",
        "stairs, staircase, steps, ladder",
        "footstep, footsteps, step",
        "ambience, ambient, atmosphere",
        "sky, skybox, skysphere, skydome, hdri, cubemap, skylight",
        "cloud, clouds, cloudy, overcast",
        "sun, sunlight, daylight, sunset, sunrise, dusk, dawn",
        "night, moon, moonlight, stars, starry",
        "weather, rain, storm, snowfall, drizzle",
        "dayandnight, daynight, timeofday, daycycle",
        "lever, switch, crank, handle",
        "interact, interaction, interactable, usable",
        "pickup, loot, drop",
        "hud, widget, menu, interface",
        "tooltip, hint",
        "health, hitpoints, life",
        "mana, energy, stamina",
        "minimap, compass, worldmap",
        "quest, mission, objective, task",
        "dialogue, dialog, conversation, speech",
        "craft, crafting, workbench, anvil, forge",
        "build, building, construction, placement",
        "save, savegame, load, checkpoint",
        "shore, beach, coast, sand",
        "waterfall, cascade",
        "foam, splash, spray",
        "ocean, sea, waves, tide",
        "skin, skins, skincolor",
        "hair, hairstyle, beard",
    ];

    private static readonly Lazy<Dictionary<string, string[]>> Groups = new(() =>
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> lines = BuiltInGroups;
        try
        {
            string own = Path.Combine(Path.GetDirectoryName(Settings.FilePath)!, "words.txt");
            if (File.Exists(own))
            {
                lines = lines.Concat(File.ReadLines(own).Where(l => !l.StartsWith('#')));
            }
        }
        catch (IOException)
        {
            // the built-in groups are enough
        }

        foreach (string line in lines)
        {
            string[] group = [.. line.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(w => w.ToLowerInvariant().Replace(" ", ""))];
            foreach (string w in group)
            {
                map[w] = map.TryGetValue(w, out string[]? had) ? [.. had.Union(group)] : group;
            }
        }

        return map;
    });

    /// <summary>The words a typed word stands for: itself, its singular, and the other words of its group.</summary>
    public static string[] Expand(string word)
    {
        string w = word.ToLowerInvariant();
        string one = w.Length > 4 && w.EndsWith("es", StringComparison.Ordinal) && !w.EndsWith("ses", StringComparison.Ordinal) ? w[..^1]
            : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w;
        var all = new List<string> { w };
        if (one != w)
        {
            all.Add(one);
        }

        if (Groups.Value.TryGetValue(w, out string[]? g) || Groups.Value.TryGetValue(one, out g))
        {
            all.AddRange(g);
        }

        return [.. all.Distinct()];
    }

    /// <summary>How well an asset fits the typed words: a whole word of its name scores most, a group word in its name
    /// next, then a word of its folders or pack, then a name word that starts with it ("sky" in "skyship"), then
    /// anywhere. Every typed word adds its best.</summary>
    public static int Score(Item i, string[] query, string[][] expanded)
    {
        HashSet<string> name = [.. Library.Words(i.Name)];
        // the asset's own words (its folders): the pack's store tags are on every asset of it and say nothing about this one
        bool Own(string t) => i.Tags.Contains(t) && !i.Pack.Tags.Contains(t, StringComparer.OrdinalIgnoreCase);
        int score = 0;
        for (int k = 0; k < query.Length; k++)
        {
            string w = query[k];
            string[] alts = expanded[k];
            score += name.Contains(w) || (alts.Length > 1 && name.Contains(alts[1]) && alts[1].Length == w.Length - 1) ? 6
                : name.Any(n => n.StartsWith(w, StringComparison.Ordinal)) || Own(w) ? 4
                : alts.Any(name.Contains) ? 3
                : alts.Any(Own) ? 2
                : name.Any(n => alts.Any(a => n.StartsWith(a, StringComparison.Ordinal))) ? 2
                : 1;
            // a word that names a game feature ("inventory") favours the logic sorted under it over things named like it
            if (i.Features.Any(f => f.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                score += 3;
            }
        }

        return score;
    }

    /// <summary>An asset's name without its level-of-detail or number ending, with its pack: copies of one thing
    /// ("Rock_LOD0", "Rock_LOD1", "Rock_02") share it, so a list can show them as one.</summary>
    public static string VariantKey(Item i) => i.Pack.Id + "|" + i.Kind + "|" + VariantRx().Replace(i.Name, "").ToLowerInvariant();

    [System.Text.RegularExpressions.GeneratedRegex(@"([-_ ]?(lod|var|v)?\d+[a-z]?)+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex VariantRx();

    /// <summary>True when every typed word, or a word of its group, is in <paramref name="searchText"/>. The typed word is
    /// tried first, so an exact match costs nothing extra.</summary>
    public static bool Matches(string searchText, string[][] expanded) =>
        expanded.All(alts => alts.Any(a => searchText.Contains(a, StringComparison.Ordinal)));
}
