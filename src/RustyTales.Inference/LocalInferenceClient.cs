using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RustyTales.Inference;

public sealed class ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

public sealed class ChatTemplateKwargs
{
    [JsonPropertyName("enable_thinking")]
    public bool EnableThinking { get; set; }
}

public sealed class ChatCompletionRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<ChatMessage> Messages { get; set; } = [];

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; }

    [JsonPropertyName("max_tokens")]
    public int MaxTokens { get; set; } = 64;

    [JsonPropertyName("logprobs")]
    public bool Logprobs { get; set; } = true;

    [JsonPropertyName("top_logprobs")]
    public int? TopLogprobs { get; set; } = 5;

    [JsonPropertyName("chat_template_kwargs")]
    public ChatTemplateKwargs? ChatTemplateKwargs { get; set; } = new() { EnableThinking = false };

    [JsonPropertyName("stop")]
    public List<string>? Stop { get; set; }
}

public sealed class ChatCompletionResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("choices")]
    public List<ChatChoice>? Choices { get; set; }
}

public sealed class ChatChoice
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("message")]
    public ChatMessage? Message { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }

    [JsonPropertyName("logprobs")]
    public ChatChoiceLogprobs? Logprobs { get; set; }
}

public sealed class ChatChoiceLogprobs
{
    [JsonPropertyName("content")]
    public List<TokenLogprob>? Content { get; set; }
}

public sealed class TokenLogprob
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("logprob")]
    public double Logprob { get; set; }

    [JsonPropertyName("top_logprobs")]
    public List<TopLogprobEntry>? TopLogprobs { get; set; }
}

public sealed class TopLogprobEntry
{
    [JsonPropertyName("token")]
    public string? Token { get; set; }

    [JsonPropertyName("logprob")]
    public double Logprob { get; set; }
}

public sealed class ModelsListResponse
{
    [JsonPropertyName("data")]
    public List<ModelInfo>? Data { get; set; }
}

public sealed class ModelInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

/// <summary>Result of probing <c>GET /v1/models</c> on a local or remote OpenAI-compatible inference server.</summary>
public sealed record InferenceHealth(
    bool Healthy,
    string BaseUrl,
    IReadOnlyList<string> Models,
    long LatencyMs,
    string? Error = null);

/// <summary>Result of one deterministic <c>POST /v1/chat/completions</c> specialist request.</summary>
public sealed record InferenceCompletion(
    bool Ok,
    string Text,
    double Confidence,
    double? MeanLogprob,
    IReadOnlyList<TokenLogprob> Tokens,
    long LatencyMs,
    string? Error = null);

