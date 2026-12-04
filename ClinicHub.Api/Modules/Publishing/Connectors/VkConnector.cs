using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClinicHub.Core.Media;
using Microsoft.AspNetCore.WebUtilities;

namespace ClinicHub.Api.Modules.Publishing.Connectors;

/// <summary>
/// Сообщество ВКонтакте через VK API от имени сообщества (from_group=1).
/// Ключ сообщества стену и фото не умеет (ошибка 27), поэтому нужен токен пользователя — администратора или редактора
/// сообщества с доступом wall и photos. Через VK ID такой токен живёт час и продлевается refresh-токеном (сервер делает это сам).
/// Фото: photos.getWallUploadServer → загрузка → photos.saveWallPhoto → wall.post с attachments. Повтор wall.post с тем же guid
/// в течение часа не создаёт дубль, поэтому потерянный ответ здесь — не «неизвестно», а обычный повтор.
/// </summary>
public sealed class VkConnector(IPublishingHttp http, TimeProvider time) : IChannelConnector, IPostStatsSource
{
    public const string Platform = "ВКонтакте";
    public const string ApiVersion = "5.199";
    public const string ApiBase = "https://api.vk.com/method/";

    public ChannelKind Kind => ChannelKind.Vk;

    /// <summary>Пауза между вызовами API: у токена пользователя не больше 3 запросов в секунду.</summary>
    public TimeSpan Throttle { get; init; } = TimeSpan.FromMilliseconds(350);

    private TimeProvider Time { get; } = time;

