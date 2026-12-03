using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Consents;
using ClinicHub.Core;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Integrations.Cards;

/// <summary>Итог одной загрузки таблицы карточек (без данных пациентов — годится для журнала).</summary>
public sealed record CardsSyncResult(
    int Rows, int Created, int Updated, int BadPhone, int Duplicates,
    int ConsentsAdded, int ConsentsKept, int RefusalsAdded, int Categories);

/// <summary>
/// Перенос таблицы карточек в базу рассылок (ADR-0016). Пациент узнаётся по мобильному номеру.
/// Согласие: «ДА» в таблице даёт согласие на рекламу по SMS (решение Свята 03.12.2026), но только если в журнале
/// согласий по пациенту ещё ничего нет — уже внесённые согласия и отказы (ответ «НЕТ», отметка администратора, Dikidi)
/// таблица не перекрывает. «НЕТ — отказ от рассылок» записывается как отзыв. Остальные значения ничего не меняют.
/// </summary>
public static class CardsSync
{
    public const string Evidence = "Таблица карточек (оцифровка бумажных карт)";

    public static async Task<CardsSyncResult> ApplyAsync(ClinicHubDbContext db, IReadOnlyList<CardRow> rows, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        int badPhone = 0, duplicates = 0, created = 0, updated = 0, consentsAdded = 0, consentsKept = 0, refusals = 0;

        // Один телефон — один пациент: первая строка главная, категории и отказ собираются со всех.
        var byPhone = new Dictionary<string, (CardRow Row, HashSet<string> Categories, CardMailing Mailing)>();
        foreach (var row in rows)
        {
            if (!PhoneNumbers.TryNormalizeRuMobile(row.Phone, out var phone))
            {
                badPhone++;
                continue;
            }
            if (byPhone.TryGetValue(phone, out var seen))
            {
                duplicates++;
                seen.Categories.UnionWith(row.Categories);
                // Отказ сильнее согласия: если хоть в одной карте отказ — рекламу не шлём.
                var mailing = seen.Mailing == CardMailing.Refused || row.Mailing == CardMailing.Refused ? CardMailing.Refused
                    : seen.Mailing == CardMailing.Yes || row.Mailing == CardMailing.Yes ? CardMailing.Yes : CardMailing.Unknown;
                byPhone[phone] = (seen.Row, seen.Categories, mailing);
            }
            else
            {
                byPhone[phone] = (row, new HashSet<string>(row.Categories), row.Mailing);
            }
        }

        var phones = byPhone.Keys.ToList();
        var patients = await db.Patients.Where(p => phones.Contains(p.Phone)).ToDictionaryAsync(p => p.Phone, ct);
        foreach (var (phone, item) in byPhone)
        {
            var row = item.Row;
            var birth = row.DateOfBirth is { } d && d.Date <= now.Date ? d.Date : (DateTime?)null;
            var lastVisit = row.LastVisit is { } v && v.Date <= now.Date
                ? DateTime.SpecifyKind(v.Date.AddHours(9), DateTimeKind.Utc)   // полдень по Москве: день визита не «уезжает» на соседний
                : (DateTime?)null;

            if (!patients.TryGetValue(phone, out var patient))
            {
                patient = new Patient
                {
                    FullName = Cut(row.FullName.Length > 0 ? row.FullName : "Без имени", 200),
                    Phone = phone,
                    DateOfBirth = birth,
                    LastVisitAt = lastVisit,
                    Source = PatientSource.Cards,
                    IsSubscribed = true,
                };
                db.Patients.Add(patient);
                patients[phone] = patient;
                created++;
            }
            else
            {
                var changed = false;
                if (patient.DateOfBirth is null && birth is not null) { patient.DateOfBirth = birth; changed = true; }
                if (lastVisit is not null && (patient.LastVisitAt is null || patient.LastVisitAt < lastVisit)) { patient.LastVisitAt = lastVisit; changed = true; }
                if (changed)
                    updated++;
            }
        }
        await db.SaveChangesAsync(ct);

        var ids = patients.Values.Select(p => p.Id).ToList();
        var journal = (await db.ConsentRecords
                .Where(r => ids.Contains(r.PatientId) && r.Purpose == MessagePurpose.Marketing
                            && (r.Channel == ConsentChannel.Sms || r.Channel == ConsentChannel.Any))
                .ToListAsync(ct))
            .ToLookup(r => r.PatientId);
        var existing = (await db.Set<PatientCategory>().Where(c => ids.Contains(c.PatientId)).ToListAsync(ct))
            .ToLookup(c => c.PatientId);

        var categories = 0;
        foreach (var (phone, item) in byPhone)
        {
            var patient = patients[phone];
            var records = journal[patient.Id].ToList();
            var card = item.Row.CardNumber is { } n ? Cut($"{Evidence}, карта № {n}", 100) : Evidence;

            if (item.Mailing == CardMailing.Yes)
            {
                if (records.Count > 0)
                {
                    consentsKept++;
                }
                else
                {
                    var at = item.Row.ConsentDate is { } cd && cd.Date <= now.Date
                        ? DateTime.SpecifyKind(cd.Date.AddHours(9), DateTimeKind.Utc) : now;
                    db.ConsentRecords.Add(new ConsentRecord
                    {
                        PatientId = patient.Id, Purpose = MessagePurpose.Marketing, Channel = ConsentChannel.Sms,
                        Granted = true, Source = ConsentSource.Cards, EvidenceRef = card, At = at,
                        Comment = "В таблице карточек: «ДА» (согласие найдено на фото карты)",
                    });
                    consentsAdded++;
                }
            }
            else if (item.Mailing == CardMailing.Refused
                     && ConsentRules.Effective(records, MessagePurpose.Marketing, ConsentChannel.Sms, now) is not { Granted: false })
            {
                db.ConsentRecords.Add(new ConsentRecord
                {
                    PatientId = patient.Id, Purpose = MessagePurpose.Marketing, Channel = ConsentChannel.Sms,
                    Granted = false, Source = ConsentSource.Cards, EvidenceRef = card, At = now,
                    Comment = "В таблице карточек: отказ от рассылок или отзыв согласия",
                });
                refusals++;
            }

            // Категории услуг приводим к тому, что сейчас в таблице.
            var have = existing[patient.Id].ToList();
            foreach (var gone in have.Where(c => !item.Categories.Contains(c.Category)))
                db.Remove(gone);
            foreach (var add in item.Categories.Where(c => have.All(h => h.Category != c)))
                db.Add(new PatientCategory { PatientId = patient.Id, Category = add });
            categories += item.Categories.Count;
        }
        await db.SaveChangesAsync(ct);

        return new CardsSyncResult(rows.Count, created, updated, badPhone, duplicates,
            consentsAdded, consentsKept, refusals, categories);
    }

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
