using System.Net;
using System.Text;
using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Publishing;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Core.Media;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClinicHub.Api.Tests;

/// <summary>Медиа-центр (ADR-0018): площадки на поддельном HTTP, очередь публикаций на базе в памяти. В сеть тесты не ходят.</summary>
public class PublishingTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly ManualTime Time = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));

    // ── Telegram ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task TelegramTextOnlyGoesAsMessageWithLink()
    {
        var http = new FakeHttp((req, _) => FakeHttp.Json("""{"ok":true,"result":{"message_id":42}}"""));
        var result = await new TelegramConnector(http).PublishAsync(
            Context(ChannelKind.Telegram, "https://t.me/regenika", "123:ABC"), Request("Скидки недели"), CancellationToken.None);

        var call = Assert.Single(http.Requests);
        Assert.EndsWith("/bot123:ABC/sendMessage", call.Url);
        Assert.Contains("chat_id=%40regenika", call.Body);
        Assert.Contains("text=", call.Body);
        Assert.Equal("42", result.ExternalId);
        Assert.Equal("https://t.me/regenika/42", result.Url);
    }

    [Fact]
    public async Task TelegramOnePhotoWithShortTextUsesCaption()
    {
        var http = new FakeHttp((req, _) => FakeHttp.Json("""{"ok":true,"result":{"message_id":7}}"""));
        await new TelegramConnector(http).PublishAsync(
            Context(ChannelKind.Telegram, "@regenika", "t"), Request("Новая процедура", photos: 1), CancellationToken.None);

        var call = Assert.Single(http.Requests);
        Assert.EndsWith("/sendPhoto", call.Url);
        Assert.Contains("caption", call.Body);
        Assert.Contains("Новая процедура", call.Body);
        Assert.Contains("photo1.jpg", call.Body);
    }

    [Fact]
    public async Task TelegramAlbumWithLongTextSendsTextSeparately()
    {
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsolutePath.EndsWith("sendMediaGroup")
            ? FakeHttp.Json("""{"ok":true,"result":[{"message_id":10},{"message_id":11},{"message_id":12}]}""")
            : FakeHttp.Json("""{"ok":true,"result":{"message_id":13}}"""));
        var text = new string('а', PublishingRules.TelegramCaptionLimit + 1);
        var result = await new TelegramConnector(http).PublishAsync(
            Context(ChannelKind.Telegram, "-1001234567890", "t"), Request(text, photos: 3), CancellationToken.None);

        Assert.Equal(2, http.Requests.Count);
        Assert.EndsWith("/sendMediaGroup", http.Requests[0].Url);
        Assert.Contains("attach://p2", http.Requests[0].Body);
        Assert.DoesNotContain("caption", http.Requests[0].Body);
        Assert.EndsWith("/sendMessage", http.Requests[1].Url);
        Assert.Equal("10", result.ExternalId);
        Assert.Equal("https://t.me/c/1234567890/10", result.Url);
    }

    [Fact]
    public async Task TelegramRateLimitIsRetriedAfterPause()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json(
            """{"ok":false,"error_code":429,"description":"Too Many Requests: retry after 7","parameters":{"retry_after":7}}""",
            HttpStatusCode.TooManyRequests));
        var ex = await Assert.ThrowsAsync<PublishException>(() => new TelegramConnector(http).PublishAsync(
            Context(ChannelKind.Telegram, "@regenika", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Retry, ex.Failure);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task TelegramForbiddenNeedsHuman()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json(
            """{"ok":false,"error_code":403,"description":"Forbidden: bot is not a member of the channel chat"}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<PublishException>(() => new TelegramConnector(http).PublishAsync(
            Context(ChannelKind.Telegram, "@regenika", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Fatal, ex.Failure);
        Assert.Contains("администратором", ex.Message);
    }

    [Fact]
    public async Task LostAnswerAfterSendingIsUncertainButNoConnectionIsRetry()
    {
        var lost = new FakeHttp((_, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded, "connection reset"));
        var ex = await Assert.ThrowsAsync<PublishException>(() => new TelegramConnector(lost).PublishAsync(
            Context(ChannelKind.Telegram, "@regenika", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Uncertain, ex.Failure);

        var offline = new FakeHttp((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        ex = await Assert.ThrowsAsync<PublishException>(() => new TelegramConnector(offline).PublishAsync(
            Context(ChannelKind.Telegram, "@regenika", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Retry, ex.Failure);
    }

    [Fact]
    public async Task TelegramCheckWarnsWhenBotIsNotAdmin()
    {
        var http = new FakeHttp((req, _) => req.RequestUri!.AbsolutePath.Split('/').Last() switch
        {
            "getMe" => FakeHttp.Json("""{"ok":true,"result":{"id":555,"is_bot":true}}"""),
            "getChat" => FakeHttp.Json("""{"ok":true,"result":{"id":-1001,"type":"channel","title":"Регеника","username":"regenika"}}"""),
            "getChatMemberCount" => FakeHttp.Json("""{"ok":true,"result":1234}"""),
            _ => FakeHttp.Json("""{"ok":true,"result":{"status":"member"}}"""),
        });
        var info = await new TelegramConnector(http).CheckAsync(Context(ChannelKind.Telegram, "regenika", "t"), CancellationToken.None);

        Assert.Equal("Регеника", info.Title);
        Assert.Equal(1234, info.Subscribers);
        Assert.Equal("https://t.me/regenika", info.Link);
        Assert.NotNull(info.Warning);
    }

    [Theory]
    [InlineData("https://t.me/regenika", "@regenika")]
    [InlineData("regenika", "@regenika")]
    [InlineData("@regenika", "@regenika")]
    [InlineData("-1001234567890", "-1001234567890")]
    public void TelegramTargetIsNormalized(string input, string expected) =>
        Assert.Equal(expected, TelegramConnector.NormalizeTarget(input));

    // ── ВКонтакте ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task VkUploadsPhotoAndPostsFromCommunity()
    {
        var http = new FakeHttp((req, body) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("https://upload.example/"))
                return FakeHttp.Json("""{"server":777,"photo":"[{\"photo\":\"x\"}]","hash":"h1"}""");
            return url.Split('/').Last() switch
            {
                "groups.getById" => FakeHttp.Json("""{"response":{"groups":[{"id":123,"name":"Регеника","screen_name":"regenika","members_count":900,"is_admin":1,"admin_level":3}],"profiles":[]}}"""),
                "photos.getWallUploadServer" => FakeHttp.Json("""{"response":{"upload_url":"https://upload.example/u1","album_id":-14,"user_id":1}}"""),
                "photos.saveWallPhoto" => FakeHttp.Json("""{"response":[{"id":456,"owner_id":-123}]}"""),
                "wall.post" => FakeHttp.Json("""{"response":{"post_id":789}}"""),
                _ => FakeHttp.Json("""{"error":{"error_code":3,"error_msg":"Unknown method"}}"""),
            };
        });
        var vk = new VkConnector(http, Time) { Throttle = TimeSpan.Zero };
        var result = await vk.PublishAsync(Context(ChannelKind.Vk, "https://vk.com/club123", "user-token"),
            Request("Акция", photos: 1, key: "clinichub-5-2"), CancellationToken.None);

        Assert.Equal(new[] { "groups.getById", "photos.getWallUploadServer", "u1", "photos.saveWallPhoto", "wall.post" },
            http.Requests.Select(r => r.Url.Split('/').Last()).ToArray());
        var post = http.Requests.Last().Body;
        Assert.Contains("owner_id=-123", post);
        Assert.Contains("from_group=1", post);
        Assert.Contains("attachments=photo-123_456", post);
        Assert.Contains("guid=clinichub-5-2", post);
        Assert.Contains("access_token=user-token", post);
        Assert.Equal("789", result.ExternalId);
        Assert.Equal("https://vk.com/wall-123_789", result.Url);
    }

    [Fact]
    public async Task VkRefreshesExpiredVkIdTokenAndKeepsNewOne()
    {
        var http = new FakeHttp((req, body) => req.RequestUri!.Host == "id.vk.com"
            ? FakeHttp.Json("""{"access_token":"NEW","refresh_token":"R2","expires_in":3600,"user_id":1}""")
            : FakeHttp.Json("""{"response":[{"id":123,"name":"Регеника","screen_name":"regenika","members_count":900,"is_admin":1,"admin_level":2}]}"""));
        var context = new ChannelContext(ChannelKind.Vk, "123", new ChannelSecret
        {
            Token = "OLD", RefreshToken = "R1", ClientId = "5100", DeviceId = "dev",
            ExpiresAt = Time.GetUtcNow().UtcDateTime.AddMinutes(-1),
        });
        var info = await new VkConnector(http, Time) { Throttle = TimeSpan.Zero }.CheckAsync(context, CancellationToken.None);

        Assert.Equal("https://id.vk.com/oauth2/auth", http.Requests[0].Url);
        Assert.Contains("grant_type=refresh_token", http.Requests[0].Body);
        Assert.Contains("refresh_token=R1", http.Requests[0].Body);
        Assert.Contains("access_token=NEW", http.Requests[1].Body);
        Assert.True(context.SecretChanged);
        Assert.Equal("NEW", context.Secret.Token);
        Assert.Equal("R2", context.Secret.RefreshToken);
        Assert.Equal(Time.GetUtcNow().UtcDateTime.AddHours(1), context.Secret.ExpiresAt);
        Assert.Null(info.Warning);
        Assert.Equal(900, info.Subscribers);
    }

    [Fact]
    public async Task VkErrorsAreClassified()
    {
        async Task<PublishException> Fail(int code)
        {
            var http = new FakeHttp((_, _) => FakeHttp.Json($$$"""{"error":{"error_code":{{{code}}},"error_msg":"test"}}"""));
            return await Assert.ThrowsAsync<PublishException>(() => new VkConnector(http, Time) { Throttle = TimeSpan.Zero }
                .PublishAsync(Context(ChannelKind.Vk, "123", "t"), Request("x"), CancellationToken.None));
        }

        Assert.Equal(PublishFailure.Fatal, (await Fail(5)).Failure);
        Assert.Equal(PublishFailure.Fatal, (await Fail(27)).Failure);
        var flood = await Fail(9);
        Assert.Equal(PublishFailure.Retry, flood.Failure);
        Assert.Equal(TimeSpan.FromMinutes(30), flood.RetryAfter);
    }

    [Theory]
    [InlineData("https://vk.com/club123", "123")]
    [InlineData("public456", "456")]
    [InlineData("https://vk.com/regenika/", "regenika")]
    [InlineData("-789", "789")]
    public void VkTargetIsNormalized(string input, string expected) =>
        Assert.Equal(expected, VkConnector.NormalizeTarget(input));

    [Fact]
    public void VkIdLinkUsesPkceAndRedirectIsParsed()
    {
        var auth = VkId.CreateAuthRequest("5100");
        Assert.StartsWith("https://id.vk.com/authorize?", auth.Url);
        Assert.Contains("code_challenge_method=S256", auth.Url);
        Assert.Contains("client_id=5100", auth.Url);
        Assert.DoesNotContain(auth.Verifier, auth.Url);

        var parsed = VkId.ParseRedirect("https://oauth.vk.com/blank.html?code=vk2.a.abc&expires_in=600&device_id=dev1&state=s1&type=code_v2");
        Assert.NotNull(parsed);
        Assert.Equal(("vk2.a.abc", "dev1", "s1"), parsed.Value);
        Assert.Null(VkId.ParseRedirect("https://oauth.vk.com/blank.html"));
    }

    // ── MAX ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MaxUploadsPhotoAndWaitsUntilAttachmentIsReady()
    {
        var messages = 0;
        var http = new FakeHttp((req, body) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("https://upload.example/"))
                return FakeHttp.Json("""{"photos":{"abc":{"token":"T1"}}}""");
            if (url.Contains("/uploads?type=image"))
                return FakeHttp.Json("""{"url":"https://upload.example/max1"}""");
            messages++;
            return messages == 1
                ? FakeHttp.Json("""{"code":"attachment.not.ready","message":"Key: errors.process.attachment.file.not.processed"}""", HttpStatusCode.BadRequest)
                : FakeHttp.Json("""{"message":{"body":{"mid":"mid.77","text":"x"},"url":"https://max.ru/c/-7100/AZ"}}""");
        });
        var max = new MaxConnector(http, Time) { NotReadyDelays = [TimeSpan.Zero, TimeSpan.Zero] };
        var result = await max.PublishAsync(Context(ChannelKind.Max, "-7100", "bot-token"), Request("Привет", photos: 1), CancellationToken.None);

        Assert.All(http.Requests, r => Assert.Equal("bot-token", r.Auth));
        var send = http.Requests.Last();
        Assert.Equal("https://platform-api2.max.ru/messages?chat_id=-7100", send.Url);
        Assert.Contains("\"photos\":{\"abc\":{\"token\":\"T1\"}}", send.Body);
        Assert.Contains("\"text\":", send.Body);
        Assert.Equal(2, messages);
        Assert.Equal("mid.77", result.ExternalId);
        Assert.Equal("https://max.ru/c/-7100/AZ", result.Url);
    }

    [Fact]
    public async Task MaxUntrustedCertificateExplainsWhatToInstall()
    {
        var http = new FakeHttp((_, _) => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "The remote certificate is invalid"));
        var ex = await Assert.ThrowsAsync<PublishException>(() => new MaxConnector(http, Time)
            .PublishAsync(Context(ChannelKind.Max, "-7100", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Fatal, ex.Failure);
        Assert.Contains("Минцифры", ex.Message);
    }

    [Fact]
    public async Task MaxNeedsNumericChatId()
    {
        var http = new FakeHttp((_, _) => FakeHttp.Json("{}"));
        var ex = await Assert.ThrowsAsync<PublishException>(() => new MaxConnector(http, Time)
            .PublishAsync(Context(ChannelKind.Max, "@regenika", "t"), Request("x"), CancellationToken.None));
        Assert.Equal(PublishFailure.Fatal, ex.Failure);
        Assert.Empty(http.Requests);
    }

    // ── очередь публикаций ───────────────────────────────────────────────────

    [Fact]
    public async Task DispatcherPublishesDuePostsAndKeepsScheduledOnes()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Telegram);
        var now = Time.GetUtcNow().UtcDateTime;
        var due = AddPost(db, channel, publishAt: null);
        var later = AddPost(db, channel, publishAt: now.AddHours(2));
        var draft = AddPost(db, channel, publishAt: null, status: PostStatus.Draft);
        await db.SaveChangesAsync();

        var connector = new FakeConnector(ChannelKind.Telegram, _ => new PublishResult("42", "https://t.me/regenika/42"));
        await Dispatcher(db, secrets, connector).RunAsync(CancellationToken.None);

        var sent = Target(db, due);
        Assert.Equal(PostTargetStatus.Sent, sent.Status);
        Assert.Equal("https://t.me/regenika/42", sent.Url);
        Assert.Equal(1, sent.Attempts);
        Assert.Equal(PostTargetStatus.Waiting, Target(db, later).Status);
        Assert.Equal(PostTargetStatus.Waiting, Target(db, draft).Status);
        Assert.Single(connector.Calls);
        Assert.Equal($"clinichub-{due}-{channel.Id}", connector.Calls[0].IdempotencyKey);
        Assert.Single(connector.Calls[0].Photos);
    }

    [Fact]
    public async Task DispatcherRetriesWithPausesThenGivesUp()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        var post = AddPost(db, channel, publishAt: null);
        await db.SaveChangesAsync();
        var connector = new FakeConnector(ChannelKind.Vk, _ => throw new PublishException("нет связи", PublishFailure.Retry));
        var dispatcher = Dispatcher(db, secrets, connector);

        await dispatcher.RunAsync(CancellationToken.None);
        var target = Target(db, post);
        Assert.Equal(PostTargetStatus.Waiting, target.Status);
        Assert.Equal(Time.GetUtcNow().UtcDateTime.AddMinutes(1), target.NextAttemptAt);

        await dispatcher.RunAsync(CancellationToken.None); // пауза ещё не прошла
        Assert.Single(connector.Calls);

        target.Attempts = PublishingDispatcher.MaxAttempts - 1;
        target.NextAttemptAt = null;
        await db.SaveChangesAsync();
        await dispatcher.RunAsync(CancellationToken.None);
        Assert.Equal(PostTargetStatus.Failed, Target(db, post).Status);
        Assert.Contains("Попыток: 6", Target(db, post).Error);
    }

    [Fact]
    public async Task DispatcherDoesNotRepeatUncertainAndSavesRefreshedToken()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Vk);
        var post = AddPost(db, channel, publishAt: null);
        await db.SaveChangesAsync();
        var connector = new FakeConnector(ChannelKind.Vk, ctx =>
        {
            ctx.UpdateSecret(ctx.Secret with { Token = "NEW", ExpiresAt = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc) });
            throw new PublishException("ответ не получен", PublishFailure.Uncertain);
        });
        var dispatcher = Dispatcher(db, secrets, connector);

        await dispatcher.RunAsync(CancellationToken.None);
        await dispatcher.RunAsync(CancellationToken.None);

        Assert.Single(connector.Calls);
        Assert.Equal(PostTargetStatus.Uncertain, Target(db, post).Status);
        var saved = db.Set<Channel>().Single();
        Assert.Equal("NEW", secrets.Unprotect(saved.SecretProtected).Token);
        Assert.Equal(new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc), saved.TokenExpiresAt);
    }

    [Fact]
    public async Task DispatcherSkipsDisabledChannelAndRecoversInterruptedSends()
    {
        var (db, secrets) = NewDb();
        var channel = AddChannel(db, secrets, ChannelKind.Max);
        channel.IsEnabled = false;
        var post = AddPost(db, channel, publishAt: null);
        var stuck = AddPost(db, channel, publishAt: null);
        await db.SaveChangesAsync();
        Target(db, stuck).Status = PostTargetStatus.Sending;
        await db.SaveChangesAsync();
        var connector = new FakeConnector(ChannelKind.Max, _ => new PublishResult("1", null));
        var dispatcher = Dispatcher(db, secrets, connector);

        Assert.Equal(1, await dispatcher.RecoverInterruptedAsync(CancellationToken.None));
        await dispatcher.RunAsync(CancellationToken.None);

        Assert.Equal(PostTargetStatus.Uncertain, Target(db, stuck).Status);
        Assert.Equal(PostTargetStatus.Failed, Target(db, post).Status);
        Assert.Empty(connector.Calls);
    }

    // ── правила и секреты ────────────────────────────────────────────────────

    [Fact]
    public void RulesCheckLengthPerPlatform()
    {
        var text = new string('а', 4500);
        var errors = PublishingRules.Validate(text, 0, [ChannelKind.Vk, ChannelKind.Telegram, ChannelKind.Max]);
        Assert.Equal(2, errors.Count); // Telegram 4096 и MAX 4000, ВКонтакте — можно
        Assert.Empty(PublishingRules.Validate(text, 0, [ChannelKind.Vk]));
        Assert.Single(PublishingRules.Validate("", 0, [ChannelKind.Vk]));
        Assert.Single(PublishingRules.Validate("x", 11, [ChannelKind.Vk]));
    }

    [Fact]
    public void ImagesAreRecognizedByContentNotName()
    {
        Assert.Equal("image/jpeg", PublishingEndpoints.SniffImage(Jpeg));
        Assert.Equal("image/png", PublishingEndpoints.SniffImage([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]));
        Assert.Null(PublishingEndpoints.SniffImage(Encoding.UTF8.GetBytes("<html>")));
    }

    [Fact]
    public void SecretsAreEncryptedAndForeignValuesRejected()
    {
        var secrets = new ChannelSecretProtector(new EphemeralDataProtectionProvider());
        var stored = secrets.Protect(new ChannelSecret { Token = "123:ABC", Proxy = "socks5://u:p@1.2.3.4:1080" });

        Assert.DoesNotContain("123:ABC", stored);
        Assert.Equal("123:ABC", secrets.Unprotect(stored).Token);
        Assert.Null(secrets.Unprotect(null).Token);
        Assert.Throws<InvalidOperationException>(() => secrets.Unprotect("не шифр"));
    }

    [Theory]
    [InlineData("http://1.2.3.4:3128", true)]
    [InlineData("socks5://user:pass@proxy.example:1080", true)]
    [InlineData("socks5://proxy.example", false)]
    [InlineData("proxy.example:1080", false)]
    public void ProxyAddressIsChecked(string proxy, bool ok)
    {
        if (ok)
            PublishingHttp.ParseProxy(proxy);
        else
            Assert.Throws<ArgumentException>(() => PublishingHttp.ParseProxy(proxy));
    }

    // ── помощники ─────────────────────────────────────────────────────────────

    private static ChannelContext Context(ChannelKind kind, string target, string token) =>
        new(kind, target, new ChannelSecret { Token = token });

    private static PublishRequest Request(string text, int photos = 0, string key = "k") =>
        new(text, Enumerable.Range(0, photos).Select(i => new PublishPhoto($"p{i}.jpg", "image/jpeg", Jpeg)).ToList(), key);

    private static (ClinicHubDbContext Db, ChannelSecretProtector Secrets) NewDb() =>
        (new ClinicHubDbContext(new DbContextOptionsBuilder<ClinicHubDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
            new ChannelSecretProtector(new EphemeralDataProtectionProvider()));

    private static Channel AddChannel(ClinicHubDbContext db, ChannelSecretProtector secrets, ChannelKind kind)
    {
        var channel = new Channel
        {
            Kind = kind, Title = "Регеника", Target = kind == ChannelKind.Max ? "-7100" : "@regenika",
            SecretProtected = secrets.Protect(new ChannelSecret { Token = "OLD" }), CreatedAt = Time.GetUtcNow().UtcDateTime,
        };
        db.Add(channel);
        db.SaveChanges();
        return channel;
    }

    private static int AddPost(ClinicHubDbContext db, Channel channel, DateTime? publishAt, PostStatus status = PostStatus.Queued)
    {
        var post = new Post
        {
            Text = "Пост", Status = status, PublishAt = publishAt, CreatedAt = Time.GetUtcNow().UtcDateTime,
            UpdatedAt = Time.GetUtcNow().UtcDateTime, CreatedBy = "тест",
            Media = [new PostMedia { FileName = "a.jpg", ContentType = "image/jpeg", Data = Jpeg, Size = Jpeg.Length }],
            Targets = [new PostTarget { ChannelId = channel.Id, Status = PostTargetStatus.Waiting }],
        };
        db.Add(post);
        db.SaveChanges();
        return post.Id;
    }

    private static PostTarget Target(ClinicHubDbContext db, int postId) => db.Set<PostTarget>().Single(t => t.PostId == postId);

    private static PublishingDispatcher Dispatcher(ClinicHubDbContext db, ChannelSecretProtector secrets, IChannelConnector connector) =>
        new(db, [connector], secrets, new ChannelGate(), Time, NullLogger<PublishingDispatcher>.Instance);

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeConnector(ChannelKind kind, Func<ChannelContext, PublishResult> publish) : IChannelConnector
    {
        public List<PublishRequest> Calls { get; } = new();
        public ChannelKind Kind => kind;

        public Task<ChannelInfo> CheckAsync(ChannelContext channel, CancellationToken ct) =>
            Task.FromResult(new ChannelInfo("Регеника", 10, null));

        public Task<PublishResult> PublishAsync(ChannelContext channel, PublishRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult(publish(channel));
        }
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : IPublishingHttp
    {
        public List<(HttpMethod Method, string Url, string Body, string? Auth)> Requests { get; } = new();
        private Func<HttpRequestMessage, string, HttpResponseMessage> Respond { get; } = respond;

        public HttpClient Create(string? proxy) => new(new Handler(this), disposeHandler: true);

        public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private sealed class Handler(FakeHttp owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
                var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.First() : null;
                owner.Requests.Add((request.Method, request.RequestUri!.ToString(), body, auth));
                return owner.Respond(request, body);
            }
        }
    }
}
