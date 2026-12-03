using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Consents;
using ClinicHub.Core;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ClinicHub.Api.Tests;

// Данные выдуманные (CLAUDE.md: реальных пациентов в репозитории нет).
public class SmsOptOutTests
{
    private static ClinicHubDbContext NewDb() => new(new DbContextOptionsBuilder<ClinicHubDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Theory]
    [InlineData("нет")]
    [InlineData(" Нет. ")]
    [InlineData("«СТОП»")]
    [InlineData("stop!")]
    [InlineData("Отписка")]
    public void CodeWordAloneIsOptOut(string text) => Assert.True(SmsOptOut.IsOptOut(text));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Нет, спасибо, я приду в пятницу")]
    [InlineData("нет 123")]
    [InlineData("Ваш код 4821")]
    [InlineData("да")]
    public void AnythingElseIsNot(string? text) => Assert.False(SmsOptOut.IsOptOut(text));

    private static async Task<Patient> SeedAsync(ClinicHubDbContext db, bool withConsent)
    {
        var patient = new Patient { FullName = "Тестова Анна", Phone = "+79000000001", IsSubscribed = true };
        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        if (withConsent)
        {
            db.ConsentRecords.Add(new ConsentRecord
            {
                PatientId = patient.Id, Purpose = MessagePurpose.Marketing, Channel = ConsentChannel.Sms,
                Granted = true, Source = ConsentSource.Dikidi, At = DateTime.UtcNow.AddDays(-3),
            });
            await db.SaveChangesAsync();
        }
        return patient;
    }

    [Fact]
    public async Task ReplyRevokesMarketingConsentOnce()
    {
        await using var db = NewDb();
        var patient = await SeedAsync(db, withConsent: true);

        var (first, found) = await SmsOptOutHandler.ApplyAsync(
            db, "8 900 000-00-01", "Нет", DateTime.UtcNow.AddMinutes(-1), "test-phone", CancellationToken.None);
        var (second, _) = await SmsOptOutHandler.ApplyAsync(
            db, "+79000000001", "СТОП", DateTime.UtcNow, "test-phone", CancellationToken.None);

        Assert.Equal(SmsOptOutOutcome.Revoked, first);
        Assert.Equal(patient.Id, found!.Id);
        Assert.Equal(SmsOptOutOutcome.AlreadyRevoked, second);

        var records = await db.ConsentRecords.Where(r => r.PatientId == patient.Id).ToListAsync();
        Assert.Equal(2, records.Count);
        var revoke = Assert.Single(records, r => !r.Granted);
        Assert.Equal(ConsentSource.Sms, revoke.Source);
        Assert.Equal(ConsentChannel.Sms, revoke.Channel);

        var decision = ConsentRules.Evaluate(patient, records, MessagePurpose.Marketing, ConsentChannel.Sms, DateTime.UtcNow);
        Assert.False(decision.Allowed);
        // Сервисные сообщения отказ от рекламы не останавливает.
        Assert.True(ConsentRules.Evaluate(patient, records, MessagePurpose.Service, ConsentChannel.Sms, DateTime.UtcNow).Allowed);
    }

    [Fact]
    public async Task RevokeWinsOverConsentDatedLaterThanSms()
    {
        await using var db = NewDb();
        var patient = await SeedAsync(db, withConsent: true);

        // Телефон был вне сети: SMS получено неделю назад, а передано только сейчас.
        var (outcome, _) = await SmsOptOutHandler.ApplyAsync(
            db, "+79000000001", "нет", DateTime.UtcNow.AddDays(-7), "test-phone", CancellationToken.None);

        Assert.Equal(SmsOptOutOutcome.Revoked, outcome);
        var records = await db.ConsentRecords.Where(r => r.PatientId == patient.Id).ToListAsync();
        Assert.False(ConsentRules.Evaluate(patient, records, MessagePurpose.Marketing, ConsentChannel.Sms, DateTime.UtcNow).Allowed);
    }

    [Fact]
    public async Task UnknownNumberAndOrdinaryTextChangeNothing()
    {
        await using var db = NewDb();
        await SeedAsync(db, withConsent: true);

        var (unknown, _) = await SmsOptOutHandler.ApplyAsync(
            db, "+79000000099", "нет", DateTime.UtcNow, "test-phone", CancellationToken.None);
        var (ordinary, _) = await SmsOptOutHandler.ApplyAsync(
            db, "+79000000001", "Нет, спасибо", DateTime.UtcNow, "test-phone", CancellationToken.None);
        var (shortCode, _) = await SmsOptOutHandler.ApplyAsync(
            db, "beeline", "нет", DateTime.UtcNow, "test-phone", CancellationToken.None);

        Assert.Equal(SmsOptOutOutcome.UnknownSender, unknown);
        Assert.Equal(SmsOptOutOutcome.Ignored, ordinary);
        Assert.Equal(SmsOptOutOutcome.UnknownSender, shortCode);
        Assert.Equal(1, await db.ConsentRecords.CountAsync());
    }
}
