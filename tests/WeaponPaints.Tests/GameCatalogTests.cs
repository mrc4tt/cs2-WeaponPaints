using System.Text;
using Newtonsoft.Json.Linq;
using Xunit;

namespace WeaponPaints.Tests;

public class KvTextTests
{
    private static readonly HashSet<string> Wanted = new() { "items", "paint_kits" };

    [Fact]
    public void Parses_wanted_sections_and_skips_the_rest()
    {
        const string text = """
            "items_game"
            {
                // a comment
                "skipped" { "a" { "b" "}" } "c" "d" }
                "paint_kits"
                {
                    "1" { "name" "one" "tag" "say \"hi\"" }
                }
                "items" { "7" { "name" "weapon_ak47" unquoted value } }
                "paint_kits" { "2" { "name" "two" } }
            }
            """;

        var root = KvText.Parse(Encoding.UTF8.GetBytes(text), Wanted);

        Assert.Equal(new[] { "paint_kits", "items", "paint_kits" }, root.Items.Select(i => i.Key));
        var kits = root.Sections("paint_kits").ToList();
        Assert.Equal(new[] { "1", "2" }, kits.Select(k => k.Key));
        Assert.Equal("say \"hi\"", kits[0].Node.Get("tag"));
        Assert.Equal("value", root.Sections("items").Single().Node.Get("unquoted"));
        Assert.Null(kits[1].Node.Get("tag"));
    }

    [Theory]
    [InlineData("\"a\" { \"b\" { \"c\" \"d\" }")]
    [InlineData("\"a\" { \"items\" { \"x\" \"unterminated }")]
    [InlineData("{ }")]
    public void Rejects_broken_text(string text)
    {
        Assert.Throws<InvalidDataException>(() => KvText.Parse(Encoding.UTF8.GetBytes(text), Wanted));
    }
}

public class VpkArchiveTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wp-vpk-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // A v2 pak: one file embedded in the directory file (with preload bytes), one in archive 000.
    private string WritePak()
    {
        var tree = new MemoryStream();
        var w = new BinaryWriter(tree);
        void Name(string s) { w.Write(Encoding.UTF8.GetBytes(s)); w.Write((byte)0); }
        void Entry(ushort archive, uint offset, uint length, byte[] preload)
        {
            w.Write(0u); w.Write((ushort)preload.Length); w.Write(archive); w.Write(offset); w.Write(length); w.Write((ushort)0xFFFF);
            w.Write(preload);
        }

        Name("txt");
        Name("scripts/items");
        Name("items_game"); Entry(0x7FFF, 0, 5, Encoding.UTF8.GetBytes("pre-"));
        Name("");
        Name("resource");
        Name("csgo_english"); Entry(0, 3, 4, []);
        Name("");
        Name("");
        Name("vtex_c");
        Name("icons");
        Name("weapon_ak47_cu_test_medium_png"); Entry(0, 0, 0, []);
        Name("other"); Entry(0, 0, 0, []);
        Name("");
        Name("");
        Name("");

        var path = Path.Combine(_dir, "pak01_dir.vpk");
        using (var file = new BinaryWriter(File.Create(path)))
        {
            file.Write(0x55AA1234u); file.Write(2u); file.Write((uint)tree.Length);
            file.Write(5u); file.Write(0u); file.Write(0u); file.Write(0u);
            file.Write(tree.ToArray());
            file.Write(Encoding.UTF8.GetBytes("embed"));
        }
        File.WriteAllBytes(Path.Combine(_dir, "pak01_000.vpk"), Encoding.UTF8.GetBytes("xxxDATAyyy"));
        return path;
    }

    [Fact]
    public void Reads_embedded_and_archived_files_and_lists_names()
    {
        var pak = VpkArchive.Open(WritePak());

        Assert.Equal("pre-embed", Encoding.UTF8.GetString(pak.Read("scripts/items/items_game.txt")!));
        Assert.Equal("DATA", Encoding.UTF8.GetString(pak.Read("resource/csgo_english.txt")!));
        Assert.Null(pak.Read("resource/csgo_danish.txt"));
        Assert.Equal(new[] { "weapon_ak47_cu_test_medium_png", "other" }, pak.FileNames("vtex_c", "icons"));
        Assert.Empty(pak.FileNames("vtex_c", "nowhere"));
    }

    [Fact]
    public void Rejects_a_file_that_is_not_a_pak_or_is_cut_off()
    {
        var notPak = Path.Combine(_dir, "x_dir.vpk");
        File.WriteAllBytes(notPak, new byte[64]);
        Assert.Throws<InvalidDataException>(() => VpkArchive.Open(notPak));

        var path = WritePak();
        var bytes = File.ReadAllBytes(path);
        // Tree size larger than the file.
        BitConverter.GetBytes((uint)bytes.Length).CopyTo(bytes, 8);
        File.WriteAllBytes(path, bytes);
        Assert.Throws<InvalidDataException>(() => VpkArchive.Open(path));
    }
}

