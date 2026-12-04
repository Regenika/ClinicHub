using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClinicHub.Core.Media;

namespace ClinicHub.Api.Modules.Publishing.Connectors;

/// <summary>
/// Канал MAX через Bot API (platform-api2.max.ru, токен в заголовке Authorization). Бот — администратор канала;
/// публиковать ботов в MAX могут только верифицированные юрлица РФ. Сертификат сервера выдан Минцифры —
/// корневой сертификат должен быть установлен на компьютере (иначе — понятная ошибка с инструкцией).
/// Фото: POST /uploads?type=image → загрузка файла (поле data) → токены в payload.photos → POST /messages.
/// Сразу после загрузки MAX ещё обрабатывает файл и отвечает attachment.not.ready — ждём и повторяем.
/// </summary>
public sealed class MaxConnector(IPublishingHttp http, TimeProvider time) : IChannelConnector, IPostStatsSource
{
    public const string Platform = "MAX";
    public const string BaseUrl = "https://platform-api2.max.ru";

    public ChannelKind Kind => ChannelKind.Max;

    /// <summary>Паузы перед повторами, пока MAX обрабатывает загруженные фото.</summary>
    public TimeSpan[] NotReadyDelays { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15)];

    private TimeProvider Time { get; } = time;

    public async Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct)
    {
        var token = channel.RequireToken(Platform);
        var chatId = ChatId(channel.Target).ToString(CultureInfo.InvariantCulture);
        using var client = http.Create(null);
        await CallAsync(client, token, HttpMethod.Get, "/me", null, publishes: false, ct);
        var chat = await CallAsync(client, token, HttpMethod.Get, $"/chats/{chatId}", null, publishes: false, ct);

        var title = chat.TryGetProperty("title", out var t) ? t.GetString() : null;
        int? members = chat.TryGetProperty("participants_count", out var pc) && pc.TryGetInt32(out var n) ? n : null;
        var link = chat.TryGetProperty("link", out var l) ? l.GetString() : null;
        var status = chat.TryGetProperty("status", out var s) ? s.GetString() : null;
        string? warning = status is null or "active" ? null : $"Бот больше не участник канала (статус «{status}»): добавьте его снова администратором.";
        return new ChannelInfo(title, members, string.IsNullOrEmpty(link) ? null : link, warning);
    }

    public async Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct)
    {
        var token = channel.RequireToken(Platform);
        var chatId = ChatId(channel.Target).ToString(CultureInfo.InvariantCulture);
        using var client = http.Create(null);

        var attachments = new JsonArray();
        for (var i = 0; i < request.Photos.Count; i++)
            attachments.Add(await UploadImageAsync(client, token, request.Photos[i], i, ct));

        var body = new JsonObject();
        if (request.Text.Trim().Length > 0)
            body["text"] = request.Text.Trim();
        if (attachments.Count > 0)
            body["attachments"] = attachments;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var sent = await CallAsync(client, token, HttpMethod.Post, $"/messages?chat_id={chatId}", body.ToJsonString(), publishes: true, ct);
                if (sent.ValueKind != JsonValueKind.Object)
                    return new PublishResult("", null);
                var message = sent.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object ? m : sent;
                var mid = message.TryGetProperty("body", out var b) && b.TryGetProperty("mid", out var midEl) ? midEl.GetString() : null;
                var url = message.TryGetProperty("url", out var u) ? u.GetString() : null;
                return new PublishResult(mid ?? "", string.IsNullOrEmpty(url) ? null : url);
            }
            catch (NotReadyException) when (attempt < NotReadyDelays.Length)
            {
                await Task.Delay(NotReadyDelays[attempt], Time, ct);
            }
            catch (NotReadyException)
            {
                throw new PublishException("MAX долго обрабатывает фото. Повторим позже.", PublishFailure.Retry, TimeSpan.FromMinutes(2));
            }
        }
    }

    /// <summary>
    /// Просмотры постов канала: GET /messages/{mid} → stat.views (MAX отдаёт их только для постов в каналах).
    /// Отметок и комментариев Bot API не отдаёт. Пост, который MAX не вернул (удалён), пропускается.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PostStats>> GetPostStatsAsync(
        ChannelContext channel, IReadOnlyList<string> externalIds, CancellationToken ct)
    {
        var token = channel.RequireToken(Platform);
        var result = new Dictionary<string, PostStats>();
        using var client = http.Create(null);
        foreach (var mid in externalIds.Where(id => id.Length > 0).Distinct())
        {
            JsonElement message;
            try
            {
                message = await CallAsync(client, token, HttpMethod.Get, "/messages/" + Uri.EscapeDataString(mid), null, publishes: false, ct);
            }
            catch (PublishException ex) when (ex.Failure == PublishFailure.Fatal)
            {
                continue; // поста больше нет или он недоступен боту; неверный токен покажет проверка канала
            }
            if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("stat", out var stat)
                && stat.ValueKind == JsonValueKind.Object && stat.TryGetProperty("views", out var views) && views.TryGetInt32(out var n))
                result[mid] = new PostStats(n, null, null, null);
        }
        return result;
    }

    /// <summary>Каналы и чаты, куда бота недавно добавили (событие bot_added) — чтобы не искать id канала вручную.</summary>
    public async Task<List<(long ChatId, string? Title, bool IsChannel)>> FindChatsAsync(string token, CancellationToken ct)
    {
        using var client = http.Create(null);
        var updates = await CallAsync(client, token.Trim(), HttpMethod.Get, "/updates?types=bot_added&timeout=0&limit=100", null, publishes: false, ct);
        var found = new List<(long, string?, bool)>();
        if (!updates.TryGetProperty("updates", out var list) || list.ValueKind != JsonValueKind.Array)
            return found;
        foreach (var update in list.EnumerateArray())
        {
            if (!update.TryGetProperty("chat_id", out var idEl) || !idEl.TryGetInt64(out var id) || found.Any(f => f.Item1 == id))
                continue;
            var isChannel = update.TryGetProperty("is_channel", out var ic) && ic.ValueKind == JsonValueKind.True;
            string? title = null;
            try
            {
                var chat = await CallAsync(client, token.Trim(), HttpMethod.Get,
                    "/chats/" + id.ToString(CultureInfo.InvariantCulture), null, publishes: false, ct);
                title = chat.TryGetProperty("title", out var t) ? t.GetString() : null;
            }
            catch (PublishException) { /* название — не главное */ }
            found.Add((id, title, isChannel));
        }
        return found;
    }

    public static long ChatId(string target) =>
        long.TryParse(target.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new PublishException(
                "MAX: укажите числовой id канала (например -71234567890). Его покажет кнопка «Найти канал» после добавления бота в канал.",
                PublishFailure.Fatal);

    private async Task<JsonNode> UploadImageAsync(HttpClient client, string token, PublishPhoto photo, int index, CancellationToken ct)
    {
        var slot = await CallAsync(client, token, HttpMethod.Post, "/uploads?type=image", null, publishes: false, ct);
        var uploadUrl = slot.TryGetProperty("url", out var u) ? u.GetString() : null;
        if (string.IsNullOrEmpty(uploadUrl))
            throw new PublishException("MAX не дал адрес для загрузки фото.", PublishFailure.Retry);

        using var form = new MultipartFormDataContent();
        var (content, name) = PublishingNet.File(photo, index);
        form.Add(content, "data", name);
        using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = form };
        request.Headers.TryAddWithoutValidation("Authorization", token);
        using var response = await PublishingNet.SendAsync(client, request, Platform, publishes: false, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new PublishException($"MAX не принял фото №{index + 1} (HTTP {(int)response.StatusCode}): {PublishingNet.Short(text, 150)}",
                (int)response.StatusCode >= 500 ? PublishFailure.Retry : PublishFailure.Fatal);

        JsonNode? uploaded = null;
        try { uploaded = JsonNode.Parse(text); } catch (JsonException) { /* бывает пустой ответ — тогда токен из POST /uploads */ }

        // Официально для изображений приходит карта токенов photos; запасные варианты — token из ответа загрузки или из /uploads.
        JsonObject payload;
        if (uploaded?["photos"] is JsonObject photos && photos.Count > 0)
            payload = new JsonObject { ["photos"] = photos.DeepClone() };
        else if (uploaded?["token"] is JsonValue tokenValue && tokenValue.TryGetValue<string>(out var uploadedToken) && uploadedToken.Length > 0)
            payload = new JsonObject { ["token"] = uploadedToken };
        else if (slot.TryGetProperty("token", out var slotToken) && slotToken.GetString() is { Length: > 0 } st)
            payload = new JsonObject { ["token"] = st };
        else
            throw new PublishException($"MAX не вернул токен загруженного фото №{index + 1}.", PublishFailure.Retry);

        return new JsonObject { ["type"] = "image", ["payload"] = payload };
    }

    private sealed class NotReadyException() : Exception("attachment.not.ready");

    private static async Task<JsonElement> CallAsync(
        HttpClient client, string token, HttpMethod method, string path, string? json, bool publishes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.TryAddWithoutValidation("Authorization", token);
        if (json is not null)
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await PublishingNet.SendAsync(client, request, Platform, publishes, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        JsonElement root = default;
        var parsed = false;
        if (body.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                root = doc.RootElement.Clone();
                parsed = true;
            }
            catch (JsonException) { }
        }

        var isObject = parsed && root.ValueKind == JsonValueKind.Object;
        var failedOk = isObject && root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False;
        if (response.IsSuccessStatusCode && !failedOk)
            return parsed ? root : default;

        // Ошибка: { "code": "...", "message": "..." }. У успешного ответа «message» — объект сообщения, поэтому строки берём только здесь.
        var code = isObject && root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var message = isObject && root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;

        if (code == "attachment.not.ready")
            throw new NotReadyException();
        throw Map(response.StatusCode, code, PublishingNet.Short(message, 200));
    }

    internal static PublishException Map(HttpStatusCode status, string? code, string message) => (int)status switch
    {
        401 => new PublishException("MAX не принял токен бота. Возьмите токен в MAX для бизнеса: «Чат-боты» → ⋮ → «Настройки».", PublishFailure.Fatal),
        403 => new PublishException($"Бот не может писать в канал: сделайте его администратором канала ({message}).", PublishFailure.Fatal),
        404 => new PublishException("MAX: канал не найден. Проверьте id канала и что бот в нём состоит.", PublishFailure.Fatal),
        429 => new PublishException("MAX просит сделать паузу: слишком много запросов.", PublishFailure.Retry, TimeSpan.FromMinutes(1)),
        >= 500 => new PublishException($"Сбой на стороне MAX ({(int)status}).", PublishFailure.Retry),
        _ => new PublishException($"MAX отклонил запрос{(code is null ? "" : $" ({code})")}: {message}", PublishFailure.Fatal),
    };
}
