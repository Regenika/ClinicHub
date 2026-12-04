using System.Globalization;
using System.Text.Json;
using ClinicHub.Core.Media;

namespace ClinicHub.Api.Modules.Publishing.Connectors;

/// <summary>
/// Telegram-канал через Bot API: бот — администратор канала с правом публикации.
/// Текст без фото — sendMessage; одно фото — sendPhoto, 2–10 — sendMediaGroup (альбом). Подпись к фото — до 1024 символов,
/// длиннее — сначала фото, потом текст отдельным сообщением. Из России api.telegram.org может быть недоступен — тогда прокси.
/// </summary>
public sealed class TelegramConnector(IPublishingHttp http) : IChannelConnector
{
    public const string Platform = "Telegram";
    public const string BaseUrl = "https://api.telegram.org";

    public ChannelKind Kind => ChannelKind.Telegram;

    /// <summary>«https://t.me/regenika», «t.me/regenika», «regenika» → «@regenika»; числовой id (-100…) — как есть.</summary>
    public static string NormalizeTarget(string target)
    {
        var t = target.Trim();
        foreach (var prefix in new[] { "https://t.me/", "http://t.me/", "https://telegram.me/", "t.me/" })
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                t = "@" + t[prefix.Length..].Trim('/');
                break;
            }
        }
        if (t.Length > 0 && t[0] != '@' && !long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            t = "@" + t;
        return t;
    }

    public async Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct)
    {
        var token = channel.RequireToken(Platform);
        var chatId = NormalizeTarget(channel.Target);
        using var client = http.Create(channel.Secret.Proxy);

        var me = await CallAsync(client, token, "getMe", Form(), publishes: false, ct);
        var botId = me.GetProperty("id").GetInt64();
        var chat = await CallAsync(client, token, "getChat", Form(("chat_id", chatId)), publishes: false, ct);
        var title = chat.TryGetProperty("title", out var t) ? t.GetString() : null;
        var username = chat.TryGetProperty("username", out var u) ? u.GetString() : null;
        var isChannel = chat.TryGetProperty("type", out var type) && type.GetString() == "channel";

        int? members = null;
        try
        {
            var count = await CallAsync(client, token, "getChatMemberCount", Form(("chat_id", chatId)), publishes: false, ct);
            members = count.TryGetInt32(out var n) ? n : null;
        }
        catch (PublishException) { /* число подписчиков — не главное */ }

        string? warning = null;
        var member = await CallAsync(client, token, "getChatMember",
            Form(("chat_id", chatId), ("user_id", botId.ToString(CultureInfo.InvariantCulture))), publishes: false, ct);
        var status = member.TryGetProperty("status", out var s) ? s.GetString() : null;
        if (status is not ("administrator" or "creator"))
            warning = "Бот не администратор канала: добавьте его в администраторы с правом «Публикация сообщений».";
        else if (isChannel && status == "administrator"
                 && member.TryGetProperty("can_post_messages", out var canPost) && canPost.ValueKind == JsonValueKind.False)
            warning = "У бота нет права «Публикация сообщений» в канале — включите его в настройках администраторов.";

        return new ChannelInfo(title, members, string.IsNullOrEmpty(username) ? null : $"https://t.me/{username}", warning);
    }

    public async Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct)
    {
        var token = channel.RequireToken(Platform);
        var chatId = NormalizeTarget(channel.Target);
        var text = request.Text.Trim();
        var photos = request.Photos;
        using var client = http.Create(channel.Secret.Proxy);

        long firstId;
        if (photos.Count == 0)
        {
            var message = await CallAsync(client, token, "sendMessage", Form(("chat_id", chatId), ("text", text)), publishes: true, ct);
            firstId = message.GetProperty("message_id").GetInt64();
        }
        else
        {
            var caption = text.Length <= PublishingRules.TelegramCaptionLimit ? text : "";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");
            if (photos.Count == 1)
            {
                if (caption.Length > 0)
                    form.Add(new StringContent(caption), "caption");
                var (content, name) = PublishingNet.File(photos[0], 0);
                form.Add(content, "photo", name);
                var message = await CallAsync(client, token, "sendPhoto", form, publishes: true, ct);
                firstId = message.GetProperty("message_id").GetInt64();
            }
            else
            {
                var media = new List<Dictionary<string, string>>();
                for (var i = 0; i < photos.Count; i++)
                {
                    var item = new Dictionary<string, string> { ["type"] = "photo", ["media"] = $"attach://p{i}" };
                    if (i == 0 && caption.Length > 0)
                        item["caption"] = caption;
                    media.Add(item);
                    var (content, name) = PublishingNet.File(photos[i], i);
                    form.Add(content, $"p{i}", name);
                }
                form.Add(new StringContent(JsonSerializer.Serialize(media)), "media");
                var messages = await CallAsync(client, token, "sendMediaGroup", form, publishes: true, ct);
                firstId = messages[0].GetProperty("message_id").GetInt64();
            }

            if (caption.Length == 0 && text.Length > 0)
            {
                try
                {
                    await CallAsync(client, token, "sendMessage", Form(("chat_id", chatId), ("text", text)), publishes: true, ct);
                }
                catch (PublishException ex)
                {
                    throw new PublishException(
                        $"Фото вышли, а текст — нет ({ex.Message}). Допишите текст в канале вручную; «Повторить» отправит фото ещё раз.",
                        PublishFailure.Uncertain, inner: ex);
                }
            }
        }

        var id = firstId.ToString(CultureInfo.InvariantCulture);
        return new PublishResult(id, PostUrl(channel, chatId, id));
    }

    /// <summary>Публичный канал — t.me/имя/номер; закрытый (-100…) — t.me/c/…/номер (откроется у подписчиков).</summary>
    public static string? PostUrl(ChannelContext channel, string chatId, string messageId)
    {
        if (channel.Link is { } link && link.StartsWith("https://t.me/", StringComparison.OrdinalIgnoreCase))
            return $"{link.TrimEnd('/')}/{messageId}";
        if (chatId.StartsWith('@'))
            return $"https://t.me/{chatId[1..]}/{messageId}";
        if (chatId.StartsWith("-100", StringComparison.Ordinal))
            return $"https://t.me/c/{chatId[4..]}/{messageId}";
        return null;
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] values) =>
        new(values.Select(v => new KeyValuePair<string, string>(v.Key, v.Value)));

    private static async Task<JsonElement> CallAsync(
        HttpClient client, string token, string method, HttpContent content, bool publishes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/bot{token}/{method}") { Content = content };
        using var response = await PublishingNet.SendAsync(client, request, Platform, publishes, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(body);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            var code = (int)response.StatusCode;
            throw new PublishException($"Telegram ответил не по протоколу (HTTP {code}).", code >= 500 ? PublishFailure.Retry : PublishFailure.Fatal);
        }

        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && root.TryGetProperty("result", out var result))
            return result;

        var errorCode = root.TryGetProperty("error_code", out var c) && c.TryGetInt32(out var ec) ? ec : (int)response.StatusCode;
        var description = root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
        TimeSpan? retryAfter = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var ra)
                               && ra.TryGetInt32(out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;
        throw Map(errorCode, PublishingNet.Short(description), retryAfter);
    }

    internal static PublishException Map(int code, string description, TimeSpan? retryAfter) => code switch
    {
        429 => new PublishException(
            $"Telegram просит сделать паузу{(retryAfter is { } r ? $" на {r.TotalSeconds:0} с" : "")}: слишком много сообщений подряд.",
            PublishFailure.Retry, retryAfter ?? TimeSpan.FromMinutes(1)),
        401 or 404 => new PublishException("Telegram не принял токен бота. Проверьте токен (его выдаёт @BotFather).", PublishFailure.Fatal),
        403 => new PublishException(
            $"Бот не может писать в канал: добавьте его администратором с правом «Публикация сообщений» ({description}).", PublishFailure.Fatal),
        400 when description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) => new PublishException(
            "Telegram: канал не найден. Проверьте @адрес канала и что бот добавлен в него администратором.", PublishFailure.Fatal),
        400 => new PublishException($"Telegram отклонил сообщение: {description}", PublishFailure.Fatal),
        >= 500 => new PublishException($"Сбой на стороне Telegram ({code}): {description}", PublishFailure.Retry),
        _ => new PublishException($"Telegram: ошибка {code}: {description}", PublishFailure.Fatal),
    };
}
