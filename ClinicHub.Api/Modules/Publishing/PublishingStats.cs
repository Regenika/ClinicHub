using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Api.Modules.Shared;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Media;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>
/// Сбор статистики медиа-центра (ADR-0019): снимок числа подписчиков каждого канала — одна строка на день,
/// и просмотры с реакциями постов, вышедших за последние 30 дней.
/// Заодно это регулярная проверка каналов: отозванный токен или удалённый из канала бот будут видны в «Каналах»
/// раньше, чем сорвётся очередной пост.
/// </summary>
public sealed class PublishingStatsCollector(
    ClinicHubDbContext db,
    IEnumerable<IChannelConnector> connectors,
    ChannelSecretProtector secrets,
    ChannelGate gate,
    TimeProvider time,
    ILogger<PublishingStatsCollector> logger)
{
    /// <summary>Подписчиков переспрашиваем не чаще. Строка за день обновляется, к вечеру в ней — итог дня.</summary>
    public static readonly TimeSpan SubscribersEvery = TimeSpan.FromHours(6);

    public static readonly TimeSpan PostStatsEvery = TimeSpan.FromHours(3);

    /// <summary>За постами старше следим не дольше: дальше числа почти не меняются.</summary>
    public const int PostStatsDays = 30;

    private const int PostBatch = 200;

    /// <summary>Два сбора одновременно не идут: иначе два снимка за один день.</summary>
    private static readonly SemaphoreSlim Running = new(1, 1);

    /// <summary>
    /// Собрать то, чему пришло время; force — всё сразу (кнопка «Обновить сейчас»). Возвращает число опрошенных каналов.
    /// Ошибка одного канала не мешает остальным.
    /// </summary>
    public async Task<int> CollectAsync(bool force, CancellationToken ct)
    {
        await Running.WaitAsync(ct);
        try
        {
            var channels = await db.Set<Channel>().Where(c => c.IsEnabled).OrderBy(c => c.Id).ToListAsync(ct);
            var asked = 0;
            foreach (var channel in channels)
            {
                ct.ThrowIfCancellationRequested();
                // С каналом одновременно работает кто-то один (см. ChannelGate); публикация могла только что продлить токен.
                using var turn = await gate.EnterAsync(channel.Id, ct);
                try
                {
                    await db.Entry(channel).ReloadAsync(ct);
                    if (db.Entry(channel).State != EntityState.Detached && channel.IsEnabled
                        && await CollectChannelAsync(channel, force, ct))
                        asked++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    await SaveAsync(channel); // сервер останавливается — продлённый токен всё равно не теряем
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Медиа-центр: статистика канала «{Channel}» не собрана: {Error}", channel.Title, ex.Message);
                }
                await SaveAsync(channel);
            }
            return asked;
        }
        finally
        {
            Running.Release();
        }
    }

    /// <summary>Сохраняем по каналу: и то, что успели собрать, и продлённый токен.</summary>
    private async Task SaveAsync(Channel channel)
    {
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Медиа-центр: статистика канала «{Channel}» не сохранена: {Error}", channel.Title, ex.Message);
            db.ChangeTracker.Clear();
        }
    }

    private async Task<bool> CollectChannelAsync(Channel channel, bool force, CancellationToken ct)
    {
        var connector = connectors.FirstOrDefault(c => c.Kind == channel.Kind);
        if (connector is null)
            return false;

        ChannelSecret secret;
        try
        {
            secret = secrets.Unprotect(channel.SecretProtected);
        }
        catch (InvalidOperationException)
        {
            return false; // токен не расшифровать — об этом скажет «Проверить» в «Каналах»
        }
        if (string.IsNullOrWhiteSpace(secret.Token) && !secret.CanRefresh)
            return false; // канал ещё не подключён

        var now = time.GetUtcNow().UtcDateTime;
        var today = MoscowTime.Date(now);
        var context = new ChannelContext(channel.Kind, channel.Target, secret, channel.Link);
        var asked = false;
        try
        {
            var snapshot = await db.Set<ChannelStat>().FirstOrDefaultAsync(s => s.ChannelId == channel.Id && s.Day == today, ct);
            if (force || snapshot is null || now - snapshot.CollectedAt >= SubscribersEvery)
            {
                asked = true;
                await SubscribersAsync(channel, connector, context, snapshot, today, now, ct);
            }

            if (connector is IPostStatsSource source)
            {
                var since = now.AddDays(-PostStatsDays);
                var staleBefore = now - PostStatsEvery;
                var targets = await db.Set<PostTarget>()
                    .Where(t => t.ChannelId == channel.Id && t.Status == PostTargetStatus.Sent && t.SentAt >= since
                                && t.ExternalId != null && t.ExternalId != ""
                                && (force || t.StatsAt == null || t.StatsAt < staleBefore))
                    .OrderBy(t => t.Id)
                    .Take(PostBatch)
                    .ToListAsync(ct);
                if (targets.Count > 0)
                {
                    asked = true;
                    var stats = await source.GetPostStatsAsync(context, targets.Select(t => t.ExternalId!).ToList(), ct);
                    foreach (var target in targets)
                    {
                        target.StatsAt = now;
                        if (!stats.TryGetValue(target.ExternalId!, out var s))
                            continue; // пост удалили на площадке — прежние числа остаются
                        target.Views = s.Views ?? target.Views;
                        target.Likes = s.Likes ?? target.Likes;
                        target.Reposts = s.Reposts ?? target.Reposts;
                        target.Comments = s.Comments ?? target.Comments;
                    }
                }
            }
        }
        finally
        {
            secrets.SaveIfChanged(channel, context);
        }
        return asked;
    }

    private async Task SubscribersAsync(Channel channel, IChannelConnector connector, ChannelContext context,
        ChannelStat? snapshot, DateOnly today, DateTime now, CancellationToken ct)
    {
        ChannelInfo info;
        try
        {
            info = await connector.CheckAsync(context, ct);
        }
        catch (PublishException ex) when (ex.Failure == PublishFailure.Fatal)
        {
            // Токен отозван, бота убрали из канала и т. п. — это должен увидеть человек в «Каналах».
            // Временные ошибки (нет связи) статус канала не трогают: следующий сбор попробует снова.
            channel.CheckedAt = now;
            channel.CheckOk = false;
            channel.CheckMessage = Cut(ex.Message, 500);
            throw;
        }

        channel.CheckedAt = now;
        channel.CheckOk = info.Warning is null;
        channel.CheckMessage = info.Warning ?? "Канал доступен, можно публиковать.";
        channel.RemoteTitle = Cut(info.Title, 200);
        channel.Link = Cut(info.Link, 300);
        if (info.Subscribers is not { } subscribers)
            return; // площадка не назвала число — снимка за этот раз нет

        channel.Subscribers = subscribers;
        if (snapshot is null)
            db.Add(new ChannelStat { ChannelId = channel.Id, Day = today, Subscribers = subscribers, CollectedAt = now });
        else
        {
            snapshot.Subscribers = subscribers;
            snapshot.CollectedAt = now;
        }
    }

    private static string? Cut(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}

