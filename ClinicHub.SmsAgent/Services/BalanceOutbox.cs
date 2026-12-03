using System.Text.Json;

namespace ClinicHub.SmsAgent.Services;

/// <summary>Остаток пакета SMS от оператора, который ещё не передан серверу. ValidUntil — «yyyy-MM-dd» или null.</summary>
public record BalanceReport(int? SubscriptionId, int SmsLeft, string? ValidUntil, DateTime At);

/// <summary>
/// Последний ответ оператора об остатке SMS по каждой SIM, ожидающий передачи на сервер.
/// Хранится только число и дата — текст ответа оператора (там же баланс в рублях) не сохраняется.
/// </summary>
public static class BalanceOutbox
{
    private const string Key = "agent.balance_outbox";
    private static readonly object Gate = new();

    /// <summary>Новый ответ по той же SIM заменяет прежний: серверу нужен только свежий остаток.</summary>
    public static void Set(BalanceReport report)
    {
        lock (Gate)
        {
            var items = Load();
            items.RemoveAll(r => r.SubscriptionId == report.SubscriptionId);
            items.Add(report);
            Save(items);
        }
    }

    public static List<BalanceReport> Snapshot()
    {
        lock (Gate)
            return Load();
    }

    public static void Remove(BalanceReport report)
    {
        lock (Gate)
        {
            var items = Load();
            if (items.Remove(report))
                Save(items);
        }
    }

    private static List<BalanceReport> Load()
    {
        try
        {
            var json = Preferences.Default.Get(Key, "");
            return json.Length == 0 ? new() : JsonSerializer.Deserialize<List<BalanceReport>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private static void Save(List<BalanceReport> items) =>
        Preferences.Default.Set(Key, JsonSerializer.Serialize(items));
}
