using System.Net;
using System.Text;
using System.Text.Json;

namespace SnapLink;

internal sealed class TranslationException(string message, bool retryable = false) : Exception(message)
{
    public bool Retryable { get; } = retryable;
}

internal static class TranslationClient
{
    // 对接 https://www.srzxkj.com/bdfy/ 的翻译接口：POST api.php {query, sourceLang, targetLang}
    private static readonly Uri Endpoint = new("https://www.srzxkj.com/bdfy/api.php");
    private const int ChunkLimit = 500;
    private const int MaxAttempts = 3;
    private const int MaxParallel = 3;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(18);

    internal static readonly (string Name, string Code)[] TargetLanguages =
    [
        ("中文(简体)", "zh"),
        ("英文", "en"),
        ("中文(繁体)", "cht"),
        ("日文", "jp"),
        ("韩文", "kor"),
        ("俄文", "ru"),
        ("泰文", "th"),
        ("中文(粤语)", "yue"),
        ("中文(文言文)", "wyw")
    ];

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static string GuessTargetLanguage(string text)
    {
        int cjk = 0, letters = 0;
        foreach (char c in text)
        {
            if (c is >= '\u4e00' and <= '\u9fff') cjk++;
            else if (char.IsLetter(c)) letters++;
        }
        return cjk > letters ? "en" : "zh";
    }

    internal static async Task<string> TranslateAsync(string text, string targetLang, CancellationToken token,
        Action<int, int>? progress = null)
    {
        var chunks = SplitIntoChunks(text).ToList();
        var results = new string[chunks.Count];
        int done = 0;
        using var gate = new SemaphoreSlim(MaxParallel);
        var tasks = chunks.Select(async (chunk, index) =>
        {
            if (string.IsNullOrWhiteSpace(chunk))
            {
                results[index] = "";
                return;
            }
            await gate.WaitAsync(token);
            try
            {
                results[index] = await TranslateChunkAsync(chunk.TrimEnd('\r', '\n'), targetLang, token);
            }
            finally { gate.Release(); }
            progress?.Invoke(Interlocked.Increment(ref done), chunks.Count);
        }).ToArray();
        await Task.WhenAll(tasks);
        return string.Join(Environment.NewLine, results).Trim();
    }

    private static IEnumerable<string> SplitIntoChunks(string text)
    {
        var current = new StringBuilder();
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (current.Length > 0 && current.Length + line.Length + 1 > ChunkLimit)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (line.Length > ChunkLimit)
            {
                for (int i = 0; i < line.Length; i += ChunkLimit)
                    yield return line.Substring(i, Math.Min(ChunkLimit, line.Length - i));
                continue;
            }
            if (current.Length > 0) current.Append('\n');
            current.Append(line);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static async Task<string> TranslateChunkAsync(string text, string targetLang, CancellationToken token)
    {
        // 接口偶尔会卡住十几秒：每次尝试单独限时，超时或异常自动重试
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await TranslateOnceAsync(text, targetLang, token);
            }
            catch (TranslationException error) when (error.Retryable && attempt < MaxAttempts && !token.IsCancellationRequested)
            {
                await Task.Delay(400 * attempt, token);
            }
        }
    }

    private static async Task<string> TranslateOnceAsync(string text, string targetLang, CancellationToken token)
    {
        string body = JsonSerializer.Serialize(new { query = text, sourceLang = "auto", targetLang });
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        attemptCts.CancelAfter(AttemptTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(body, new UTF8Encoding(false), "application/json")
            };
            using var response = await Http.SendAsync(request, attemptCts.Token);
            string json = await response.Content.ReadAsStringAsync(attemptCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                throw new TranslationException(error.GetString() ?? "翻译失败。", retryable: false);
            if (!response.IsSuccessStatusCode)
                throw new TranslationException($"翻译请求失败（HTTP {(int)response.StatusCode}）。",
                    retryable: (int)response.StatusCode >= 500);
            if (root.TryGetProperty("translations", out var result) && result.ValueKind == JsonValueKind.String)
                return result.GetString() ?? "";
            throw new TranslationException("翻译接口返回的数据格式不正确。", retryable: true);
        }
        catch (JsonException)
        {
            throw new TranslationException("翻译接口返回的数据格式不正确。", retryable: true);
        }
        catch (HttpRequestException)
        {
            throw new TranslationException("无法连接翻译服务，请检查网络后重试。", retryable: true);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TranslationException("翻译超时：翻译服务响应太慢，请稍后重试。", retryable: true);
        }
    }
}
