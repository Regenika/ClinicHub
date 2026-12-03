using ClinicHub.Api.Data;
using ClinicHub.Api.Modules.Consents;
using ClinicHub.Api.Modules.Integrations.Cards;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ClinicHub.Api.Tests;

// Fixtures/cards-sample.xlsx — выдуманные данные с теми же заголовками, что у настоящей таблицы карточек.
public class CardsTableTests
{
    private static ClinicHubDbContext NewDb() => new(new DbContextOptionsBuilder<ClinicHubDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static List<CardRow> Sample()
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cards-sample.xlsx"));
        return CardsTable.Read(file);
    }

    [Fact]
    public void ReadsPatientsSheetByHeaders()
    {
        var rows = Sample();

        Assert.Equal(6, rows.Count);
        var anna = rows[0];
        Assert.Equal("Тестова Анна Ивановна", anna.FullName);
        Assert.Equal(CardMailing.Yes, anna.Mailing);
        Assert.Equal(new DateTime(1990, 5, 3), anna.DateOfBirth);
        Assert.Equal(new DateTime(2024, 3, 12), anna.ConsentDate);
        Assert.Equal(new[] { "лазерная эпиляция", "чистка/уход" }, anna.Categories);
        Assert.Equal("1001", anna.CardNumber);

        // Пометка неуверенного распознавания «(?)» отбрасывается.
        var maria = rows[1];
        Assert.Equal("Пробная Мария", maria.FullName);
        Assert.Equal(CardMailing.Refused, maria.Mailing);
        Assert.Equal(new DateTime(1985, 8, 7), maria.DateOfBirth);
        Assert.Equal("ИМ1234567", maria.CardNumber);

        Assert.Equal(CardMailing.Unknown, rows[2].Mailing);
        Assert.Null(rows[3].LastVisit);                 // «2019» — только год, датой не считаем
        Assert.Equal("79000000006", rows[5].Phone);     // телефон в ячейке записан числом
    }

    [Theory]
    [InlineData("ДА", CardMailing.Yes)]
    [InlineData("да", CardMailing.Yes)]
    [InlineData("НЕТ — отказ от рассылок", CardMailing.Refused)]
    [InlineData("НЕТ — согласие не подписано", CardMailing.Unknown)]
    [InlineData("НЕТ ДАННЫХ — согласие не найдено на фото", CardMailing.Unknown)]
    [InlineData("УТОЧНИТЬ", CardMailing.Unknown)]
    [InlineData("", CardMailing.Unknown)]
    public void MailingColumn(string value, CardMailing expected) => Assert.Equal(expected, CardsTable.Mailing(value));

    [Fact]
    public async Task ImportsPatientsConsentsAndCategoriesAndIsRepeatable()
    {
        await using var db = NewDb();
        var rows = Sample();

        var first = await CardsSync.ApplyAsync(db, rows, CancellationToken.None);
        var second = await CardsSync.ApplyAsync(db, rows, CancellationToken.None);

        Assert.Equal(new CardsSyncResult(6, 4, 0, 1, 1, 2, 0, 1, 5), first);
        Assert.Equal(new CardsSyncResult(6, 0, 0, 1, 1, 0, 2, 0, 5), second);
        Assert.Equal(4, await db.Patients.CountAsync());
        Assert.Equal(3, await db.ConsentRecords.CountAsync());

        var anna = await db.Patients.SingleAsync(p => p.Phone == "+79000000001");
        Assert.Equal(PatientSource.Cards, anna.Source);
        Assert.Equal(new DateTime(2026, 11, 20), anna.LastVisitAt!.Value.Date);
        // Категории собраны с обеих карт одного телефона.
        Assert.Equal(new[] { "лазерная эпиляция", "пилинг", "чистка/уход" },
            await db.Set<PatientCategory>().Where(c => c.PatientId == anna.Id).Select(c => c.Category).OrderBy(c => c).ToListAsync());

        var now = DateTime.UtcNow;
        bool CanAdvertise(Patient p) => ConsentRules.Evaluate(
            p, db.ConsentRecords.Where(r => r.PatientId == p.Id).ToList(), MessagePurpose.Marketing, ConsentChannel.Sms, now).Allowed;
        Assert.True(CanAdvertise(anna));
        Assert.False(CanAdvertise(await db.Patients.SingleAsync(p => p.Phone == "+79000000002")));   // отказ в карте
        Assert.False(CanAdvertise(await db.Patients.SingleAsync(p => p.Phone == "+79000000003")));   // согласие не подписано
    }

    [Fact]
    public async Task TableDoesNotOverrideEarlierRefusal()
    {
        await using var db = NewDb();
        var anna = new Patient { FullName = "Тестова Анна", Phone = "+79000000001", IsSubscribed = true };
        db.Patients.Add(anna);
        await db.SaveChangesAsync();
        // Пациент уже ответил «НЕТ» на рассылку.
        db.ConsentRecords.Add(new ConsentRecord
        {
            PatientId = anna.Id, Purpose = MessagePurpose.Marketing, Channel = ConsentChannel.Sms,
            Granted = false, Source = ConsentSource.Sms, At = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync();

        var result = await CardsSync.ApplyAsync(db, Sample(), CancellationToken.None);

        Assert.Equal(1, result.ConsentsKept);
        var records = await db.ConsentRecords.Where(r => r.PatientId == anna.Id).ToListAsync();
        Assert.Single(records);
        Assert.False(ConsentRules.Evaluate(anna, records, MessagePurpose.Marketing, ConsentChannel.Sms, DateTime.UtcNow).Allowed);
    }

    [Fact]
    public async Task CategoriesFollowTheTable()
    {
        await using var db = NewDb();
        await CardsSync.ApplyAsync(db, Sample(), CancellationToken.None);

        // В новой версии таблицы у пациента осталась одна категория.
        var changed = Sample().Take(1).Select(r => r with { Categories = ["консультация"] }).ToList();
        await CardsSync.ApplyAsync(db, changed, CancellationToken.None);

        var anna = await db.Patients.SingleAsync(p => p.Phone == "+79000000001");
        Assert.Equal(new[] { "консультация" },
            await db.Set<PatientCategory>().Where(c => c.PatientId == anna.Id).Select(c => c.Category).ToListAsync());
    }
}

public class CardsFileProbeTests
{
    [Fact]
    public void ProbeTellsMissingFromPresent()
    {
        var dir = Directory.CreateTempSubdirectory("cards-probe-");
        try
        {
            var file = Path.Combine(dir.FullName, "таблица.xlsx");
            Assert.Equal(CardsFileState.NotSet, CardsRunner.Probe(null).State);
            Assert.Equal(CardsFileState.NotFound, CardsRunner.Probe(file).State);
            Assert.Equal(CardsFileState.NotFound, CardsRunner.Probe(dir.FullName).State);   // папка, а не файл

            File.WriteAllBytes(file, [1, 2, 3]);
            var (state, _, size) = CardsRunner.Probe(file);
            Assert.Equal(CardsFileState.Ok, state);
            Assert.Equal(3, size);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void GrantCommandQuotesRightsForPowerShell() =>
        Assert.Equal("icacls \"" + Path.GetDirectoryName(Path.Combine("C:", "Карты", "т.xlsx")) + "\" /grant \"*S-1-5-19:(OI)(CI)RX\"",
            CardsRunner.GrantCommand(Path.Combine("C:", "Карты", "т.xlsx")));
}
