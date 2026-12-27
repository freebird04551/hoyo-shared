using System.Net;
using System.Net.Http;
using System.Reflection;

namespace HoYoShared.App;

internal static class SoftwareUpdates
{
    const string Repository = "freebird04551/hoyo-shared";
    internal const string ProjectPage = "https://github.com/" + Repository;
    internal const string ReleasePage = ProjectPage + "/releases/latest";
    const string InvalidMetadata = "无法读取软件版本信息，请稍后重试。";
    internal static readonly string CurrentVersion = typeof(SoftwareUpdates).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static bool IsNewer(Version latest, string installed)
    {
        var parts = installed.Split('-', 2);
        var current = Version.Parse(parts[0]);
        return latest > current || latest == current && parts.Length == 2;
    }

    public static async Task<Version> Check(CancellationToken token, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("HoYoShared/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2026-03-10");
        using var response = await client.GetAsync($"https://api.github.com/repos/{Repository}/releases/latest", token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new IOException("GitHub 请求暂时受限，请稍后再检查软件更新。");
        response.EnsureSuccessStatusCode();
        try
        {
            var data = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            bool IsFalse(string key) => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.False;
            if (data.ValueKind != JsonValueKind.Object || !IsFalse("draft") || !IsFalse("prerelease")
                || !data.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
                throw new IOException(InvalidMetadata);
            string number = tag.GetString()!;
            if (number.StartsWith('v')) number = number[1..];
            if (!Version.TryParse(number, out var version) || version.Build < 0 || version.Revision >= 0 || number != version.ToString(3))
                throw new IOException(InvalidMetadata);
            return version;
        }
        catch (JsonException error) { throw new IOException(InvalidMetadata, error); }
    }
}
