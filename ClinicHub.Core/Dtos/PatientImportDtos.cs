namespace ClinicHub.Core.Dtos;

/// <summary>Строка выгрузки клиентов (Dikidi «Клиенты» → Excel). Телефон — как в файле, сервер приведёт к E.164.</summary>
public class PatientImportRowDto
{
    public string FullName { get; set; } = "";
    public string Phone { get; set; } = "";
    public DateTime? DateOfBirth { get; set; }
    public string? Email { get; set; }

    /// <summary>Колонка согласия на рассылку из Dikidi: true — да, false — нет, null — пусто или не выбрана.</summary>
    public bool? MarketingConsent { get; set; }
}

public class PatientImportRequestDto
{
    public List<PatientImportRowDto> Rows { get; set; } = new();

    /// <summary>Только посчитать, ничего не записывать.</summary>
    public bool DryRun { get; set; }

    /// <summary>Откуда согласия (для журнала): «Dikidi, выгрузка clients.xlsx от 30.11.2026». До 100 символов.</summary>
    public string? ConsentEvidence { get; set; }
}

public class PatientImportResultDto
{
    public int Total { get; set; }
    /// <summary>Новые пациенты.</summary>
    public int Created { get; set; }
    /// <summary>Уже были — дописали пустые поля (дата рождения, почта, имя вместо пустого).</summary>
    public int Updated { get; set; }
    /// <summary>Уже были, дописывать нечего.</summary>
    public int Unchanged { get; set; }
    /// <summary>Телефон не российский мобильный или пустой.</summary>
    public int BadPhone { get; set; }
    /// <summary>Тот же телефон уже встречался выше в файле.</summary>
    public int Duplicates { get; set; }

    /// <summary>Внесено согласий на рекламу по SMS из колонки Dikidi.</summary>
    public int ConsentsAdded { get; set; }

    /// <summary>В файле «да», но не внесли: у пациента уже есть запись о рекламном согласии или отзыве, либо он отписан.</summary>
    public int ConsentsKept { get; set; }
}
