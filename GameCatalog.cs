using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Newtonsoft.Json.Linq;

namespace WeaponPaints;

// Item catalog from the server's own game files (Config.CatalogGameFilesEnabled).
//
// csgo/pak01_dir.vpk holds scripts/items/items_game.txt (every paint kit, sticker, charm, music kit
// and agent the installed game build knows), resource/csgo_<language>.txt (their names) and one
// inventory icon per weapon + paint kit pairing. Reading those gives the plugin the items of a game
// update the moment the server is updated, with no download and no dependency on the online API.
//
// Like the online merge it is ADDITIVE: entries the installed lists don't have are appended, skins
// without a float range get the paint kit's, nothing is removed or renamed. It runs after the
// online merge, so the API's names and images win where both know an item.
//
// Everything here is pure and runs on the thread pool; the caller swaps references on the game
// thread. The pak is only parsed again when its directory file changed (see Catalog.cs).
internal static class GameCatalog
{
    internal sealed record Outcome(
        CatalogMerge.Lists Lists,
        CatalogMerge.Counts Added,
        Dictionary<(int, int), (float Min, float Max)> FloatRange,
        int FloatRangesAdded)
    {
        internal bool Changed => FloatRangesAdded > 0 || Added.Skins + Added.Gloves + Added.Stickers + Added.Keychains + Added.Agents + Added.Music > 0;
    }

