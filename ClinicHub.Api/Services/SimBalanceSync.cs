using ClinicHub.Api.Data;
using ClinicHub.Core;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Services;

/// <summary>
/// Сверка остатка SMS на SIM с оператором: телефон сам запрашивает остаток пакета (USSD) и присылает число.
/// Остаток на сервере заменяется на данные оператора, изменение пишется в журнал остатка SIM.
/// Отдельных полей в базе нет: время и подпись последней сверки берутся из журнала (<see cref="OperatorBalance.LogReasonPrefix"/>).
/// </summary>
public static class SimBalanceSync
{
    /// <summary>Если остаток не изменился, запись «сверено» добавляется не чаще этого — чтобы не засорять журнал.</summary>
    private static readonly TimeSpan UnchangedLogEvery = TimeSpan.FromHours(12);

    /// <returns>SIM, к которой применён остаток, или null — не удалось понять, какая это SIM.</returns>
    public static async Task<(SimCard? Sim, int Before)> ApplyAsync(
        ClinicHubDbContext db, int phoneId, int? subscriptionId, int smsLeft, DateOnly? validUntil, CancellationToken ct)
    {
        if (smsLeft < 0 || smsLeft > 1_000_000)
            return (null, 0);

        var sims = await db.SimCards.Where(s => s.PhoneId == phoneId && s.IsActive).OrderBy(s => s.Id).ToListAsync(ct);
        // SIM узнаём по линии Android; если на телефоне одна SIM — это она (линию администратор мог не указывать).
        var sim = (subscriptionId is { } sub ? sims.FirstOrDefault(s => s.SubscriptionId == sub) : null)
                  ?? (sims.Count == 1 ? sims[0] : null);
        if (sim is null)
            return (null, 0);

        var before = sim.Balance;
        var now = DateTime.UtcNow;
        var reason = OperatorBalance.LogReasonPrefix
                     + (validUntil is { } until ? $" (пакет до {until:dd.MM.yyyy})" : "");

        if (before == smsLeft)
        {
            var last = await db.BalanceLogs
                .Where(l => l.SimCardId == sim.Id && l.Reason.StartsWith(OperatorBalance.LogReasonPrefix))
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => (DateTime?)l.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (last is { } at && now - at < UnchangedLogEvery)
                return (sim, before);
        }

        sim.Balance = smsLeft;
        if (string.IsNullOrWhiteSpace(sim.Operator))
            sim.Operator = "Билайн";
        db.BalanceLogs.Add(new BalanceLog
        {
            SimCardId = sim.Id,
            Change = smsLeft - before,
            Reason = reason,
            BalanceAfter = smsLeft,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return (sim, before);
    }

    /// <summary>Последняя сверка с оператором по каждой SIM: когда и с какой подписью.</summary>
    public static async Task<Dictionary<int, (DateTime At, string Note)>> LastChecksAsync(
        ClinicHubDbContext db, IReadOnlyCollection<int> simIds, CancellationToken ct)
    {
        if (simIds.Count == 0)
            return new();

        var logs = await db.BalanceLogs
            .Where(l => simIds.Contains(l.SimCardId) && l.Reason.StartsWith(OperatorBalance.LogReasonPrefix))
            .Select(l => new { l.SimCardId, l.CreatedAt, l.Reason })
            .ToListAsync(ct);
        return logs
            .GroupBy(l => l.SimCardId)
            .ToDictionary(g => g.Key, g =>
            {
                var last = g.OrderByDescending(l => l.CreatedAt).First();
                return (last.CreatedAt, last.Reason);
            });
    }
}
