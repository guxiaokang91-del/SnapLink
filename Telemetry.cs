using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal static class UsageTelemetry
{
    private static string DeviceIdPath => Path.Combine(KeySettings.DirectoryPath, "device-id.txt");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(6),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    private static string GetOrCreateDeviceId()
    {
        try
        {
            if (File.Exists(DeviceIdPath))
            {
                string existing = File.ReadAllText(DeviceIdPath, Encoding.UTF8).Trim();
                if (Guid.TryParseExact(existing, "N", out _))
                    return existing.ToLowerInvariant();
            }
            string id = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(KeySettings.DirectoryPath);
            string temp = DeviceIdPath + ".tmp";
            File.WriteAllText(temp, id, Encoding.UTF8);
            File.Move(temp, DeviceIdPath, overwrite: true);
            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Guid.NewGuid().ToString("N");
        }
    }

    private static string GetOsTag()
    {
        var ver = Environment.OSVersion.Version;
        if (ver.Major >= 10 && ver.Build >= 22000) return "Win11";
        if (ver.Major >= 10) return "Win10";
        return "Win";
    }

    internal static async Task ReportAsync(CancellationToken token)
    {
        try
        {
            var channels = await UpdateFeed.ResolveChannelsAsync(token);
            var endpoint = new Uri(channels.ServerFeed, "stats.php");
            string version = Application.ProductVersion.Split('+')[0].Split('-')[0];
            string payload = JsonSerializer.Serialize(new
            {
                id = GetOrCreateDeviceId(),
                ver = version,
                os = GetOsTag()
            });

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, new UTF8Encoding(false), "application/json")
            };
            request.Headers.TryAddWithoutValidation("User-Agent", "SnapLink/1.1");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceWarning("SnapLink telemetry skipped: {0}", ex.GetType().Name);
        }
    }
}
