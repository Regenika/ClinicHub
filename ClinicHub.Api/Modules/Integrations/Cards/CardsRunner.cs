using ClinicHub.Api.Data;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Integrations.Cards;

/// <summary>Состояние загрузки таблицы карточек для панели и фоновой задачи (в памяти; после перезапуска таблица читается заново).</summary>
public sealed class CardsSyncState
{
    private readonly object _lock = new();

    /// <summary>Не даёт фоновой и ручной загрузке идти одновременно.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public DateTime? LastAttemptAt { get; private set; }
    public DateTime? LastSuccessAt { get; private set; }
    public DateTime? LastErrorAt { get; private set; }
    public string? LastError { get; private set; }
    public CardsSyncResult? LastResult { get; private set; }

    /// <summary>Отпечаток файла (время изменения и размер), который уже загружен: без изменений файл не перечитываем.</summary>
    public string? LoadedStamp { get; private set; }
    public DateTime? FileChangedAt { get; private set; }

    public void Started(DateTime nowUtc) { lock (_lock) LastAttemptAt = nowUtc; }

    public void Succeeded(DateTime nowUtc, CardsSyncResult result, string stamp, DateTime fileChangedAt)
    {
        lock (_lock)
        {
            LastSuccessAt = nowUtc; LastResult = result; LoadedStamp = stamp; FileChangedAt = fileChangedAt;
            LastError = null; LastErrorAt = null;
        }
    }

    public void Failed(DateTime nowUtc, string error) { lock (_lock) { LastErrorAt = nowUtc; LastError = error; } }

    /// <summary>Путь сменили — прежний отпечаток больше ничего не значит.</summary>
    public void Reset() { lock (_lock) { LoadedStamp = null; LastError = null; LastErrorAt = null; } }
}

/// <summary>Что с файлом таблицы по сохранённому пути.</summary>
public enum CardsFileState
{
    NotSet,
    Ok,
    NotFound,
    /// <summary>Файл, возможно, есть, но службе сервера (LOCAL SERVICE) запрещено читать папку.</summary>
    NoAccess,
}

/// <summary>Читает файл таблицы карточек с диска и переносит его в базу. Путь к файлу хранится в настройках (AppSettings).</summary>
public sealed class CardsRunner(ClinicHubDbContext db, CardsSyncState state, Services.EventLog events)
{
    public const string PathKey = "Cards.Path";

