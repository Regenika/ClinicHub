using ClinicHub.Api.Services;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Endpoints;

public static class PhonesEndpoints
{
    public static IEndpointRouteBuilder MapPhonesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/phones")
            .WithTags("Телефоны и SIM")
            .RequireAuthorization();

        group.MapGet("/", GetList);
        group.MapPost("/", Create);
        group.MapGet("/{id:int}", GetById);
        group.MapPost("/{id:int}/activate", SetActive(true));
        group.MapPost("/{id:int}/deactivate", SetActive(false));
        group.MapDelete("/{id:int}", Delete);
        group.MapPost("/{id:int}/sim", AddSim);
        group.MapGet("/sim/{simId:int}/balance-log", GetBalanceLog);
        group.MapPost("/sim/{simId:int}/balance", SetBalance);

        return app;
    }

    private static async Task<IResult> GetList(Data.ClinicHubDbContext db)
    {
        var onlineCutoff = DateTime.UtcNow.AddMinutes(-2);
        var phones = await db.Phones
            .Include(p => p.SimCards)
            .OrderBy(p => p.Id)
            .ToListAsync();

        var result = phones.Select(p => ToDto(p, onlineCutoff)).ToList();
        await AddOperatorChecksAsync(db, result);
        return Results.Ok(result);
    }

    private static async Task<IResult> GetById(int id, Data.ClinicHubDbContext db)
    {
        var phone = await db.Phones
            .Include(p => p.SimCards)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (phone is null)
            return Results.NotFound();

        var dto = ToDto(phone, DateTime.UtcNow.AddMinutes(-2));
        await AddOperatorChecksAsync(db, [dto]);
        return Results.Ok(dto);
    }

    private static async Task<IResult> Create(
        PhoneInputDto dto,
        Data.ClinicHubDbContext db,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.PhoneNumber))
            return Results.BadRequest("Укажите номер телефона.");

        var normalized = dto.PhoneNumber.Trim();
        if (await db.Phones.AnyAsync(p => p.PhoneNumber == normalized, ct))
            return Results.BadRequest("Телефон с таким номером уже зарегистрирован.");

        var phone = new Phone
        {
            PhoneNumber = normalized,
            IsActive = dto.IsActive,
        };

        db.Phones.Add(phone);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/phones/{phone.Id}",
            new { phone.Id, phone.PhoneNumber, phone.IsActive });
    }

    private static Func<int, Data.ClinicHubDbContext, CancellationToken, Task<IResult>> SetActive(bool active)
        => async (id, db, ct) =>
        {
            var phone = await db.Phones.FindAsync(id);
            if (phone is null)
                return Results.NotFound();

            phone.IsActive = active;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { phone.Id, phone.IsActive });
        };

    /// <summary>
    /// Удалить телефон (дубль после переустановки приложения, проданный или сломанный аппарат).
    /// Телефон на связи не удаляем — он тут же подключится заново. Его SIM и журнал остатков удаляются;
    /// неотправленные SMS возвращаются в общую очередь, а история отправок остаётся, только без привязки к телефону.
    /// </summary>
    private static async Task<IResult> Delete(int id, Data.ClinicHubDbContext db, EventLog events, CancellationToken ct)
    {
        var phone = await db.Phones.Include(p => p.SimCards).FirstOrDefaultAsync(p => p.Id == id, ct);
        if (phone is null)
            return Results.NotFound();
        if (phone.IsActive && phone.LastSeenAt is { } seen && seen > DateTime.UtcNow.AddMinutes(-2))
            return Results.Problem("Телефон сейчас на связи — он сразу подключится снова. Сначала закройте на нём ClinicHub SMS " +
                "(или удалите приложение) и подождите пару минут.", statusCode: 409);

        var simIds = phone.SimCards.Select(s => s.Id).ToList();
        var queue = await db.SmsQueue
            .Where(q => q.PhoneId == id || (q.SimCardId != null && simIds.Contains(q.SimCardId.Value)))
            .ToListAsync(ct);
        var returned = 0;
        foreach (var q in queue)
        {
            if (q.Status == QueueItemStatus.Assigned)
            {
                q.Status = QueueItemStatus.Pending; // не отправлено — заберёт другой телефон
                returned++;
            }
            q.PhoneId = null;
            q.SimCardId = null;
        }

        var logs = await db.SmsLogs
            .Where(l => l.PhoneId == id || (l.SimCardId != null && simIds.Contains(l.SimCardId.Value)))
            .ToListAsync(ct);
        foreach (var l in logs)
        {
            l.PhoneId = null;
            l.SimCardId = null;
        }

        db.Phones.Remove(phone);
        await db.SaveChangesAsync(ct);
        events.Write("Телефон", $"Удалён «{phone.PhoneNumber}» (#{phone.Id}), SIM: " +
            $"{string.Join(", ", phone.SimCards.Select(s => s.Number))}; в очередь возвращено SMS: {returned}.");
        return Results.Ok(new { Returned = returned });
    }

    private static async Task<IResult> AddSim(
        int id,
        SimCardInputDto dto,
        Data.ClinicHubDbContext db,
        CancellationToken ct)
    {
        var phone = await db.Phones.FindAsync(id);
        if (phone is null)
            return Results.NotFound();

        var sim = new SimCard
        {
            PhoneId = id,
            Number = dto.Number,
            Operator = dto.Operator,
            LimitPerMinute = dto.LimitPerMinute,
            LimitPerHour = dto.LimitPerHour,
            LimitPerDay = dto.LimitPerDay,
            Balance = dto.Balance,
            SubscriptionId = dto.SubscriptionId,
            IsActive = dto.IsActive,
        };

        db.SimCards.Add(sim);

        if (dto.Balance != 0)
        {
            db.BalanceLogs.Add(new BalanceLog
            {
                SimCard = sim,
                Change = dto.Balance,
                Reason = "Пополнение",
                BalanceAfter = dto.Balance,
                CreatedAt = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/phones/{id}/sim/{sim.Id}", ToSimDto(sim));
    }

    private static async Task<IResult> SetBalance(
        int simId,
        SetBalanceDto dto,
        Data.ClinicHubDbContext db,
        CancellationToken ct)
    {
        var sim = await db.SimCards.FindAsync(simId);
        if (sim is null)
            return Results.NotFound();

        var change = dto.NewBalance - sim.Balance;
        sim.Balance = dto.NewBalance;

        db.BalanceLogs.Add(new BalanceLog
        {
            SimCardId = sim.Id,
            Change = change,
            Reason = string.IsNullOrWhiteSpace(dto.Reason) ? "Корректировка" : dto.Reason,
            BalanceAfter = sim.Balance,
            CreatedAt = DateTime.UtcNow,
        });

        await db.SaveChangesAsync(ct);
        return Results.Ok(ToSimDto(sim));
    }

    private static async Task<IResult> GetBalanceLog(
        int simId,
        Data.ClinicHubDbContext db,
        int? take)
    {
        var logs = await db.BalanceLogs
            .Where(l => l.SimCardId == simId)
            .OrderByDescending(l => l.CreatedAt)
            .Take(take ?? 100)
            .Select(l => new BalanceLogDto
            {
                Id = l.Id,
                SimCardId = l.SimCardId,
                Change = l.Change,
                Reason = l.Reason,
                CreatedAt = l.CreatedAt,
                BalanceAfter = l.BalanceAfter,
            })
            .ToListAsync();

        return Results.Ok(logs);
    }

    /// <summary>Дописывает к SIM время и подпись последней сверки остатка с оператором (из журнала остатка).</summary>
    private static async Task AddOperatorChecksAsync(Data.ClinicHubDbContext db, IReadOnlyCollection<PhoneDto> phones)
    {
        var sims = phones.SelectMany(p => p.SimCards).ToList();
        var checks = await Services.SimBalanceSync.LastChecksAsync(db, sims.Select(s => s.Id).ToList(), CancellationToken.None);
        foreach (var sim in sims)
        {
            if (!checks.TryGetValue(sim.Id, out var check))
                continue;
            sim.OperatorCheckedAt = check.At;
            sim.OperatorNote = check.Note;
        }
    }

    private static PhoneDto ToDto(Phone p, DateTime onlineCutoff) => new()
    {
        Id = p.Id,
        PhoneNumber = p.PhoneNumber,
        IsActive = p.IsActive,
        LastSeenAt = p.LastSeenAt,
        IsOnline = p.IsActive && p.LastSeenAt != null && p.LastSeenAt.Value >= onlineCutoff,
        SimCards = p.SimCards.Select(ToSimDto).ToList(),
    };

    private static SimCardDto ToSimDto(SimCard s) => new()
    {
        Id = s.Id,
        PhoneId = s.PhoneId,
        Number = s.Number,
        Operator = s.Operator,
        LimitPerMinute = s.LimitPerMinute,
        LimitPerHour = s.LimitPerHour,
        LimitPerDay = s.LimitPerDay,
        Balance = s.Balance,
        SubscriptionId = s.SubscriptionId,
        IsActive = s.IsActive,
    };
}