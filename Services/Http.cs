using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace KVANTLauncher.Services;

/// <summary>
/// Один общий HttpClient на всё приложение вместо `new HttpClient()` на каждый запрос
/// (создание клиента на каждый вызов исчерпывает пул сокетов и лишний раз дёргает DNS).
///
/// Таймаут и User-Agent задаются ПО ЗАПРОСУ: у бывших клиентов они были разными
/// (3 с для Ely.by, 15 с для API модов, 5–10 мин для загрузок), а менять
/// свойства общего клиента параллельно нельзя.
/// </summary>
public static class Http
{
    // Общий клиент без собственного таймаута — он задаётся на каждый запрос (см. SendAsync).
    private static readonly HttpClient _client = new HttpClient
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    /// <summary>Общий клиент. НЕ вызывать Dispose; заголовки/таймауты — только на уровне запроса.</summary>
    public static HttpClient Client => _client;

    public static async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string url,
        HttpContent? content = null,
        string? userAgent = null,
        TimeSpan? timeout = null,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        if (!string.IsNullOrEmpty(userAgent))
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        // CTS намеренно НЕ dispose-ится: при ResponseHeadersRead тело ответа читается уже
        // после SendAsync, и таймаут должен прерывать и его (как делал client.Timeout).
        // Живёт CTS максимум до срабатывания таймаута — для лаунчера это единицы штук.
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(100)); // 100 с = прежний дефолт HttpClient

        return await _client.SendAsync(request, completion, timeoutCts.Token).ConfigureAwait(false);
    }

    public static Task<HttpResponseMessage> GetAsync(
        string url,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        string? userAgent = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, url, null, userAgent, timeout, completion, ct);

    public static async Task<string> GetStringAsync(
        string url,
        string? userAgent = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, url, null, userAgent, timeout, ct: ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // как у прежнего HttpClient.GetStringAsync
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> GetByteArrayAsync(
        string url,
        string? userAgent = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, url, null, userAgent, timeout, ct: ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // как у прежнего HttpClient.GetByteArrayAsync
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Возвращает response — вызывающий сам dispose-ит его (using).</summary>
    public static Task<HttpResponseMessage> PostAsync(
        string url,
        HttpContent content,
        string? userAgent = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, url, content, userAgent, timeout, ct: ct);
}
