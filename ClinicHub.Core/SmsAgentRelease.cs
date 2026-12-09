using System.Text.Json;

namespace ClinicHub.Core;

/// <summary>
/// Выпуск приложения для телефона ClinicHub SMS (SmsAgent) в GitHub Releases: тег <c>smsagent-v1.2.3</c> и файл <c>*.apk</c>.
/// Их выкладывает workflow «Релиз SmsAgent». Сайт берёт отсюда свежий APK, чтобы его можно было скачать из админки
/// по сети клиники, а не перекидывать на телефоны вручную.
/// </summary>
public sealed record SmsAgentRelease(Version Version, string Tag, string AssetName, string DownloadUrl, long Size, DateTime? PublishedAt)
{
    public const string TagPrefix = "smsagent-v";

    /// <summary>Номер версии для людей: «0.1.0».</summary>
    public string VersionText => Version.ToString(3);

    /// <summary>
    /// Самый новый выпуск SmsAgent из ответа <c>GET /repos/{owner}/{repo}/releases</c>. Черновики, пред-релизы,
    /// выпуски сайта и сервера (<c>clinic-v*</c>) и выпуски без APK пропускаются. Ничего не нашлось — null.
    /// </summary>
    public static SmsAgentRelease? PickLatest(string releasesJson)
    {
        using var doc = JsonDocument.Parse(releasesJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        SmsAgentRelease? best = null;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (Bool(r, "draft") || Bool(r, "prerelease"))
                continue;
            var tag = Str(r, "tag_name");
            if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ParseVersion(tag[TagPrefix.Length..]) is not { } version)
                continue;
            if (best is not null && version <= best.Version)
                continue;
            if (!r.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var a in assets.EnumerateArray())
            {
                var name = Str(a, "name");
                var url = Str(a, "browser_download_url");
                if (name is null || url is null || !name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                    continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                DateTime? published = r.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
                    && p.TryGetDateTime(out var d) ? d.ToUniversalTime() : null;
                best = new SmsAgentRelease(version, tag, name, url, size, published);
                break;
            }
        }
        return best;
    }

    /// <summary>Строго «число.число.число», как требует workflow: «0.1.0» — да, «0.1.0-test» и «1.2» — нет.</summary>
    public static Version? ParseVersion(string text)
    {
        var parts = text.Split('.');
        if (parts.Length != 3 || parts.Any(x => x.Length == 0 || !x.All(char.IsAsciiDigit)))
            return null;
        return Version.TryParse(text, out var v) ? v : null;
    }

    /// <summary>
    /// Имя файла, под которым APK хранится на сайте: только буквы, цифры, точка, дефис и подчёркивание,
    /// чтобы имя из ответа GitHub не могло увести файл в другую папку.
    /// </summary>
    public string SafeFileName()
    {
        var name = new string(AssetName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());
        name = name.TrimStart('.');
        return name.Length is > 4 and <= 120 ? name : $"ClinicHub-SmsAgent-{VersionText}.apk";
    }

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
