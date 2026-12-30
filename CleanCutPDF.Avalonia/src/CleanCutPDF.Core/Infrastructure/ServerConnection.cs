using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CleanCutPDF.Core.Infrastructure;

/// <summary>A failed call, with a message that can be shown as it is.</summary>
public sealed class ServerException(string message, int? status = null, string? code = null) : Exception(message)
{
    /// <summary>The server's own name for the problem; null when the answer came from something in between.</summary>
    public string? Code { get; } = code;

    /// <summary>
    /// The server is off, unreachable, or busy, so the same thing can work later. An answer without
    /// a code is not from our server: it is what a tunnel says while the server behind it is off.
    /// </summary>
    public bool TryLater => Code is null || Status is null or 429 or >= 500;

    /// <summary>The HTTP status, or null when the server was not reached at all.</summary>
    public int? Status { get; } = status;
}

/// <summary>
/// Calls to the CleanCutPDF server (license requests and feedback). The app holds no password or
/// token for it: it can only hand things in and ask about what it handed in itself.
/// </summary>
public sealed class ServerConnection(HttpClient http, Uri? address)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>False until the server's address is set (CleanCutServerUrl in Directory.Build.props).</summary>
    public bool IsConfigured => address is not null;

    /// <summary>"Are you there?" The server runs on a computer that is not always on.</summary>
    public async Task<bool> IsOnlineAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RemoteEndpoints.RequestTimeout);
        try
        {
            return (await SendAsync<Hello>(HttpMethod.Get, "api/alive", cancellationToken: timeout.Token))?.Online == true;
        }
        catch (Exception error) when (error is ServerException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed record Hello(bool Online);

    public async Task<T?> SendAsync<T>(HttpMethod method, string path, HttpContent? content = null, string? secret = null,
        CancellationToken cancellationToken = default)
    {
        if (address is null)
        {
            throw new ServerException("This version of CleanCutPDF is not connected to a server yet.");
        }

        using var request = new HttpRequestMessage(method, new Uri(address, path)) { Content = content };
        if (secret is not null)
        {
            request.Headers.Add("X-Request-Secret", secret);
        }

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return response.StatusCode == System.Net.HttpStatusCode.NoContent ? default
                    : await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            }

            var (code, message) = await ReadErrorAsync(response, cancellationToken);
            throw new ServerException(message, (int)response.StatusCode, code);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                      || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ServerException("The CleanCutPDF server could not be reached. Check your internet connection and try again.");
        }
    }

    public static HttpContent Json(object value) => JsonContent.Create(value, options: JsonOptions);

    private static async Task<(string? Code, string Message)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 and < 500 } message
                && body.TryGetProperty("code", out var code) && code.GetString() is { Length: > 0 } name)
            {
                return (name, message);
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NotSupportedException)
        {
            // Not from our server (a proxy's error page, for example).
        }

        return (null, $"The CleanCutPDF server is not online right now ({(int)response.StatusCode}).");
    }
}
