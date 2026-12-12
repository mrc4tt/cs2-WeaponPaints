using Xunit;

namespace WeaponPaints.Tests;

public class InputHardeningTests
{
    [Fact]
    public void OversizedLengthPrefixIsInvalidNotAnException()
    {
        // 0x00, field 12 (wire 2) with length 0x7FFFFFFF, 4-byte checksum: `pos + length` wrapped negative.
        Assert.Equal(InspectParseResult.Invalid, InspectItemPreview.TryParse("0062FFFFFFFF0700000000", out _));
    }

    [Theory]
    [InlineData(float.NaN, 0.5f)]
    [InlineData(float.PositiveInfinity, 0.5f)]
    [InlineData(float.NegativeInfinity, 0.5f)]
    [InlineData(2f, 1f)]
    [InlineData(-1f, 0f)]
    [InlineData(0.25f, 0.25f)]
    public void GenFloatIsFiniteAndInRange(float input, float expected)
    {
        Assert.Equal(expected, WeaponPaints.GenFloat(input, 0f, 1f, 0.5f));
    }

    [Fact]
    public void NametagFitsColumn()
    {
        Assert.Null(WeaponSynchronization.FitNametagColumn(null));
        Assert.Null(WeaponSynchronization.FitNametagColumn(""));
        Assert.Equal("My AK", WeaponSynchronization.FitNametagColumn("My AK"));
        Assert.Equal(new string('a', 128), WeaponSynchronization.FitNametagColumn(new string('a', 160)));

        // A surrogate pair straddling the cut is dropped whole.
        var straddling = new string('a', 127) + "😀" + "tail";
        Assert.Equal(new string('a', 127), WeaponSynchronization.FitNametagColumn(straddling));
    }

    private static readonly List<List<string>> Groups = [["stickers", "sticker"], ["knife"], ["float", "wear"]];

    [Theory]
    [InlineData("css_sticker", true)] // listed itself
    [InlineData("css_stickers", true)] // alias of a listed command
    [InlineData("css_wear", true)] // listed as "!float"
    [InlineData("css_knife", false)]
    [InlineData("css_unknown", false)]
    public void VipGateCoversEveryAlias(string command, bool gated)
    {
        Assert.Equal(gated, WeaponPaints.IsVipGated(command, ["sticker", "!float"], Groups));
    }

    [Fact]
    public void VipGateMatchesCommandOutsideAnyGroup()
    {
        Assert.True(WeaponPaints.IsVipGated("css_custom", ["CSS_Custom"], Groups));
    }
}

public class SkinSearchTests
{
    private static Newtonsoft.Json.Linq.JObject Skin(string name, int paint) =>
        new() { ["paint_name"] = name, ["paint"] = paint };

    private static readonly Dictionary<string, List<Newtonsoft.Json.Linq.JObject>> Catalog = new()
    {
        ["weapon_ak47"] = [Skin("AK-47 | Default", 0), Skin("AK-47 | Redline", 282), Skin("AK-47 | Asiimov", 801)],
        ["weapon_awp"] = [Skin("AWP | Asiimov", 279), Skin("AWP | Redline", 259)],
    };

    [Fact]
    public void EveryWordMustMatchAcrossWeapons()
    {
        var all = WeaponPaints.SearchSkins(Catalog, "asiimov", 10, out var total);
        Assert.Equal(2, total);
        Assert.Equal([("weapon_ak47", 801, "AK-47 | Asiimov"), ("weapon_awp", 279, "AWP | Asiimov")], all);

        var one = WeaponPaints.SearchSkins(Catalog, "awp RED", 10, out total);
        Assert.Equal(1, total);
        Assert.Equal(259, one[0].Paint);
    }

    [Fact]
    public void DashlessWeaponNameMatchesAndDefaultIsLeftOut()
    {
        var results = WeaponPaints.SearchSkins(Catalog, "ak47", 10, out var total);
        Assert.Equal(2, total);
        Assert.DoesNotContain(results, r => r.Paint == 0);
    }

    [Fact]
    public void LimitCapsListButNotTotal()
    {
        var results = WeaponPaints.SearchSkins(Catalog, "i", 1, out var total);
        Assert.Single(results);
        Assert.True(total > 1);
        Assert.Empty(WeaponPaints.SearchSkins(Catalog, "  ", 10, out _));
    }
}
