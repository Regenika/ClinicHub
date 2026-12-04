using System.Text;
using ClinicHub.Core.Media;
using ClinicHub.Web.Booking;

namespace ClinicHub.Web.Site;

/// <summary>
/// Прайс-лист для Яндекс Бизнеса (Карты и Поиск), ADR-0017. Строится из «Услуг и цен» сайта при каждом запросе:
/// ссылку один раз вставляют в Яндекс Бизнесе, и цены в карточке обновляются вслед за сайтом.
/// Пока сайт не открыт в интернет, тот же файл скачивают в админке и загружают вручную.
/// </summary>
public sealed class PriceFeedBuilder(ISiteCatalog catalog, SiteStore store, TimeProvider clock)
{
    public async Task<PriceFeedResult> BuildAsync()
    {
        var clinic = await store.GetClinicAsync();
        var services = catalog.Services.Select(s => new PriceFeedService(s.Id, s.Name, s.Text, s.Price, s.DurationMinutes, s.Section));
        var now = ClinicTime.ToLocal(clock.GetUtcNow());
        return YandexPriceFeed.Build(new PriceFeedShop(clinic.Name, clinic.LegalName, clinic.BaseUrl), services, now);
    }
}

public static class PriceFeedEndpoints
{
    public static IEndpointRouteBuilder MapPriceFeedEndpoints(this IEndpointRouteBuilder app)
    {
        // Открыт без входа: это публичный прайс, его забирает робот Яндекса. ?download=1 — скачать файлом из админки.
        app.MapGet(YandexPriceFeed.Path, async (HttpContext http, PriceFeedBuilder builder) =>
        {
            var feed = await builder.BuildAsync();
            if (http.Request.Query.ContainsKey("download"))
                http.Response.Headers.ContentDisposition = "attachment; filename=\"yandex-prices.yml\"";
            http.Response.Headers.CacheControl = "no-cache";
            return Results.Text(feed.Xml, "application/xml; charset=utf-8", Encoding.UTF8);
        });
        return app;
    }
}
