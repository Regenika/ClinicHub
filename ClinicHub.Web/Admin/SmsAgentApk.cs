using System.Text.Json;
using ClinicHub.Core;
using ClinicHub.Web.Data;

namespace ClinicHub.Web.Admin;

/// <summary>
/// Свежий APK приложения «ClinicHub SMS» для телефонов: сайт сам берёт его из GitHub Releases (тег <c>smsagent-v*</c>)
/// и хранит копию в <c>config\smsagent</c>. Телефон в сети клиники скачивает его по адресу <see cref="DownloadPath"/>
/// (страница «SMS» → «Приложение», там же QR-код) — без Bluetooth и без входа в GitHub.
/// Если GitHub недоступен, отдаётся последняя скачанная версия.
/// </summary>
public sealed class SmsAgentApk
{
    /// <summary>Под /admin — значит, только из сети клиники (см. Program.cs), но без входа: телефону вход не нужен.</summary>
    public const string DownloadPath = "/admin/apk";

    public const string ContentType = "application/vnd.android.package-archive";

    public const string HttpClientName = "github-releases";

    /// <summary>Не чаще раза в 30 минут: у GitHub без токена 60 запросов в час на адрес.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);

    private readonly IHttpClientFactory http;
    private readonly TimeProvider time;
    private readonly ILogger<SmsAgentApk> log;
    private readonly string releasesUrl;
    private readonly string directory;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTime? lastCheck;

    public SmsAgentApk(IHttpClientFactory http, IConfiguration config, IHostEnvironment env, TimeProvider time, ILogger<SmsAgentApk> log)
    {
        this.http = http;
        this.time = time;
        this.log = log;
        releasesUrl = config["SmsAgent:ReleasesUrl"] ?? "https://api.github.com/repos/Regenika/ClinicHub/releases?per_page=50";
        // Служба сайта может писать только в logs и config (deploy/web/install.ps1), а config переживает переустановку.
        directory = Path.Combine(DbConnectionStore.ConfigDirectory(config, env), "smsagent");
        Current = ReadInfo();
    }

    /// <summary>APK, который сейчас лежит на сайте. null — ещё ни разу не скачивали.</summary>
    public StoredApk? Current { get; private set; }

    /// <summary>Когда последний раз спрашивали GitHub (UTC).</summary>
    public DateTime? LastCheckAt => lastCheck;

    /// <summary>Почему последняя проверка не удалась; null — удалась.</summary>
    public string? Problem { get; private set; }

    /// <summary>Полный путь к файлу текущего APK, если он на месте.</summary>
    public string? CurrentFile => Current is { } c && File.Exists(Path.Combine(directory, c.FileName)) ? Path.Combine(directory, c.FileName) : null;