    public async Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct)
    {
        using var client = http.Create(null);
        var session = new Session(this, client, channel, ct);
        var group = await session.GroupAsync();
        string? warning = null;
        if (group.IsAdmin == false)
            warning = "Владелец токена не администратор и не редактор сообщества — публиковать от имени сообщества не получится.";
        else if (group.AdminLevel is < 2)
            warning = "Владелец токена — модератор: для публикации нужен редактор или администратор сообщества.";
        return new ChannelInfo(group.Name, group.Members, $"https://vk.com/{group.ScreenName}", warning);
    }

    public async Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct)
    {
        using var client = http.Create(null);
        var session = new Session(this, client, channel, ct);
        var group = await session.GroupAsync();
        var groupId = group.Id.ToString(CultureInfo.InvariantCulture);

        var attachments = new List<string>();
        for (var i = 0; i < request.Photos.Count; i++)
        {
            var server = await session.CallAsync("photos.getWallUploadServer", false, ("group_id", groupId));
            var uploadUrl = server.GetProperty("upload_url").GetString()
                            ?? throw new PublishException("ВКонтакте не дал адрес для загрузки фото.", PublishFailure.Retry);
            var uploaded = await session.UploadAsync(uploadUrl, request.Photos[i], i);
            var saved = await session.CallAsync("photos.saveWallPhoto", false,
                ("group_id", groupId), ("photo", uploaded.Photo), ("server", uploaded.Server), ("hash", uploaded.Hash));
            var photo = saved[0];
            attachments.Add(string.Create(CultureInfo.InvariantCulture,
                $"photo{photo.GetProperty("owner_id").GetInt64()}_{photo.GetProperty("id").GetInt64()}"));
        }

        var args = new List<(string, string)>
        {
            ("owner_id", "-" + groupId),
            ("from_group", "1"),
            ("guid", request.IdempotencyKey),
        };
        if (request.Text.Trim().Length > 0)
            args.Add(("message", request.Text.Trim()));
        if (attachments.Count > 0)
            args.Add(("attachments", string.Join(",", attachments)));

        // publishes: false — повтор с тем же guid безопасен (см. описание класса).
        var post = await session.CallAsync("wall.post", false, args.ToArray());
        var postId = post.GetProperty("post_id").GetInt64().ToString(CultureInfo.InvariantCulture);
        return new PublishResult(postId, $"https://vk.com/wall-{groupId}_{postId}");
    }

    /// <summary>
    /// Просмотры, отметки «Нравится», репосты и комментарии записей со стены сообщества: wall.getById, до 100 записей за вызов.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, PostStats>> GetPostStatsAsync(
        ChannelContext channel, IReadOnlyList<string> externalIds, CancellationToken ct)
    {
        var result = new Dictionary<string, PostStats>();
        var ids = externalIds.Where(id => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _)).Distinct().ToList();
        if (ids.Count == 0)
            return result;

        using var client = http.Create(null);
        var session = new Session(this, client, channel, ct);
        var group = await session.GroupAsync();
        var owner = "-" + group.Id.ToString(CultureInfo.InvariantCulture);
        foreach (var chunk in ids.Chunk(100))
        {
            var response = await session.CallAsync("wall.getById", false, ("posts", string.Join(",", chunk.Select(id => $"{owner}_{id}"))));
            // Ответ — массив записей; в новых версиях API бывает { items: [...] }.
            var items = response.ValueKind == JsonValueKind.Array ? response
                : response.ValueKind == JsonValueKind.Object && response.TryGetProperty("items", out var inner) ? inner
                : default;
            if (items.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var post in items.EnumerateArray())
            {
                if (post.ValueKind != JsonValueKind.Object || !post.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id))
                    continue;
                result[id.ToString(CultureInfo.InvariantCulture)] = new PostStats(
                    Count(post, "views"), Count(post, "likes"), Count(post, "reposts"), Count(post, "comments"));
            }
        }
        return result;
    }

    /// <summary>В записи счётчики лежат объектами: "views": { "count": 120 }.</summary>
    private static int? Count(JsonElement post, string name) =>
        post.TryGetProperty(name, out var counter) && counter.ValueKind == JsonValueKind.Object
        && counter.TryGetProperty("count", out var count) && count.TryGetInt32(out var n)
            ? n
            : null;

    /// <summary>«https://vk.com/club123», «public123», «123» → 123; «https://vk.com/regenika» → «regenika» (имя узнаём у API).</summary>
    public static string NormalizeTarget(string target)
    {
        var t = target.Trim().TrimEnd('/');
        foreach (var prefix in new[] { "https://vk.com/", "http://vk.com/", "https://m.vk.com/", "https://vk.ru/", "vk.com/", "vk.ru/" })
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                t = t[prefix.Length..];
                break;
            }
        }
        t = t.TrimStart('@', '-');
        foreach (var prefix in new[] { "club", "public", "event" })
        {
            if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && long.TryParse(t[prefix.Length..], out _))
                return t[prefix.Length..];
        }
        return t;
    }

    internal sealed record GroupInfo(long Id, string Name, string ScreenName, int? Members, bool? IsAdmin, int? AdminLevel);

    internal sealed record Uploaded(string Server, string Photo, string Hash);

    /// <summary>Вызовы одного действия: общий токен, продление по refresh-токену, пауза между запросами.</summary>
    private sealed class Session(VkConnector owner, HttpClient client, ChannelContext channel, CancellationToken ct)
    {
        private DateTime _lastCall = DateTime.MinValue;
        private bool _refreshed;

        public async Task<GroupInfo> GroupAsync()
        {
            var target = NormalizeTarget(channel.Target);
            if (target.Length == 0)
                throw new PublishException("ВКонтакте: не указано сообщество (id или адрес).", PublishFailure.Fatal);
            var response = await CallAsync("groups.getById", false,
                ("group_id", target), ("fields", "members_count,is_admin,admin_level,screen_name"));
            // До 5.150 ответ — массив, после — { groups: [...], profiles: [...] }.
            var list = response.ValueKind == JsonValueKind.Array ? response
                : response.TryGetProperty("groups", out var g) ? g : default;
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
                throw new PublishException("ВКонтакте: сообщество не найдено. Проверьте адрес или id.", PublishFailure.Fatal);
            var group = list[0];
            return new GroupInfo(
                group.GetProperty("id").GetInt64(),
                group.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                group.TryGetProperty("screen_name", out var sn) ? sn.GetString() ?? "" : "",
                group.TryGetProperty("members_count", out var mc) && mc.TryGetInt32(out var members) ? members : null,
                group.TryGetProperty("is_admin", out var ia) && ia.TryGetInt32(out var isAdmin) ? isAdmin == 1 : null,
                group.TryGetProperty("admin_level", out var al) && al.TryGetInt32(out var level) ? level : null);
        }

        public async Task<JsonElement> CallAsync(string method, bool publishes, params (string Key, string Value)[] args)
        {
            await EnsureFreshAsync(force: false);
            for (var attempt = 0; ; attempt++)
            {
                await PauseAsync();
                var values = args.Select(a => new KeyValuePair<string, string>(a.Key, a.Value)).ToList();
                values.Add(new("access_token", channel.RequireToken(Platform)));
                values.Add(new("v", ApiVersion));
                using var request = new HttpRequestMessage(HttpMethod.Post, ApiBase + method) { Content = new FormUrlEncodedContent(values) };
                using var response = await PublishingNet.SendAsync(client, request, Platform, publishes, ct);
                var root = await ReadJsonAsync(response);

                if (root.TryGetProperty("response", out var result))
                    return result;
                if (!root.TryGetProperty("error", out var error))
                    throw new PublishException($"ВКонтакте ответил без результата ({method}).", PublishFailure.Retry);

                var code = error.TryGetProperty("error_code", out var c) && c.TryGetInt32(out var ec) ? ec : 0;
                var message = error.TryGetProperty("error_msg", out var m) ? m.GetString() ?? "" : "";
                if (code == 5 && channel.Secret.CanRefresh && !_refreshed)
                {
                    await EnsureFreshAsync(force: true);
                    continue;
                }
                if (code == 6 && attempt < 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), owner.Time, ct);
                    continue;
                }
                throw Map(code, PublishingNet.Short(message));
            }
        }

        public async Task<Uploaded> UploadAsync(string uploadUrl, PublishPhoto photo, int index)
        {
            using var form = new MultipartFormDataContent();
            var (content, name) = PublishingNet.File(photo, index);
            form.Add(content, "photo", name);
            using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = form };
            using var response = await PublishingNet.SendAsync(client, request, Platform, publishes: false, ct);
            var root = await ReadJsonAsync(response);
            var photoJson = !root.TryGetProperty("photo", out var p) ? null
                : p.ValueKind == JsonValueKind.String ? p.GetString() : p.GetRawText();
            if (string.IsNullOrEmpty(photoJson) || photoJson == "[]" || !root.TryGetProperty("server", out var server)
                || !root.TryGetProperty("hash", out var hash))
            {
                var reason = root.TryGetProperty("error", out var e) ? e.ToString() : "пустой ответ";
                throw new PublishException(
                    $"ВКонтакте не принял фото №{index + 1} ({PublishingNet.Short(reason, 120)}). Нужен JPG или PNG до 50 МБ.",
                    PublishFailure.Fatal);
            }
            return new Uploaded(server.ToString(), photoJson, hash.GetString() ?? "");
        }

        private async Task PauseAsync()
        {
            var now = owner.Time.GetUtcNow().UtcDateTime;
            var wait = _lastCall + owner.Throttle - now;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, owner.Time, ct);
            _lastCall = owner.Time.GetUtcNow().UtcDateTime;
        }

        /// <summary>VK ID: токен живёт час. Продлеваем заранее (за 5 минут) или после ошибки 5.</summary>
        private async Task EnsureFreshAsync(bool force)
        {
            var secret = channel.Secret;
            if (!secret.CanRefresh)
                return;
            var now = owner.Time.GetUtcNow().UtcDateTime;
            if (!force && (secret.ExpiresAt is null || secret.ExpiresAt > now.AddMinutes(5)) && !string.IsNullOrEmpty(secret.Token))
                return;

            _refreshed = true;
            var tokens = await VkId.RequestTokensAsync(client, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = secret.RefreshToken!,
                ["client_id"] = secret.ClientId!,
                ["device_id"] = secret.DeviceId!,
                ["state"] = VkId.RandomString(16),
                // Продление не обрываем на полпути (остановка сервера, закрытая страница): refresh-токен одноразовый,
                // и если ответ с новым потеряется, сообщество придётся подключать заново. Запрос ограничен временем самого клиента.
            }, CancellationToken.None);
            channel.UpdateSecret(secret with
            {
                Token = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken ?? secret.RefreshToken,
                ExpiresAt = now.AddSeconds(tokens.ExpiresIn > 0 ? tokens.ExpiresIn : 3600),
            });
        }

        private async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                var code = (int)response.StatusCode;
                throw new PublishException($"ВКонтакте ответил не по протоколу (HTTP {code}).",
                    code >= 500 || code == 429 ? PublishFailure.Retry : PublishFailure.Fatal);
            }
        }
    }

    internal static PublishException Map(int code, string message) => code switch
    {
        5 => new PublishException(
            "ВКонтакте не принял токен: он истёк или отозван. Подключите сообщество заново («Каналы» → «Подключить через VK ID»).",
            PublishFailure.Fatal),
        6 => new PublishException("ВКонтакте: слишком много запросов в секунду.", PublishFailure.Retry, TimeSpan.FromSeconds(30)),
        9 => new PublishException("ВКонтакте временно ограничил частые публикации. Повторим позже.", PublishFailure.Retry, TimeSpan.FromMinutes(30)),
        10 => new PublishException($"Внутренняя ошибка ВКонтакте: {message}", PublishFailure.Retry),
        14 => new PublishException("ВКонтакте запросил капчу. Опубликуйте пост вручную или повторите позже.", PublishFailure.Fatal),
        15 or 27 or 203 or 214 => new PublishException(
            $"Нет прав публиковать в сообществе: нужен токен администратора или редактора сообщества с доступом wall и photos ({message}).",
            PublishFailure.Fatal),
        100 or 113 => new PublishException($"ВКонтакте: неверный параметр ({message}). Проверьте адрес сообщества.", PublishFailure.Fatal),
        219 => new PublishException("ВКонтакте: рекламная запись уже публиковалась недавно.", PublishFailure.Fatal),
        222 => new PublishException("ВКонтакте запретил ссылки в этом посте — уберите их из текста.", PublishFailure.Fatal),
        _ => new PublishException($"ВКонтакте: ошибка {code}: {message}", PublishFailure.Fatal),
    };
}