    // Config.SkinsLanguage -> the game's resource/csgo_<name>.txt.
    private static readonly Dictionary<string, string> GameLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bg"] = "bulgarian", ["cs"] = "czech", ["da"] = "danish", ["de"] = "german",
        ["el"] = "greek", ["en"] = "english", ["es-ES"] = "spanish", ["es-MX"] = "latam", ["fi"] = "finnish",
        ["fr"] = "french", ["hu"] = "hungarian", ["it"] = "italian", ["ja"] = "japanese",
        ["ko"] = "koreana", ["nl"] = "dutch", ["no"] = "norwegian", ["pl"] = "polish",
        ["pt-BR"] = "brazilian", ["pt-PT"] = "portuguese", ["ro"] = "romanian", ["ru"] = "russian",
        ["sv"] = "swedish", ["th"] = "thai", ["tr"] = "turkish", ["uk"] = "ukrainian",
        ["vi"] = "vietnamese", ["zh-CN"] = "schinese", ["zh-TW"] = "tchinese",
    };

    private const string ItemsGamePath = "scripts/items/items_game.txt";
    private const string IconDirectory = "panorama/images/econ/default_generated";
    private const string IconSuffix = "_medium_png";
    private const string AgentModelPrefix = "agents/models/";
    private const string GlovePrefab = "hands_paintable";
    private const string AgentPrefab = "customplayertradable";

    // The game's defaults for a paint kit that names no wear_remap_min / wear_remap_max.
    private const float DefaultWearMin = 0.06f;
    private const float DefaultWearMax = 0.80f;

    private static readonly HashSet<string> Sections = new(StringComparer.Ordinal)
    {
        "items", "paint_kits", "sticker_kits", "keychain_definitions", "music_definitions", "client_loot_lists", "item_sets",
    };

    /// <summary>"length:ticks" of the pak directory file: changes with every game update.</summary>
    internal static string? PakStamp(string pakPath)
    {
        try
        {
            var info = new FileInfo(pakPath);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : null;
        }
        catch (Exception)
        {
            // Unreadable = unknown: the caller then reads the pak, which reports the real error.
            return null;
        }
    }

    /// <summary>Reads the pak and merges what the installed lists lack. Throws when the pak is unusable.</summary>
    internal static Outcome ReadAndMerge(
        string pakPath, string language,
        IReadOnlyDictionary<int, string> weaponClasses, IReadOnlyDictionary<string, string> weaponNames,
        CatalogMerge.Lists current, IReadOnlyDictionary<(int, int), (float Min, float Max)> currentFloatRange)
    {
        var pak = VpkArchive.Open(pakPath);
        var itemsGame = pak.Read(ItemsGamePath) ?? throw new InvalidDataException($"{ItemsGamePath} is not in {pakPath}");
        var root = KvText.Parse(itemsGame, Sections);

        var icons = new List<string>();
        foreach (var name in pak.FileNames("vtex_c", IconDirectory))
        {
            if (name.EndsWith(IconSuffix, StringComparison.Ordinal))
                icons.Add(name[..^IconSuffix.Length]);
        }

        return Merge(root, icons, needed =>
        {
            var translations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // English first: a token the chosen language lacks keeps its English text.
            AddTranslations(pak.Read("resource/csgo_english.txt"), needed, translations);
            if (GameLanguages.TryGetValue(language, out var gameLanguage) && gameLanguage != "english")
                AddTranslations(pak.Read($"resource/csgo_{gameLanguage}.txt"), needed, translations);
            return translations;
        }, weaponClasses, weaponNames, current, currentFloatRange);
    }

    private sealed record PaintKit(int Id, string Name, string? Tag, bool Legacy, float Min, float Max);

    private sealed record PaintTarget(int DefIndex, string ClassName, bool Glove, string? NameToken);

    /// <summary>
    /// The merge itself. <paramref name="icons"/> are "weapon class + _ + paint kit name" pairings;
    /// <paramref name="loadTranslations"/> is called once, and only when something new was found,
    /// with the tokens (no leading '#') whose text is needed.
    /// </summary>
    internal static Outcome Merge(
        KvNode root, IReadOnlyCollection<string> icons,
        Func<HashSet<string>, IReadOnlyDictionary<string, string>> loadTranslations,
        IReadOnlyDictionary<int, string> weaponClasses, IReadOnlyDictionary<string, string> weaponNames,
        CatalogMerge.Lists current, IReadOnlyDictionary<(int, int), (float Min, float Max)> currentFloatRange)
    {
        // --- what the game knows -------------------------------------------------------------
        var kitsByName = new Dictionary<string, PaintKit>(StringComparer.Ordinal);
        var kitsById = new Dictionary<int, PaintKit>();
        foreach (var (key, kit) in root.Sections("paint_kits"))
        {
            if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || kit.Get("name") is not { Length: > 0 } name)
                continue;
            var parsed = new PaintKit(id, name, Token(kit.Get("description_tag")), kit.Get("use_legacy_model") == "1",
                ReadFloat(kit.Get("wear_remap_min"), DefaultWearMin), ReadFloat(kit.Get("wear_remap_max"), DefaultWearMax));
            kitsByName[name] = parsed;
            kitsById[id] = parsed;
        }

        var targets = new Dictionary<string, PaintTarget>(StringComparer.Ordinal);
        var agents = new List<(int Team, string Model, string? NameToken, string DefIndex)>();
        foreach (var (key, item) in root.Sections("items"))
        {
            if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || item.Get("name") is not { Length: > 0 } className)
                continue;

            var prefab = item.Get("prefab");
            if (weaponClasses.TryGetValue(id, out var known) && known == className)
            {
                // Only weapons the plugin can give and apply; anything else would be menu noise.
                targets[className] = new PaintTarget(id, className, false, null);
            }
            else if (prefab == GlovePrefab && id is > 0 and <= ushort.MaxValue)
            {
                targets[className] = new PaintTarget(id, className, true, Token(item.Get("item_name")));
            }
            else if (prefab == AgentPrefab && item.Get("model_player") is { } model
                     && model.StartsWith(AgentModelPrefix, StringComparison.Ordinal) && model.EndsWith(".vmdl", StringComparison.Ordinal)
                     && item.Child("used_by_classes") is { } teams)
            {
                var modelKey = model[AgentModelPrefix.Length..^".vmdl".Length];
                if (teams.Get("terrorists") == "1")
                    agents.Add((2, modelKey, Token(item.Get("item_name")), key));
                if (teams.Get("counter-terrorists") == "1")
                    agents.Add((3, modelKey, Token(item.Get("item_name")), key));
            }
        }

        // The schema keeps test and unreleased gun finishes, stickers and charms; those only count
        // when a case, capsule or collection lists them ("[name]weapon_ak47", "[name]sticker",
        // "[name]keychain"). Knife and glove finishes are listed nowhere but as icons.
        var released = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, list) in root.Sections("client_loot_lists"))
            CollectPairings(list, released);
        foreach (var (_, set) in root.Sections("item_sets"))
        {
            if (set.Child("items") is { } items)
                CollectPairings(items, released);
        }

        // --- what is missing -----------------------------------------------------------------
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var skinKeys = PaintKeys(current.Skins);
        var gloveKeys = PaintKeys(current.Gloves);
        var newPaints = new List<(PaintTarget Target, PaintKit Kit)>();
        foreach (var pair in icons)
        {
            // Longest class name first, so weapon_m4a1_silencer is not read as weapon_m4a1 + "silencer_...".
            for (var split = pair.LastIndexOf('_'); split > 0; split = pair.LastIndexOf('_', split - 1))
            {
                if (!targets.TryGetValue(pair[..split], out var target) || !kitsByName.TryGetValue(pair[(split + 1)..], out var kit))
                    continue;

                var isGun = !target.Glove && target.DefIndex < 500;
                if ((!isGun || released.Contains($"[{kit.Name}]{target.ClassName}"))
                    && kit.Tag != null && (target.Glove ? gloveKeys : skinKeys).Add((target.DefIndex, kit.Id)))
                {
                    newPaints.Add((target, kit));
                    needed.Add(kit.Tag);
                    if (target.NameToken != null)
                        needed.Add(target.NameToken);
                }
                break;
            }
        }

        var newStickers = MissingById(root.Sections("sticker_kits"), current.Stickers, needed, "item_name",
            kit => !string.IsNullOrEmpty(kit.Get("sticker_material")) && released.Contains($"[{kit.Get("name")}]sticker"));
        var newKeychains = MissingById(root.Sections("keychain_definitions"), current.Keychains, needed, "loc_name",
            // A highlight charm is its tournament's charm plus a clip; on its own it is not an item.
            charm => charm.Get("highlight_reel") == null && released.Contains($"[{charm.Get("name")}]keychain"));
        var newMusic = MissingById(root.Sections("music_definitions"), current.Music, needed, "loc_name", _ => true);

        var agentModels = new HashSet<string>(current.Agents.Select(a => a["model"]?.ToString() ?? ""), StringComparer.Ordinal);
        var newAgents = agents.Where(a => a.NameToken != null && agentModels.Add(a.Model)).ToList();
        foreach (var agent in newAgents)
            needed.Add(agent.NameToken!);

        // --- float ranges (need no names) ----------------------------------------------------
        var floatRange = new Dictionary<(int, int), (float Min, float Max)>(currentFloatRange);
        var rangesAdded = 0;
        foreach (var (defIndex, paint) in skinKeys.Concat(gloveKeys))
        {
            if (paint > 0 && kitsById.TryGetValue(paint, out var kit) && kit.Max > kit.Min && floatRange.TryAdd((defIndex, paint), (kit.Min, kit.Max)))
                rangesAdded++;
        }

        // --- names, then the new entries -----------------------------------------------------
        var text = needed.Count > 0 ? loadTranslations(needed) : new Dictionary<string, string>();
        string? Text(string? token) => token != null && text.TryGetValue(token, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

        var weaponPrefix = NamePrefixes(current.Skins);
        var glovePrefix = NamePrefixes(current.Gloves);
        var addedSkins = new List<JObject>();
        var addedGloves = new List<JObject>();
        foreach (var (target, kit) in newPaints)
        {
            if (Text(kit.Tag) is not { } kitName)
                continue;

            string? owner;
            if (target.Glove)
                owner = glovePrefix.GetValueOrDefault(target.DefIndex) ?? (Text(target.NameToken) is { } glove ? "★ " + glove : null);
            else
                owner = weaponPrefix.GetValueOrDefault(target.DefIndex) ?? weaponNames.GetValueOrDefault(target.ClassName);
            if (string.IsNullOrEmpty(owner))
                continue;

            var row = new JObject
            {
                ["weapon_defindex"] = target.DefIndex,
                ["paint"] = kit.Id.ToString(CultureInfo.InvariantCulture),
                ["image"] = "",
                ["paint_name"] = $"{owner} | {kitName}",
            };
            if (target.Glove)
            {
                addedGloves.Add(row);
            }
            else
            {
                row["weapon_name"] = target.ClassName;
                row["legacy_model"] = kit.Legacy;
                addedSkins.Add(row);
            }
        }

        var stickers = Append(current.Stickers, newStickers, Text, ListPrefix(current.Stickers, "Sticker"), out var addedStickers);
        var keychains = Append(current.Keychains, newKeychains, Text, ListPrefix(current.Keychains, "Charm"), out var addedKeychains);
        var music = Append(current.Music, newMusic, Text, ListPrefix(current.Music, "Music Kit"), out var addedMusic);

        var agentList = current.Agents;
        var addedAgents = 0;
        foreach (var agent in newAgents)
        {
            if (Text(agent.NameToken) is not { } name)
                continue;
            if (addedAgents++ == 0)
                agentList = new List<JObject>(current.Agents);
            agentList.Add(new JObject { ["team"] = agent.Team, ["image"] = "", ["model"] = agent.Model, ["agent_name"] = name, ["def_index"] = agent.DefIndex });
        }

        // Copies, so the installed objects are never mutated while the game thread reads them.
        var skins = current.Skins;
        if (rangesAdded > 0 || addedSkins.Count > 0)
        {
            skins = new List<JObject>(current.Skins.Count + addedSkins.Count);
            foreach (var skin in current.Skins.Concat(addedSkins))
            {
                var key = ((int?)skin["weapon_defindex"] ?? 0, (int?)skin["paint"] ?? 0);
                if (skin["min_float"] == null && floatRange.TryGetValue(key, out var range))
                {
                    var copy = (JObject)skin.DeepClone();
                    copy["min_float"] = range.Min;
                    copy["max_float"] = range.Max;
                    skins.Add(copy);
                }
                else
                {
                    skins.Add(skin);
                }
            }
        }

        var gloves = current.Gloves;
        if (addedGloves.Count > 0)
        {
            gloves = new List<JObject>(current.Gloves);
            gloves.AddRange(addedGloves);
        }

        return new Outcome(
            new CatalogMerge.Lists(skins, gloves, stickers, keychains, agentList, music, current.Pins),
            new CatalogMerge.Counts(addedSkins.Count, addedGloves.Count, addedStickers, addedKeychains, addedAgents, addedMusic, 0),
            floatRange, rangesAdded);
    }

    private static string? Token(string? value) => value is { Length: > 1 } && value[0] == '#' ? value[1..] : null;

    private static float ReadFloat(string? value, float fallback) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed) ? parsed : fallback;

    private static void CollectPairings(KvNode node, HashSet<string> into)
    {
        foreach (var (key, _, _) in node.Items)
        {
            if (key.Length > 0 && key[0] == '[')
                into.Add(key);
        }
    }

    private static HashSet<(int, int)> PaintKeys(List<JObject> items)
    {
        var keys = new HashSet<(int, int)>();
        foreach (var item in items)
            keys.Add(((int?)item["weapon_defindex"] ?? 0, (int?)item["paint"] ?? 0));
        return keys;
    }

    // "★ Karambit" from "★ Karambit | Fade", per defindex: new entries are named like their neighbours,
    // in the catalog's own language.
    private static Dictionary<int, string> NamePrefixes(List<JObject> items)
    {
        var prefixes = new Dictionary<int, string>();
        foreach (var item in items)
        {
            var defIndex = (int?)item["weapon_defindex"] ?? 0;
            if (prefixes.ContainsKey(defIndex) || ((int?)item["paint"] ?? 0) == 0)
                continue;
            var name = item["paint_name"]?.ToString();
            var at = name?.IndexOf(" | ", StringComparison.Ordinal) ?? -1;
            if (at > 0)
                prefixes[defIndex] = name![..at].Trim();
        }
        return prefixes;
    }

    // "Sticker" from "Sticker | Shooter (Foil)": the list's own word for its kind.
    private static string ListPrefix(List<JObject> items, string fallback)
    {
        foreach (var item in items)
        {
            var name = item["name"]?.ToString();
            var at = name?.IndexOf(" | ", StringComparison.Ordinal) ?? -1;
            if (at > 0)
                return name![..at].Trim();
        }
        return fallback;
    }

    private static List<(string Id, string Token)> MissingById(
        IEnumerable<(string Key, KvNode Node)> definitions, List<JObject> current, HashSet<string> needed, string nameField, Func<KvNode, bool> include)
    {
        var known = new HashSet<string>(current.Select(e => e["id"]?.ToString() ?? ""), StringComparer.Ordinal);
        var missing = new List<(string, string)>();
        foreach (var (key, node) in definitions)
        {
            if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                continue;
            if (Token(node.Get(nameField)) is not { } token || !include(node) || !known.Add(key))
                continue;
            missing.Add((key, token));
            needed.Add(token);
        }
        return missing;
    }

    private static List<JObject> Append(List<JObject> current, List<(string Id, string Token)> missing, Func<string?, string?> text, string prefix, out int added)
    {
        added = 0;
        var list = current;
        foreach (var (id, token) in missing)
        {
            if (text(token) is not { } name)
                continue;
            if (added++ == 0)
                list = new List<JObject>(current);
            list.Add(new JObject { ["id"] = id, ["name"] = $"{prefix} | {name}", ["image"] = "" });
        }
        return list;
    }

    /// <summary>Adds the needed tokens of a resource/csgo_*.txt file ("token" "text" per line).</summary>
    internal static void AddTranslations(byte[]? file, HashSet<string> needed, Dictionary<string, string> into)
    {
        if (file == null)
            return;

        // UTF-8 in CS2; a UTF-16 file (old layout) is recognised by its byte order mark.
        var content = file.Length >= 2 && file[0] == 0xFF && file[1] == 0xFE ? Encoding.Unicode.GetString(file, 2, file.Length - 2) : Encoding.UTF8.GetString(file);
        foreach (var line in content.AsSpan().EnumerateLines())
        {
            var open = line.IndexOf('"');
            if (open < 0)
                continue;
            var rest = line[(open + 1)..];
            var close = rest.IndexOf('"');
            if (close <= 0)
                continue;
            var key = rest[..close].ToString();
            if (!needed.Contains(key))
                continue;

            rest = rest[(close + 1)..];
            var valueOpen = rest.IndexOf('"');
            if (valueOpen < 0)
                continue;
            rest = rest[(valueOpen + 1)..];

            var value = new StringBuilder();
            for (var i = 0; i < rest.Length; i++)
            {
                var c = rest[i];
                if (c == '"')
                    break;
                if (c == '\\' && i + 1 < rest.Length && rest[i + 1] is '"' or '\\')
                    c = rest[++i];
                value.Append(c);
            }
            into[key] = value.ToString();
        }
    }
}

