using ClinicHub.Api.Services;
using Npgsql;

namespace ClinicHub.Api.Data;

/// <summary>
/// Готова ли база (миграции применены, начальные данные созданы). Фоновые процессы ждут её здесь,
/// а не падают с ошибкой каждые несколько секунд, пока базы нет.
/// </summary>
public sealed class DatabaseReadiness
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady => _ready.Task.IsCompleted;

    /// <summary>Последняя причина, по которой подключиться не удалось (для /api/debug/state; в ответах наружу не отдаём).</summary>
    public string? LastError { get; private set; }

    public void MarkReady()
    {
        LastError = null;
        _ready.TrySetResult();
    }

    public void SetError(string error) => LastError = error;

    /// <summary>Ждать готовности базы. false — сервер останавливается, дальше работать не нужно.</summary>
    public async Task<bool> WaitAsync(CancellationToken ct)
    {
        try
        {
            await _ready.Task.WaitAsync(ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>
/// Подключение к базе после запуска сервера (#48). На компьютере клиники база может быть на другом компьютере
/// (у Свята дома, через VPN) и временно недоступна. Раньше сервер в таком случае падал при запуске; теперь он
/// запускается, отвечает на /api/health и раз в 30 секунд пробует снова, записывая понятную причину в журнал.
/// Служба Windows к тому же обязана ответить системе за 30 секунд — ждать базу до старта нельзя.
/// </summary>
public sealed class DatabaseStartupService(
    IServiceScopeFactory scopes, DatabaseReadiness readiness, IConfiguration config, EventLog eventLog,
    ILogger<DatabaseStartupService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        string? lastLogged = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ClinicHubDbContext>();
                await DbInitializer.InitializeAsync(db, logger, config);
                readiness.MarkReady();
                if (lastLogged is not null)
                    eventLog.Write("Сервер", "Связь с базой данных есть, сервер работает.");
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var reason = Explain(ex);
                readiness.SetError(reason);
                // Одна и та же причина — одна строка в журнале, а не каждые 30 секунд.
                if (reason != lastLogged)
                {
                    logger.LogError("Нет связи с базой данных: {Reason} Сервер работает и пробует снова каждые 30 секунд.", reason);
                    lastLogged = reason;
                }
            }

            try { await Task.Delay(RetryEvery, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Причина человеческими словами. Строку подключения и пароль не выводим.</summary>
    internal static string Explain(Exception ex)
    {
        var pg = ex as PostgresException ?? ex.InnerException as PostgresException;
        if (pg is not null)
        {
            return pg.SqlState switch
            {
                "28P01" or "28000" => "PostgreSQL не принял пользователя или пароль из строки подключения.",
                "3D000" => "база данных из строки подключения не найдена.",
                "42501" => "у пользователя базы нет прав на эту операцию.",
                "57P03" => "PostgreSQL ещё запускается.",
                _ => $"PostgreSQL: {pg.MessageText} ({pg.SqlState})",
            };
        }
        var npg = ex as NpgsqlException ?? ex.InnerException as NpgsqlException;
        if (npg is not null)
        {
            return npg.InnerException is TimeoutException
                ? "сервер базы данных не ответил вовремя."
                : "сервер базы данных не найден или недоступен (проверьте, что служба PostgreSQL запущена).";
        }
        return $"{ex.GetType().Name}: {ex.Message}";
    }
}
