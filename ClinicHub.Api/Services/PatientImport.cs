using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Consents;
using ClinicHub.Core;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Services;

/// <summary>
/// Загрузка клиентской базы из файла (Dikidi «Клиенты» → Excel; веб-панель, ADR-0012).
/// Пациент ищется по телефону (E.164). Существующих не переписываем — только дописываем пустые поля.
/// Согласие на рекламу ставится только из колонки «согласие на рассылку» Dikidi (ADR-0013, Source = Dikidi)
/// и только тем, у кого в журнале ещё нет ни одной записи о рекламном согласии: «СТОП» и отзывы не перекрываются.
/// </summary>
public static class PatientImport
{
    public const int MaxRows = 5000;

    public static async Task<PatientImportResultDto> ApplyAsync(
        ClinicHubDbContext db, PatientImportRequestDto request, CancellationToken ct, int? byUserId = null, string? byLogin = null)
    {
        var now = DateTime.UtcNow;
        var evidence = Clean(request.ConsentEvidence, 100) ?? "Dikidi, выгрузка клиентов";
        var result = new PatientImportResultDto { Total = request.Rows.Count };

        // Разбор и дубли внутри файла.
        var rows = new Dictionary<string, PatientImportRowDto>();
        foreach (var row in request.Rows)
        {
            if (!PhoneNumbers.TryNormalizeRuMobile(row.Phone, out var phone))
            {
                result.BadPhone++;
                continue;
            }
            if (!rows.TryAdd(phone, row))
            {
                result.Duplicates++;
                // Повтор с «да» не должен потерять согласие из-за порядка строк.
                if (row.MarketingConsent == true)
                    rows[phone].MarketingConsent = true;
            }
        }

        var phones = rows.Keys.ToList();
        var existing = new Dictionary<string, Patient>();
        foreach (var chunk in phones.Chunk(500))
        {
            foreach (var p in await db.Patients.Where(p => chunk.Contains(p.Phone)).ToListAsync(ct))
                existing.TryAdd(p.Phone, p);
        }

        // У кого уже есть хоть одна запись о рекламном согласии по SMS (или по всем каналам) — не трогаем.
        var existingIds = existing.Values.Select(p => p.Id).ToList();
        var withMarketingRecord = new HashSet<int>();
        foreach (var chunk in existingIds.Chunk(500))
        {
            var list = chunk.ToList();
            foreach (var id in await db.ConsentRecords
                         .Where(r => list.Contains(r.PatientId) && r.Purpose == MessagePurpose.Marketing
                                     && (r.Channel == ConsentChannel.Sms || r.Channel == ConsentChannel.Any))
                         .Select(r => r.PatientId).Distinct().ToListAsync(ct))
                withMarketingRecord.Add(id);
        }

        void Consent(Patient patient, PatientImportRowDto row)
        {
            if (row.MarketingConsent != true)
                return;
            if (!patient.IsSubscribed || (patient.Id != 0 && withMarketingRecord.Contains(patient.Id)))
            {
                result.ConsentsKept++;
                return;
            }
            db.ConsentRecords.Add(new ConsentRecord
            {
                Patient = patient,
                Purpose = MessagePurpose.Marketing,
                Channel = ConsentChannel.Sms,
                Granted = true,
                Source = ConsentSource.Dikidi,
                EvidenceRef = evidence,
                At = now,
                ById = byUserId,
                Comment = string.IsNullOrWhiteSpace(byLogin) ? "Отметка в карточке Dikidi" : $"Отметка в карточке Dikidi; загрузил {byLogin}",
                RecordedAt = now,
            });
            result.ConsentsAdded++;
        }

        foreach (var (phone, row) in rows)
        {
            var name = Clean(row.FullName, 200);
            var email = Clean(row.Email, 200);
            var dob = row.DateOfBirth is { } d && d.Year >= 1900 && d.Date <= DateTime.UtcNow.Date ? d.Date : (DateTime?)null;

            if (existing.TryGetValue(phone, out var patient))
            {
                var changed = false;
                if (patient.DateOfBirth is null && dob is not null) { patient.DateOfBirth = dob; changed = true; }
                if (string.IsNullOrWhiteSpace(patient.Email) && email is not null) { patient.Email = email; changed = true; }
                if (string.IsNullOrWhiteSpace(patient.FullName) && name is not null) { patient.FullName = name; changed = true; }
                if (changed) result.Updated++; else result.Unchanged++;
                Consent(patient, row);
                continue;
            }

            var created = new Patient
            {
                FullName = name ?? "Без имени",
                Phone = phone,
                Email = email,
                DateOfBirth = dob,
                IsSubscribed = true,
                Source = PatientSource.Dikidi,
            };
            db.Patients.Add(created);
            result.Created++;
            Consent(created, row);
        }

        if (!request.DryRun)
            await db.SaveChangesAsync(ct);
        else
            db.ChangeTracker.Clear();
        return result;
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var s = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= max ? s : s[..max];
    }
}