/// <summary>A parsed KeyValues block: its entries in file order (keys may repeat).</summary>
internal sealed class KvNode
{
    internal List<(string Key, string? Value, KvNode? Child)> Items { get; } = new();

    internal string? Get(string key)
    {
        foreach (var (name, value, _) in Items)
        {
            if (value != null && name == key)
                return value;
        }
        return null;
    }

    internal KvNode? Child(string key)
    {
        foreach (var (name, _, child) in Items)
        {
            if (child != null && name == key)
                return child;
        }
        return null;
    }

    /// <summary>The entries of every block called <paramref name="key"/> (items_game repeats its sections).</summary>
    internal IEnumerable<(string Key, KvNode Node)> Sections(string key)
    {
        foreach (var (name, _, section) in Items)
        {
            if (section == null || name != key)
                continue;
            foreach (var (entry, _, node) in section.Items)
            {
                if (node != null)
                    yield return (entry, node);
            }
        }
    }
}

/// <summary>
/// KeyValues1 text ("key" "value" / "key" { ... }, // comments), read straight from UTF-8 bytes.
/// Only the top-level sections asked for are built; the rest of the file is skipped without
/// allocating, which is most of items_game.txt.
/// </summary>
internal static class KvText
{
    private const int MaxDepth = 64;

    internal static KvNode Parse(ReadOnlySpan<byte> text, IReadOnlySet<string> wantedSections)
    {
        var reader = new Reader(text);
        var root = new KvNode();
        // "items_game" { ... }: one named block; its content is the root.
        if (reader.Next(out _) != TokenKind.Text || reader.Next(out _) != TokenKind.Open)
            throw new InvalidDataException("KeyValues text does not start with a named block");

        while (true)
        {
            var kind = reader.Next(out var key);
            if (kind == TokenKind.Close)
                return root;
            if (kind == TokenKind.End)
                throw new InvalidDataException("KeyValues: block not closed");
            if (kind != TokenKind.Text)
                throw new InvalidDataException("KeyValues: key expected");

            var next = reader.Next(out var value);
            if (next == TokenKind.Text)
            {
                root.Items.Add((Encoding.UTF8.GetString(key), Encoding.UTF8.GetString(value), null));
            }
            else if (next == TokenKind.Open)
            {
                var name = Encoding.UTF8.GetString(key);
                if (wantedSections.Contains(name))
                    root.Items.Add((name, null, ReadBlock(ref reader, 1)));
                else
                    reader.SkipBlock();
            }
            else
            {
                throw new InvalidDataException("KeyValues: value expected");
            }
        }
    }

