namespace ClinicHub.Core.Media;

/// <summary>Площадка, куда выходит пост медиа-центра (ADR-0018).</summary>
public enum ChannelKind
{
    Vk = 1,
    Telegram = 2,
    Max = 3,
}

/// <summary>Пост целиком: черновик, в очереди (сразу или по расписанию) или отменён.</summary>
public enum PostStatus
{
    Draft = 0,
    Queued = 1,
    Cancelled = 2,
}

/// <summary>Публикация поста в одном канале.</summary>
public enum PostTargetStatus
{
    /// <summary>Ждёт своего времени или следующей попытки.</summary>
    Waiting = 0,
    /// <summary>Сервер отправляет прямо сейчас.</summary>
    Sending = 1,
    /// <summary>Вышел: есть номер записи и ссылка.</summary>
    Sent = 2,
    /// <summary>Не вышел, сам не исправится (токен, права, текст) — нужна помощь человека.</summary>
    Failed = 3,
    /// <summary>
    /// Ответ площадки потерян после отправки: пост мог выйти. Сервер не повторяет сам, чтобы не было дублей —
    /// проверьте канал и нажмите «Повторить», только если поста там нет.
    /// </summary>
    Uncertain = 4,
    Cancelled = 5,
}

/// <summary>Ограничения площадок, общие для сервера и панели (панель показывает их до отправки).</summary>
public static class PublishingRules
{
    public const int MaxPhotos = 10;
    /// <summary>Фото до 10 МБ — предел Telegram; панель перед загрузкой уменьшает снимки до 2560 px, это обычно 0,5–2 МБ.</summary>
    public const int MaxPhotoBytes = 10 * 1024 * 1024;
    public const int MaxThumbBytes = 256 * 1024;
    /// <summary>Самый длинный текст, который принимает хоть одна площадка (ВКонтакте).</summary>
    public const int MaxTextLength = 15000;
    /// <summary>Подпись к фото в Telegram. Длиннее — фото и текст уходят двумя сообщениями.</summary>
    public const int TelegramCaptionLimit = 1024;

    public static int TextLimit(ChannelKind kind) => kind switch
    {
        ChannelKind.Telegram => 4096,
        ChannelKind.Max => 4000,
        _ => MaxTextLength,
    };

    public static string KindName(ChannelKind kind) => kind switch
    {
        ChannelKind.Vk => "ВКонтакте",
        ChannelKind.Telegram => "Telegram",
        ChannelKind.Max => "MAX",
        _ => kind.ToString(),
    };

    /// <summary>Что мешает опубликовать пост в выбранные площадки. Пусто — можно.</summary>
    public static List<string> Validate(string? text, int photos, IEnumerable<ChannelKind> kinds)
    {
        var errors = new List<string>();
        var length = (text ?? "").Trim().Length;
        if (length == 0 && photos == 0)
            errors.Add("Пустой пост: добавьте текст или фото.");
        if (photos > MaxPhotos)
            errors.Add($"Не больше {MaxPhotos} фото в одном посте.");
        foreach (var kind in kinds.Distinct().OrderBy(k => k))
        {
            var limit = TextLimit(kind);
            if (length > limit)
                errors.Add($"{KindName(kind)}: текст длиннее {limit} символов (сейчас {length}).");
        }
        return errors;
    }
}
