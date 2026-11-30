using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Consents;
using ClinicHub.Api.Services;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ClinicHub.Api.Tests;

// Данные выдуманные (CLAUDE.md: реальных пациентов в репозитории нет).
public class PatientImportTests
{
    private static ClinicHubDbContext NewDb() => new(new DbContextOptionsBuilder<ClinicHubDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static PatientImportRowDto Row(string name, string phone, DateTime? dob = null) =>
        new() { FullName = name, Phone = phone, DateOfBirth = dob };

    [Fact]
    public async Task CreatesNewSkipsBadAndDuplicates()
    {
        await using var db = NewDb();
        var result = await PatientImport.ApplyAsync(db, new PatientImportRequestDto
        {
            Rows =
            [
                Row("Тестова  Анна", "8 (900) 000-00-01", new DateTime(1990, 5, 3)),
                Row("Тестова Анна (дубль)", "+7 900 000 00 01"),
                Row("Городской", "+7 812 000-00-00"),
                Row("Пусто", ""),
                Row("", "9000000002"),
            ],
        }, CancellationToken.None);

        Assert.Equal(5, result.Total);
        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.Duplicates);
        Assert.Equal(2, result.BadPhone);
        var anna = await db.Patients.SingleAsync(p => p.Phone == "+79000000001");
        Assert.Equal("Тестова Анна", anna.FullName);
        Assert.Equal(PatientSource.Dikidi, anna.Source);
        Assert.Equal("Без имени", (await db.Patients.SingleAsync(p => p.Phone == "+79000000002")).FullName);
    }

    [Fact]
    public async Task ExistingKeepsDataAndFillsBlanks()
    {
        await using var db = NewDb();
        db.Patients.Add(new Patient { FullName = "Иванова Мария", Phone = "+79000000003" });
        db.Patients.Add(new Patient { FullName = "Петров Пётр", Phone = "+79000000004", DateOfBirth = new DateTime(1980, 1, 1) });
        await db.SaveChangesAsync();

        var result = await PatientImport.ApplyAsync(db, new PatientImportRequestDto
        {
            Rows =
            [
                Row("Другое имя", "89000000003", new DateTime(1985, 2, 2)),
                Row("Петров П.", "89000000004", new DateTime(1999, 9, 9)),
            ],
        }, CancellationToken.None);

        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Unchanged);
        var maria = await db.Patients.SingleAsync(p => p.Phone == "+79000000003");
        Assert.Equal("Иванова Мария", maria.FullName);
        Assert.Equal(new DateTime(1985, 2, 2), maria.DateOfBirth);
        Assert.Equal(new DateTime(1980, 1, 1), (await db.Patients.SingleAsync(p => p.Phone == "+79000000004")).DateOfBirth);
    }

    [Fact]
    public async Task DryRunWritesNothing()
    {
        await using var db = NewDb();
        var result = await PatientImport.ApplyAsync(db, new PatientImportRequestDto
        {
            DryRun = true,
            Rows = [Row("Тестов Олег", "+79000000005")],
        }, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal(0, await db.Patients.CountAsync());
    }

    [Fact]
    public async Task DikidiConsentGrantedOnlyWhereJournalIsEmpty()
    {
        await using var db = NewDb();
        var revoked = new Patient { FullName = "Тестов Отказ", Phone = "+79000000011" };
        var unsubscribed = new Patient { FullName = "Тестов Стоп", Phone = "+79000000012", IsSubscribed = false };
        var plain = new Patient { FullName = "Тестова Без", Phone = "+79000000013" };
        db.Patients.AddRange(revoked, unsubscribed, plain);
        await db.SaveChangesAsync();
        db.ConsentRecords.Add(new ConsentRecord
        {
            PatientId = revoked.Id, Purpose = MessagePurpose.Marketing, Channel = ConsentChannel.Sms,
            Granted = false, Source = ConsentSource.Sms, At = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync();

        var result = await PatientImport.ApplyAsync(db, new PatientImportRequestDto
        {
            ConsentEvidence = "Dikidi, тест",
            Rows =
            [
                new() { FullName = "Тестов Отказ", Phone = "89000000011", MarketingConsent = true },
                new() { FullName = "Тестов Стоп", Phone = "89000000012", MarketingConsent = true },
                new() { FullName = "Тестова Без", Phone = "89000000013", MarketingConsent = true },
                new() { FullName = "Тестов Новый", Phone = "89000000014", MarketingConsent = true },
                new() { FullName = "Тестова Нет", Phone = "89000000015", MarketingConsent = false },
            ],
        }, CancellationToken.None, byUserId: null, byLogin: "admin");

        Assert.Equal(2, result.ConsentsAdded);
        Assert.Equal(2, result.ConsentsKept);
        var granted = await db.ConsentRecords.Where(r => r.Source == ConsentSource.Dikidi).Select(r => r.PatientId).ToListAsync();
        var fresh = await db.Patients.SingleAsync(p => p.Phone == "+79000000014");
        Assert.Equal(new[] { plain.Id, fresh.Id }.OrderBy(i => i), granted.OrderBy(i => i));
        // Отказ по «СТОП» остаётся действующим.
        var decision = ConsentRules.Evaluate(revoked, await db.ConsentRecords.Where(r => r.PatientId == revoked.Id).ToListAsync(),
            MessagePurpose.Marketing, ConsentChannel.Sms, DateTime.UtcNow);
        Assert.False(decision.Allowed);
    }
}