    private static KvNode ReadBlock(ref Reader reader, int depth)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException("KeyValues: nested too deep");

        var node = new KvNode();
        while (true)
        {
            var kind = reader.Next(out var key);
            if (kind == TokenKind.Close)
                return node;
            if (kind != TokenKind.Text)
                throw new InvalidDataException("KeyValues: block not closed");

            var next = reader.Next(out var value);
            if (next == TokenKind.Text)
                node.Items.Add((Unescape(key), Unescape(value), null));
            else if (next == TokenKind.Open)
                node.Items.Add((Unescape(key), null, ReadBlock(ref reader, depth + 1)));
            else
                throw new InvalidDataException("KeyValues: value expected");
        }
    }

    private static string Unescape(ReadOnlySpan<byte> raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        return text.Contains('\\') ? text.Replace("\\\"", "\"").Replace("\\\\", "\\") : text;
    }

    private enum TokenKind { Text, Open, Close, End }

    private ref struct Reader(ReadOnlySpan<byte> text)
    {
        private readonly ReadOnlySpan<byte> _text = text;
        private int _at = text.Length >= 3 && text[0] == 0xEF && text[1] == 0xBB && text[2] == 0xBF ? 3 : 0;

        internal TokenKind Next(out ReadOnlySpan<byte> token)
        {
            token = default;
            while (_at < _text.Length)
            {
                var c = _text[_at];
                if (c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    _at++;
                }
                else if (c == (byte)'/' && _at + 1 < _text.Length && _text[_at + 1] == (byte)'/')
                {
                    var end = _text[_at..].IndexOf((byte)'\n');
                    _at = end < 0 ? _text.Length : _at + end + 1;
                }
                else
                {
                    break;
                }
            }

            if (_at >= _text.Length)
                return TokenKind.End;

            switch (_text[_at])
            {
                case (byte)'{':
                    _at++;
                    return TokenKind.Open;
                case (byte)'}':
                    _at++;
                    return TokenKind.Close;
                case (byte)'"':
                {
                    var start = ++_at;
                    while (_at < _text.Length && _text[_at] != (byte)'"')
                        _at += _text[_at] == (byte)'\\' ? 2 : 1;
                    if (_at >= _text.Length)
                        throw new InvalidDataException("KeyValues: string not closed");
                    token = _text[start.._at];
                    _at++;
                    return TokenKind.Text;
                }
                default:
                {
                    var start = _at;
                    while (_at < _text.Length && _text[_at] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'{' or (byte)'}' or (byte)'"'))
                        _at++;
                    token = _text[start.._at];
                    return TokenKind.Text;
                }
            }
        }

        /// <summary>Skips to the '}' matching an already read '{'.</summary>
        internal void SkipBlock()
        {
            var depth = 1;
            while (depth > 0)
            {
                var kind = Next(out _);
                if (kind == TokenKind.Open)
                    depth++;
                else if (kind == TokenKind.Close)
                    depth--;
                else if (kind == TokenKind.End)
                    throw new InvalidDataException("KeyValues: block not closed");
            }
        }
    }
}

