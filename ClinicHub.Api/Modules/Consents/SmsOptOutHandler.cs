using ClinicHub.Api.Data;
using ClinicHub.Core;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Consents;

/// <summary>Чем закончилась обработка входящего SMS.</summary>
public enum SmsOptOutOutcome
{
    /// <summary>Не кодовое слово — ничего не делаем.</summary>
    Ignored,
    /// <summary>Номер не разобрать или пациента с таким номером нет.</summary>
    UnknownSender,
    /// <summary>Согласие на рекламу по SMS уже отозвано.</summary>
    AlreadyRevoked,
    /// <summary>Отзыв записан в журнал согласий.</summary>
    Revoked,
}

/// <summary>
/// Отказ от рассылки ответным SMS (PLAN 1.4): пациент ответил кодовым словом — в журнал согласий
/// дописывается отзыв рекламного согласия по SMS. Сервисные сообщения отзыв не останавливает
/// (ARCHITECTURE §3.2); полная отписка остаётся ручной — в карточке пациента.
/// </summary>
public static class SmsOptOutHandler
{
    public static async Task<(SmsOptOutOutcome Outcome, Patient? Patient)> ApplyAsync(
        ClinicHubDbContext db, string? from, string? text, DateTime? receivedAtUtc, string receivedBy, CancellationToken ct)
    {
        if (!SmsOptOut.IsOptOut(text))
            return (SmsOptOutOutcome.Ignored, null);
        if (!PhoneNumbers.TryNormalizeRuMobile(from, out var e164))
            return (SmsOptOutOutcome.UnknownSender, null);

        var patient = await db.Patients.FirstOrDefaultAsync(p => p.Phone == e164, ct);
        if (patient is null)
            return (SmsOptOutOutcome.UnknownSender, null);

        var now = DateTime.UtcNow;
        var at = receivedAtUtc is { } given && given <= now ? DateTime.SpecifyKind(given, DateTimeKind.Utc) : now;

        var records = await db.ConsentRecords
            .Where(r => r.PatientId == patient.Id && r.Purpose == MessagePurpose.Marketing)
            .ToListAsync(ct);
        if (ConsentRules.Effective(records, MessagePurpose.Marketing, ConsentChannel.Sms, now) is { Granted: false })
            return (SmsOptOutOutcome.AlreadyRevoked, patient);

        // Отзыв должен оказаться последней записью: если согласие внесли «задним числом» позже времени SMS, берём текущее время.
        if (records.Any(r => r.At >= at))
            at = now;

        var word = text!.Trim();
        db.ConsentRecords.Add(new ConsentRecord
        {
            PatientId = patient.Id,
            Purpose = MessagePurpose.Marketing,
            Channel = ConsentChannel.Sms,
            Granted = false,
            Source = ConsentSource.Sms,
            EvidenceRef = Cut($"Ответ по SMS на телефон «{receivedBy}»", 100),
            At = at,
            Comment = Cut($"Пациент ответил «{word}»", 500),
        });
        await db.SaveChangesAsync(ct);
        return (SmsOptOutOutcome.Revoked, patient);
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
