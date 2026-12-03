using Android.App;
using Android.Content;
using Android.Provider;
using ClinicHub.Core;
using ClinicHub.SmsAgent.Services;

namespace ClinicHub.SmsAgent;

/// <summary>
/// Входящие SMS: ловит ответы с кодовым словом отказа от рассылки («НЕТ», «СТОП»…) и ответ оператора об остатке
/// пакета SMS, кладёт их в очередь на передачу серверу. Всё остальное игнорируется — не сохраняется,
/// не пишется в журнал и не уходит с телефона.
/// Permission = BROADCAST_SMS: принимать рассылку можно только от системы, а не от другого приложения.
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = true, Permission = "android.permission.BROADCAST_SMS")]
[IntentFilter(new[] { "android.provider.Telephony.SMS_RECEIVED" })]
public class SmsIncomingReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != "android.provider.Telephony.SMS_RECEIVED")
            return;

        try
        {
            var parts = Telephony.Sms.Intents.GetMessagesFromIntent(intent);
            if (parts is null || parts.Length == 0)
                return;

            // Длинное SMS приходит частями — склеиваем по отправителю.
            foreach (var group in parts.Where(p => p is not null).GroupBy(p => p.OriginatingAddress ?? ""))
            {
                var from = group.Key;
                var text = string.Concat(group.Select(p => p.MessageBody ?? ""));
                if (from.Length == 0)
                    continue;

                // Ответ оператора на запрос остатков (*102#): сохраняем только число SMS и дату пакета.
                if (OperatorBalance.IsOperatorSender(from) && OperatorBalance.TryParse(text, out var package))
                {
                    var sub = intent.GetIntExtra("subscription", -1);
                    BalanceOutbox.Set(new BalanceReport(
                        sub >= 0 ? sub : UssdBalance.DefaultSubscriptionId(),
                        package.SmsLeft, package.ValidUntil?.ToString("yyyy-MM-dd"), DateTime.UtcNow));
                    AgentLog.Write($"Остаток SMS: оператор сообщил — {package.SmsLeft} SMS, передам серверу.");
                    continue;
                }

                if (!SmsOptOut.IsOptOut(text))
                    continue;

                IncomingOutbox.Add(new IncomingSms(from, text.Trim(), DateTime.UtcNow));
                AgentLog.Write($"Входящее SMS: отказ от рассылки с номера {Mask(from)} — передам серверу.");
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write("Ошибка при разборе входящего SMS", ex);
        }
    }

    /// <summary>В журнале телефона номер виден не целиком: «+7900•••••67».</summary>
    private static string Mask(string number) =>
        number.Length <= 6 ? number : number[..5] + new string('•', number.Length - 7) + number[^2..];
}
