using ClinicHub.Api.Data;
using ClinicHub.Api.Services;
using ClinicHub.Core;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ClinicHub.Api.Tests;

public class OperatorBalanceTests
{
    private static ClinicHubDbContext NewDb() => new(new DbContextOptionsBuilder<ClinicHubDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public void ParsesBeelineTariffSms()
    {
        const string text = "Ваш тариф \"Решение за 400\". До 16.12.2026 у вас есть:\n3900 минут\n105.0 Гб трафика\n900 SMS.\n\n" +
                            "Услуги работают, пока номер не заблокирован.";
        Assert.True(OperatorBalance.TryParse(text, out var package));
        Assert.Equal(900, package.SmsLeft);
        Assert.Equal(new DateOnly(2026, 12, 16), package.ValidUntil);
    }

    [Theory]
    [InlineData("У вас осталось 0 СМС в пакете", 0)]
    [InlineData("Остаток по тарифу: 12 Гб, 45 sms, 100 мин", 45)]
    public void ParsesOtherWordings(string text, int expected)
    {
        Assert.True(OperatorBalance.TryParse(text, out var package));
        Assert.Equal(expected, package.SmsLeft);
        Assert.Null(package.ValidUntil);
    }

    [Theory]
    [InlineData("В текущем периоде потрачено 218.59 руб.")]
    [InlineData("Отправьте SMS с кодом 1234 на номер 900")]
    [InlineData("Ваш код: 4821")]
    [InlineData("")]
    public void IgnoresOtherMessages(string text) => Assert.False(OperatorBalance.TryParse(text, out _));

    [Theory]
    [InlineData("beeline", true)]
    [InlineData("0611", true)]
    [InlineData("+79000000001", false)]
    [InlineData("89000000001", false)]
    public void TellsOperatorFromPerson(string from, bool expected) =>
        Assert.Equal(expected, OperatorBalance.IsOperatorSender(from));

    private static async Task<Phone> SeedAsync(ClinicHubDbContext db, params int?[] subscriptions)
    {
        var phone = new Phone { PhoneNumber = "test-phone", IsActive = true };
        foreach (var sub in subscriptions)
            phone.SimCards.Add(new SimCard { Number = "sim" + sub, Balance = 500, SubscriptionId = sub, IsActive = true });
        db.Phones.Add(phone);
        await db.SaveChangesAsync();
        return phone;
    }

    [Fact]
    public async Task ReplacesBalanceAndLogsOncePerChange()
    {
        await using var db = NewDb();
        var phone = await SeedAsync(db, (int?)null);

        var (sim, before) = await SimBalanceSync.ApplyAsync(db, phone.Id, 3, 900, new DateOnly(2026, 12, 16), CancellationToken.None);
        await SimBalanceSync.ApplyAsync(db, phone.Id, 3, 900, new DateOnly(2026, 12, 16), CancellationToken.None);

        Assert.NotNull(sim);
        Assert.Equal(500, before);
        Assert.Equal(900, (await db.SimCards.SingleAsync()).Balance);
        var log = await db.BalanceLogs.SingleAsync();
        Assert.Equal(400, log.Change);
        Assert.Equal("Остаток от оператора (пакет до 16.12.2026)", log.Reason);

        var checks = await SimBalanceSync.LastChecksAsync(db, [sim!.Id], CancellationToken.None);
        Assert.Equal(log.Reason, checks[sim.Id].Note);
    }

    [Fact]
    public async Task PicksSimBySubscriptionAndRefusesToGuess()
    {
        await using var db = NewDb();
        var phone = await SeedAsync(db, 1, 2);

        var (second, _) = await SimBalanceSync.ApplyAsync(db, phone.Id, 2, 70, null, CancellationToken.None);
        var (unknown, _) = await SimBalanceSync.ApplyAsync(db, phone.Id, null, 10, null, CancellationToken.None);

        Assert.Equal(2, second!.SubscriptionId);
        Assert.Null(unknown);
        Assert.Equal(500, (await db.SimCards.SingleAsync(s => s.SubscriptionId == 1)).Balance);
        Assert.Equal(70, (await db.SimCards.SingleAsync(s => s.SubscriptionId == 2)).Balance);
    }
}
