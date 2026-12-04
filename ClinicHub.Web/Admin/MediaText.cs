using ClinicHub.Core.Dtos;
using ClinicHub.Core.Media;

namespace ClinicHub.Web.Admin;

/// <summary>Подписи медиа-центра в панели (ADR-0018).</summary>
public static class MediaText
{
    public static string Kind(ChannelKind kind) => PublishingRules.KindName(kind);

    /// <summary>Значок площадки для плашки: короткий и без логотипов.</summary>
    public static string KindShort(ChannelKind kind) => kind switch
    {
        ChannelKind.Vk => "ВК",
        ChannelKind.Telegram => "TG",
        ChannelKind.Max => "MAX",
        _ => kind.ToString(),
    };

    /// <summary>Пост в целом: (текст, класс плашки).</summary>
    public static (string Text, string Css) PostStatus(PostDto post)
    {
        if (post.Status == ClinicHub.Core.Media.PostStatus.Draft)
            return ("Черновик", "");
        var targets = post.Targets;
        if (targets.Count == 0)
            return (post.Status == ClinicHub.Core.Media.PostStatus.Cancelled ? "Отменён" : "Без каналов", "");

        var sent = targets.Count(t => t.Status == PostTargetStatus.Sent);
        var waiting = targets.Count(t => t.Status is PostTargetStatus.Waiting or PostTargetStatus.Sending);
        var bad = targets.Count(t => t.Status is PostTargetStatus.Failed or PostTargetStatus.Uncertain);
        var cancelled = targets.Count(t => t.Status == PostTargetStatus.Cancelled);

        if (post.Status == ClinicHub.Core.Media.PostStatus.Cancelled && sent == 0)
            return ("Отменён", "");
        if (waiting > 0)
        {
            if (post.PublishAt is { } at && at > DateTime.UtcNow && sent == 0 && bad == 0)
                return ("Запланирован на " + MailingText.When(at), "m-chip--wait");
            return ("Публикуется", "m-chip--wait");
        }
        if (bad > 0)
            return (sent > 0 ? "Вышел не везде" : "Не вышел", "m-chip--bad");
        if (sent > 0)
            return (cancelled > 0 ? "Вышел (часть отменена)" : "Вышел", "m-chip--ok");
        return ("Отменён", "");
    }

    /// <summary>Публикация в одном канале: (текст, класс плашки).</summary>
    public static (string Text, string Css) TargetStatus(PostTargetDto target, PostDto post) => target.Status switch
    {
        PostTargetStatus.Waiting when target.NextAttemptAt is { } next => ("Повтор " + MailingText.When(next), "m-chip--wait"),
        PostTargetStatus.Waiting when post.Status == ClinicHub.Core.Media.PostStatus.Draft => ("Черновик", ""),
        PostTargetStatus.Waiting when post.PublishAt is { } at && at > DateTime.UtcNow => ("Ждёт " + MailingText.When(at), "m-chip--wait"),
        PostTargetStatus.Waiting => ("В очереди", "m-chip--wait"),
        PostTargetStatus.Sending => ("Отправляется", "m-chip--wait"),
        PostTargetStatus.Sent => ("Вышел " + MailingText.When(target.SentAt), "m-chip--ok"),
        PostTargetStatus.Failed => ("Не вышел", "m-chip--bad"),
        PostTargetStatus.Uncertain => ("Неизвестно — проверьте канал", "m-chip--bad"),
        PostTargetStatus.Cancelled => ("Отменён", ""),
        _ => (target.Status.ToString(), ""),
    };

    /// <summary>Пост ещё можно править: черновик или в очереди, но ни одна публикация не начиналась.</summary>
    public static bool CanEdit(PostDto post) =>
        post.Status != ClinicHub.Core.Media.PostStatus.Cancelled
        && post.Targets.All(t => t.Status == PostTargetStatus.Waiting && t.Attempts == 0 && t.NextAttemptAt is null);

    public static bool CanDelete(PostDto post) =>
        post.Targets.All(t => t.Status is not (PostTargetStatus.Sent or PostTargetStatus.Sending or PostTargetStatus.Uncertain));

    public static bool IsActive(PostDto post) =>
        post.Status == ClinicHub.Core.Media.PostStatus.Queued
        && post.Targets.Any(t => t.Status is PostTargetStatus.Waiting or PostTargetStatus.Sending);

    public static string Excerpt(string text, int max = 280)
    {
        var t = text.Trim();
        return t.Length <= max ? t : t[..max].TrimEnd() + "…";
    }

    public static string Members(int? count) => count switch
    {
        null => "",
        _ => $"{count:N0} {Plural(count.Value, "подписчик", "подписчика", "подписчиков")}".Replace(',', ' '),
    };

    public static string Plural(int n, string one, string few, string many)
    {
        var n10 = n % 10;
        var n100 = n % 100;
        return n10 == 1 && n100 != 11 ? one
            : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? few
            : many;
    }
}
