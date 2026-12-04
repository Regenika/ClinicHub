using ClinicHub.Core.Media;

namespace ClinicHub.Core.Dtos;

// Медиа-центр (ADR-0018): каналы и посты. Токены наружу не отдаются никогда — только признак «задан».

public sealed class ChannelDto
{
    public int Id { get; set; }
    public ChannelKind Kind { get; set; }
    /// <summary>Как канал называется в панели.</summary>
    public string Title { get; set; } = "";
    /// <summary>ВКонтакте — id или адрес сообщества, Telegram — @канал или -100…, MAX — id канала.</summary>
    public string Target { get; set; } = "";
    public bool IsEnabled { get; set; }
    public bool HasToken { get; set; }
    public bool HasProxy { get; set; }
    /// <summary>ВКонтакте: задан refresh-токен VK ID, сервер сам продлевает доступ.</summary>
    public bool AutoRefresh { get; set; }
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime? CheckedAt { get; set; }
    public bool? CheckOk { get; set; }
    public string? CheckMessage { get; set; }
    /// <summary>Название канала на самой площадке (по последней проверке).</summary>
    public string? RemoteTitle { get; set; }
    public int? Subscribers { get; set; }
    public string? Link { get; set; }
}

public sealed class ChannelInputDto
{
    public ChannelKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Target { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    /// <summary>Токен бота / токен доступа. null или пусто — оставить прежний.</summary>
    public string? Token { get; set; }
    /// <summary>ВКонтакте (VK ID): refresh-токен, id приложения и device_id для автоматического продления. null — не менять.</summary>
    public string? RefreshToken { get; set; }
    public string? ClientId { get; set; }
    public string? DeviceId { get; set; }
    /// <summary>Прокси для Telegram (http://… или socks5://…). null — не менять, пустая строка — убрать.</summary>
    public string? Proxy { get; set; }
}

/// <summary>Найденный канал MAX, куда добавили бота (из событий бота).</summary>
public sealed class MaxChatFoundDto
{
    public long ChatId { get; set; }
    public string? Title { get; set; }
    public bool IsChannel { get; set; }
}

/// <summary>Подключение ВКонтакте через VK ID: шаг 1 — ссылка для входа администратора сообщества.</summary>
public sealed class VkAuthStartDto
{
    public string ClientId { get; set; } = "";
}

public sealed class VkAuthLinkDto
{
    public string Url { get; set; } = "";
    public string RedirectUri { get; set; } = "";
}

/// <summary>Шаг 2 — адрес страницы, на которую VK ID вернул после входа (в нём code, device_id и state).</summary>
public sealed class VkAuthCompleteDto
{
    public string RedirectedUrl { get; set; } = "";
}

public sealed class PostMediaDto
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public int Size { get; set; }
    /// <summary>Миниатюра JPEG в base64 для панели.</summary>
    public string? ThumbBase64 { get; set; }
}

public sealed class NewPostMediaDto
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "image/jpeg";
    public string Base64 { get; set; } = "";
    public string? ThumbBase64 { get; set; }
}

public sealed class PostTargetDto
{
    public int Id { get; set; }
    public int ChannelId { get; set; }
    public ChannelKind Kind { get; set; }
    public string ChannelTitle { get; set; } = "";
    public PostTargetStatus Status { get; set; }
    public int Attempts { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? SentAt { get; set; }
    public string? Url { get; set; }
    public string? Error { get; set; }
    // Статистика вышедшего поста (ADR-0019). null — площадка этого не отдаёт или данные ещё не собраны.
    public int? Views { get; set; }
    public int? Likes { get; set; }
    public int? Reposts { get; set; }
    public int? Comments { get; set; }
    public DateTime? StatsAt { get; set; }
}

public sealed class PostDto
{
    public int Id { get; set; }
    public string Text { get; set; } = "";
    public PostStatus Status { get; set; }
    /// <summary>Когда публиковать (UTC). null — сразу после постановки в очередь.</summary>
    public DateTime? PublishAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public int MediaCount { get; set; }
    /// <summary>Фото с миниатюрами — только в карточке поста, в списке пусто.</summary>
    public List<PostMediaDto> Media { get; set; } = new();
    public List<PostTargetDto> Targets { get; set; } = new();
}

public sealed class PostInputDto
{
    public string Text { get; set; } = "";
    public List<int> ChannelIds { get; set; } = new();
    /// <summary>Когда публиковать (UTC). null — сразу.</summary>
    public DateTime? PublishAt { get; set; }
    /// <summary>true — сохранить черновиком, никуда не отправлять.</summary>
    public bool Draft { get; set; }
    /// <summary>Уже загруженные фото поста, которые остаются (в этом порядке, перед новыми).</summary>
    public List<int> KeepMediaIds { get; set; } = new();
    public List<NewPostMediaDto> NewMedia { get; set; } = new();
}

// ── статистика (ADR-0019) ─────────────────────────────────────────────────────

public sealed class ChannelStatPointDto
{
    /// <summary>День по московскому времени.</summary>
    public DateOnly Day { get; set; }
    public int Subscribers { get; set; }
}

public sealed class ChannelStatsDto
{
    public int ChannelId { get; set; }
    public ChannelKind Kind { get; set; }
    public string Title { get; set; } = "";
    public bool IsEnabled { get; set; }
    public string? Link { get; set; }
    /// <summary>Подписчиков сейчас: последний снимок периода, а если снимков нет — число из последней проверки канала.</summary>
    public int? Subscribers { get; set; }
    public DateTime? CollectedAt { get; set; }
    /// <summary>Изменение за период: последний снимок минус первый. null — снимков меньше двух.</summary>
    public int? Delta { get; set; }
    /// <summary>С какого дня посчитано изменение (первый снимок периода).</summary>
    public DateOnly? DeltaSince { get; set; }
    public List<ChannelStatPointDto> Points { get; set; } = new();
    /// <summary>Сколько постов вышло в канал за период.</summary>
    public int Posts { get; set; }
    /// <summary>Просмотры этих постов в сумме. null — площадка просмотры не отдаёт или они ещё не собраны.</summary>
    public long? Views { get; set; }
    public bool ViewsSupported { get; set; }
}

public sealed class PostStatsRowDto
{
    public int PostId { get; set; }
    public string Text { get; set; } = "";
    /// <summary>Когда пост вышел в первый из каналов (UTC).</summary>
    public DateTime SentAt { get; set; }
    public List<PostTargetDto> Targets { get; set; } = new();
}

public sealed class PublishingStatsDto
{
    public int Days { get; set; }
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    /// <summary>Когда статистику собирали в последний раз (UTC).</summary>
    public DateTime? UpdatedAt { get; set; }
    /// <summary>«Обновить сейчас» не дождалось конца сбора: часть чисел может быть прежней, сбор идёт в фоне.</summary>
    public bool Collecting { get; set; }
    public List<ChannelStatsDto> Channels { get; set; } = new();
    public List<PostStatsRowDto> Posts { get; set; } = new();
}