    /// <summary>
    /// Проверка файла без чтения. File.Exists здесь не годится: при запрете доступа к папке он отвечает «нет файла»,
    /// а служба сервера работает от LOCAL SERVICE и пользовательские папки (Рабочий стол, Документы) по умолчанию не видит.
    /// </summary>
    public static (CardsFileState State, DateTime ChangedAt, long Size) Probe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (CardsFileState.NotSet, default, 0);
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                return (CardsFileState.NotFound, default, 0);
            var file = new FileInfo(path);
            return (CardsFileState.Ok, file.LastWriteTimeUtc, file.Length);
        }
        catch (UnauthorizedAccessException)
        {
            return (CardsFileState.NoAccess, default, 0);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return (CardsFileState.NotFound, default, 0);
        }
    }

    /// <summary>Команда, которая разрешает службе сервера только чтение папки с таблицей (для подсказки в панели).</summary>
    public static string GrantCommand(string path) =>
        // Права в кавычках: без них PowerShell принимает «(OI)» за выражение.
        $"icacls \"{Path.GetDirectoryName(path)}\" /grant \"*S-1-5-19:(OI)(CI)RX\"";

    public async Task<string?> GetPathAsync(CancellationToken ct) =>
        (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == PathKey, ct))?.Value is { Length: > 0 } p ? p : null;

    public async Task SetPathAsync(string? path, CancellationToken ct)
    {
        var value = string.IsNullOrWhiteSpace(path) ? null : path.Trim().Trim('"');
        var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == PathKey, ct);
        if (setting is null)
            db.AppSettings.Add(new AppSetting
            {
                Key = PathKey, Value = value,
                Description = "Путь к Excel-файлу таблицы карточек на этом компьютере (ADR-0016)",
            });
        else
            setting.Value = value;
        await db.SaveChangesAsync(ct);
        state.Reset();
    }

    /// <summary>
    /// Загружает таблицу. force = false — только если файл изменился с прошлой загрузки.
    /// Возвращает null, если загружать нечего (путь не задан или файл не менялся); ошибки чтения — исключением с понятным текстом.
    /// </summary>
    public async Task<CardsSyncResult?> RunAsync(bool force, CancellationToken ct)
    {
        var path = await GetPathAsync(ct);
        if (path is null)
            return null;

        await state.Gate.WaitAsync(ct);
        try
        {
            var (fileState, changedAt, size) = Probe(path);
            if (fileState == CardsFileState.NoAccess)
                throw Fail("Службе сервера (учётная запись LOCAL SERVICE) запрещено читать папку с таблицей. " +
                           "Разрешите ей чтение этой папки — команда в разделе «Пациенты» → «Таблица карточек».");
            if (fileState != CardsFileState.Ok)
                throw Fail("Файл таблицы карточек не найден по указанному пути. Проверьте путь и имя файла.");

            var stamp = $"{changedAt.Ticks}:{size}";
            if (!force && stamp == state.LoadedStamp)
                return null;

            state.Started(DateTime.UtcNow);
            List<CardRow> rows;
            try
            {
                // Таблицу в это время может пересобирать другая программа — читаем копию в памяти, файл не блокируем.
                await using var disk = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var memory = new MemoryStream();
                await disk.CopyToAsync(memory, ct);
                memory.Position = 0;
                rows = CardsTable.Read(memory);
            }
            catch (InvalidDataException ex)
            {
                throw Fail(ex.Message);
            }
            catch (UnauthorizedAccessException)
            {
                throw Fail("Службе сервера (учётная запись LOCAL SERVICE) запрещено читать файл таблицы. " +
                           "Разрешите ей чтение этой папки — команда в разделе «Пациенты» → «Таблица карточек».");
            }
            catch (IOException)
            {
                throw Fail("Файл таблицы карточек сейчас занят другой программой — попробую при следующей проверке.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Текст исключения парсера в журнал не пишем: в нём могут оказаться значения ячеек.
                throw Fail($"Файл таблицы карточек не удалось разобрать ({ex.GetType().Name}). Возможно, он записан не полностью.");
            }

            var result = await CardsSync.ApplyAsync(db, rows, ct);
            state.Succeeded(DateTime.UtcNow, result, stamp, changedAt);
            events.Write("Таблица карточек",
                $"Загружено строк: {result.Rows}. Новых пациентов {result.Created}, обновлено {result.Updated}, " +
                $"согласий добавлено {result.ConsentsAdded} (не тронуто {result.ConsentsKept}), отказов {result.RefusalsAdded}, " +
                $"без мобильного номера {result.BadPhone}, повторов номера {result.Duplicates}.");
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private InvalidOperationException Fail(string message)
    {
        state.Failed(DateTime.UtcNow, message);
        return new InvalidOperationException(message);
    }
}

/// <summary>Фоновая проверка: раз в несколько минут смотрит, не изменился ли файл таблицы карточек, и загружает его.</summary>
public sealed class CardsWorker(
    IServiceScopeFactory scopes, CardsSyncState state, DatabaseReadiness database, ILogger<CardsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!await database.WaitAsync(ct))
            return;
        try { await Task.Delay(TimeSpan.FromMinutes(1), ct); } catch (OperationCanceledException) { return; }

        string? lastLogged = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<CardsRunner>().RunAsync(force: false, ct);
                lastLogged = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Одну и ту же ошибку (файл убрали, нет доступа) не повторяем в журнале каждые пять минут.
                var text = state.LastError ?? ex.GetType().Name;
                if (text != lastLogged)
                    logger.LogError("ОШИБКА загрузки таблицы карточек: {Error}", text);
                lastLogged = text;
            }

            try { await Task.Delay(Interval, ct); } catch (OperationCanceledException) { break; }
        }
    }
}
