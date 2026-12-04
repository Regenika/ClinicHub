using System.Net;
using System.Text;
using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Publishing;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Media;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClinicHub.Api.Tests;

/// <summary>Статистика медиа-центра (ADR-0019): площадки на поддельном HTTP, сбор — на базе в памяти. В сеть тесты не ходят.</summary>
public class PublishingStatsTests
{
    /// <summary>12:00 по Москве.</summary>
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 4);

    // ── площадки ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task VkReadsCountersOfCommunityPosts()
    {
        var http = new FakeHttp(req => req.RequestUri!.AbsolutePath.EndsWith("groups.getById")
            ? Json("""{"response":{"groups":[{"id":123,"name":"Регеника","screen_name":"regenika"}]}}""")
            : Json("""{"response":[{"id":789,"views":{"count":1204},"likes":{"count":38},"reposts":{"count":4},"comments":{"count":2}},{"id":790,"likes":{"count":1}}]}"""));
        var vk = new VkConnector(http, new Clock(Start)) { Throttle = TimeSpan.Zero };

        var stats = await vk.GetPostStatsAsync(Context(ChannelKind.Vk, "123"), ["789", "790", "не число"], CancellationToken.None);

        Assert.Equal(2, stats.Count);
        Assert.Equal(new PostStats(1204, 38, 4, 2), stats["789"]);
        Assert.Equal(new PostStats(null, 1, null, null), stats["790"]);
        var call = http.Requests.Last();
        Assert.EndsWith("/wall.getById", call.Url);
        Assert.Contains("posts=-123_789%2C-123_790", call.Body);
    }

    [Fact]
    public async Task VkUnderstandsItemsWrapperAndAsksInBatchesOfHundred()
    {
        var http = new FakeHttp(req => req.RequestUri!.AbsolutePath.EndsWith("groups.getById")
            ? Json("""{"response":[{"id":123,"name":"Регеника","screen_name":"regenika"}]}""")
            : Json("""{"response":{"items":[{"id":5,"views":{"count":7}}]}}"""));
        var vk = new VkConnector(http, new Clock(Start)) { Throttle = TimeSpan.Zero };
        var ids = Enumerable.Range(1, 150).Select(i => i.ToString()).ToList();

        var stats = await vk.GetPostStatsAsync(Context(ChannelKind.Vk, "123"), ids, CancellationToken.None);

        Assert.Equal(new PostStats(7, null, null, null), stats["5"]);
        Assert.Equal(2, http.Requests.Count(r => r.Url.EndsWith("/wall.getById")));
    }

    [Fact]
    public async Task MaxReadsViewsAndSkipsDeletedPosts()
    {
        var http = new FakeHttp(req => req.RequestUri!.AbsolutePath.EndsWith("mid.gone")
            ? Json("""{"code":"not.found","message":"Message not found"}""", HttpStatusCode.NotFound)
            : Json("""{"recipient":{"chat_id":-7100},"body":{"mid":"mid.77","text":"x"},"stat":{"views":52},"url":"https://max.ru/c/-7100/AZ"}"""));
        var max = new MaxConnector(http, new Clock(Start));

        var stats = await max.GetPostStatsAsync(Context(ChannelKind.Max, "-7100"), ["mid.77", "mid.gone"], CancellationToken.None);

        Assert.Equal(new PostStats(52, null, null, null), Assert.Single(stats).Value);
        Assert.Equal("https://platform-api2.max.ru/messages/mid.77", http.Requests[0].Url);
        Assert.All(http.Requests, r => Assert.Equal("token", r.Auth));
    }

    // ── сбор ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SubscribersSnapshotIsOneRowPerDay()
    {
        var (db, secrets) = NewDb();
        AddChannel(db, secrets, ChannelKind.Vk);
        var clock = new Clock(Start);
        var vk = new FakeConnector(ChannelKind.Vk) { Subscribers = 900 };
        var collector = Collector(db, secrets, clock, vk);

        Assert.Equal(1, await collector.CollectAsync(force: false, CancellationToken.None));
        var row = Assert.Single(db.Set<ChannelStat>().ToList());
        Assert.Equal(Today, row.Day);
        Assert.Equal(900, row.Subscribers);
        var channel = db.Set<Channel>().Single();
        Assert.Equal(900, channel.Subscribers);
        Assert.True(channel.CheckOk);

        clock.Now = Start.AddHours(1); // рано: площадку не дёргаем
        Assert.Equal(0, await collector.CollectAsync(force: false, CancellationToken.None));
        Assert.Equal(1, vk.Checks);

        clock.Now = Start.AddHours(7); // тот же день по Москве — строка обновляется, а не добавляется
        vk.Subscribers = 905;
        await collector.CollectAsync(force: false, CancellationToken.None);
        Assert.Equal(905, Assert.Single(db.Set<ChannelStat>().ToList()).Subscribers);

        clock.Now = Start.AddHours(24);
        vk.Subscribers = 910;
        await collector.CollectAsync(force: false, CancellationToken.None);
        Assert.Equal(2, db.Set<ChannelStat>().Count());
        Assert.Equal(910, db.Set<ChannelStat>().Single(s => s.Day == Today.AddDays(1)).Subscribers);
    }

    [Fact]
    public async Task PostNumbersAreRefreshedEveryThreeHoursForThirtyDays()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        var fresh = AddTarget(db, channel, "789", PostTargetStatus.Sent, Start.UtcDateTime.AddDays(-2));
        var old = AddTarget(db, channel, "100", PostTargetStatus.Sent, Start.UtcDateTime.AddDays(-45));
        var waiting = AddTarget(db, channel, null, PostTargetStatus.Waiting, null);
        var clock = new Clock(Start);
        var vk = new FakeConnector(ChannelKind.Vk);
        vk.Stats["789"] = new PostStats(120, 8, 1, 0);
        var collector = Collector(db, secrets, clock, vk);

        await collector.CollectAsync(force: false, CancellationToken.None);

        Assert.Equal(new[] { "789" }, Assert.Single(vk.StatCalls));
        Assert.Equal(120, fresh.Views);
        Assert.Equal(8, fresh.Likes);
        Assert.Equal(Start.UtcDateTime, fresh.StatsAt);
        Assert.Null(old.StatsAt);     // старше 30 дней — не следим
        Assert.Null(waiting.StatsAt); // ещё не вышел

        clock.Now = Start.AddHours(1);
        await collector.CollectAsync(force: false, CancellationToken.None);
        Assert.Single(vk.StatCalls); // рано

        clock.Now = Start.AddHours(4);
        vk.Stats["789"] = new PostStats(300, 9, 1, 2);
        await collector.CollectAsync(force: false, CancellationToken.None);
        Assert.Equal(2, vk.StatCalls.Count);
        Assert.Equal(300, fresh.Views);
        Assert.Equal(2, fresh.Comments);
    }

    [Fact]
    public async Task DeletedPostKeepsOldNumbersAndForceAsksAgain()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Max);
        var target = AddTarget(db, channel, "mid.1", PostTargetStatus.Sent, Start.UtcDateTime.AddDays(-1));
        target.Views = 40;
        db.SaveChanges();
        var max = new FakeConnector(ChannelKind.Max); // площадка пост не вернула
        var collector = Collector(db, secrets, new Clock(Start), max);

        await collector.CollectAsync(force: false, CancellationToken.None);
        Assert.Equal(40, target.Views);
        Assert.Equal(Start.UtcDateTime, target.StatsAt);

        await collector.CollectAsync(force: true, CancellationToken.None); // «Обновить сейчас» спрашивает, даже если недавно спрашивали
        Assert.Equal(2, max.StatCalls.Count);
        Assert.Equal(2, max.Checks);
    }

    [Fact]
    public async Task TelegramGivesSubscribersButNoPostNumbers()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Telegram);
        var target = AddTarget(db, channel, "42", PostTargetStatus.Sent, Start.UtcDateTime.AddDays(-1));
        var telegram = new PlainConnector(ChannelKind.Telegram, 154);

        await Collector(db, secrets, new Clock(Start), telegram).CollectAsync(force: false, CancellationToken.None);

        Assert.Equal(154, Assert.Single(db.Set<ChannelStat>().ToList()).Subscribers);
        Assert.Null(target.StatsAt);
        Assert.Null(target.Views);
    }

    [Fact]
    public async Task RevokedTokenIsShownOnChannelAndOtherChannelsAreStillCollected()
    {
        var (db, secrets) = NewDb();
        var broken = AddChannel(db, secrets, ChannelKind.Vk);
        var flaky = AddChannel(db, secrets, ChannelKind.Telegram);
        var fine = AddChannel(db, secrets, ChannelKind.Max);
        var vk = new FakeConnector(ChannelKind.Vk) { CheckError = new PublishException("ВКонтакте не принял токен.", PublishFailure.Fatal) };
        var telegram = new FakeConnector(ChannelKind.Telegram) { CheckError = new PublishException("нет связи", PublishFailure.Retry) };
        var max = new FakeConnector(ChannelKind.Max) { Subscribers = 41 };

        await Collector(db, secrets, new Clock(Start), vk, telegram, max).CollectAsync(force: false, CancellationToken.None);

        Assert.False(broken.CheckOk);
        Assert.Equal("ВКонтакте не принял токен.", broken.CheckMessage);
        Assert.Null(flaky.CheckOk); // временная ошибка статус канала не трогает
        var row = Assert.Single(db.Set<ChannelStat>().ToList());
        Assert.Equal(fine.Id, row.ChannelId);
        Assert.Equal(41, row.Subscribers);
    }

    [Fact]
    public async Task DisabledAndNotConnectedChannelsAreSkipped()
    {
        var (db, secrets) = NewDb();
        var disabled = AddChannel(db, secrets, ChannelKind.Vk);
        disabled.IsEnabled = false;
        var noToken = AddChannel(db, secrets, ChannelKind.Max);
        noToken.SecretProtected = secrets.Protect(new ChannelSecret());
        db.SaveChanges();
        var vk = new FakeConnector(ChannelKind.Vk);
        var max = new FakeConnector(ChannelKind.Max);

        Assert.Equal(0, await Collector(db, secrets, new Clock(Start), vk, max).CollectAsync(force: true, CancellationToken.None));

        Assert.Equal(0, vk.Checks + max.Checks);
        Assert.Empty(db.Set<ChannelStat>().ToList());
    }

    [Fact]
    public async Task TokenRefreshedDuringCollectionIsSaved()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        var vk = new FakeConnector(ChannelKind.Vk) { NewToken = "NEW" };

        await Collector(db, secrets, new Clock(Start), vk).CollectAsync(force: false, CancellationToken.None);

        Assert.Equal("NEW", secrets.Unprotect(channel.SecretProtected).Token);
    }

    [Fact]
    public async Task TokenRefreshedBeforeServerStopIsSaved()
    {
        var (db, secrets) = NewDb();
        AddChannel(db, secrets, ChannelKind.Vk);
        using var stop = new CancellationTokenSource();
        var vk = new FakeConnector(ChannelKind.Vk) { NewToken = "NEW", StopOnCheck = stop };

        // ВКонтакте уже выдал новый токен взамен одноразового, и тут сервер остановили.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Collector(db, secrets, new Clock(Start), vk).CollectAsync(force: true, stop.Token));

        db.ChangeTracker.Clear();
        Assert.Equal("NEW", secrets.Unprotect(db.Set<Channel>().Single().SecretProtected).Token);
    }

    [Fact]
    public async Task ManualCheckKeepsRefreshedTokenEvenWhenInterrupted()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        using var stop = new CancellationTokenSource();
        var vk = new FakeConnector(ChannelKind.Vk) { NewToken = "NEW", StopOnCheck = stop };

        // «Проверить» в «Каналах»: страницу закрыли посреди проверки, а токен уже продлён.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PublishingEndpoints.CheckAsync(channel, db, secrets, [vk], new ChannelGate(), new Clock(Start), stop.Token));

        db.ChangeTracker.Clear();
        Assert.Equal("NEW", secrets.Unprotect(db.Set<Channel>().Single().SecretProtected).Token);
    }

    [Fact]
    public async Task ManualCheckReadsTokenRefreshedByNeighbour()
    {
        var options = new DbContextOptionsBuilder<ClinicHubDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var secrets = new ChannelSecretProtector(new EphemeralDataProtectionProvider());
        using var db = new ClinicHubDbContext(options);
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        // Канал уже загружен запросом панели, а сбор статистики тем временем продлил токен и записал его в базу.
        using (var neighbour = new ClinicHubDbContext(options))
        {
            neighbour.Set<Channel>().Single().SecretProtected = secrets.Protect(new ChannelSecret { Token = "FRESH" });
            neighbour.SaveChanges();
        }
        var vk = new FakeConnector(ChannelKind.Vk);

        await PublishingEndpoints.CheckAsync(channel, db, secrets, [vk], new ChannelGate(), new Clock(Start), CancellationToken.None);

        Assert.Equal("FRESH", vk.SeenToken); // проверка шла со свежим токеном, а не с тем, что был в памяти
        Assert.True(channel.CheckOk);
    }

    // ── очередь к каналу и «Обновить сейчас» ────────────────────────────────

    [Fact]
    public async Task OnlyOneWorkerTalksToChannelAtATime()
    {
        var gate = new ChannelGate();
        var first = await gate.EnterAsync(1, CancellationToken.None);
        var otherChannel = await gate.EnterAsync(2, CancellationToken.None); // другой канал не ждёт

        var second = gate.EnterAsync(1, CancellationToken.None);
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose(); // повторное освобождение не пускает двоих
        var turn = await second.WaitAsync(TimeSpan.FromSeconds(5));
        var third = gate.EnterAsync(1, CancellationToken.None);
        Assert.False(third.IsCompleted);

        turn.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        otherChannel.Dispose();
    }

    [Fact]
    public async Task RefreshRequestWakesCollectorAndWaitsForItsRun()
    {
        var signal = new PublishingStatsSignal();
        Assert.False(await signal.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None)); // никто не просил

        var first = signal.RequestAsync();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        var run = signal.Begin();
        var second = signal.RequestAsync(); // пришла во время сбора — относится уже к следующему
        Assert.False(first.IsCompleted);

        run.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);

        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        signal.Begin().TrySetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RefreshStopsWaitingWhenPlatformsAreSlow()
    {
        var signal = new PublishingStatsSignal();
        // Сбор не успел — панель не ждёт вечно и узнаёт, что он ещё идёт.
        Assert.False(await signal.RequestAndWaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None));

        // Сама просьба при этом не потерялась.
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        var run = signal.Begin();
        var patient = signal.RequestAndWaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); // это уже к следующему сбору
        run.TrySetResult();
        Assert.True(await signal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        signal.Begin().TrySetResult();
        Assert.True(await patient);
    }

    // ── отчёт ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ReportCountsChangeAndViewsPerChannel()
    {
        var vk = new Channel { Id = 1, Kind = ChannelKind.Vk, Title = "ВКонтакте", IsEnabled = true, Subscribers = 922 };
        var telegram = new Channel { Id = 2, Kind = ChannelKind.Telegram, Title = "Telegram", IsEnabled = true, Subscribers = 150 };
        var retired = new Channel { Id = 3, Kind = ChannelKind.Max, Title = "Старый", IsEnabled = false };
        var stats = new List<ChannelStat>
        {
            Stat(1, Today.AddDays(-40), 800), // вне периода
            Stat(1, Today.AddDays(-10), 900),
            Stat(1, Today.AddDays(-1), 915),
            Stat(1, Today, 922),
            Stat(2, Today, 154),
        };
        var sent = new List<SentTargetRow>
        {
            Row(10, 1, ChannelKind.Vk, Start.UtcDateTime.AddDays(-3), views: 100),
            Row(10, 2, ChannelKind.Telegram, Start.UtcDateTime.AddDays(-3).AddMinutes(1), views: null),
            Row(11, 1, ChannelKind.Vk, Start.UtcDateTime.AddDays(-1), views: 50),
        };

        var report = PublishingStatsBuilder.Build([vk, telegram, retired], stats, sent,
            new HashSet<ChannelKind> { ChannelKind.Vk, ChannelKind.Max }, 30, Today);

        Assert.Equal(Today.AddDays(-29), report.From);
        Assert.Equal(Today, report.To);
        Assert.Equal(new[] { 1, 2 }, report.Channels.Select(c => c.ChannelId).ToArray()); // выключенный канал без данных скрыт

        var first = report.Channels[0];
        Assert.Equal(922, first.Subscribers);
        Assert.Equal(22, first.Delta);
        Assert.Equal(Today.AddDays(-10), first.DeltaSince);
        Assert.Equal(3, first.Points.Count);
        Assert.Equal(2, first.Posts);
        Assert.Equal(150L, first.Views);
        Assert.True(first.ViewsSupported);

        var second = report.Channels[1];
        Assert.Equal(154, second.Subscribers); // снимок важнее числа из последней проверки
        Assert.Null(second.Delta);
        Assert.Null(second.Views);
        Assert.False(second.ViewsSupported);

        Assert.Equal(new[] { 11, 10 }, report.Posts.Select(p => p.PostId).ToArray()); // свежие сверху
        Assert.Equal(2, report.Posts[1].Targets.Count);
        Assert.Equal(Start.UtcDateTime.AddDays(-3), report.Posts[1].SentAt);
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData(7, 7)]
    [InlineData(90, 90)]
    [InlineData(15, 30)]
    [InlineData(100000, 30)]
    public void PeriodIsOneOfThree(int? asked, int expected) => Assert.Equal(expected, PublishingStatsBuilder.NormalizeDays(asked));

    // ── помощники ─────────────────────────────────────────────────────────────

    private static ChannelContext Context(ChannelKind kind, string target) => new(kind, target, new ChannelSecret { Token = "token" });

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (ClinicHubDbContext Db, ChannelSecretProtector Secrets) NewDb() =>
        (new ClinicHubDbContext(new DbContextOptionsBuilder<ClinicHubDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
            new ChannelSecretProtector(new EphemeralDataProtectionProvider()));

    private static PublishingStatsCollector Collector(ClinicHubDbContext db, ChannelSecretProtector secrets, Clock clock,
        params IChannelConnector[] connectors) =>
        new(db, connectors, secrets, new ChannelGate(), clock, NullLogger<PublishingStatsCollector>.Instance);

    private static Channel AddChannel(ClinicHubDbContext db, ChannelSecretProtector secrets, ChannelKind kind)
    {
        var channel = new Channel
        {
            Kind = kind, Title = kind.ToString(), Target = kind == ChannelKind.Max ? "-7100" : "@regenika",
            SecretProtected = secrets.Protect(new ChannelSecret { Token = "OLD" }), CreatedAt = Start.UtcDateTime,
        };
        db.Add(channel);
        db.SaveChanges();
        return channel;
    }

    private static PostTarget AddTarget(ClinicHubDbContext db, Channel channel, string? externalId, PostTargetStatus status, DateTime? sentAt)
    {
        var post = new Post { Text = "Пост", Status = PostStatus.Queued, CreatedAt = Start.UtcDateTime, UpdatedAt = Start.UtcDateTime, CreatedBy = "тест" };
        var target = new PostTarget { Post = post, ChannelId = channel.Id, Status = status, ExternalId = externalId, SentAt = sentAt };
        db.Add(target);
        db.SaveChanges();
        return target;
    }

    private static ChannelStat Stat(int channelId, DateOnly day, int subscribers) =>
        new() { ChannelId = channelId, Day = day, Subscribers = subscribers, CollectedAt = Start.UtcDateTime };

    private static SentTargetRow Row(int postId, int channelId, ChannelKind kind, DateTime sentAt, int? views) =>
        new(postId, "Текст поста " + postId, new PostTargetDto
        {
            ChannelId = channelId, Kind = kind, ChannelTitle = kind.ToString(), Status = PostTargetStatus.Sent, SentAt = sentAt, Views = views,
        });

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Площадка, которая отдаёт и подписчиков, и числа постов (как ВКонтакте и MAX).</summary>
    private sealed class FakeConnector(ChannelKind kind) : IChannelConnector, IPostStatsSource
    {
        public ChannelKind Kind => kind;
        public int Subscribers { get; set; } = 100;
        public int Checks { get; private set; }
        public PublishException? CheckError { get; init; }
        public string? NewToken { get; init; }
        /// <summary>Проверку обрывают сразу после продления токена: сервер остановили или страницу закрыли.</summary>
        public CancellationTokenSource? StopOnCheck { get; init; }
        public string? SeenToken { get; private set; }
        public Dictionary<string, PostStats> Stats { get; } = new();
        public List<string[]> StatCalls { get; } = new();

        public Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct)
        {
            Checks++;
            SeenToken = channel.Secret.Token;
            if (NewToken is not null)
                channel.UpdateSecret(channel.Secret with { Token = NewToken });
            if (StopOnCheck is not null)
            {
                StopOnCheck.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            if (CheckError is not null)
                throw CheckError;
            return Task.FromResult(new ChannelInfo("Регеника", Subscribers, null));
        }

        public Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, PostStats>> GetPostStatsAsync(
            ChannelContext channel, IReadOnlyList<string> externalIds, CancellationToken ct)
        {
            StatCalls.Add(externalIds.ToArray());
            return Task.FromResult<IReadOnlyDictionary<string, PostStats>>(
                Stats.Where(s => externalIds.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value));
        }
    }

    /// <summary>Площадка без чисел постов (как Telegram для ботов).</summary>
    private sealed class PlainConnector(ChannelKind kind, int subscribers) : IChannelConnector
    {
        public ChannelKind Kind => kind;

        public Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct) =>
            Task.FromResult(new ChannelInfo("Регеника", subscribers, "https://t.me/regenika"));

        public Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : IPublishingHttp
    {
        public List<(string Url, string Body, string? Auth)> Requests { get; } = new();
        private Func<HttpRequestMessage, HttpResponseMessage> Respond { get; } = respond;

        public HttpClient Create(string? proxy) => new(new Handler(this), disposeHandler: true);

        private sealed class Handler(FakeHttp owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
                var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.First() : null;
                owner.Requests.Add((request.RequestUri!.ToString(), body, auth));
                return owner.Respond(request);
            }
        }
    }
}