/// <summary>
/// VK ID (id.vk.com, OAuth 2.1 с PKCE): ссылка на вход администратора сообщества, обмен кода и продление токена.
/// Приложению VK ID нужны доступы wall и photos (их выдаёт поддержка ВКонтакте по заявке) и доверенный адрес возврата
/// <see cref="RedirectUri"/>: после входа браузер откроет эту пустую страницу, а её адрес (в нём код) вставляют в панель.
/// </summary>
public static class VkId
{
    public const string Base = "https://id.vk.com/";
    public const string RedirectUri = "https://oauth.vk.com/blank.html";
    public const string Scopes = "wall photos groups";

    public sealed record Tokens(string AccessToken, string? RefreshToken, int ExpiresIn);

    public sealed record AuthRequest(string Url, string State, string Verifier);

    public static AuthRequest CreateAuthRequest(string clientId)
    {
        var verifier = RandomString(64);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = RandomString(32);
        var url = QueryHelpers.AddQueryString(Base + "authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["scope"] = Scopes,
            ["redirect_uri"] = RedirectUri,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
        });
        return new AuthRequest(url, state, verifier);
    }

    /// <summary>Из адреса после входа: code, device_id, state. null — в адресе их нет (вставили не ту ссылку).</summary>
    public static (string Code, string DeviceId, string State)? ParseRedirect(string redirectedUrl)
    {
        var text = redirectedUrl.Trim();
        var q = text.IndexOf('?');
        if (q < 0)
            return null;
        var hash = text.IndexOf('#', q);
        var query = QueryHelpers.ParseQuery(hash < 0 ? text[q..] : text[q..hash]);
        string Get(string key) => query.TryGetValue(key, out var v) ? v.ToString() : "";
        var (code, device, state) = (Get("code"), Get("device_id"), Get("state"));
        return code.Length > 0 && device.Length > 0 ? (code, device, state) : null;
    }

    public static async Task<Tokens> RequestTokensAsync(HttpClient client, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Base + "oauth2/auth") { Content = new FormUrlEncodedContent(form) };
        using var response = await PublishingNet.SendAsync(client, request, VkConnector.Platform, publishes: false, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(body);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new PublishException($"VK ID ответил не по протоколу (HTTP {(int)response.StatusCode}).", PublishFailure.Retry);
        }

        if (root.TryGetProperty("access_token", out var access) && access.GetString() is { Length: > 0 } token)
        {
            var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            var expires = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 3600;
            return new Tokens(token, string.IsNullOrEmpty(refresh) ? null : refresh, expires);
        }

        var error = root.TryGetProperty("error", out var er) ? er.GetString() : null;
        var description = root.TryGetProperty("error_description", out var ed) ? ed.GetString() : null;
        throw error is "invalid_grant" or "invalid_client" or "invalid_request" or "unauthorized_client"
            ? new PublishException(
                $"VK ID отказал в доступе ({error}{(description is null ? "" : ": " + PublishingNet.Short(description, 150))}). "
                + "Подключите сообщество заново («Каналы» → «Подключить через VK ID»).", PublishFailure.Fatal)
            : new PublishException($"VK ID: ошибка {error ?? ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}.",
                PublishFailure.Retry);
    }

    public static string RandomString(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-";
        return RandomNumberGenerator.GetString(alphabet, length);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