    /// <summary>
    /// Спросить GitHub о новой версии и, если она есть, скачать. Без force — не чаще <see cref="CheckInterval"/>.
    /// Ошибки не выбрасывает: остаётся прежний APK, а причина — в <see cref="Problem"/>.
    /// </summary>
    public async Task RefreshAsync(bool force, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (!force && lastCheck is { } last && now - last < CheckInterval)
                return;
            lastCheck = now;

            var client = http.CreateClient(HttpClientName);
            string json;
            using (var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                listCts.CancelAfter(TimeSpan.FromSeconds(30));
                using var request = new HttpRequestMessage(HttpMethod.Get, releasesUrl);
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var response = await client.SendAsync(request, listCts.Token);
                response.EnsureSuccessStatusCode();
                json = await response.Content.ReadAsStringAsync(listCts.Token);
            }

            if (SmsAgentRelease.PickLatest(json) is not { } release)
            {
                Problem = "На GitHub ещё нет выпуска приложения (релиз с тегом smsagent-v…). Его выпускает workflow «Релиз SmsAgent».";
                return;
            }
            if (Current is { } cur && cur.Version == release.VersionText && CurrentFile is not null)
            {
                Problem = null;
                return;
            }

            await DownloadAsync(client, release, ct);
            Problem = null;
            log.LogInformation("Скачан APK SmsAgent {Version} ({Size} байт)", release.VersionText, Current?.Size);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException
                                       or InvalidDataException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            Problem = ex is OperationCanceledException
                ? "GitHub не ответил вовремя. На сайте осталась прежняя версия."
                : $"Не удалось получить приложение с GitHub: {ex.Message}";
            log.LogWarning("APK SmsAgent: {Problem}", Problem);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task DownloadAsync(HttpClient client, SmsAgentRelease release, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var fileName = release.SafeFileName();
        var target = Path.Combine(directory, fileName);
        var temp = target + ".part";

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromMinutes(10));
            using var response = await client.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cts.Token);
            await using var file = File.Create(temp);
            await source.CopyToAsync(file, cts.Token);
        }

        // APK — это zip: первые байты «PK». Обрезанный файл или страница с ошибкой вместо APK на сайт не попадут.
        var size = new FileInfo(temp).Length;
        var head = new byte[2];
        await using (var check = File.OpenRead(temp))
            _ = await check.ReadAsync(head, ct);
        if (head[0] != (byte)'P' || head[1] != (byte)'K' || (release.Size > 0 && size != release.Size))
        {
            File.Delete(temp);
            throw new InvalidDataException("скачанный файл не похож на APK или скачался не полностью");
        }

        File.Move(temp, target, overwrite: true);
        var info = new StoredApk(release.VersionText, fileName, size, release.PublishedAt, time.GetUtcNow().UtcDateTime);
        await File.WriteAllTextAsync(InfoPath, JsonSerializer.Serialize(info), ct);
        Current = info;

        // Старые версии не храним: на сайте всегда одна, самая новая.
        foreach (var old in Directory.EnumerateFiles(directory, "*.apk").Where(f => !string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase)))
        {
            try { File.Delete(old); }
            catch (IOException) { } // файл как раз скачивает телефон — удалится в следующий раз
        }
    }

    private string InfoPath => Path.Combine(directory, "release.json");

    private StoredApk? ReadInfo()
    {
        try
        {
            return File.Exists(InfoPath) ? JsonSerializer.Deserialize<StoredApk>(File.ReadAllText(InfoPath)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Какой APK лежит на сайте: версия, имя файла, размер, когда выпущен на GitHub и когда скачан (UTC).</summary>
public sealed record StoredApk(string Version, string FileName, long Size, DateTime? PublishedAt, DateTime DownloadedAt);

/// <summary>Раз в 6 часов (и через минуту после запуска) подтягивает свежий APK, чтобы телефону не ждать GitHub.</summary>
public sealed class SmsAgentApkRefresher(SmsAgentApk apk) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await apk.RefreshAsync(force: false, stoppingToken);
                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

}

public static class SmsAgentApkEndpoints
{
    /// <summary>
    /// <see cref="SmsAgentApk.DownloadPath"/>: скачать APK. Открыт без входа, но только из сети клиники (весь /admin).
    /// Если на сайте ещё ничего нет — сначала пробуем взять с GitHub.
    /// </summary>
    public static IEndpointRouteBuilder MapSmsAgentApk(this IEndpointRouteBuilder app)
    {
        app.MapGet(SmsAgentApk.DownloadPath, async (SmsAgentApk apk, HttpContext context, CancellationToken ct) =>
        {
            if (apk.CurrentFile is null)
                await apk.RefreshAsync(force: false, ct);
            if (apk.CurrentFile is not { } path || apk.Current is not { } current)
            {
                return Results.Text("Приложения «ClinicHub SMS» на сайте пока нет. " + (apk.Problem ?? "Попробуйте позже."),
                    "text/plain; charset=utf-8", statusCode: StatusCodes.Status404NotFound);
            }
            context.Response.Headers.CacheControl = "no-cache";
            return Results.File(path, SmsAgentApk.ContentType, current.FileName, enableRangeProcessing: true);
        });
        return app;
    }
}
