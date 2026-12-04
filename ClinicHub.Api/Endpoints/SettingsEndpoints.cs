using ClinicHub.Api.Data;
using ClinicHub.Core;
using ClinicHub.Core.Dtos;
using ClinicHub.Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Endpoints;

/// <summary>Настройки рассылок, которые клиника меняет в панели. Пока одна — подпись в рекламных SMS.</summary>
public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings").WithTags("Настройки").RequireAuthorization();

        group.MapGet("/sms-footer", GetSmsFooter);
        group.MapPut("/sms-footer", PutSmsFooter).RequireAuthorization(new AuthorizeAttribute { Roles = "Admin" });
        return app;
    }

    private static async Task<IResult> GetSmsFooter(ClinicHubDbContext db, CancellationToken ct)
    {
        var custom = (await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == SmsFooter.SettingKey, ct))?.Value;
        return Results.Ok(ToDto(custom));
    }

    private static async Task<IResult> PutSmsFooter(SmsFooterInputDto dto, ClinicHubDbContext db, CancellationToken ct)
    {
        if (SmsFooter.Validate(dto.Footer) is { } problem)
            return Results.Problem(problem, statusCode: 400);

        var clean = SmsFooter.Clean(dto.Footer);
        // Стандартную подпись не храним: если её текст когда-нибудь поменяется в программе, клиника получит новый.
        var value = clean.Length == 0 || clean == SmsFooter.Default ? null : clean;

        var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == SmsFooter.SettingKey, ct);
        if (setting is null)
            db.AppSettings.Add(new AppSetting
            {
                Key = SmsFooter.SettingKey,
                Value = value,
                Description = "Подпись в конце рекламных SMS: кто пишет и как отказаться. Пусто — стандартная.",
            });
        else
            setting.Value = value;
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(value));
    }

    private static SmsFooterDto ToDto(string? custom) => new()
    {
        Footer = SmsFooter.Effective(custom),
        IsDefault = SmsFooter.Clean(custom).Length == 0,
        Default = SmsFooter.Default,
    };
}
