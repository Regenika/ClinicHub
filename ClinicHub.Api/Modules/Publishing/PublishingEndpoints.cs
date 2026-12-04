using System.Collections.Concurrent;
using System.Security.Claims;
using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Api.Modules.Shared;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Media;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>Медиа-центр в панели (ADR-0018): каналы, посты, очередь публикаций.</summary>
public static class PublishingEndpoints
{
    /// <summary>Тело поста с фото в base64: 10 фото по 10 МБ — с запасом.</summary>
    private const long MaxPostRequestBytes = 150L * 1024 * 1024;

    public static IEndpointRouteBuilder MapPublishingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/publishing").WithTags("Медиа-центр")
            .RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });

        group.MapGet("/channels", ListChannels);
        group.MapPost("/channels", CreateChannel);
        group.MapPut("/channels/{id:int}", UpdateChannel);
        group.MapDelete("/channels/{id:int}", DeleteChannel);
        group.MapPost("/channels/{id:int}/check", CheckChannel);
        group.MapPost("/channels/{id:int}/vk/start", VkStart);
        group.MapPost("/channels/{id:int}/vk/complete", VkComplete);
        group.MapPost("/channels/{id:int}/max/find", MaxFind);

        group.MapGet("/posts", ListPosts);
        group.MapGet("/posts/{id:int}", GetPost);
        group.MapPost("/posts", CreatePost).WithMetadata(new RequestSizeLimitAttribute(MaxPostRequestBytes));
        group.MapPut("/posts/{id:int}", UpdatePost).WithMetadata(new RequestSizeLimitAttribute(MaxPostRequestBytes));
        group.MapPost("/posts/{id:int}/cancel", CancelPost);
        group.MapDelete("/posts/{id:int}", DeletePost);
        group.MapPost("/targets/{id:int}/retry", RetryTarget);
        group.MapPost("/targets/{id:int}/cancel", CancelTarget);

        group.MapGet("/stats", GetStats);
        group.MapPost("/stats/refresh", RefreshStats);
        return app;
    }

    // ── каналы ────────────────────────────────────────────────────────────────

    private static async Task<IResult> ListChannels(ClinicHubDbContext db, ChannelSecretProtector secrets, CancellationToken ct)
    {
        var channels = await db.Set<Channel>().OrderBy(c => c.Kind).ThenBy(c => c.Title).ToListAsync(ct);
        return Results.Ok(channels.Select(c => ToDto(c, secrets)).ToList());
    }

    private static async Task<IResult> CreateChannel(ChannelInputDto dto, ClinicHubDbContext db, ChannelSecretProtector secrets,
        TimeProvider time, CancellationToken ct)
    {
        var channel = new Channel { Kind = dto.Kind, CreatedAt = time.GetUtcNow().UtcDateTime };
        if (Apply(channel, dto, secrets, isNew: true) is { } error)
            return Results.Problem(error, statusCode: 400);
        db.Add(channel);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(channel, secrets));
    }

    private static async Task<IResult> UpdateChannel(int id, ChannelInputDto dto, ClinicHubDbContext db, ChannelSecretProtector secrets,
        ChannelGate gate, CancellationToken ct)
    {
        // Под очередью канала (см. ChannelGate): иначе правка запишет токен, прочитанный до того, как его продлил
        // сбор статистики или публикация, — и сообщество ВКонтакте пришлось бы подключать заново.
        using var turn = await gate.EnterAsync(id, ct);
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        if (dto.Kind != channel.Kind)
            return Results.Problem("Площадку у канала поменять нельзя — добавьте новый канал.", statusCode: 400);
        if (Apply(channel, dto, secrets, isNew: false) is { } error)
            return Results.Problem(error, statusCode: 400);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(channel, secrets));
    }

    private static async Task<IResult> DeleteChannel(int id, ClinicHubDbContext db, ChannelGate gate, CancellationToken ct)
    {
        using var turn = await gate.EnterAsync(id, ct); // не удаляем канал, пока с ним работает сбор или проверка
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        if (await db.Set<PostTarget>().AnyAsync(t => t.ChannelId == id, ct))
            return Results.Problem("В этот канал уже публиковали посты — его можно только выключить, чтобы журнал остался целым.", statusCode: 409);
        db.Remove(channel);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> CheckChannel(int id, ClinicHubDbContext db, ChannelSecretProtector secrets,
        IEnumerable<IChannelConnector> connectors, ChannelGate gate, TimeProvider time, CancellationToken ct)
    {
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        await CheckAsync(channel, db, secrets, connectors, gate, time, ct);
        return Results.Ok(ToDto(channel, secrets));
    }

    /// <summary>Проверить канал на площадке и запомнить название, число подписчиков и ссылку.</summary>
    public static async Task CheckAsync(Channel channel, ClinicHubDbContext db, ChannelSecretProtector secrets,
        IEnumerable<IChannelConnector> connectors, ChannelGate gate, TimeProvider time, CancellationToken ct)
    {
        // С каналом одновременно работает кто-то один (см. ChannelGate); токен мог только что продлить сосед.
        using var turn = await gate.EnterAsync(channel.Id, ct);
        await db.Entry(channel).ReloadAsync(ct);
        channel.CheckedAt = time.GetUtcNow().UtcDateTime;
        var connector = connectors.FirstOrDefault(c => c.Kind == channel.Kind);
        ChannelContext? context = null;
        try
        {
            if (connector is null)
                throw new PublishException($"Площадка {channel.Kind} не поддерживается.", PublishFailure.Fatal);
            context = new ChannelContext(channel.Kind, channel.Target, secrets.Unprotect(channel.SecretProtected), channel.Link);
            var info = await connector.CheckAsync(context, ct);
            channel.RemoteTitle = Cut(info.Title, 200);
            channel.Subscribers = info.Subscribers;
            channel.Link = Cut(info.Link, 300);
            channel.CheckOk = info.Warning is null;
            channel.CheckMessage = info.Warning ?? "Канал доступен, можно публиковать.";
        }
        catch (Exception ex) when (ex is PublishException or InvalidOperationException)
        {
            channel.CheckOk = false;
            channel.CheckMessage = Cut(ex.Message, 500);
        }
        finally
        {
            // Сохраняем в любом случае, даже если проверку оборвали (закрыли страницу, остановили сервер):
            // ВКонтакте мог уже выдать новый токен взамен одноразового, и потерять его нельзя.
            if (context is not null)
                secrets.SaveIfChanged(channel, context);
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private static string? Apply(Channel channel, ChannelInputDto dto, ChannelSecretProtector secrets, bool isNew)
    {
        if (!Enum.IsDefined(dto.Kind))
            return "Выберите площадку: ВКонтакте, Telegram или MAX.";
        var title = dto.Title.Trim();
        var target = dto.Target.Trim();
        if (title.Length is 0 or > 100)
            return "Название канала — от 1 до 100 символов.";
        if (target.Length is 0 or > 200)
            return dto.Kind switch
            {
                ChannelKind.Vk => "Укажите сообщество: адрес (https://vk.com/…) или id.",
                ChannelKind.Telegram => "Укажите канал: @имя или числовой id (-100…).",
                _ => "Укажите id канала MAX (кнопка «Найти канал» подскажет его).",
            };
        if (dto.Kind == ChannelKind.Max && !long.TryParse(target, out _))
            return "MAX: нужен числовой id канала, например -71234567890.";

        ChannelSecret secret;
        try
        {
            secret = isNew ? new ChannelSecret() : secrets.Unprotect(channel.SecretProtected);
        }
        catch (InvalidOperationException)
        {
            secret = new ChannelSecret(); // ключи сменились — старый токен всё равно не прочитать, принимаем новый
        }

        if (!string.IsNullOrWhiteSpace(dto.Token))
        {
            var token = dto.Token.Trim();
            if (token.Length > 1000 || token.Any(char.IsWhiteSpace))
                return "Токен вставлен с ошибкой: в нём не должно быть пробелов и переносов строк.";
            secret = secret with { Token = token, ExpiresAt = null };
        }
        if (dto.RefreshToken is not null)
            secret = secret with { RefreshToken = Empty(dto.RefreshToken) };
        if (dto.ClientId is not null)
            secret = secret with { ClientId = Empty(dto.ClientId) };
        if (dto.DeviceId is not null)
            secret = secret with { DeviceId = Empty(dto.DeviceId) };
        if (dto.Proxy is not null)
        {
            var proxy = Empty(dto.Proxy);
            if (proxy is not null)
            {
                try { PublishingHttp.ParseProxy(proxy); }
                catch (ArgumentException ex) { return ex.Message; }
            }
            secret = secret with { Proxy = proxy };
        }

        if (channel.Target != target)
        {
            channel.RemoteTitle = null;
            channel.Subscribers = null;
            channel.Link = null;
            channel.CheckOk = null;
            channel.CheckMessage = null;
        }
        channel.Title = title;
        channel.Target = target;
        channel.IsEnabled = dto.IsEnabled;
        channel.SecretProtected = secrets.Protect(secret);
        channel.TokenExpiresAt = secret.ExpiresAt;
        return null;
    }

    // ── подключение ВКонтакте через VK ID ─────────────────────────────────────

    private static async Task<IResult> VkStart(int id, VkAuthStartDto dto, ClinicHubDbContext db, VkAuthSessions sessions, CancellationToken ct)
    {
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        if (channel.Kind != ChannelKind.Vk)
            return Results.Problem("Это не канал ВКонтакте.", statusCode: 400);
        var clientId = dto.ClientId.Trim();
        if (clientId.Length is 0 or > 20 || !clientId.All(char.IsAsciiDigit))
            return Results.Problem("ID приложения VK ID — число из настроек приложения на id.vk.com.", statusCode: 400);

        var auth = VkId.CreateAuthRequest(clientId);
        sessions.Put(id, new VkAuthSession(clientId, auth.State, auth.Verifier, DateTime.UtcNow));
        return Results.Ok(new VkAuthLinkDto { Url = auth.Url, RedirectUri = VkId.RedirectUri });
    }

    private static async Task<IResult> VkComplete(int id, VkAuthCompleteDto dto, ClinicHubDbContext db, VkAuthSessions sessions,
        ChannelSecretProtector secrets, IPublishingHttp http, IEnumerable<IChannelConnector> connectors, ChannelGate gate,
        TimeProvider time, CancellationToken ct)
    {
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        if (sessions.Take(id) is not { } session)
            return Results.Problem("Ссылка для входа устарела (живёт 15 минут). Нажмите «Получить ссылку» ещё раз.", statusCode: 400);
        if (VkId.ParseRedirect(dto.RedirectedUrl) is not { } redirect)
            return Results.Problem("В адресе нет кода VK ID. Скопируйте адрес страницы целиком — он начинается с https://oauth.vk.com/blank.html?code=…", statusCode: 400);
        if (redirect.State.Length > 0 && redirect.State != session.State)
            return Results.Problem("Адрес от другого входа. Нажмите «Получить ссылку» ещё раз и войдите заново.", statusCode: 400);

        try
        {
            using var client = http.Create(null);
            var tokens = await VkId.RequestTokensAsync(client, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = redirect.Code,
                ["code_verifier"] = session.Verifier,
                ["client_id"] = session.ClientId,
                ["device_id"] = redirect.DeviceId,
                ["redirect_uri"] = VkId.RedirectUri,
                ["state"] = session.State,
            }, ct);

            // Код входа уже обменян на токены, а он одноразовый: дальше не прерываемся, даже если страницу закрыли.
            using var turn = await gate.EnterAsync(channel.Id, CancellationToken.None);
            await db.Entry(channel).ReloadAsync(CancellationToken.None);
            var old = secrets.Unprotect(channel.SecretProtected);
            var secret = old with
            {
                Token = tokens.AccessToken,
                RefreshToken = tokens.RefreshToken,
                ClientId = session.ClientId,
                DeviceId = redirect.DeviceId,
                ExpiresAt = time.GetUtcNow().UtcDateTime.AddSeconds(tokens.ExpiresIn),
            };
            channel.SecretProtected = secrets.Protect(secret);
            channel.TokenExpiresAt = secret.ExpiresAt;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (PublishException ex)
        {
            return Results.Problem(ex.Message, statusCode: 400);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: 400);
        }

        await CheckAsync(channel, db, secrets, connectors, gate, time, ct);
        return Results.Ok(ToDto(channel, secrets));
    }

    // ── MAX: найти канал по событию «бота добавили» ──────────────────────────

    private static async Task<IResult> MaxFind(int id, ClinicHubDbContext db, ChannelSecretProtector secrets,
        IEnumerable<IChannelConnector> connectors, CancellationToken ct)
    {
        var channel = await db.Set<Channel>().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (channel is null)
            return Results.NotFound();
        if (channel.Kind != ChannelKind.Max || connectors.OfType<MaxConnector>().FirstOrDefault() is not { } max)
            return Results.Problem("Это не канал MAX.", statusCode: 400);
        try
        {
            var token = secrets.Unprotect(channel.SecretProtected).Token;
            if (string.IsNullOrWhiteSpace(token))
                return Results.Problem("Сначала сохраните токен бота MAX.", statusCode: 400);
            var found = await max.FindChatsAsync(token, ct);
            return Results.Ok(found.Select(f => new MaxChatFoundDto { ChatId = f.ChatId, Title = f.Title, IsChannel = f.IsChannel }).ToList());
        }
        catch (Exception ex) when (ex is PublishException or InvalidOperationException)
        {
            return Results.Problem(ex.Message, statusCode: 400);
        }
    }

    // ── посты ─────────────────────────────────────────────────────────────────

    private static async Task<IResult> ListPosts(ClinicHubDbContext db, int? take, CancellationToken ct)
    {
        var n = Math.Clamp(take ?? 50, 1, 200);
        var posts = await db.Set<Post>()
            .OrderByDescending(p => p.CreatedAt)
            .Take(n)
            .Select(p => new PostDto
            {
                Id = p.Id,
                Text = p.Text,
                Status = p.Status,
                PublishAt = p.PublishAt,
                CreatedAt = p.CreatedAt,
                CreatedBy = p.CreatedBy,
                UpdatedAt = p.UpdatedAt,
                MediaCount = p.Media.Count,
            })
            .ToListAsync(ct);
        await FillTargetsAsync(db, posts, ct);
        return Results.Ok(posts);
    }

    private static async Task<IResult> GetPost(int id, ClinicHubDbContext db, CancellationToken ct)
    {
        var post = await db.Set<Post>().Where(p => p.Id == id)
            .Select(p => new PostDto
            {
                Id = p.Id,
                Text = p.Text,
                Status = p.Status,
                PublishAt = p.PublishAt,
                CreatedAt = p.CreatedAt,
                CreatedBy = p.CreatedBy,
                UpdatedAt = p.UpdatedAt,
                MediaCount = p.Media.Count,
            })
            .FirstOrDefaultAsync(ct);
        if (post is null)
            return Results.NotFound();

        var media = await db.Set<PostMedia>().Where(m => m.PostId == id).OrderBy(m => m.Position)
            .Select(m => new { m.Id, m.FileName, m.ContentType, m.Size, m.Thumb })
            .ToListAsync(ct);
        post.Media = media.Select(m => new PostMediaDto
        {
            Id = m.Id,
            FileName = m.FileName,
            ContentType = m.ContentType,
            Size = m.Size,
            ThumbBase64 = m.Thumb is { Length: > 0 } thumb ? Convert.ToBase64String(thumb) : null,
        }).ToList();
        await FillTargetsAsync(db, [post], ct);
        return Results.Ok(post);
    }

    private static async Task FillTargetsAsync(ClinicHubDbContext db, List<PostDto> posts, CancellationToken ct)
    {
        var ids = posts.Select(p => p.Id).ToList();
        var targets = await db.Set<PostTarget>()
            .Where(t => ids.Contains(t.PostId))
            .OrderBy(t => t.Channel.Kind).ThenBy(t => t.Channel.Title)
            .Select(t => new
            {
                t.PostId,
                Dto = new PostTargetDto
                {
                    Id = t.Id,
                    ChannelId = t.ChannelId,
                    Kind = t.Channel.Kind,
                    ChannelTitle = t.Channel.Title,
                    Status = t.Status,
                    Attempts = t.Attempts,
                    NextAttemptAt = t.NextAttemptAt,
                    SentAt = t.SentAt,
                    Url = t.Url,
                    Error = t.Error,
                    Views = t.Views,
                    Likes = t.Likes,
                    Reposts = t.Reposts,
                    Comments = t.Comments,
                    StatsAt = t.StatsAt,
                },
            })
            .ToListAsync(ct);
        foreach (var post in posts)
            post.Targets = targets.Where(t => t.PostId == post.Id).Select(t => t.Dto).ToList();
    }

    // ── статистика (ADR-0019) ─────────────────────────────────────────────────

    private static async Task<IResult> GetStats(int? days, ClinicHubDbContext db, IEnumerable<IChannelConnector> connectors,
        TimeProvider time, CancellationToken ct) =>
        Results.Ok(await LoadStatsAsync(db, connectors, time, PublishingStatsBuilder.NormalizeDays(days), ct));

    /// <summary>
    /// «Обновить сейчас»: просим фоновую задачу опросить площадки немедленно и ждём её не дольше <see cref="RefreshWait"/>.
    /// Площадки опрашивает не этот запрос: если панель закроют на полпути, продление токена ВКонтакте не потеряется.
    /// Не успела — отдаём то, что есть, с пометкой <see cref="PublishingStatsDto.Collecting"/>; сбор закончится сам.
    /// </summary>
    private static async Task<IResult> RefreshStats(int? days, ClinicHubDbContext db, PublishingStatsSignal signal,
        IEnumerable<IChannelConnector> connectors, TimeProvider time, CancellationToken ct)
    {
        var finished = await signal.RequestAndWaitAsync(RefreshWait, ct);
        var report = await LoadStatsAsync(db, connectors, time, PublishingStatsBuilder.NormalizeDays(days), ct);
        report.Collecting = !finished;
        return Results.Ok(report);
    }

    private static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(45);

    private static async Task<PublishingStatsDto> LoadStatsAsync(ClinicHubDbContext db, IEnumerable<IChannelConnector> connectors,
        TimeProvider time, int days, CancellationToken ct)
    {
        var today = MoscowTime.Date(time.GetUtcNow().UtcDateTime);
        var from = today.AddDays(-(days - 1));
        var fromUtc = MoscowTime.DayRangeUtc(from).FromUtc;

        var channels = await db.Set<Channel>().AsNoTracking().OrderBy(c => c.Kind).ThenBy(c => c.Title).ToListAsync(ct);
        var stats = await db.Set<ChannelStat>().AsNoTracking().Where(s => s.Day >= from).ToListAsync(ct);
        var sent = await db.Set<PostTarget>().AsNoTracking()
            .Where(t => t.Status == PostTargetStatus.Sent && t.SentAt >= fromUtc)
            .Select(t => new
            {
                t.PostId,
                t.Post.Text,
                Dto = new PostTargetDto
                {
                    Id = t.Id,
                    ChannelId = t.ChannelId,
                    Kind = t.Channel.Kind,
                    ChannelTitle = t.Channel.Title,
                    Status = t.Status,
                    Attempts = t.Attempts,
                    SentAt = t.SentAt,
                    Url = t.Url,
                    Views = t.Views,
                    Likes = t.Likes,
                    Reposts = t.Reposts,
                    Comments = t.Comments,
                    StatsAt = t.StatsAt,
                },
            })
            .ToListAsync(ct);

        var viewKinds = connectors.OfType<IPostStatsSource>().Select(s => s.Kind).ToHashSet();
        return PublishingStatsBuilder.Build(channels, stats,
            sent.Select(r => new SentTargetRow(r.PostId, r.Text, r.Dto)).ToList(), viewKinds, days, today);
    }

    private static async Task<IResult> CreatePost(PostInputDto dto, ClinicHubDbContext db, ClaimsPrincipal user, TimeProvider time,
        PublishingSignal signal, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var post = new Post
        {
            CreatedAt = now,
            CreatedBy = Cut(user.Identity?.Name, 100) ?? "",
        };
        if (await ApplyAsync(post, dto, db, now, ct) is { } error)
            return Results.Problem(error, statusCode: 400);
        db.Add(post);
        await db.SaveChangesAsync(ct);
        if (post.Status == PostStatus.Queued)
            signal.Notify();
        return Results.Ok(new { post.Id });
    }

    private static async Task<IResult> UpdatePost(int id, PostInputDto dto, ClinicHubDbContext db, TimeProvider time,
        PublishingSignal signal, CancellationToken ct)
    {
        var post = await db.Set<Post>().Include(p => p.Targets).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (post is null)
            return Results.NotFound();
        if (post.Status == PostStatus.Cancelled || post.Targets.Any(t => t.Attempts > 0 || t.Status != PostTargetStatus.Waiting))
            return Results.Problem("Пост уже начал публиковаться — менять его нельзя. Создайте новый.", statusCode: 409);

        var now = time.GetUtcNow().UtcDateTime;
        if (await ApplyAsync(post, dto, db, now, ct) is { } error)
            return Results.Problem(error, statusCode: 400);
        await db.SaveChangesAsync(ct);
        if (post.Status == PostStatus.Queued)
            signal.Notify();
        return Results.Ok(new { post.Id });
    }

    /// <summary>Проверить и перенести в пост текст, фото, каналы и время. Ошибка — текст для панели.</summary>
    private static async Task<string?> ApplyAsync(Post post, PostInputDto dto, ClinicHubDbContext db, DateTime now, CancellationToken ct)
    {
        var text = (dto.Text ?? "").Replace("\r\n", "\n").Trim();
        var channelIds = dto.ChannelIds.Distinct().ToList();
        var channels = await db.Set<Channel>().Where(c => channelIds.Contains(c.Id)).ToListAsync(ct);
        if (channels.Count != channelIds.Count)
            return "Один из выбранных каналов удалён. Обновите страницу.";
        if (!dto.Draft)
        {
            if (channels.Count == 0)
                return "Выберите хотя бы один канал.";
            if (channels.FirstOrDefault(c => !c.IsEnabled) is { } off)
                return $"Канал «{off.Title}» выключен.";
        }

        // Фото: сначала оставшиеся (в указанном порядке), потом новые.
        var existing = post.Id == 0
            ? new List<PostMedia>()
            : await db.Set<PostMedia>().Where(m => m.PostId == post.Id).ToListAsync(ct);
        var keep = dto.KeepMediaIds.Distinct().Where(id => existing.Any(m => m.Id == id)).ToList();
        var newMedia = new List<PostMedia>();
        foreach (var item in dto.NewMedia)
        {
            if (Decode(item, out var media) is { } mediaError)
                return mediaError;
            newMedia.Add(media!);
        }
        var photoCount = keep.Count + newMedia.Count;

        var errors = PublishingRules.Validate(text, photoCount, channels.Select(c => c.Kind));
        if (errors.Count > 0)
            return string.Join(" ", errors);
        if (text.Length > PublishingRules.MaxTextLength)
            return $"Текст длиннее {PublishingRules.MaxTextLength} символов.";

        DateTime? publishAt = dto.PublishAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
        if (!dto.Draft && publishAt is { } when && when < now.AddMinutes(-1))
            return "Время публикации уже прошло. Выберите время позже или «Опубликовать сейчас».";
        if (publishAt is { } far && far > now.AddDays(366))
            return "Запланировать можно не дальше чем на год вперёд.";

        post.Text = text;
        post.PublishAt = publishAt;
        post.Status = dto.Draft ? PostStatus.Draft : PostStatus.Queued;
        post.UpdatedAt = now;

        foreach (var media in existing.Where(m => !keep.Contains(m.Id)))
            db.Remove(media);
        var position = 0;
        foreach (var id in keep)
            existing.First(m => m.Id == id).Position = position++;
        foreach (var media in newMedia)
        {
            media.Position = position++;
            post.Media.Add(media);
        }

        // Каналы: убрать невыбранные, добавить новые; все ждут публикации заново.
        foreach (var target in post.Targets.Where(t => !channelIds.Contains(t.ChannelId)).ToList())
        {
            post.Targets.Remove(target);
            db.Remove(target);
        }
        foreach (var channel in channels.Where(c => post.Targets.All(t => t.ChannelId != c.Id)))
            post.Targets.Add(new PostTarget { ChannelId = channel.Id, Status = PostTargetStatus.Waiting });
        foreach (var target in post.Targets)
        {
            target.Status = PostTargetStatus.Waiting;
            target.NextAttemptAt = null;
            target.Error = null;
        }
        return null;
    }

    private static string? Decode(NewPostMediaDto item, out PostMedia? media)
    {
        media = null;
        byte[] data;
        byte[]? thumb = null;
        try
        {
            data = Convert.FromBase64String(item.Base64 ?? "");
            if (!string.IsNullOrEmpty(item.ThumbBase64))
                thumb = Convert.FromBase64String(item.ThumbBase64);
        }
        catch (FormatException)
        {
            return "Фото повреждено при загрузке. Добавьте его ещё раз.";
        }

        var name = Path.GetFileName(item.FileName ?? "").Trim();
        if (name.Length == 0)
            name = "photo.jpg";
        if (data.Length == 0)
            return $"Фото «{name}» пустое.";
        if (data.Length > PublishingRules.MaxPhotoBytes)
            return $"Фото «{name}» больше {PublishingRules.MaxPhotoBytes / 1024 / 1024} МБ.";
        var type = SniffImage(data);
        if (type is null)
            return $"«{name}» — не фото JPEG или PNG.";
        if (thumb is { Length: > PublishingRules.MaxThumbBytes } || (thumb is not null && SniffImage(thumb) is null))
            thumb = null;

        media = new PostMedia
        {
            FileName = Cut(name, 200)!,
            ContentType = type,
            Size = data.Length,
            Data = data,
            Thumb = thumb,
        };
        return null;
    }

    /// <summary>Тип по первым байтам, а не по имени файла: JPEG или PNG.</summary>
    public static string? SniffImage(byte[] data) => data switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, 0x50, 0x4E, 0x47, ..] => "image/png",
        _ => null,
    };

    private static async Task<IResult> CancelPost(int id, ClinicHubDbContext db, CancellationToken ct)
    {
        var post = await db.Set<Post>().Include(p => p.Targets).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (post is null)
            return Results.NotFound();
        foreach (var target in post.Targets.Where(t => t.Status == PostTargetStatus.Waiting))
            target.Status = PostTargetStatus.Cancelled;
        post.Status = PostStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeletePost(int id, ClinicHubDbContext db, CancellationToken ct)
    {
        var post = await db.Set<Post>().Include(p => p.Targets).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (post is null)
            return Results.NotFound();
        if (post.Targets.Any(t => t.Status is PostTargetStatus.Sent or PostTargetStatus.Sending or PostTargetStatus.Uncertain))
            return Results.Problem("Пост уже вышел (или мог выйти) — здесь он остаётся в журнале. Удалите его на площадках вручную.", statusCode: 409);
        db.Remove(post);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RetryTarget(int id, ClinicHubDbContext db, PublishingSignal signal, CancellationToken ct)
    {
        var target = await db.Set<PostTarget>().Include(t => t.Post).FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null)
            return Results.NotFound();
        if (target.Status is not (PostTargetStatus.Failed or PostTargetStatus.Uncertain or PostTargetStatus.Cancelled))
            return Results.Problem("Повторить можно только то, что не вышло.", statusCode: 409);
        target.Status = PostTargetStatus.Waiting;
        target.Attempts = 0;
        target.NextAttemptAt = null;
        target.Error = null;
        if (target.Post.Status != PostStatus.Queued)
            target.Post.Status = PostStatus.Queued;
        await db.SaveChangesAsync(ct);
        signal.Notify();
        return Results.NoContent();
    }

    private static async Task<IResult> CancelTarget(int id, ClinicHubDbContext db, CancellationToken ct)
    {
        var target = await db.Set<PostTarget>().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (target is null)
            return Results.NotFound();
        if (target.Status != PostTargetStatus.Waiting)
            return Results.Problem("Отменить можно только то, что ещё ждёт публикации.", statusCode: 409);
        target.Status = PostTargetStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    // ── общее ─────────────────────────────────────────────────────────────────

    internal static ChannelDto ToDto(Channel c, ChannelSecretProtector secrets)
    {
        ChannelSecret secret;
        try { secret = secrets.Unprotect(c.SecretProtected); }
        catch (InvalidOperationException) { secret = new ChannelSecret(); }
        return new ChannelDto
        {
            Id = c.Id,
            Kind = c.Kind,
            Title = c.Title,
            Target = c.Target,
            IsEnabled = c.IsEnabled,
            HasToken = !string.IsNullOrEmpty(secret.Token),
            HasProxy = !string.IsNullOrEmpty(secret.Proxy),
            AutoRefresh = secret.CanRefresh,
            TokenExpiresAt = c.TokenExpiresAt,
            CheckedAt = c.CheckedAt,
            CheckOk = c.CheckOk,
            CheckMessage = c.CheckMessage,
            RemoteTitle = c.RemoteTitle,
            Subscribers = c.Subscribers,
            Link = c.Link,
        };
    }

    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Cut(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}

public sealed record VkAuthSession(string ClientId, string State, string Verifier, DateTime CreatedAt);

/// <summary>Незавершённые входы через VK ID (state и code_verifier) — в памяти, 15 минут.</summary>
public sealed class VkAuthSessions
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<int, VkAuthSession> _sessions = new();

    public void Put(int channelId, VkAuthSession session)
    {
        foreach (var old in _sessions.Where(s => DateTime.UtcNow - s.Value.CreatedAt > Lifetime).ToList())
            _sessions.TryRemove(old.Key, out _);
        _sessions[channelId] = session;
    }

    public VkAuthSession? Take(int channelId) =>
        _sessions.TryRemove(channelId, out var session) && DateTime.UtcNow - session.CreatedAt <= Lifetime ? session : null;
}
