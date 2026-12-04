using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ClinicHub.Core.Media;

/// <summary>Как читается текстовая цена с сайта («от 3 000 ₽», «по запросу»…).</summary>
public enum PriceKind
{
    /// <summary>Одно число: «3 000 ₽».</summary>
    Exact,
    /// <summary>«от 3 000 ₽», диапазон или несколько цен — в фид идёт наименьшая.</summary>
    From,
    /// <summary>Чисел нет («по запросу», «индивидуально»).</summary>
    OnRequest,
    /// <summary>«бесплатно».</summary>
    Free,
}

public readonly record struct ParsedPrice(PriceKind Kind, decimal? Min, decimal? Max);

/// <summary>Услуга сайта для фида: то, что видно на сайте в «Услугах и ценах».</summary>
public sealed record PriceFeedService(string Key, string Name, string Text, string Price, int DurationMinutes, string Section);

/// <summary>Магазин в терминах YML — клиника.</summary>
public sealed record PriceFeedShop(string Name, string Company, string? BaseUrl);

/// <summary>Услуга, которая не попала в фид, и почему (для админки).</summary>
public sealed record PriceFeedSkip(string Key, string Name, string Reason);

public sealed record PriceFeedResult(string Xml, int Offers, IReadOnlyList<PriceFeedSkip> Skipped, IReadOnlyList<string> Sections);

/// <summary>
/// Прайс-лист для карточки организации в Яндекс Бизнесе (Карты и Поиск) в формате YML (ADR-0017).
/// Требования Яндекса: у позиции одна точная цена (диапазонов и «от» нет), позиции без цены или с ценой 0
/// не публикуются, категория и производитель обязательны. Поэтому: «от N» и диапазоны идут наименьшей ценой,
/// а исходный текст цены с сайта — в коротком описании; «по запросу» и «бесплатно» в фид не попадают.
/// </summary>
public static partial class YandexPriceFeed
{
    public const string Path = "/feeds/yandex-prices.yml";
    public const string DefaultSection = "Услуги";

    private const int MaxName = 250, MaxDescription = 3000, MaxShort = 250, MaxUrl = 512;

    /// <summary>Цены меньше этого считаем не ценой, а количеством («курс из 5 процедур»).</summary>
    private const decimal MinPrice = 50;

