using System.Text.Json;

namespace ClinicHub.SmsAgent.Services;

/// <summary>Входящее SMS с кодовым словом отказа, которое ещё не передано серверу.</summary>
public record IncomingSms(string From, string Text, DateTime ReceivedAt);

/// <summary>
/// Очередь отказов от рассылки, ожидающих отправки на сервер. Хранится в Preferences, поэтому переживает
/// перезапуск приложения и телефона: SMS может прийти, когда сервер недоступен (телефон не в сети клиники).
/// Сюда попадают только сообщения из одного кодового слова — остальная переписка не сохраняется и не передаётся.
/// </summary>
public static class IncomingOutbox
{
    private const string Key = "agent.incoming_outbox";
    private const int MaxItems = 200;
    private static readonly object Gate = new();

    public static void Add(IncomingSms sms)
    {
        lock (Gate)
        {
            var items = Load();
            items.Add(sms);
            if (items.Count > MaxItems)
                items.RemoveRange(0, items.Count - MaxItems);
            Save(items);
        }
    }

    public static List<IncomingSms> Snapshot()
    {
        lock (Gate)
            return Load();
    }

    public static void Remove(IncomingSms sms)
    {
        lock (Gate)
        {
            var items = Load();
            if (items.Remove(sms))
                Save(items);
        }
    }

    private static List<IncomingSms> Load()
    {
        try
        {
            var json = Preferences.Default.Get(Key, "");
            return json.Length == 0 ? new() : JsonSerializer.Deserialize<List<IncomingSms>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private static void Save(List<IncomingSms> items) =>
        Preferences.Default.Set(Key, JsonSerializer.Serialize(items));
}