public class GameCatalogMergeTests
{
    private const string ItemsGame = """
        "items_game"
        {
            "paint_kits"
            {
                "0" { "name" "default" }
                "10" { "name" "cu_old" "description_tag" "#PaintKit_old_Tag" "use_legacy_model" "1" "wear_remap_min" "0.1" "wear_remap_max" "0.7" }
                "11" { "name" "cu_new" "description_tag" "#PaintKit_new_Tag" }
                "12" { "name" "cu_unreleased" "description_tag" "#PaintKit_unreleased_Tag" }
                "13" { "name" "am_fade" "description_tag" "#PaintKit_fade_Tag" "wear_remap_max" "0.08" }
                "14" { "name" "glove_new" "description_tag" "#PaintKit_glove_Tag" }
            }
            "items"
            {
                "7" { "name" "weapon_ak47" "prefab" "weapon_ak47_prefab" }
                "60" { "name" "weapon_m4a1_silencer" }
                "16" { "name" "weapon_m4a1" }
                "507" { "name" "weapon_knife_karambit" "prefab" "melee_unusual" }
                "5030" { "name" "sporty_gloves" "prefab" "hands_paintable" "item_name" "#Gloves_Sport" }
                "4000" { "name" "agent_new" "prefab" "customplayertradable" "item_name" "#Agent_New"
                         "model_player" "agents/models/tm_new/tm_new_varianta.vmdl" "used_by_classes" { "terrorists" "1" } }
                "9999" { "name" "weapon_unknown" }
            }
            "sticker_kits"
            {
                "1" { "name" "old" "item_name" "#StickerKit_old" "sticker_material" "a/old" }
                "2" { "name" "fresh" "item_name" "#StickerKit_fresh" "sticker_material" "a/fresh" }
                "3" { "name" "unreleased" "item_name" "#StickerKit_unreleased" "sticker_material" "a/unreleased" }
                "4" { "name" "patch" "item_name" "#PatchKit_x" "patch_material" "a/patch" }
            }
            "keychain_definitions"
            {
                "5" { "name" "kc_new" "loc_name" "#keychain_kc_new" }
                "6" { "name" "kc_clip" "loc_name" "#HighlightReel_clip" "highlight_reel" "clip" }
            }
            "music_definitions" { "9" { "name" "mk" "loc_name" "#musickit_mk" } }
            "client_loot_lists"
            {
                "crate" { "[cu_new]weapon_ak47" "1" "[cu_new]weapon_m4a1_silencer" "1" "[fresh]sticker" "1" "[kc_new]keychain" "1" "[kc_clip]keychain" "1" "[patch]patch" "1" }
            }
            "item_sets" { "set_a" { "items" { "[cu_old]weapon_ak47" "1" } } }
        }
        """;