/// <summary>
/// Thin, NativeAOT-clean OpenAI-compatible HTTP client shared by <see cref="HelpersMode.Remote"/>
/// and <see cref="HelpersMode.Bundled"/> modes. Never throws on offline/network/server failures.
/// </summary>
public sealed class LocalInferenceClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _v1BaseUrl;

    public LocalInferenceClient(
        string baseUrl,
        string? apiKey = null,
        TimeSpan? timeout = null,
        HttpMessageHandler? handler = null)
    {
        _v1BaseUrl = NormalizeV1BaseUrl(baseUrl);
        _http = handler is not null
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient();
        _ownsHttp = true;
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(4);

        string? resolvedKey = ResolveApiKey(apiKey);
        if (!string.IsNullOrWhiteSpace(resolvedKey))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", resolvedKey);
        }
    }

    public string BaseUrl => _v1BaseUrl;

    public static string NormalizeV1BaseUrl(string raw)
    {
        string trimmed = (raw ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return "http://127.0.0.1:8080/v1";
        }

        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/v1";
    }

    public static string? ResolveApiKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        if (trimmed.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            string varName = trimmed[4..].Trim();
            return string.IsNullOrEmpty(varName) ? null : Environment.GetEnvironmentVariable(varName);
        }

        return trimmed;
    }

    public async Task<InferenceHealth> CheckHealthAsync(CancellationToken ct = default)
    {
        Stopwatch sw = Stopwatch.StartNew();
        string url = $"{_v1BaseUrl}/models";
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            sw.Stop();
            if (!response.IsSuccessStatusCode)
            {
                return new InferenceHealth(
                    Healthy: false,
                    BaseUrl: _v1BaseUrl,
                    Models: [],
                    LatencyMs: sw.ElapsedMilliseconds,
                    Error: $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ModelsListResponse? parsed = JsonSerializer.Deserialize(body, InferenceJsonContext.Default.ModelsListResponse);
            List<string> models = [];
            if (parsed?.Data is not null)
            {
                foreach (ModelInfo entry in parsed.Data)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Id))
                    {
                        models.Add(entry.Id);
                    }
                }
            }

            return new InferenceHealth(
                Healthy: true,
                BaseUrl: _v1BaseUrl,
                Models: models,
                LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            sw.Stop();
            return new InferenceHealth(
                Healthy: false,
                BaseUrl: _v1BaseUrl,
                Models: [],
                LatencyMs: sw.ElapsedMilliseconds,
                Error: ex.Message);
        }
    }

    public async Task<InferenceCompletion> CompleteAsync(
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens = 64,
        IReadOnlyList<string>? stop = null,
        CancellationToken ct = default)
    {
        Stopwatch sw = Stopwatch.StartNew();
        string url = $"{_v1BaseUrl}/chat/completions";
        ChatCompletionRequest request = new()
        {
            Model = model,
            Temperature = 0.0,
            MaxTokens = Math.Max(1, maxTokens),
            Logprobs = true,
            TopLogprobs = 5,
            ChatTemplateKwargs = new ChatTemplateKwargs { EnableThinking = false },
            Stop = stop is { Count: > 0 } ? [.. stop] : null,
            Messages =
            [
                new ChatMessage { Role = "system", Content = systemPrompt },
                new ChatMessage { Role = "user", Content = userPrompt },
            ],
        };

        try
        {
            string payload = JsonSerializer.Serialize(request, InferenceJsonContext.Default.ChatCompletionRequest);
            using StringContent content = new(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
            sw.Stop();

            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string snippet = body.Length > 200 ? body[..200] : body;
                return new InferenceCompletion(
                    Ok: false,
                    Text: "",
                    Confidence: 0.0,
                    MeanLogprob: null,
                    Tokens: [],
                    LatencyMs: sw.ElapsedMilliseconds,
                    Error: $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {snippet}".Trim());
            }

            ChatCompletionResponse? parsed = JsonSerializer.Deserialize(body, InferenceJsonContext.Default.ChatCompletionResponse);
            ChatChoice? choice = parsed?.Choices is { Count: > 0 } ? parsed.Choices[0] : null;
            if (choice?.Message is null)
            {
                return new InferenceCompletion(
                    Ok: false,
                    Text: "",
                    Confidence: 0.0,
                    MeanLogprob: null,
                    Tokens: [],
                    LatencyMs: sw.ElapsedMilliseconds,
                    Error: "Inference server returned no choices.");
            }

            string text = (choice.Message.Content ?? "").Trim();
            IReadOnlyList<TokenLogprob> tokens = choice.Logprobs?.Content ?? [];
            (double confidence, double? meanLogprob) = ComputeConfidence(tokens);

            return new InferenceCompletion(
                Ok: true,
                Text: text,
                Confidence: confidence,
                MeanLogprob: meanLogprob,
                Tokens: tokens,
                LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            sw.Stop();
            return new InferenceCompletion(
                Ok: false,
                Text: "",
                Confidence: 0.0,
                MeanLogprob: null,
                Tokens: [],
                LatencyMs: sw.ElapsedMilliseconds,
                Error: ex.Message);
        }
    }

    /// <summary>
    /// Computes calibrated sequence confidence <c>exp(mean(logprob))</c> from token logprobs.
    /// Returns <c>0.0</c> with <c>null</c> mean logprob when the endpoint omitted logprobs so
    /// callers never silently auto-execute uncalibrated output.
    /// </summary>
    public static (double Confidence, double? MeanLogprob) ComputeConfidence(IReadOnlyList<TokenLogprob> tokens)
    {
        if (tokens.Count == 0)
        {
            return (0.0, null);
        }

        double sum = 0.0;
        int count = 0;
        foreach (TokenLogprob token in tokens)
        {
            if (double.IsNaN(token.Logprob) || double.IsInfinity(token.Logprob))
            {
                continue;
            }

            // Ignore pure newline/whitespace trailing tokens when averaging command confidence.
            if (count > 0 && string.IsNullOrWhiteSpace(token.Token))
            {
                continue;
            }

            sum += Math.Min(0.0, token.Logprob);
            count++;
        }

        if (count == 0)
        {
            return (0.0, null);
        }

        double mean = sum / count;
        double confidence = Math.Clamp(Math.Exp(mean), 0.0, 1.0);
        return (confidence, mean);
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
