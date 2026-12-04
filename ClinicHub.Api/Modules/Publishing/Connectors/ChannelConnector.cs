using System.Net;
using ClinicHub.Core.Media;

namespace ClinicHub.Api.Modules.Publishing.Connectors;

/// <summary>Канал для одного вызова площадки. Коннектор может обновить секрет (ВКонтакте продлевает токен) — тогда его сохранят.</summary>
public sealed class ChannelContext(ChannelKind kind, string target, ChannelSecret secret, string? link = null)
{
    public ChannelKind Kind { get; } = kind;
    public string Target { get; } = target;
    /// <summary>Ссылка на канал по последней проверке (https://t.me/… и т. п.) — для ссылок на посты.</summary>
    public string? Link { get; } = link;
    public ChannelSecret Secret { get; private set; } = secret;
    public bool SecretChanged { get; private set; }

    public void UpdateSecret(ChannelSecret secret)
    {
        Secret = secret;
        SecretChanged = true;
    }

    public string RequireToken(string platform) => string.IsNullOrWhiteSpace(Secret.Token)
        ? throw new PublishException($"{platform}: не задан токен. Откройте «Каналы» и введите его.", PublishFailure.Fatal)
        : Secret.Token.Trim();
}

public sealed record PublishPhoto(string FileName, string ContentType, byte[] Data);

/// <param name="IdempotencyKey">Один и тот же для повторов одной публикации (ВКонтакте не создаст дубль в течение часа).</param>
public sealed record PublishRequest(string Text, IReadOnlyList<PublishPhoto> Photos, string IdempotencyKey);

public sealed record PublishResult(string ExternalId, string? Url);

/// <param name="Warning">Канал доступен, но что-то помешает публиковать (бот не администратор и т. п.).</param>
public sealed record ChannelInfo(string? Title, int? Subscribers, string? Link, string? Warning = null);

public enum PublishFailure
{
    /// <summary>Временная ошибка (связь, лимит площадки): повторим сами позже.</summary>
    Retry,
    /// <summary>Сама не пройдёт (токен, права, текст): нужен человек.</summary>
    Fatal,
    /// <summary>Ответ потерян после отправки: пост мог выйти — сами не повторяем, чтобы не было дублей.</summary>
    Uncertain,
}

public sealed class PublishException(string message, PublishFailure failure, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public PublishFailure Failure { get; } = failure;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Площадка: проверить канал и опубликовать пост.</summary>
public interface IChannelConnector
{
    ChannelKind Kind { get; }
    Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct);
    Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct);
}

/// <summary>Статистика вышедшего поста. null в поле — площадка этого числа не отдаёт.</summary>
public sealed record PostStats(int? Views, int? Likes, int? Reposts, int? Comments);

/// <summary>
/// Площадка, которая отдаёт статистику постов (ADR-0019): ВКонтакте — просмотры, отметки «Нравится», репосты, комментарии;
/// MAX — просмотры. Telegram ботам статистику не отдаёт, поэтому его коннектор этот интерфейс не реализует.
/// </summary>
public interface IPostStatsSource
{
    ChannelKind Kind { get; }

    /// <summary>Ключ — номер записи на площадке (PostTarget.ExternalId). Постов, которых площадка не вернула (удалены), в ответе нет.</summary>
    Task<IReadOnlyDictionary<string, PostStats>> GetPostStatsAsync(
        ChannelContext channel, IReadOnlyList<string> externalIds, CancellationToken ct);
}

/// <summary>HttpClient для площадок. С прокси (Telegram из России) — отдельный обработчик. Клиент освобождает вызывающий.</summary>
public interface IPublishingHttp
{
    HttpClient Create(string? proxy);
}

public sealed class PublishingHttp(IHttpClientFactory factory) : IPublishingHttp
{
    /// <summary>Именованный клиент без журналов запросов: в адресе запроса Telegram стоит токен бота.</summary>
    public const string ClientName = "publishing";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(100);

    public HttpClient Create(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
            return factory.CreateClient(ClientName);

        var uri = ParseProxy(proxy);
        var webProxy = new WebProxy(new UriBuilder(uri) { UserName = "", Password = "" }.Uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            webProxy.Credentials = new NetworkCredential(
                Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        var handler = new SocketsHttpHandler
        {
            Proxy = webProxy,
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout };
    }

    /// <summary>Прокси: http://хост:порт, socks5://хост:порт, с логином — http://user:pass@хост:порт.</summary>
    public static Uri ParseProxy(string proxy)
    {
        if (!Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks5" or "socks4" or "socks4a")
            || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0)
            throw new ArgumentException("Прокси: укажите адрес вида http://хост:порт или socks5://хост:порт (с логином — socks5://логин:пароль@хост:порт).");
        return uri;
    }
}

/// <summary>Отправка запроса с понятной классификацией сетевых ошибок.</summary>
internal static class PublishingNet
{
    public const string MaxCertificateHelp =
        "Компьютер не доверяет сертификату MAX. Установите корневой сертификат Минцифры («Russian Trusted Root CA», "
        + "файл с gosuslugi.ru/crt) в «Доверенные корневые центры сертификации» этого компьютера (хранилище «Локальный компьютер») и повторите.";

    /// <param name="publishes">Запрос публикует пост: если ответ потерян после отправки, пост мог выйти (Uncertain).</param>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpRequestMessage request, string platform, bool publishes, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new PublishException(platform == "MAX"
                ? MaxCertificateHelp
                : $"{platform}: не удалось установить защищённое соединение ({ex.Message}).", PublishFailure.Fatal, inner: ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError
                                                  or HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError)
        {
            // Соединения не было — запрос точно не дошёл, повторять безопасно.
            throw new PublishException($"{platform}: нет связи с сервером площадки ({ex.Message}).", PublishFailure.Retry, inner: ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            var reason = ex is TaskCanceledException ? "нет ответа за отведённое время" : ex.Message;
            throw publishes
                ? new PublishException(
                    $"{platform}: ответ не получен ({reason}). Пост мог выйти — проверьте канал, прежде чем повторять.",
                    PublishFailure.Uncertain, inner: ex)
                : new PublishException($"{platform}: ответ не получен ({reason}).", PublishFailure.Retry, inner: ex);
        }
    }

    /// <summary>Файл для multipart: имя с расширением по типу (площадки определяют формат по нему).</summary>
    public static (ByteArrayContent Content, string FileName) File(PublishPhoto photo, int index)
    {
        var content = new ByteArrayContent(photo.Data);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
            string.IsNullOrWhiteSpace(photo.ContentType) ? "image/jpeg" : photo.ContentType);
        var ext = photo.ContentType switch
        {
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => ".jpg",
        };
        return (content, $"photo{index + 1}{ext}");
    }

    public static string Short(string? text, int max = 300)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }
}
