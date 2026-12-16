using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zyron.Print.Configuration;
using Zyron.Print.Infrastructure;
using Zyron.Print.Models;

namespace Zyron.Print.Services;

public sealed class SupabaseDeviceClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    private readonly SettingsStore _settings;
    private readonly CredentialStore _credentials;
    private readonly FileLogger _logger;
    private readonly HttpClient _http;

    public SupabaseDeviceClient(SettingsStore settings, CredentialStore credentials, FileLogger logger, HttpClient? http = null)
    {
        _settings = settings;
        _credentials = credentials;
        _logger = logger;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    }

    public bool IsConfigured
    {
        get
        {
            var settings = _settings.Current;
            return Uri.TryCreate(settings.SupabaseUrl, UriKind.Absolute, out _) &&
                   !string.IsNullOrWhiteSpace(settings.SupabaseAnonKey);
        }
    }

    public async Task<PairingResult> PairAsync(string code, string deviceName, CancellationToken cancellationToken)
    {
        var settings = RequireSettings();
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{settings.SupabaseUrl.TrimEnd('/')}/functions/v1/zyron-print-pair");
        request.Headers.Add("apikey", settings.SupabaseAnonKey);
        request.Content = JsonContent.Create(new
        {
            code = NormalizePairingCode(code),
            device_name = deviceName,
            platform = "windows",
            app_version = Application.ProductVersion
        });
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ReadError(body, "O código não pôde ser pareado."));
        var result = JsonSerializer.Deserialize<PairingResponse>(body, JsonOptions)
                     ?? throw new InvalidOperationException("Resposta de pareamento inválida.");
        return new PairingResult(
            result.DeviceId,
            result.RestaurantId,
            result.RestaurantName,
            result.AccessToken,
            result.RefreshToken,
            result.ExpiresIn);
    }

    public async Task<PrintJob?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        using var response = await CallRpcAsync("claim_print_job", new { }, cancellationToken);
        if (response.RootElement.ValueKind == JsonValueKind.Array)
        {
            var first = response.RootElement.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Undefined) return null;
            return ParseJob(first);
        }
        if (response.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return ParseJob(response.RootElement);
    }

    public async Task CompleteAsync(Guid jobId, CancellationToken cancellationToken)
    {
        using var response = await CallRpcAsync("complete_print_job", new { p_job_id = jobId }, cancellationToken);
    }

    public async Task FailAsync(Guid jobId, string error, int retrySeconds, CancellationToken cancellationToken)
    {
        using var response = await CallRpcAsync("fail_print_job", new
        {
            p_job_id = jobId,
            p_error = Limit(error, 500),
            p_retry_seconds = retrySeconds
        }, cancellationToken);
    }

    public async Task<bool> HeartbeatAsync(string printerName, string status, CancellationToken cancellationToken)
    {
        using var response = await CallRpcAsync("heartbeat_print_device", new
        {
            p_printer_name = printerName,
            p_status = status,
            p_app_version = Application.ProductVersion
        }, cancellationToken);
        return response.RootElement.ValueKind == JsonValueKind.Object
            && response.RootElement.TryGetProperty("store_open", out var storeOpen)
            && storeOpen.ValueKind == JsonValueKind.True;
    }

    private async Task<JsonDocument> CallRpcAsync(string function, object payload, CancellationToken cancellationToken)
    {
        var settings = RequireSettings();
        var credential = _credentials.Load() ?? throw new InvalidOperationException("Este computador ainda não está pareado.");
        if (credential.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(1))
            credential = await RefreshSessionAsync(settings, credential, cancellationToken);

        var (response, body) = await SendRpcAsync(settings, credential.AccessToken, function, payload, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && !string.IsNullOrWhiteSpace(credential.RefreshToken))
        {
            response.Dispose();
            credential = await RefreshSessionAsync(settings, credential, cancellationToken);
            (response, body) = await SendRpcAsync(settings, credential.AccessToken, function, payload, cancellationToken);
        }
        using (response)
        {
        if (!response.IsSuccessStatusCode)
        {
            var message = ReadError(body, $"Falha ao chamar {function}.");
            _logger.Warning(message);
            throw new InvalidOperationException(message);
        }
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
        }
    }

    private async Task<(HttpResponseMessage Response, string Body)> SendRpcAsync(
        AppSettings settings, string accessToken, string function, object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{settings.SupabaseUrl.TrimEnd('/')}/functions/v1/zyron-print-pair");
        request.Headers.Add("apikey", settings.SupabaseAnonKey);
        request.Content = JsonContent.Create(new { action = function, token = accessToken, payload });
        var response = await _http.SendAsync(request, cancellationToken);
        return (response, await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private async Task<DeviceCredential> RefreshSessionAsync(
        AppSettings settings, DeviceCredential credential, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credential.RefreshToken))
            throw new InvalidOperationException("A sessão do computador expirou. Faça o pareamento novamente.");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{settings.SupabaseUrl.TrimEnd('/')}/auth/v1/token?grant_type=refresh_token");
        request.Headers.Add("apikey", settings.SupabaseAnonKey);
        request.Content = JsonContent.Create(new { refresh_token = credential.RefreshToken });
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ReadError(body, "A sessão expirou. Faça o pareamento novamente."));
        var refreshed = JsonSerializer.Deserialize<RefreshResponse>(body, JsonOptions)
                        ?? throw new InvalidOperationException("Resposta de renovação inválida.");
        cancellationToken.ThrowIfCancellationRequested();
        if (_credentials.Load()?.Pairing != credential.Pairing)
            throw new InvalidOperationException("Pareamento alterado durante a renovação da sessão.");
        credential.AccessToken = refreshed.AccessToken;
        credential.RefreshToken = string.IsNullOrWhiteSpace(refreshed.RefreshToken)
            ? credential.RefreshToken
            : refreshed.RefreshToken;
        credential.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, refreshed.ExpiresIn));
        _credentials.Save(credential);
        return credential;
    }

    private AppSettings RequireSettings()
    {
        var settings = _settings.Current;
        if (!IsConfigured)
            throw new InvalidOperationException("Informe a URL e a chave pública (anon) do Supabase.");
        return settings;
    }

    private static PrintJob ParseJob(JsonElement element)
    {
        var payload = element.TryGetProperty("receipt_payload", out var receipt)
            ? receipt.Clone()
            : JsonDocument.Parse("{}").RootElement.Clone();
        return new PrintJob
        {
            Id = element.GetProperty("id").GetGuid(),
            RestaurantId = element.GetProperty("restaurant_id").GetGuid(),
            PaperWidth = element.TryGetProperty("paper_width", out var width) ? width.GetInt32() : 58,
            Copies = element.TryGetProperty("copies", out var copies) ? copies.GetInt32() : 1,
            Cut = !element.TryGetProperty("cut", out var cut) || cut.GetBoolean(),
            IsReprint = element.TryGetProperty("is_reprint", out var reprint) && reprint.GetBoolean(),
            ReceiptPayload = payload
        };
    }

    public static string NormalizePairingCode(string code) =>
        new(code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];

    private static string ReadError(string body, string fallback)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("message", out var message)) return message.GetString() ?? fallback;
            if (json.RootElement.TryGetProperty("error", out var error)) return error.GetString() ?? fallback;
        }
        catch
        {
            // A resposta pode não ser JSON.
        }
        return fallback;
    }

    private sealed class PairingResponse
    {
        [JsonPropertyName("device_id")] public Guid DeviceId { get; set; }
        [JsonPropertyName("restaurant_id")] public Guid RestaurantId { get; set; }
        [JsonPropertyName("restaurant_name")] public string RestaurantName { get; set; } = "";
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; } = 3600;
    }

    private sealed class RefreshResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; } = 3600;
    }
}
