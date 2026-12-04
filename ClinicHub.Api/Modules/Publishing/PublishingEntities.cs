using ClinicHub.Core.Media;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>Канал клиники на площадке: сообщество ВКонтакте, Telegram-канал, канал MAX (ADR-0018).</summary>
public sealed class Channel
{
    public int Id { get; set; }
    public ChannelKind Kind { get; set; }
    /// <summary>Как канал называется в панели.</summary>
    public string Title { get; set; } = "";
    /// <summary>ВКонтакте — id или адрес сообщества, Telegram — @канал или -100…, MAX — id канала.</summary>
    public string Target { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    /// <summary>
    /// Токены и прокси: JSON <see cref="ChannelSecret"/>, зашифрованный ключами сервера (<see cref="ChannelSecretProtector"/>).
    /// Открытым текстом в базе их нет; без папки ключей сервера (config\keys) расшифровать нельзя.
    /// </summary>
    public string? SecretProtected { get; set; }
    /// <summary>Когда истекает токен доступа (VK ID — через час, продлевается сам по refresh-токену).</summary>
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime? CheckedAt { get; set; }
    public bool? CheckOk { get; set; }
    public string? CheckMessage { get; set; }
    public string? RemoteTitle { get; set; }
    public int? Subscribers { get; set; }
    public string? Link { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Пост медиа-центра: один текст и фото для нескольких каналов.</summary>
public sealed class Post
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public PostStatus Status { get; set; }
    /// <summary>Когда публиковать (UTC). null — сразу после постановки в очередь.</summary>
    public DateTime? PublishAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public List<PostMedia> Media { get; set; } = new();
    public List<PostTarget> Targets { get; set; } = new();
}

/// <summary>Фото поста. Хранится в базе (до 10 штук по 10 МБ): так пост переживает перезапуск и переезд сервера.</summary>
public sealed class PostMedia
{
    public int Id { get; set; }
    public int PostId { get; set; }
    public Post Post { get; set; } = null!;
    public int Position { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    public byte[] Data { get; set; } = [];
    /// <summary>Миниатюра для панели (делает браузер при загрузке).</summary>
    public byte[]? Thumb { get; set; }
}

/// <summary>Публикация поста в одном канале: статус, попытки, ссылка на вышедшую запись или ошибка.</summary>
public sealed class PostTarget
{
    public int Id { get; set; }
    public int PostId { get; set; }
    public Post Post { get; set; } = null!;
    public int ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    public PostTargetStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }
    /// <summary>Номер записи на площадке (ВКонтакте — post_id, Telegram — message_id, MAX — mid).</summary>
    public string? ExternalId { get; set; }
    public string? Url { get; set; }
    public string? Error { get; set; }

    // Статистика вышедшего поста (ADR-0019): последние значения с площадки. null — площадка этого не отдаёт
    // (Telegram ботам — ничего, MAX — только просмотры) или данные ещё не собраны.
    public int? Views { get; set; }
    public int? Likes { get; set; }
    public int? Reposts { get; set; }
    public int? Comments { get; set; }
    /// <summary>Когда статистику спрашивали в последний раз (UTC), даже если площадка ничего не вернула.</summary>
    public DateTime? StatsAt { get; set; }
}

/// <summary>
/// Снимок числа подписчиков канала за день (ADR-0019). Одна строка на канал и день по Москве: повторный сбор
/// в тот же день обновляет её, поэтому график — это «сколько было к концу дня».
/// </summary>
public sealed class ChannelStat
{
    public int Id { get; set; }
    public int ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    /// <summary>День по московскому времени.</summary>
    public DateOnly Day { get; set; }
    public int Subscribers { get; set; }
    public DateTime CollectedAt { get; set; }
}
