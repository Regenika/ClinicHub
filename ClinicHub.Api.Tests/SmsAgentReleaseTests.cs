using ClinicHub.Core;

namespace ClinicHub.Api.Tests;

/// <summary>Какой APK сайт берёт с GitHub для скачивания на телефоны: самый новый выпуск smsagent-v*, с файлом .apk.</summary>
public class SmsAgentReleaseTests
{
    private static string Release(string tag, string asset = "app.apk", bool draft = false, bool prerelease = false, long size = 100) =>
        $$"""
        {"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
         "published_at":"2026-12-08T10:00:00Z",
         "assets":[{"name":"{{asset}}","size":{{size}},"browser_download_url":"https://github.com/Regenika/ClinicHub/releases/download/{{tag}}/{{asset}}"}]}
        """;

    private static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    [Fact]
    public void PicksNewestSmsAgentVersionNotNewestInList()
    {
        var json = List(
            Release("clinic-v2026.12.04", "update.zip"),
            Release("smsagent-v0.2.0", "ClinicHub-SmsAgent-0.2.0.apk", size: 31_000_000),
            Release("smsagent-v0.10.0", "ClinicHub-SmsAgent-0.10.0.apk"),
            Release("smsagent-v0.9.1", "ClinicHub-SmsAgent-0.9.1.apk"));

        var r = SmsAgentRelease.PickLatest(json);

        Assert.NotNull(r);
        Assert.Equal("0.10.0", r.VersionText);
        Assert.Equal("ClinicHub-SmsAgent-0.10.0.apk", r.AssetName);
        Assert.StartsWith("https://github.com/", r.DownloadUrl);
        Assert.Equal(new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc), r.PublishedAt);
    }

    [Fact]
    public void SkipsDraftsPrereleasesTestBuildsAndReleasesWithoutApk()
    {
        var json = List(
            Release("smsagent-v0.3.0", draft: true),
            Release("smsagent-v0.2.0", prerelease: true),
            Release("smsagent-v0.1.5", "notes.txt"),
            Release("smsagent-v0.0.7-test"),
            Release("smsagent-v0.1.0", "ClinicHub-SmsAgent-0.1.0.apk"));

        Assert.Equal("0.1.0", SmsAgentRelease.PickLatest(json)?.VersionText);
    }

    [Fact]
    public void NothingWhenNoSmsAgentReleases()
    {
        Assert.Null(SmsAgentRelease.PickLatest("[]"));
        Assert.Null(SmsAgentRelease.PickLatest(List(Release("clinic-v2026.12.04", "update.zip"))));
        Assert.Null(SmsAgentRelease.PickLatest("""{"message":"API rate limit exceeded"}"""));
    }

    [Fact]
    public void FileNameCannotEscapeFolder()
    {
        var r = SmsAgentRelease.PickLatest(List(Release("smsagent-v1.0.0", "..%2F..%2Fevil.apk")))!;
        var name = r.SafeFileName();
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("\\", name);
        Assert.False(name.StartsWith('.'));
        Assert.EndsWith(".apk", name);
    }
}