    // «3 000», «3 000,50», «15000», «1.500»? — нет: точка и запятая только для копеек (1–2 знака).
    [GeneratedRegex(@"\d{1,3}(?: \d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    public static ParsedPrice ParsePrice(string? text)
    {
        var t = Normalize(text).ToLowerInvariant();
        if (t.Length == 0)
            return new(PriceKind.OnRequest, null, null);
        if (t.Contains("бесплатн"))
            return new(PriceKind.Free, 0, 0);

        var numbers = Number().Matches(t)
            .Select(m => decimal.TryParse(m.Value.Replace(" ", "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0)
            .Where(v => v >= MinPrice)
            .ToList();
        if (numbers.Count == 0)
            return new(PriceKind.OnRequest, null, null);

        var min = numbers.Min();
        var max = numbers.Max();
        // «от», «до», несколько чисел — цена не точная: в фид идёт наименьшая, исходный текст — в описание.
        var notExact = numbers.Count > 1 || Word("от").IsMatch(t) || Word("до").IsMatch(t);
        return new(notExact ? PriceKind.From : PriceKind.Exact, min, max);
    }

    /// <summary>Отдельное слово (не часть «работ», «подбор»).</summary>
    private static Regex Word(string word) => new($@"(?<![\p{{L}}]){word}(?![\p{{L}}])", RegexOptions.CultureInvariant);

    public static PriceFeedResult Build(PriceFeedShop shop, IEnumerable<PriceFeedService> services, DateTimeOffset nowMoscow)
    {
        var baseUrl = AbsoluteBase(shop.BaseUrl);
        var vendor = Cut(Clean(shop.Name), 100);
        if (vendor.Length == 0)
            vendor = "Клиника";

        var skipped = new List<PriceFeedSkip>();
        var categories = new List<(long Id, string Name)>();
        var offers = new List<XElement>();
        foreach (var s in services)
        {
            var price = ParsePrice(s.Price);
            if (price.Kind == PriceKind.Free)
            {
                skipped.Add(new(s.Key, s.Name, "бесплатно — Яндекс не публикует позиции с ценой 0"));
                continue;
            }
            if (price.Kind == PriceKind.OnRequest || price.Min is not { } amount)
            {
                skipped.Add(new(s.Key, s.Name, $"нет цены числом («{Clean(s.Price)}») — Яндекс не публикует позиции без цены"));
                continue;
            }

            var section = Cut(Clean(s.Section), 100);
            if (section.Length == 0)
                section = DefaultSection;
            var categoryId = CategoryId(section);
            if (categories.All(c => c.Id != categoryId))
                categories.Add((categoryId, section));

            var priceText = Clean(s.Price);
            var duration = s.DurationMinutes > 0 ? $"Длительность — около {s.DurationMinutes} мин." : "";
            var shortText = price.Kind == PriceKind.Exact
                ? duration
                : $"Цена: {priceText}. Точная стоимость — после консультации. {duration}";
            var description = string.Join("\n\n", new[] { Clean(s.Text, keepNewLines: true), shortText.Trim() }.Where(x => x.Length > 0));

            var offer = new XElement("offer",
                new XAttribute("id", s.Key),
                new XAttribute("available", "true"),
                new XElement("name", Cut(Clean(s.Name), MaxName)),
                new XElement("vendor", vendor),
                new XElement("price", amount.ToString(amount == decimal.Truncate(amount) ? "0" : "0.00", CultureInfo.InvariantCulture)),
                new XElement("currencyId", "RUB"),
                new XElement("categoryId", categoryId.ToString(CultureInfo.InvariantCulture)));
            if (description.Length > 0)
                offer.Add(new XElement("description", Cut(description, MaxDescription)));
            if (shortText.Trim().Length > 0)
                offer.Add(new XElement("shortDescription", Cut(shortText.Trim(), MaxShort)));
            if (baseUrl is not null)
            {
                var url = $"{baseUrl}/zapis?service={Uri.EscapeDataString(s.Key)}";
                if (url.Length <= MaxUrl)
                    offer.Add(new XElement("url", url));
            }
            offers.Add(offer);
        }

        var shopElement = new XElement("shop",
            new XElement("name", vendor),
            new XElement("company", Cut(Clean(shop.Company), 200) is { Length: > 0 } company ? company : vendor));
        if (baseUrl is not null)
            shopElement.Add(new XElement("url", baseUrl));
        shopElement.Add(
            new XElement("currencies", new XElement("currency", new XAttribute("id", "RUB"), new XAttribute("rate", "1"))),
            new XElement("categories", categories.Select(c =>
                new XElement("category", new XAttribute("id", c.Id.ToString(CultureInfo.InvariantCulture)), c.Name))),
            new XElement("offers", offers));

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement("yml_catalog", new XAttribute("date", nowMoscow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)), shopElement));

        var sb = new StringBuilder();
        using (var writer = XmlWriter.Create(new Utf8StringWriter(sb), new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) }))
            doc.Save(writer);
        return new PriceFeedResult(sb.ToString(), offers.Count, skipped, categories.Select(c => c.Name).ToList());
    }

    /// <summary>Постоянный номер раздела (Яндекс требует целое до 18 цифр): от названия, а не от порядка — чтобы не «прыгал».</summary>
    public static long CategoryId(string section)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(section.Trim().ToLowerInvariant()));
        return (long)(BitConverter.ToUInt64(hash, 0) % 900_000_000UL) + 100_000_000L;
    }

    /// <summary>Адрес сайта для ссылок: только абсолютный http(s) без завершающего «/»; иначе ссылок в фиде нет.</summary>
    private static string? AbsoluteBase(string? baseUrl) =>
        Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;

    private static string Normalize(string? text) =>
        (text ?? "").Replace(' ', ' ').Replace(' ', ' ').Replace(' ', ' ').Trim();

    /// <summary>Без управляющих символов (в YML запрещены коды 0–31, кроме табуляции и переводов строки) и лишних пробелов.</summary>
    private static string Clean(string? text, bool keepNewLines = false)
    {
        var sb = new StringBuilder();
        foreach (var c in Normalize(text))
        {
            if (c is '\n' or '\r')
                sb.Append(keepNewLines ? c : ' ');
            else if (c == '\t' || !char.IsControl(c))
                sb.Append(c);
        }
        var s = sb.ToString().Replace("\r\n", "\n");
        return keepNewLines
            ? string.Join("\n", s.Split('\n').Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries)))).Trim()
            : string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";

    private sealed class Utf8StringWriter(StringBuilder sb) : StringWriter(sb, CultureInfo.InvariantCulture)
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }
}
