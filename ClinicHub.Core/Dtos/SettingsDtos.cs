namespace ClinicHub.Core.Dtos;

/// <summary>Подпись в конце рекламных SMS (см. <see cref="SmsFooter"/>).</summary>
public sealed class SmsFooterDto
{
    /// <summary>Подпись, которая реально уйдёт: своя или по умолчанию.</summary>
    public string Footer { get; set; } = "";
    /// <summary>true — своя подпись не задана, действует стандартная.</summary>
    public bool IsDefault { get; set; }
    public string Default { get; set; } = "";
}

public sealed class SmsFooterInputDto
{
    /// <summary>Новый текст подписи. null или пусто — вернуть стандартную.</summary>
    public string? Footer { get; set; }
}
