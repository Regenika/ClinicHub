using ClinicHub.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Modules.Integrations.Cards;

/// <summary>Таблица карточек в панели: путь к файлу, состояние загрузки, «загрузить сейчас», категории услуг для отбора.</summary>
public static class CardsEndpoints
{
    public static IEndpointRouteBuilder MapCardsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/integrations/cards").WithTags("Таблица карточек")
            .RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });

        group.MapGet("/status", GetStatus);
        group.MapPut("/path", SetPath);
        group.MapPost("/sync", SyncNow);
        group.MapGet("/categories", GetCategories);
        return app;
    }

    /// <summary>FileState: NotSet, Ok, NotFound, NoAccess. GrantCommand — команда выдачи прав на чтение, если NoAccess.</summary>
    public record CardsStatusDto(
        string? Path, bool FileExists, string FileState, string? GrantCommand, DateTime? FileChangedAt, DateTime? LastSuccessAt,
        DateTime? LastErrorAt, string? LastError, CardsSyncResult? LastResult);

    public record CardsPathDto(string? Path);

    public record CardsCategoryDto(string Category, int Patients);

    private static async Task<IResult> GetStatus(CardsRunner runner, CardsSyncState state, CancellationToken ct)
    {
        var path = await runner.GetPathAsync(ct);
        var (fileState, _, _) = CardsRunner.Probe(path);
        return Results.Ok(new CardsStatusDto(
            path, fileState == CardsFileState.Ok, fileState.ToString(),
            fileState == CardsFileState.NoAccess && path is not null ? CardsRunner.GrantCommand(path) : null,
            state.FileChangedAt, state.LastSuccessAt, state.LastErrorAt, state.LastError, state.LastResult));
    }

    private static async Task<IResult> SetPath(CardsPathDto dto, CardsRunner runner, CancellationToken ct)
    {
        var path = dto.Path?.Trim().Trim('"');
        if (!string.IsNullOrEmpty(path))
        {
            if (path.Length > 400 || !System.IO.Path.IsPathFullyQualified(path))
                return Results.Problem("Укажите полный путь к файлу, например C:\\Карты\\Таблица.xlsx.", statusCode: 400);
            if (!path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
                return Results.Problem("Нужен файл Excel с расширением .xlsx.", statusCode: 400);
        }
        await runner.SetPathAsync(path, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> SyncNow(CardsRunner runner, CancellationToken ct)
    {
        if (await runner.GetPathAsync(ct) is null)
            return Results.Problem("Сначала укажите путь к файлу таблицы карточек.", statusCode: 400);
        try
        {
            return Results.Ok(await runner.RunAsync(force: true, ct));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
    }

    /// <summary>Категории услуг из таблицы и сколько пациентов в каждой — для отбора в мастере рассылки.</summary>
    private static async Task<IResult> GetCategories(ClinicHubDbContext db, CancellationToken ct)
    {
        var rows = await db.Set<PatientCategory>()
            .GroupBy(c => c.Category)
            .Select(g => new { Category = g.Key, Patients = g.Count() })
            .ToListAsync(ct);
        return Results.Ok(rows.OrderByDescending(r => r.Patients).ThenBy(r => r.Category)
            .Select(r => new CardsCategoryDto(r.Category, r.Patients)));
    }
}
