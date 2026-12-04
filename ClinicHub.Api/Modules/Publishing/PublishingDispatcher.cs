using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Core.Media;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>
/// Очередь публикаций: берёт публикации, которым пришло время, и отправляет их по одной.
/// Временные ошибки повторяет с паузами (1, 5, 15, 30, 60 минут; всего до 6 попыток), постоянные — сразу показывает.
/// Если ответ площадки потерян после отправки, публикация получает статус «неизвестно» и сама не повторяется.
/// </summary>
public sealed class PublishingDispatcher(
    ClinicHubDbContext db,
    IEnumerable<IChannelConnector> connectors,
    ChannelSecretProtector secrets,
    ChannelGate gate,
    TimeProvider time,
    ILogger<PublishingDispatcher> logger)
{
    public static readonly TimeSpan[] Backoff =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)];

    public const int MaxAttempts = 6;
    private const int BatchSize = 20;

    /// <summary>Опубликовать всё, чему пришло время. Возвращает, сколько публикаций обработано.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = Now();
        var due = await db.Set<PostTarget>()
            .Where(t => t.Status == PostTargetStatus.Waiting
                        && t.Post.Status == PostStatus.Queued
                        && (t.Post.PublishAt == null || t.Post.PublishAt <= now)
                        && (t.NextAttemptAt == null || t.NextAttemptAt <= now))
            .OrderBy(t => t.PostId).ThenBy(t => t.Id)
            .Select(t => t.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var id in due)
            await PublishOneAsync(id, ct);
        return due.Count;
    }

    /// <summary>После перезапуска: публикации, застрявшие «в отправке», могли выйти — помечаем «неизвестно».</summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken ct)
    {
        var stuck = await db.Set<PostTarget>().Where(t => t.Status == PostTargetStatus.Sending).ToListAsync(ct);
        foreach (var target in stuck)
        {
            target.Status = PostTargetStatus.Uncertain;
            target.Error = "Сервер перезапустился во время отправки. Пост мог выйти — проверьте канал, прежде чем повторять.";
        }
        if (stuck.Count > 0)
            await db.SaveChangesAsync(ct);
        return stuck.Count;
    }

    private async Task PublishOneAsync(int targetId, CancellationToken ct)
    {
        var channelId = await db.Set<PostTarget>().Where(t => t.Id == targetId).Select(t => (int?)t.ChannelId).FirstOrDefaultAsync(ct);
        if (channelId is null)
            return;
        // С каналом одновременно работает кто-то один (см. ChannelGate): сбор статистики мог только что продлить токен.
        using var turn = await gate.EnterAsync(channelId.Value, ct);

        var target = await db.Set<PostTarget>()
            .Include(t => t.Channel)
            .Include(t => t.Post)
            .FirstOrDefaultAsync(t => t.Id == targetId, ct);
        if (target is null || target.Status != PostTargetStatus.Waiting)
            return;

        var channel = target.Channel;
        await db.Entry(channel).ReloadAsync(ct);
        var connector = connectors.FirstOrDefault(c => c.Kind == channel.Kind);
        if (!channel.IsEnabled || connector is null)
        {
            Fail(target, !channel.IsEnabled ? "Канал выключен в панели." : $"Площадка {channel.Kind} не поддерживается.");
            await db.SaveChangesAsync(ct);
            return;
        }

        ChannelSecret secret;
        try
        {
            secret = secrets.Unprotect(channel.SecretProtected);
        }
        catch (InvalidOperationException ex)
        {
            Fail(target, ex.Message);
            await db.SaveChangesAsync(ct);
            return;
        }

        target.Status = PostTargetStatus.Sending;
        target.Attempts++;
        await db.SaveChangesAsync(ct);

        var photos = await db.Set<PostMedia>()
            .Where(m => m.PostId == target.PostId)
            .OrderBy(m => m.Position)
            .Select(m => new PublishPhoto(m.FileName, m.ContentType, m.Data))
            .ToListAsync(ct);
        var context = new ChannelContext(channel.Kind, channel.Target, secret, channel.Link);
        var request = new PublishRequest(target.Post.Text, photos, IdempotencyKey(target));

        try
        {
            var result = await connector.PublishAsync(context, request, ct);
            target.Status = PostTargetStatus.Sent;
            target.SentAt = Now();
            target.ExternalId = result.ExternalId;
            target.Url = result.Url;
            target.Error = null;
            target.NextAttemptAt = null;
            logger.LogInformation("Медиа-центр: пост #{Post} вышел в «{Channel}» {Url}", target.PostId, channel.Title, result.Url ?? "");
        }
        catch (PublishException ex)
        {
            Apply(target, ex);
            logger.LogWarning("Медиа-центр: пост #{Post} → «{Channel}»: {Error}", target.PostId, channel.Title, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            target.Status = PostTargetStatus.Uncertain;
            target.Error = "Сервер остановился во время отправки. Пост мог выйти — проверьте канал, прежде чем повторять.";
            SaveSecret(channel, context);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            // Непредвиденное (ошибка разбора ответа и т. п.): запрос мог уйти — не повторяем вслепую.
            target.Status = PostTargetStatus.Uncertain;
            target.Error = Cut($"Внутренняя ошибка при отправке ({ex.GetType().Name}: {ex.Message}). Проверьте канал, прежде чем повторять.");
            logger.LogError(ex, "Медиа-центр: пост #{Post} → «{Channel}»: внутренняя ошибка", target.PostId, channel.Title);
        }

        SaveSecret(channel, context);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Повтор одной публикации — один и тот же ключ (ВКонтакте по нему не создаст дубль).</summary>
    public static string IdempotencyKey(PostTarget target) => $"clinichub-{target.PostId}-{target.ChannelId}";

    public void Apply(PostTarget target, PublishException ex)
    {
        switch (ex.Failure)
        {
            case PublishFailure.Retry when target.Attempts < MaxAttempts:
                var pause = Backoff[Math.Clamp(target.Attempts, 1, Backoff.Length) - 1];
                if (ex.RetryAfter is { } retryAfter && retryAfter > pause)
                    pause = retryAfter;
                target.Status = PostTargetStatus.Waiting;
                target.NextAttemptAt = Now() + pause;
                target.Error = Cut(ex.Message);
                break;
            case PublishFailure.Retry:
                Fail(target, $"{ex.Message} Попыток: {target.Attempts}, больше не повторяем — нажмите «Повторить», когда площадка заработает.");
                break;
            case PublishFailure.Uncertain:
                target.Status = PostTargetStatus.Uncertain;
                target.NextAttemptAt = null;
                target.Error = Cut(ex.Message);
                break;
            default:
                Fail(target, ex.Message);
                break;
        }
    }

    private void SaveSecret(Channel channel, ChannelContext context)
    {
        if (!context.SecretChanged)
            return;
        channel.SecretProtected = secrets.Protect(context.Secret);
        channel.TokenExpiresAt = context.Secret.ExpiresAt;
    }

    private static void Fail(PostTarget target, string message)
    {
        target.Status = PostTargetStatus.Failed;
        target.NextAttemptAt = null;
        target.Error = Cut(message);
    }

    private static string Cut(string text) => text.Length <= 1000 ? text : text[..999] + "…";

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}

/// <summary>«Опубликовать сейчас» в панели будит очередь, не дожидаясь очередного круга.</summary>
public sealed class PublishingSignal
{
    private readonly SemaphoreSlim _gate = new(0, 1);

    public void Notify()
    {
        try { _gate.Release(); }
        catch (SemaphoreFullException) { /* уже разбужена */ }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _gate.WaitAsync(timeout, ct);
}

/// <summary>Фоновая очередь публикаций: круг каждые 20 секунд или сразу по сигналу из панели.</summary>
public sealed class PublishingWorker(
    IServiceScopeFactory scopes, DatabaseReadiness database, PublishingSignal signal, ILogger<PublishingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!await database.WaitAsync(ct))
            return;

        try
        {
            using var scope = scopes.CreateScope();
            var recovered = await scope.ServiceProvider.GetRequiredService<PublishingDispatcher>().RecoverInterruptedAsync(ct);
            if (recovered > 0)
                logger.LogWarning("Медиа-центр: {Count} публикаций прервал перезапуск — помечены «неизвестно», проверьте каналы.", recovered);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ОШИБКА медиа-центра при запуске: {Error}", ex.Message);
        }

        string? lastError = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<PublishingDispatcher>().RunAsync(ct);
                lastError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Одну и ту же ошибку (нет базы) не повторяем в журнале каждые 20 секунд.
                if (ex.Message != lastError)
                    logger.LogError(ex, "ОШИБКА очереди публикаций: {Error}", ex.Message);
                lastError = ex.Message;
            }

            try { await signal.WaitAsync(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