/// <summary>
/// Read-only Valve pak (VPK v1/v2) directory: lists file names and reads single files, from the
/// "_dir" file and the numbered archives next to it. Only what the catalog needs; no writing.
/// </summary>
internal sealed class VpkArchive
{
    private const uint Signature = 0x55AA1234;
    private const ushort EmbeddedArchive = 0x7FFF;
    private const int MaxFileBytes = 256 * 1024 * 1024;

    private readonly string _dirPath;
    private readonly byte[] _data;
    private readonly int _treeStart;
    private readonly int _treeEnd;

    private VpkArchive(string dirPath, byte[] data, int treeStart, int treeEnd)
    {
        _dirPath = dirPath;
        _data = data;
        _treeStart = treeStart;
        _treeEnd = treeEnd;
    }

    internal static VpkArchive Open(string dirPath)
    {
        var data = File.ReadAllBytes(dirPath);
        if (data.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Signature)
            throw new InvalidDataException($"{dirPath} is not a VPK directory file");

        var version = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        var treeSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8));
        var headerSize = version switch
        {
            1 => 12,
            2 => 28,
            _ => throw new InvalidDataException($"{dirPath}: unsupported VPK version {version}"),
        };
        if (treeSize > data.Length - headerSize)
            throw new InvalidDataException($"{dirPath}: VPK tree is larger than the file");

        return new VpkArchive(dirPath, data, headerSize, headerSize + (int)treeSize);
    }

    private readonly record struct Entry(ushort Archive, uint Offset, uint Length, int PreloadAt, ushort PreloadLength);

    // Walks the tree: extension -> directory -> file. Returns false to stop.
    private void Walk(Func<string, string, bool> wantDirectory, Func<string, Entry, bool> onFile)
    {
        var at = _treeStart;
        while (true)
        {
            var extension = ReadName(ref at);
            if (extension.Length == 0)
                return;
            while (true)
            {
                var directory = ReadName(ref at);
                if (directory.Length == 0)
                    break;
                var wanted = wantDirectory(Encoding.UTF8.GetString(extension), Encoding.UTF8.GetString(directory));
                while (true)
                {
                    var name = ReadName(ref at);
                    if (name.Length == 0)
                        break;
                    if (at + 18 > _treeEnd)
                        throw new InvalidDataException("VPK tree is cut off");
                    var preload = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(at + 4));
                    var entry = new Entry(
                        BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(at + 6)),
                        BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(at + 8)),
                        BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(at + 12)),
                        at + 18, preload);
                    at += 18 + preload;
                    if (at > _treeEnd)
                        throw new InvalidDataException("VPK tree is cut off");
                    if (wanted && !onFile(Encoding.UTF8.GetString(name), entry))
                        return;
                }
            }
        }
    }

    private ReadOnlySpan<byte> ReadName(ref int at)
    {
        var rest = _data.AsSpan(at, _treeEnd - at);
        var end = rest.IndexOf((byte)0);
        if (end < 0)
            throw new InvalidDataException("VPK tree is cut off");
        at += end + 1;
        return rest[..end];
    }

    /// <summary>File names (no extension) in one directory with one extension.</summary>
    internal List<string> FileNames(string extension, string directory)
    {
        var names = new List<string>();
        Walk((ext, dir) => ext == extension && dir == directory, (name, _) =>
        {
            names.Add(name);
            return true;
        });
        return names;
    }

    /// <summary>The bytes of "dir/name.ext", or null when the pak has no such file.</summary>
    internal byte[]? Read(string path)
    {
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        if (dot <= slash)
            throw new ArgumentException("path needs an extension", nameof(path));
        var directory = slash < 0 ? " " : path[..slash];
        var fileName = path[(slash + 1)..dot];
        var extension = path[(dot + 1)..];

        Entry? found = null;
        Walk((ext, dir) => ext == extension && dir == directory, (name, entry) =>
        {
            if (name != fileName)
                return true;
            found = entry;
            return false;
        });
        if (found is not { } target)
            return null;

        if (target.Length > MaxFileBytes)
            throw new InvalidDataException($"{path}: larger than {MaxFileBytes} bytes");
        var result = new byte[target.PreloadLength + (int)target.Length];
        _data.AsSpan(target.PreloadAt, target.PreloadLength).CopyTo(result);
        if (target.Length == 0)
            return result;

        var body = result.AsSpan(target.PreloadLength);
        if (target.Archive == EmbeddedArchive)
        {
            var start = (long)_treeEnd + target.Offset;
            if (start + target.Length > _data.Length)
                throw new InvalidDataException($"{path}: data is outside the pak");
            _data.AsSpan((int)start, (int)target.Length).CopyTo(body);
            return result;
        }

        // pak01_dir.vpk -> pak01_007.vpk
        const string dirSuffix = "_dir.vpk";
        if (!_dirPath.EndsWith(dirSuffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{_dirPath}: not a _dir.vpk, cannot find its archives");
        var archivePath = $"{_dirPath[..^dirSuffix.Length]}_{target.Archive:D3}.vpk";
        using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(target.Offset, SeekOrigin.Begin);
        stream.ReadExactly(body);
        return result;
    }
}
