using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Telephony;
using AndroidX.Core.Content;
using ClinicHub.Core;
using ClinicHub.SmsAgent.Services;

namespace ClinicHub.SmsAgent;

/// <summary>
/// Запрос остатка пакета SMS у оператора USSD-командой (Билайн: *102#). Оператор отвечает либо сразу в USSD,
/// либо отдельным SMS — его ловит <see cref="SmsIncomingReceiver"/>. В обоих случаях на сервер уходит только число SMS и дата.
/// Нужно разрешение CALL_PHONE («Телефон»); без него рассылка работает, а остаток вводят вручную в панели.
/// </summary>
public static class UssdBalance
{
    public static bool HasCallPermission(Context context)
        => ContextCompat.CheckSelfPermission(context, Android.Manifest.Permission.CallPhone) == Permission.Granted;

    /// <summary>Линия SIM, с которой Android отправляет SMS по умолчанию; null — не определить.</summary>
    public static int? DefaultSubscriptionId()
    {
        try
        {
            var id = SmsManager.DefaultSmsSubscriptionId;
            return id >= 0 ? id : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Отправляет запрос остатков. true — запрос ушёл (ответ придёт позже).</summary>
    public static bool Request(int? subscriptionId)
    {
        var ctx = Android.App.Application.Context;
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || !HasCallPermission(ctx))
            return false;

        try
        {
            var tm = (TelephonyManager?)ctx.GetSystemService(Context.TelephonyService);
            if (subscriptionId is { } id && id >= 0)
                tm = tm?.CreateForSubscriptionId(id);
            if (tm is null)
                return false;

            tm.SendUssdRequest(OperatorBalance.DefaultUssd, new Callback(subscriptionId), new Handler(Looper.MainLooper!));
            AgentLog.Write($"Остаток SMS: отправлен запрос {OperatorBalance.DefaultUssd} (линия {subscriptionId?.ToString() ?? "по умолчанию"}).");
            return true;
        }
        catch (Exception ex)
        {
            AgentLog.Write("Остаток SMS: не удалось отправить запрос оператору — " + ex.Message);
            return false;
        }
    }

    private sealed class Callback(int? subscriptionId) : TelephonyManager.UssdResponseCallback
    {
        public override void OnReceiveUssdResponse(TelephonyManager? telephonyManager, string? request, Java.Lang.ICharSequence? response)
        {
            // Текст ответа в журнал не пишем: в нём баланс счёта.
            if (OperatorBalance.TryParse(response?.ToString(), out var package))
            {
                BalanceOutbox.Set(new BalanceReport(
                    subscriptionId, package.SmsLeft, package.ValidUntil?.ToString("yyyy-MM-dd"), DateTime.UtcNow));
                AgentLog.Write($"Остаток SMS: оператор ответил — {package.SmsLeft} SMS.");
            }
            else
            {
                AgentLog.Write("Остаток SMS: оператор принял запрос, жду ответ в SMS.");
            }
        }

        public override void OnReceiveUssdResponseFailed(TelephonyManager? telephonyManager, string? request, UssdResultCode failureCode)
        {
            AgentLog.Write($"Остаток SMS: оператор не ответил на запрос (код {(int)failureCode}). Возможно, ответ всё равно придёт в SMS.");
        }
    }
}
