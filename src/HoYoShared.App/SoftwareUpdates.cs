using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace HoYoShared.App;

internal static class SoftwareUpdates
{
    internal const string ReleasePage = "https://github.com/freebird04551/hoyo-shared/releases/latest";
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
        using var response = await client.GetAsync("https://api.github.com/repos/freebird04551/hoyo-shared/releases/latest", token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new IOException("GitHub 请求暂时受限，请稍后再检查软件更新。");
        response.EnsureSuccessStatusCode();
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                || !data.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False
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
