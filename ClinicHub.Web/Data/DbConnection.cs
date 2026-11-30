using System.Security.Cryptography;
using ClinicHub.Web.Site;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Web.Data;

/// <summary>Данные со страницы «Подключение к базе данных».</summary>
public sealed class DbConnectionForm
{
    /// <summary>Адрес PostgreSQL: «localhost», «192.168.1.10», через двоеточие — порт: «localhost:5433».</summary>
    public string? Server { get; set; } = "localhost";
    public string? Database { get; set; } = "clinichub";
    /// <summary>Пользователь PostgreSQL.</summary>
    public string? Login { get; set; } = "clinichub";
    public string? Password { get; set; }

    public string ToConnectionString()
    {
        var server = Server?.Trim() ?? "";
        var port = 5432;
        var colon = server.LastIndexOf(':');
        if (colon > 0 && int.TryParse(server[(colon + 1)..], out var p))
        {
            port = p;
            server = server[..colon];
        }
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = server,
            Port = port,
            Database = string.IsNullOrWhiteSpace(Database) ? "clinichub" : Database.Trim(),
            Username = Login?.Trim() ?? "",
            Password = Password ?? "",
            Timeout = 10,
            ApplicationName = "ClinicHub.Web",
        };
        return b.ConnectionString;
    }

    /// <summary>Форма для повторного показа: адрес, база и пользователь, но не пароль.</summary>
    public static DbConnectionForm FromConnectionString(string connectionString)
    {
        var b = new NpgsqlConnectionStringBuilder(connectionString);
        return new DbConnectionForm
        {
            Server = b.Port == 5432 ? b.Host : $"{b.Host}:{b.Port}",
            Database = b.Database,
            Login = b.Username,
        };
    }
}

public enum DbState
{
    /// <summary>Подключение не задано: сайт показывает только страницу настройки.</summary>
    NotConfigured,
    /// <summary>Подключение задано, сайт подключается к базе (после запуска службы, в фоне). Посетители видят «подождите».</summary>
    Connecting,
    /// <summary>Подключение задано, но база недоступна. Сайт пробует снова каждые 30 секунд.</summary>
    Failed,
    Ready,
}