/// <summary>Фоновый сбор статистики: раз в полчаса смотрит, чему пришло время (сам сбор — раз в 3–6 часов).</summary>
public sealed class PublishingStatsWorker(
    IServiceScopeFactory scopes, DatabaseReadiness database, PublishingStatsSignal signal,
    ILogger<PublishingStatsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!await database.WaitAsync(ct))
            return;

        bool forced;
        try { forced = await signal.WaitAsync(FirstDelay, ct); }
        catch (OperationCanceledException) { return; }

        string? lastError = null;
        while (!ct.IsCancellationRequested)
        {
            // forced — нажали «Обновить сейчас»: собираем всё и сообщаем ждущим, когда закончили.
            var waiting = forced ? signal.Begin() : null;
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<PublishingStatsCollector>().CollectAsync(forced, ct);
                lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Одну и ту же ошибку (нет базы) не повторяем в журнале каждые полчаса.
                if (ex.Message != lastError)
                    logger.LogError(ex, "ОШИБКА сбора статистики медиа-центра: {Error}", ex.Message);
                lastError = ex.Message;
            }
            finally
            {
                waiting?.TrySetResult();
            }

            try { forced = await signal.WaitAsync(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}

/// <summary>Одна вышедшая публикация для отчёта: пост, его текст и числа по каналу.</summary>
public sealed record SentTargetRow(int PostId, string Text, PostTargetDto Target);

/// <summary>Собирает отчёт «Статистика» из снимков и вышедших постов. Чистая функция — проверяется тестами без базы.</summary>
public static class PublishingStatsBuilder
{
    public static readonly int[] Periods = [7, 30, 90];
    public const int MaxPosts = 100;

    /// <summary>Период из запроса: только 7, 30 или 90 дней; всё остальное — 30.</summary>
    public static int NormalizeDays(int? days) => days is { } d && Periods.Contains(d) ? d : 30;

    /// <param name="stats">Снимки подписчиков (любые — лишние по дате отбрасываются).</param>
    /// <param name="sent">Вышедшие за период публикации.</param>
    /// <param name="viewKinds">Площадки, которые отдают просмотры постов.</param>
    /// <param name="today">Сегодня по Москве — правая граница периода.</param>
    public static PublishingStatsDto Build(
        IReadOnlyList<Channel> channels,
        IReadOnlyList<ChannelStat> stats,
        IReadOnlyList<SentTargetRow> sent,
        IReadOnlySet<ChannelKind> viewKinds,
        int days,
        DateOnly today)
    {
        var from = today.AddDays(-(days - 1));
        var report = new PublishingStatsDto { Days = days, From = from, To = today };

        foreach (var channel in channels)
        {
            var points = stats
                .Where(s => s.ChannelId == channel.Id && s.Day >= from && s.Day <= today)
                .OrderBy(s => s.Day)
                .ToList();
            var mine = sent.Where(r => r.Target.ChannelId == channel.Id).ToList();
            if (!channel.IsEnabled && points.Count == 0 && mine.Count == 0)
                continue; // выключенный канал без данных за период в отчёте не нужен

            var supportsViews = viewKinds.Contains(channel.Kind);
            report.Channels.Add(new ChannelStatsDto
            {
                ChannelId = channel.Id,
                Kind = channel.Kind,
                Title = channel.Title,
                IsEnabled = channel.IsEnabled,
                Link = channel.Link,
                Subscribers = points.Count > 0 ? points[^1].Subscribers : channel.Subscribers,
                CollectedAt = points.Count > 0 ? points[^1].CollectedAt : channel.CheckedAt,
                Delta = points.Count >= 2 ? points[^1].Subscribers - points[0].Subscribers : null,
                DeltaSince = points.Count >= 2 ? points[0].Day : null,
                Points = points.Select(p => new ChannelStatPointDto { Day = p.Day, Subscribers = p.Subscribers }).ToList(),
                Posts = mine.Count,
                ViewsSupported = supportsViews,
                Views = supportsViews && mine.Any(r => r.Target.Views is not null) ? mine.Sum(r => (long)(r.Target.Views ?? 0)) : null,
            });
        }

        report.UpdatedAt = stats.Count > 0 ? stats.Max(s => s.CollectedAt) : null;
        report.Posts = sent
            .GroupBy(r => r.PostId)
            .Select(g => new PostStatsRowDto
            {
                PostId = g.Key,
                Text = g.First().Text,
                SentAt = g.Min(r => r.Target.SentAt ?? DateTime.MinValue),
                Targets = g.Select(r => r.Target).OrderBy(t => t.Kind).ThenBy(t => t.ChannelTitle).ToList(),
            })
            .OrderByDescending(p => p.SentAt)
            .Take(MaxPosts)
            .ToList();
        return report;
    }
}
