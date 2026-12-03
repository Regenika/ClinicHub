using System.Xml.Linq;
using ClinicHub.Core.Media;
using Xunit;

namespace ClinicHub.Api.Tests;

public class YandexPriceFeedTests
{
    [Theory]
    [InlineData("3 000 ₽", PriceKind.Exact, 3000)]
    [InlineData("от 3 000 ₽", PriceKind.From, 3000)]
    [InlineData("от 4 500 руб.", PriceKind.From, 4500)]
    [InlineData("от 1 500 до 2 500 ₽", PriceKind.From, 1500)]
    [InlineData("3000–5000 ₽", PriceKind.From, 3000)]
    [InlineData("до 5 000 ₽", PriceKind.From, 5000)]
    [InlineData("курс из 5 процедур — 20 000 ₽", PriceKind.Exact, 20000)]
    [InlineData("комплекс работ 7 000 ₽", PriceKind.Exact, 7000)]      // «работ» — не «от»
    [InlineData("1 990,50 ₽", PriceKind.Exact, 1990.50)]
    public void ParsesSitePrices(string text, PriceKind kind, double min)
    {
        var p = YandexPriceFeed.ParsePrice(text);
        Assert.Equal(kind, p.Kind);
        Assert.Equal((decimal)min, p.Min);
    }

    [Theory]
    [InlineData("по запросу", PriceKind.OnRequest)]
    [InlineData("", PriceKind.OnRequest)]
    [InlineData("Бесплатно", PriceKind.Free)]
    public void NoPrice(string text, PriceKind kind) => Assert.Equal(kind, YandexPriceFeed.ParsePrice(text).Kind);

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 1, 30, 0, TimeSpan.FromHours(3));

    private static PriceFeedResult Sample(string? baseUrl = "https://regenika.example/") => YandexPriceFeed.Build(
        new PriceFeedShop("Регеника", "ООО «Тест»", baseUrl),
        [
            new("laser-legs", "Лазерная эпиляция голеней", "Диодный лазер.\nБез боли.", "от 3 000 ₽", 40, "Лазерная эпиляция"),
            new("laser-arm", "Лазерная эпиляция подмышек", "", "1 500 ₽", 15, "лазерная эпиляция "),
            new("consult", "Консультация врача", "", "Бесплатно", 30, ""),
            new("prp", "PRP-терапия & плазма <лица>", "Текст\u0001 с управляющим символом", "по запросу", 60, ""),
            new("peel", "Пилинг", "", "2 500 ₽", 30, ""),
        ],
        Now);

    [Fact]
    public void BuildsYmlForYandexBusiness()
    {
        var feed = Sample();
        var doc = XDocument.Parse(feed.Xml);
        var root = doc.Root!;

        Assert.Equal("yml_catalog", root.Name.LocalName);
        Assert.Equal("2026-12-04 01:30", root.Attribute("date")!.Value);
        var shop = root.Element("shop")!;
        Assert.Equal("Регеника", shop.Element("name")!.Value);
        Assert.Equal("https://regenika.example", shop.Element("url")!.Value);

        // Разделы с разным регистром и пробелами — один раздел; без раздела — «Услуги».
        var categories = shop.Element("categories")!.Elements("category").ToList();
        Assert.Equal(new[] { "Лазерная эпиляция", "Услуги" }, categories.Select(c => c.Value));
        Assert.All(categories, c => Assert.Matches("^[0-9]{9}$", c.Attribute("id")!.Value));

        var offers = shop.Element("offers")!.Elements("offer").ToList();
        Assert.Equal(3, feed.Offers);
        Assert.Equal(new[] { "laser-legs", "laser-arm", "peel" }, offers.Select(o => o.Attribute("id")!.Value));

        var legs = offers[0];
        Assert.Equal("3000", legs.Element("price")!.Value);
        Assert.Equal("RUB", legs.Element("currencyId")!.Value);
        Assert.Equal("Регеника", legs.Element("vendor")!.Value);
        Assert.Equal(categories[0].Attribute("id")!.Value, legs.Element("categoryId")!.Value);
        Assert.Contains("Цена: от 3 000 ₽", legs.Element("shortDescription")!.Value);
        Assert.StartsWith("Диодный лазер.\nБез боли.", legs.Element("description")!.Value);
        Assert.Equal("https://regenika.example/zapis?service=laser-legs", legs.Element("url")!.Value);
        Assert.Equal(categories[0].Attribute("id")!.Value, offers[1].Element("categoryId")!.Value);

        // Бесплатное и «по запросу» Яндекс не публикует — их нет в фиде, админка объясняет почему.
        Assert.Equal(new[] { "consult", "prp" }, feed.Skipped.Select(s => s.Key));
    }

    [Fact]
    public void WithoutSiteAddressThereAreNoLinks()
    {
        var doc = XDocument.Parse(Sample(baseUrl: "").Xml);
        Assert.Empty(doc.Descendants("url"));
    }

    [Fact]
    public void CategoryIdIsStable() =>
        Assert.Equal(YandexPriceFeed.CategoryId("Пилинги"), YandexPriceFeed.CategoryId(" пилинги "));
}