    private static readonly Dictionary<string, string> Translations = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PaintKit_new_Tag"] = "Newline", ["PaintKit_fade_Tag"] = "Fade", ["PaintKit_glove_Tag"] = "Stripes",
        ["PaintKit_unreleased_Tag"] = "Secret", ["Gloves_Sport"] = "Sport Gloves", ["Agent_New"] = "New Guy | Crew",
        ["StickerKit_fresh"] = "Fresh", ["keychain_kc_new"] = "Tiny", ["musickit_mk"] = "Band, Song",
    };

    private static readonly Dictionary<int, string> Classes = new()
    {
        [7] = "weapon_ak47", [16] = "weapon_m4a1", [60] = "weapon_m4a1_silencer", [507] = "weapon_knife_karambit",
    };

    private static readonly Dictionary<string, string> Names = new()
    {
        ["weapon_ak47"] = "AK-47", ["weapon_m4a1"] = "M4A4", ["weapon_m4a1_silencer"] = "M4A1-S", ["weapon_knife_karambit"] = "Karambit",
    };

    private static readonly string[] Icons =
    [
        "weapon_ak47_cu_old", "weapon_ak47_cu_new", "weapon_ak47_cu_unreleased", "weapon_m4a1_silencer_cu_new",
        "weapon_knife_karambit_am_fade", "sporty_gloves_glove_new", "weapon_unknown_cu_new", "weapon_ak47_no_such_kit",
    ];

    private static CatalogMerge.Lists Installed() => new(
        Skins: [JObject.Parse("""{"weapon_defindex":7,"weapon_name":"weapon_ak47","paint":"10","paint_name":"AK-47 | Old","legacy_model":true}""")],
        Gloves: [],
        Stickers: [JObject.Parse("""{"id":"1","name":"Sticker | Old","image":"x"}""")],
        Keychains: [],
        Agents: [],
        Music: [JObject.Parse("""{"id":"1","name":"Valve, CS2","image":""}"""), JObject.Parse("""{"id":"3","name":"Music Kit | A, B","image":""}""")],
        Pins: []);

    private static GameCatalog.Outcome Run(CatalogMerge.Lists lists, Action? onTranslate = null) =>
        GameCatalog.Merge(KvText.Parse(Encoding.UTF8.GetBytes(ItemsGame), new HashSet<string>
            { "items", "paint_kits", "sticker_kits", "keychain_definitions", "music_definitions", "client_loot_lists", "item_sets" }),
            Icons, needed =>
            {
                onTranslate?.Invoke();
                return Translations.Where(t => needed.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value, StringComparer.OrdinalIgnoreCase);
            }, Classes, Names, lists, new Dictionary<(int, int), (float, float)>());

    [Fact]
    public void Adds_released_guns_knives_and_gloves_only()
    {
        var installed = Installed();
        var result = Run(installed);

        var added = result.Lists.Skins.Skip(1).Select(s => $"{s["weapon_name"]}:{s["paint"]}:{s["paint_name"]}:{s["legacy_model"]}").ToList();
        Assert.Equal(new[]
        {
            "weapon_ak47:11:AK-47 | Newline:False",
            "weapon_m4a1_silencer:11:M4A1-S | Newline:False",
            "weapon_knife_karambit:13:Karambit | Fade:False",
        }, added);
        Assert.Equal("★ Sport Gloves | Stripes", result.Lists.Gloves.Single()["paint_name"]!.ToString());
        Assert.Equal(5030, (int)result.Lists.Gloves.Single()["weapon_defindex"]!);
        Assert.Equal(3, result.Added.Skins);
        Assert.Equal(1, result.Added.Gloves);
    }

    [Fact]
    public void Adds_released_stickers_charms_music_and_agents()
    {
        var result = Run(Installed());

        Assert.Equal(new[] { "1", "2" }, result.Lists.Stickers.Select(s => s["id"]!.ToString()));
        Assert.Equal("Sticker | Fresh", result.Lists.Stickers[1]["name"]!.ToString());
        Assert.Equal("Charm | Tiny", result.Lists.Keychains.Single()["name"]!.ToString());
        Assert.Equal("Music Kit | Band, Song", result.Lists.Music.Last()["name"]!.ToString());
        var agent = result.Lists.Agents.Single();
        Assert.Equal("tm_new/tm_new_varianta", agent["model"]!.ToString());
        Assert.Equal(2, (int)agent["team"]!);
        Assert.Equal("New Guy | Crew", agent["agent_name"]!.ToString());
    }

    [Fact]
    public void Fills_float_ranges_without_touching_installed_objects()
    {
        var installed = Installed();
        var result = Run(installed);

        Assert.Equal((0.1f, 0.7f), result.FloatRange[(7, 10)]);
        Assert.Equal((0.06f, 0.80f), result.FloatRange[(7, 11)]);
        Assert.Equal((0.06f, 0.08f), result.FloatRange[(507, 13)]);
        Assert.Equal(0.1f, (float)result.Lists.Skins[0]["min_float"]!);
        Assert.Null(installed.Skins[0]["min_float"]);
        Assert.Single(installed.Skins);
        Assert.Single(installed.Stickers);
    }

    [Fact]
    public void A_second_run_changes_nothing_and_reads_no_translations()
    {
        var first = Run(Installed());
        var translated = false;
        var second = GameCatalog.Merge(KvText.Parse(Encoding.UTF8.GetBytes(ItemsGame), new HashSet<string>
            { "items", "paint_kits", "sticker_kits", "keychain_definitions", "music_definitions", "client_loot_lists", "item_sets" }),
            Icons, _ => { translated = true; return Translations; }, Classes, Names, first.Lists, first.FloatRange);

        Assert.False(second.Changed);
        Assert.False(translated);
        Assert.Same(first.Lists.Skins, second.Lists.Skins);
        Assert.Same(first.Lists.Stickers, second.Lists.Stickers);
    }

    [Fact]
    public void An_item_without_a_name_is_left_out()
    {
        var result = GameCatalog.Merge(KvText.Parse(Encoding.UTF8.GetBytes(ItemsGame), new HashSet<string>
            { "items", "paint_kits", "sticker_kits", "keychain_definitions", "music_definitions", "client_loot_lists", "item_sets" }),
            Icons, _ => new Dictionary<string, string>(), Classes, Names, Installed(), new Dictionary<(int, int), (float, float)>());

        Assert.Equal(new CatalogMerge.Counts(0, 0, 0, 0, 0, 0, 0), result.Added);
        Assert.True(result.FloatRangesAdded > 0);
    }

    [Fact]
    public void AddTranslations_takes_only_needed_tokens_and_unescapes_quotes()
    {
        var file = Encoding.UTF8.GetBytes("\"lang\"\n{\n\"Tokens\"\n{\n\t\"PaintKit_a\"\t\t\"Say \\\"A\\\"\"\n\t\"Other\"\t\"x\"\n\t\"paintkit_B\" \"B\" // note\n}\n}\n");
        var into = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        GameCatalog.AddTranslations(file, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "paintkit_a", "PaintKit_B" }, into);
        GameCatalog.AddTranslations(null, new HashSet<string> { "x" }, into);

        Assert.Equal(2, into.Count);
        Assert.Equal("Say \"A\"", into["PaintKit_a"]);
        Assert.Equal("B", into["PaintKit_B"]);
    }
}
