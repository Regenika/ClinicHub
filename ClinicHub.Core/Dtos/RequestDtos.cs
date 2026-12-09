using ClinicHub.Core.Entities;

namespace ClinicHub.Core.Dtos;

public class RecipientInputDto
{
    public int? PatientId { get; set; }

    /// <summary>Номер получателя (если PatientId не задан или у пациента свой номер на этот случай).</summary>
    public string? Phone { get; set; }

    /// <summary>Персональный текст (если нужен не шаблонный).</summary>
    public string? MessageText { get; set; }

    /// <summary>Момент события/приёма (для режимов "за день/час").</summary>
    public DateTime? AppointmentAt { get; set; }
}

public class CreateSmsRequestDto
{
    public RequestType Type { get; set; }

    /// <summary>Обязательно: Service (напоминание о записи, перенос) или Marketing (реклама — только с согласием).</summary>
    public MessagePurpose? Purpose { get; set; }
    public string Title { get; set; } = "";
    public SendMode SendMode { get; set; } = SendMode.Now;

    /// <summary>Конкретный момент отправки для режима Custom.</summary>
    public DateTime? PlannedSendAt { get; set; }

    public string? TextTemplate { get; set; }
    public string? ExternalId { get; set; }

    /// <summary>
    /// Момент события/приёма на уровне всей заявки (например, общее время записи для
    /// массовой рассылки). Используется как AppointmentAt для получателей, у которых он
    /// не задан индивидуально — в том числе для режима AllSubscribers.
    /// </summary>
    public DateTime? AppointmentAt { get; set; }

    /// <summary>Получатели (для Mass — список). Для Personal — один.</summary>
    public List<RecipientInputDto> Recipients { get; set; } = new();

    /// <summary>Быстрая массовая рассылка: выбрать всех подписчиков (IsSubscribed).</summary>
    public bool AllSubscribers { get; set; }
}

public class RecipientOutDto
{
    public int Id { get; set; }
    public int? PatientId { get; set; }
    public string? PatientName { get; set; }
    public string Phone { get; set; } = "";
    public string MessageText { get; set; } = "";
    public int SmsSegments { get; set; }
    public DateTime? AppointmentAt { get; set; }
    public DateTime? SendAfter { get; set; }
    public string Status { get; set; } = "";
    public DateTime? SentAt { get; set; }

    /// <summary>Почему не отправлено (для статуса Skipped).</summary>
    public string? SkipReason { get; set; }
}

public class SmsRequestOutDto
{
    public int Id { get; set; }
    public string Type { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public string SendMode { get; set; } = "";
    public DateTime? PlannedSendAt { get; set; }
    public string? TextTemplate { get; set; }
    public string? ExternalId { get; set; }
    public DateTime CreatedAt { get; set; }
    public int RecipientCount { get; set; }
    public int SentCount { get; set; }
    public int FailedCount { get; set; }

    /// <summary>Пропущено по правилам (нет согласия, отписка).</summary>
    public int SkippedCount { get; set; }

    /// <summary>Не ушло этим текстом: текст изменили, сообщения перешли в новую версию.</summary>
    public int ReplacedCount { get; set; }

    /// <summary>Новая версия (текст изменили) — для ссылки «новая версия» в списке и журнале.</summary>
    public int? ReplacedById { get; set; }
    public DateTime? ReplacedAt { get; set; }

    /// <summary>Предыдущая версия, если эта рассылка — изменённый текст другой.</summary>
    public int? PreviousVersionId { get; set; }
    public List<RecipientOutDto> Recipients { get; set; } = new();
}

/// <summary>Новый текст действующей рассылки: POST /api/requests/{id}/text.</summary>
public class ChangeRequestTextDto
{
    /// <summary>Текст как в мастере: «{Имя}» / «{name}» заменятся на имя, подпись к рекламе уже добавлена панелью.</summary>
    public string TextTemplate { get; set; } = "";
}

/// <summary>Итог изменения текста: старая версия и новая.</summary>
public class ChangeRequestTextResultDto
{
    public int OldId { get; set; }
    public int NewId { get; set; }
    /// <summary>Сколько сообщений перешло в новую версию (уйдут новым текстом).</summary>
    public int Moved { get; set; }
    /// <summary>Сколько уже выдано телефонам — уйдут старым текстом, отозвать нельзя.</summary>
    public int AlreadyOnPhones { get; set; }
}

/// <summary>Расчёт рассылки до запуска: POST /api/requests/estimate.</summary>
public class RequestEstimateDto
{
    /// <summary>Сколько всего в выбранной группе.</summary>
    public int Total { get; set; }
    /// <summary>Сколько получат (с телефоном и с нужным согласием на сейчас).</summary>
    public int Recipients { get; set; }
    /// <summary>Кого пропустим и почему, по причинам.</summary>
    public List<SkipGroupDto> Skipped { get; set; } = new();
    public int SegmentsPerMessage { get; set; }
    public int TotalSms { get; set; }
    /// <summary>Сколько включённых SIM делят отправку.</summary>
    public int Phones { get; set; }
    public int PerMinute { get; set; }
    public DateTime StartsAt { get; set; }
    /// <summary>Примерное окончание (UTC) с учётом окна отправки и суточных лимитов.</summary>
    public DateTime? FinishesAt { get; set; }
}

public class SkipGroupDto
{
    public string Reason { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>Строка журнала: одно сообщение одному получателю (GET /api/requests/recipients).</summary>
public class RecipientLogDto
{
    public int Id { get; set; }
    public int RequestId { get; set; }
    public string RequestTitle { get; set; } = "";
    public string RequestType { get; set; } = "";
    public string Purpose { get; set; } = "";
    public int? PatientId { get; set; }
    public string? PatientName { get; set; }
    public string Phone { get; set; } = "";
    public string MessageText { get; set; } = "";
    public string Status { get; set; } = "";
    public string? SkipReason { get; set; }
    public string? LastError { get; set; }
    public DateTime? SendAfter { get; set; }
    public DateTime? SentAt { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Новая версия рассылки, если текст изменили (для Status = Replaced — куда ушло сообщение).</summary>
    public int? ReplacedByRequestId { get; set; }
}
