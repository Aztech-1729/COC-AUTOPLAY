using CocAutoplay.App.Services;
using Xunit;

namespace CocAutoplay.Tests;

public sealed class RewardsServiceTests
{
    [Theory]
    [InlineData("voucher", "https://link.clashofclans.com/en/?action=voucher&code=cf429ed9-9889-44cd-a8bc-ebdc74ad6abd", true)]
    [InlineData("voucher", "https://link.clashofclans.com/?action=voucher&code=11111111-2222-3333-4444-555555555555", true)]
    [InlineData("voucher", "https://evil.example/?action=voucher&code=11111111-2222-3333-4444-555555555555", false)]
    [InlineData("voucher", "http://link.clashofclans.com/?action=voucher&code=11111111-2222-3333-4444-555555555555", false)]
    [InlineData("store_gift", "https://store.supercell.com/clashofclans/product/free-gift-/456cbf2f", true)]
    [InlineData("store_gift", "https://store.supercell.com.evil/clashofclans/product/free-gift-/456cbf2f", false)]
    [InlineData("voucher", "https://link.clashofclans.com/?action=voucher&code=11111111-2222-3333-4444-555555555555\n", false)]
    [InlineData("store_gift", "https://store.supercell.com/clashofclans/product/free-gift-/456cbf2f\n", false)]
    [InlineData("voucher", "", false)]
    [InlineData("voucher", null, false)]
    [InlineData("store_gift", "https://store.supercell.com/clashofclans/product/café/456cbf2f", false)]
    [InlineData("other", "https://store.supercell.com/clashofclans/product/free-gift-/456cbf2f", false)]
    public void IsSafeUrl_EnforcesStrictSupercellAllowlist(string kind, string? url, bool expected)
    {
        Assert.Equal(expected, RewardsService.IsSafeUrl(kind, url));
    }

    [Fact]
    public void ClassifyAllIcons_ParsesSingleAndBundledRewards()
    {
        Assert.Equal(["gold"], RewardsService.ClassifyAllIcons("x200000 Gold"));
        Assert.Equal(["builder_bite"], RewardsService.ClassifyAllIcons("CLASHMAS 1x Builder Bite"));
        Assert.Equal(["book_of_heroes", "glowy_ore"], RewardsService.ClassifyAllIcons("Book of Heroes + 50 Glowy Ore"));
        Assert.Equal(["gift"], RewardsService.ClassifyAllIcons("Mystery Event Drop"));
        Assert.Equal(["gift"], RewardsService.ClassifyAllIcons(null));
        Assert.Equal(["gift"], RewardsService.ClassifyAllIcons("   "));
        Assert.Equal("gift", RewardsService.ClassifyIcon(null));
    }

    [Fact]
    public void ParseJsonWithMeta_FiltersExpiredUnsafeAndDuplicates()
    {
        const string json = """
            {
              "updated": "2026-12-31T08:37:01Z",
              "data": [
                {
                  "kind": "store_gift",
                  "url": "https://store.supercell.com/clashofclans/product/free-gift-/456cbf2f",
                  "label": "x200000 Gold",
                  "official": false,
                  "posted": "2026-12-31",
                  "expires": "2027-01-01",
                  "status": "active",
                  "source_count": 2,
                  "sources": [{"name": "fan-sites"}]
                },
                {
                  "kind": "store_gift",
                  "url": "https://store.supercell.com/clashofclans/product/free-gift-/456cbf2f",
                  "label": "Duplicate Gold",
                  "expires": "2027-01-01"
                },
                {
                  "kind": "voucher",
                  "url": "https://evil.example/?action=voucher&code=11111111-2222-3333-4444-555555555555",
                  "label": "Evil"
                },
                {
                  "kind": "voucher",
                  "url": "https://link.clashofclans.com/en/?action=voucher&code=cf429ed9-9889-44cd-a8bc-ebdc74ad6abd",
                  "label": "Expired Bite",
                  "expires": "2026-12-01"
                },
                {
                  "kind": "voucher",
                  "url": "https://link.clashofclans.com/en/?action=voucher&code=22222222-3333-4444-5555-666666666666",
                  "label": "Book of Heroes + 50 Glowy Ore",
                  "official": true,
                  "posted": "2026-12-30",
                  "expires": "",
                  "status": "listed",
                  "source_count": 1
                }
              ]
            }
            """;

        var (items, updated) = RewardsService.ParseJsonWithMeta(json, new DateOnly(2026, 12, 31));
        Assert.Equal("2026-12-31T08:37:01Z", updated);
        Assert.Equal(2, items.Count);
        Assert.Equal("gold", items[0].IconName);
        Assert.Equal(2, items[0].SourceCount);
        Assert.Contains("2 sources", items[0].MetaLine);
        Assert.Equal("book_of_heroes", items[1].IconName);
        Assert.True(items[1].IsOfficial);
        Assert.Contains("OFFICIAL", items[1].MetaLine);
    }
}
