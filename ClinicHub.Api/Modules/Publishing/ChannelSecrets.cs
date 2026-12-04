using System.Text.Json;
using ClinicHub.Api.Modules.Publishing.Connectors;
using ClinicHub.Api.Services;
using Microsoft.AspNetCore.DataProtection;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>Токены и прокси канала. В базе — только зашифрованным (<see cref="ChannelSecretProtector"/>).</summary>
public sealed record ChannelSecret
{
    /// <summary>Токен бота (Telegram, MAX) или токен доступа пользователя (ВКонтакте).</summary>
    public string? Token { get; init; }
    /// <summary>ВКонтакте через VK ID: refresh-токен (живёт 180 дней, обновляется при каждом продлении).</summary>
    public string? RefreshToken { get; init; }
    public string? ClientId { get; init; }
    public string? DeviceId { get; init; }
    /// <summary>Когда истекает <see cref="Token"/> (UTC). null — бессрочный или неизвестно.</summary>
    public DateTime? ExpiresAt { get; init; }
    /// <summary>Прокси для Telegram: http://user:pass@host:port или socks5://host:port.</summary>
    public string? Proxy { get; init; }

    public bool CanRefresh => !string.IsNullOrEmpty(RefreshToken) && !string.IsNullOrEmpty(ClientId) && !string.IsNullOrEmpty(DeviceId);
}

/// <summary>
/// Шифрует секреты каналов ключами DataProtection сервера. У службы это та же папка config\keys, что у SecretStore
/// (ключи защищены DPAPI учётной записи службы), у разработчика — %LOCALAPPDATA%\ClinicHub\keys.
/// Назначение (purpose) своё, поэтому секреты каналов нельзя расшифровать как секреты сервера и наоборот.
/// </summary>
public sealed class ChannelSecretProtector(IDataProtectionProvider provider)
{
    public const string Purpose = "ClinicHub.Api.Publishing.Channels.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public static IDataProtectionProvider CreateProvider(IConfiguration config, IHostEnvironment env)
    {
        var dir = SecretStore.DirectoryFor(config, env) is { } secrets
            ? Path.Combine(secrets, "keys")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClinicHub", "keys");
        return DataProtectionProvider.Create(new DirectoryInfo(dir), b =>
        {
            b.SetApplicationName("ClinicHub.Api");
            if (OperatingSystem.IsWindows())
                b.ProtectKeysWithDpapi();
        });
    }

    public string Protect(ChannelSecret secret) => _protector.Protect(JsonSerializer.Serialize(secret));

    /// <summary>Коннектор обновил секрет (ВКонтакте продлил токен) — зашифровать и положить в канал. Сохраняет вызывающий.</summary>
    public void SaveIfChanged(Channel channel, ChannelContext context)
    {
        if (!context.SecretChanged)
            return;
        channel.SecretProtected = Protect(context.Secret);
        channel.TokenExpiresAt = context.Secret.ExpiresAt;
    }

    /// <summary>Пустое значение — пустой секрет. Повреждённое или зашифрованное чужими ключами — понятная ошибка.</summary>
    public ChannelSecret Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return new ChannelSecret();
        try
        {
            return JsonSerializer.Deserialize<ChannelSecret>(_protector.Unprotect(value)) ?? new ChannelSecret();
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            throw new InvalidOperationException(
                "Не удалось расшифровать токен канала: ключи сервера сменились (переустановка без папки config\\keys?). Введите токен заново.", ex);
        }
    }
}