/// <summary>
/// Подключение к базе сайта. Источник по приоритету:
///   1) ConnectionStrings:ClinicHub из user-secrets или переменной окружения (разработка, ADR-0009);
///   2) файл config\db-connection.dat, который пишет страница /nastroika-bd (компьютер клиники).
/// Файл зашифрован ASP.NET Data Protection, ключи — в config\keys под защитой DPAPI учётной записи сайта:
/// прочитать пароль может только сама служба сайта на этом компьютере.
/// </summary>
public sealed class DbConnectionStore(
    IConfiguration config,
    IHostEnvironment env,
    IDataProtectionProvider dataProtection,
    ILogger<DbConnectionStore> logger)
{
    public const string SetupPath = "/nastroika-bd";

    private readonly IDataProtector _protector = dataProtection.CreateProtector("ClinicHub.Web.DbConnection");
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Строка задана в конфигурации — менять её со страницы нельзя.</summary>
    public bool IsFromConfiguration { get; private set; }
    public string? ConnectionString { get; private set; }
    public DbState State { get; private set; } = DbState.NotConfigured;
    /// <summary>Почему база недоступна — для страницы настройки и журнала.</summary>
    public string? LastError { get; private set; }

    public string SettingsFile => Path.Combine(ConfigDirectory(config, env), "db-connection.dat");

    /// <summary>
    /// Строку подключения кладёт установщик (deploy/update/install-clinic.ps1) открытым текстом в папку config,
    /// доступную только службе и администраторам. При запуске сайт шифрует её в db-connection.dat и удаляет файл.
    /// </summary>
    public string PlainSettingsFile => Path.Combine(ConfigDirectory(config, env), "db-connection.txt");

    /// <summary>Папка с настройками, которые сайт пишет сам. Служба может писать только сюда и в logs.</summary>
    public static string ConfigDirectory(IConfiguration config, IHostEnvironment env) =>
        Path.Combine(env.ContentRootPath, config["Database:ConfigDirectory"] ?? "config");

    /// <summary>
    /// После запуска, в фоне (<see cref="DbConnectionMonitor"/>): прочитать подключение и подготовить базу. Ошибки не роняют сайт.
    /// Не до старта сайта: служба Windows обязана ответить системе за 30 секунд, а база по интернету может отвечать дольше.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var fromConfig = config.GetConnectionString("ClinicHub");
        if (!string.IsNullOrWhiteSpace(fromConfig))
        {
            IsFromConfiguration = true;
            ConnectionString = fromConfig;
        }
        else
        {
            AdoptPlainFile();
            ConnectionString = ReadFile();
        }

        if (ConnectionString is null)
        {
            logger.LogWarning("Подключение к базе не задано. Откройте на этом компьютере http://localhost:<порт>{Path}", SetupPath);
            return;
        }
        State = DbState.Connecting;
        logger.LogInformation("Подключаюсь к базе: сервер {Server}", new NpgsqlConnectionStringBuilder(ConnectionString).Host);
        await ActivateAsync(ConnectionString, ct);
        if (State == DbState.Ready)
            logger.LogInformation("База сайта готова");
    }

    /// <summary>Повторная попытка, если база была недоступна (например, SQL Server запустился позже сайта).</summary>
    public async Task RetryAsync(CancellationToken ct)
    {
        if (State == DbState.Failed && ConnectionString is { } cs)
            await ActivateAsync(cs, ct);
    }

    /// <summary>Проверить подключение, подготовить базу и только потом сохранить. Возвращает текст ошибки или null.</summary>
    public async Task<string?> SaveAsync(DbConnectionForm form, CancellationToken ct = default)
    {
        if (IsFromConfiguration)
            return "Подключение задано в настройках сайта (ConnectionStrings:ClinicHub), со страницы его поменять нельзя.";

        string cs;
        try
        {
            cs = form.ToConnectionString();
        }
        catch (ArgumentException ex)
        {
            return "Неверные данные подключения: " + ex.Message;
        }

        // Повторная отправка того же (двойной клик, «Обновить» после POST): подключение уже сохранено и работает.
        if (cs == ConnectionString && State == DbState.Ready)
            return null;

        var error = await PrepareDatabaseAsync(cs, ct);
        if (error is not null)
            return error;

        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        await File.WriteAllTextAsync(SettingsFile, _protector.Protect(cs), ct);
        ConnectionString = cs;
        State = DbState.Ready;
        LastError = null;
        var b = new NpgsqlConnectionStringBuilder(cs);
        logger.LogInformation("Подключение к базе сохранено: сервер {Server}, база {Database}, пользователь {User}",
            b.Host, b.Database, b.Username);
        return null;
    }

    private async Task ActivateAsync(string cs, CancellationToken ct)
    {
        var error = await PrepareDatabaseAsync(cs, ct);
        if (error is null)
        {
            // Иначе в журнале видны только ошибки, и кажется, что база так и не подключилась.
            if (State == DbState.Failed)
                logger.LogInformation("База сайта снова доступна");
            State = DbState.Ready;
            LastError = null;
            return;
        }
        if (State != DbState.Failed || LastError != error)
            logger.LogError("База сайта недоступна: {Error}. Повтор через 30 секунд", error);
        State = DbState.Failed;
        LastError = error;
    }

    /// <summary>Миграции схемы site и начальное наполнение. Одновременно — не больше одной подготовки.</summary>
    private async Task<string?> PrepareDatabaseAsync(string cs, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var content = config.GetSection("Site").Get<SiteContent>() ?? new SiteContent();
            await SiteSeeder.MigrateAndSeedAsync(cs, content, logger, ct);
            return null;
        }
        catch (NpgsqlException ex)
        {
            return Explain(ex);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is NpgsqlException npg)
        {
            return Explain(npg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Не сеть и не права: например, сборка сайта не совпадает со схемой базы. Сайт не падает
            // (иначе служба уйдёт в цикл перезапусков), а показывает причину на странице настройки.
            logger.LogError(ex, "Не удалось подготовить базу сайта");
            return "Не удалось подготовить базу: " + ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void AdoptPlainFile()
    {
        if (!File.Exists(PlainSettingsFile))
            return;
        try
        {
            var cs = File.ReadAllText(PlainSettingsFile).Trim();
            if (cs.Length > 0)
            {
                _ = new NpgsqlConnectionStringBuilder(cs); // неверная строка — исключение, файл остаётся для разбора
                File.WriteAllText(SettingsFile, _protector.Protect(cs));
                logger.LogInformation("Подключение к базе от установщика принято и зашифровано");
            }
            File.Delete(PlainSettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            logger.LogError(ex, "Не удалось принять подключение к базе из {File}", PlainSettingsFile);
        }
    }

    private string? ReadFile()
    {
        if (!File.Exists(SettingsFile))
            return null;
        try
        {
            return _protector.Unprotect(File.ReadAllText(SettingsFile));
        }
        catch (CryptographicException ex)
        {
            // Ключи шифрования потеряны (папку config\keys удалили или сайт запущен под другой учётной записью).
            logger.LogError(ex, "Не удалось расшифровать {File}. Задайте подключение заново на странице {Path}", SettingsFile, SetupPath);
            LastError = "Сохранённое подключение не удалось расшифровать. Введите данные заново.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Например, у службы нет прав на папку config. Сайт не падает, а показывает причину на странице настройки.
            logger.LogError(ex, "Не удалось прочитать {File}", SettingsFile);
            LastError = $"Не удалось прочитать сохранённое подключение ({ex.Message}). Проверьте права службы на папку config или введите данные заново.";
            return null;
        }
    }

    /// <summary>Понятная причина по коду ошибки PostgreSQL; исходный текст — в скобках, для разработчика.</summary>
    private static string Explain(NpgsqlException ex)
    {
        var reason = ex is PostgresException pg
            ? pg.SqlState switch
            {
                "28P01" => "Неверный пользователь или пароль.",
                "28000" => "Сервер не пускает этого пользователя с этого компьютера (pg_hba.conf).",
                "3D000" => "Такой базы на сервере нет. Её создаёт установщик ClinicHub (или CREATE DATABASE).",
                "42501" => "У пользователя нет прав на базу или схему. Владельцем базы должен быть этот пользователь.",
                _ => "PostgreSQL вернул ошибку.",
            }
            : "Сервер не найден или не отвечает. Проверьте адрес и что служба PostgreSQL запущена.";
        return $"{reason} ({ex.Message})";
    }
}

/// <summary>Контексты БД из текущего подключения: после сохранения на странице настройки перезапуск не нужен.</summary>
public sealed class SiteDbContextFactory(DbConnectionStore store) : IDbContextFactory<SiteDbContext>
{
    private (string ConnectionString, DbContextOptions<SiteDbContext> Options)? _cached;

    public SiteDbContext CreateDbContext()
    {
        var cs = store.ConnectionString ?? throw new InvalidOperationException("Подключение к базе сайта не задано.");
        var cached = _cached;
        if (cached is null || cached.Value.ConnectionString != cs)
        {
            var builder = new DbContextOptionsBuilder<SiteDbContext>();
            SiteDbContext.Configure(builder, cs);
            cached = _cached = (cs, builder.Options);
        }
        return new SiteDbContext(cached.Value.Options);
    }
}

/// <summary>Подключается к базе после запуска сайта, а если база недоступна — пробует снова, пока не получится.</summary>
public sealed class DbConnectionMonitor(DbConnectionStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Отпускаем запуск сайта сразу: всё дальнейшее — в фоне.
        await Task.Yield();
        await store.InitializeAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await store.RetryAsync(stoppingToken);
    }
}
