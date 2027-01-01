using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public sealed record HostRegistration(
    string HostId,
    string HostToken,
    string PairingCode,
    DateTimeOffset PairingExpiresAt);

public sealed record HostPairingCode(
    string PairingCode,
    DateTimeOffset PairingExpiresAt);

public sealed record HostMcpCapability(
    string Token,
    DateTimeOffset ExpiresAt);

public sealed record HostCommand(
    string Id,
    string Kind,
    string? Instruction,
    string? SessionId = null);

public sealed record PairedDeviceStatus(
    string DeviceId,
    string DeviceName,
    string Platform,
    bool Online,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastSeenAt);

public sealed record RelayHostStatus(
    IReadOnlyList<PairedDeviceStatus> MobileDevices);

public sealed record HostQuestionChoice(string Id, string Label);

public sealed record HostQuestionResponse(
    string RequestId,
    DateTimeOffset ExpiresAt);

public sealed record HostQuestionStatus(
    string Status,
    string? Text,
    string? ChoiceId);

public sealed record TaskProgressResponse(
    bool Updated,
    bool CancelRequested);

public sealed class RelayHostClient : IDisposable
{
    private const int MaxScreenshotBytes = 25 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;

    public RelayHostClient(string relayUrl, string hostToken)
    {
        if (string.IsNullOrWhiteSpace(hostToken))
        {
            throw new ArgumentException("Host token cannot be blank.", nameof(hostToken));
        }

        var normalizedUrl = NormalizeRelayUrl(relayUrl);
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri($"{normalizedUrl}/", UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(60)
        };
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", hostToken);
    }

    public static async Task<HostRegistration> RegisterAsync(
        string relayUrl,
        CancellationToken cancellationToken)
    {
        using var client = CreateUnauthenticatedClient(relayUrl);
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(
            "v1/host/register",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<HostRegistration>(response, cancellationToken);
    }

    public async Task<HostPairingCode> CreatePairingCodeAsync(
        CancellationToken cancellationToken)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            "v1/host/pairing",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<HostPairingCode>(response, cancellationToken);
    }

    public async Task<HostMcpCapability> CreateMcpCapabilityAsync(
        string? commandId,
        CancellationToken cancellationToken)
    {
        if (commandId is not null && !Guid.TryParseExact(commandId, "D", out _))
        {
            throw new ArgumentException("Command ID must be a UUID.", nameof(commandId));
        }

        var payload = commandId is null
            ? "{}"
            : JsonSerializer.Serialize(new { commandId }, JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            "v1/host/mcp-capability",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<HostMcpCapability>(response, cancellationToken);
    }

    public async Task<HostCommand?> GetNextCommandAsync(
        CancellationToken cancellationToken,
        bool screenshotsOnly = false)
    {
        var path = screenshotsOnly
            ? "v1/host/commands/next?screenshotOnly=true"
            : "v1/host/commands/next";
        using var response = await _httpClient.GetAsync(
            path,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        var responseBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        using var document = JsonDocument.Parse(responseBytes);
        if (!document.RootElement.TryGetProperty("command", out var commandElement))
        {
            throw new InvalidDataException("Relay response is missing the command field.");
        }
        if (commandElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var command = commandElement.Deserialize<HostCommand>(JsonOptions);
        if (command is null ||
            string.IsNullOrWhiteSpace(command.Id) ||
            string.IsNullOrWhiteSpace(command.Kind))
        {
            throw new InvalidDataException("Relay returned an invalid host command.");
        }

        return command;
    }

    public async Task<RelayHostStatus> GetHostStatusAsync(
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            "v1/host/status",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<RelayHostStatus>(response, cancellationToken);
    }

    public async Task UnpairMobileDeviceAsync(
        string deviceId,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.DeleteAsync(
            $"v1/host/mobile-devices/{Uri.EscapeDataString(deviceId)}",
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task SubmitCommandResultAsync(
        string commandId,
        string status,
        string summary,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(
            new { status, summary },
            JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            $"v1/host/commands/{Uri.EscapeDataString(commandId)}/result",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<TaskProgressResponse> UpdateTaskProgressAsync(
        string commandId,
        string phase,
        string message,
        string output,
        IReadOnlyList<string> actions,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(
            new { phase, message, output, actions },
            JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            $"v1/host/commands/{Uri.EscapeDataString(commandId)}/progress",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<TaskProgressResponse>(response, cancellationToken);
    }

    public async Task<HostQuestionResponse> CreateQuestionAsync(
        string title,
        string question,
        IReadOnlyList<HostQuestionChoice> choices,
        bool allowsFreeText,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        if (timeoutSeconds is < 30 or > 1800)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeoutSeconds),
                "Mobile question timeouts must be between 30 and 1800 seconds.");
        }

        var payload = JsonSerializer.Serialize(
            new { title, question, choices, allowsFreeText, timeoutSeconds },
            JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            "v1/host/requests",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<HostQuestionResponse>(response, cancellationToken);
    }

    public async Task<HostQuestionStatus> GetQuestionStatusAsync(
        string requestId,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(
            $"v1/host/requests/{Uri.EscapeDataString(requestId)}",
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadJsonAsync<HostQuestionStatus>(response, cancellationToken);
    }

    public async Task CancelQuestionAsync(
        string requestId,
        CancellationToken cancellationToken)
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            $"v1/host/requests/{Uri.EscapeDataString(requestId)}/cancel",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task SendEventAsync(
        string kind,
        string title,
        string summary,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(
            new { kind, title, summary },
            JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(
            "v1/host/events",
            content,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task UploadScreenshotAsync(
        string? commandId,
        byte[] png,
        CancellationToken cancellationToken)
    {
        if (png.Length == 0 || png.Length > MaxScreenshotBytes)
        {
            throw new InvalidDataException("Screenshot is empty or exceeds the supported size.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/host/screenshots");
        if (commandId is not null)
        {
            request.Headers.Add("x-command-id", commandId);
        }
        request.Content = new ByteArrayContent(png);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await ReadJsonAsync<ScreenshotUploadResponse>(response, cancellationToken);
    }

    public static string NormalizeRelayUrl(string relayUrl)
    {
        if (!Uri.TryCreate(relayUrl?.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException(
                "Relay URL must use HTTPS and cannot include credentials, a query, or a fragment.",
                nameof(relayUrl));
        }

        return uri.ToString().TrimEnd('/');
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private static HttpClient CreateUnauthenticatedClient(string relayUrl)
    {
        var normalizedUrl = NormalizeRelayUrl(relayUrl);
        return new HttpClient
        {
            BaseAddress = new Uri($"{normalizedUrl}/", UriKind.Absolute),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    private static async Task<T> ReadJsonAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var responseBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(responseBytes, JsonOptions)
                ?? throw new InvalidDataException("Relay returned an empty response.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Relay returned invalid JSON.", exception);
        }
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        var detail = "The relay rejected the request.";
        if (!string.IsNullOrWhiteSpace(responseText))
        {
            try
            {
                using var document = JsonDocument.Parse(responseText);
                if (document.RootElement.TryGetProperty("message", out var message) &&
                    message.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(message.GetString()))
                {
                    detail = message.GetString()!;
                }
            }
            catch (JsonException)
            {
                detail = "The relay returned an HTTP error.";
            }
        }

        throw new HttpRequestException(
            $"Relay returned HTTP {(int)response.StatusCode}: {detail}",
            inner: null,
            response.StatusCode);
    }

    private sealed record ScreenshotUploadResponse(string ScreenshotId);
}
