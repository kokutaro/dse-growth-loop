using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

public interface IAiCredentials
{
    Task<string> BearerAsync(string provider, CancellationToken ct);
}

public sealed class OpenAiCredentials(IConfiguration config) : IAiCredentials
{
    internal static bool IsConfigured(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.All(c => c is >= '!' and <= '~');

    public Task<string> BearerAsync(string provider, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = config["OPENAI_API_KEY"];
        if (provider != "OpenAI" || !IsConfigured(key))
            throw new AiException(AiFailure.Unauthorized) { InferenceNotDispatched = true };
        return Task.FromResult(key!);
    }
}

public sealed record AiWireResponse(JsonObject Body, AiUsage? Usage, string? RequestId = null);
public interface IAiTransport
{
    Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct);
}

// CAS closes the cancellation/dispatch race: abandoned credential work can never send later.
public sealed class AiDispatchState(CancellationToken caller = default)
{
    internal string? ClientRequestId { get; init; }
    private int phase; // 0 preparing, 1 dispatched, 2 abandoned before dispatch
    public bool TryAbandonBeforeDispatch() => Interlocked.CompareExchange(ref phase, 2, 0) == 0 || Volatile.Read(ref phase) == 2;
    public void MarkDispatched(CancellationToken ct)
    {
        caller.ThrowIfCancellationRequested();
        ct.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref phase, 1, 0) != 0) throw new OperationCanceledException(ct);
    }
}
public interface IDispatchTrackingAiTransport : IAiTransport
{
    Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct, AiDispatchState dispatch);
}

// Raw HTTP has no SDK retry policy. The executor is the only inference retry owner.
public sealed class AiHttpTransport(HttpClient http, IAiCredentials credentials, TimeProvider clock, IConfiguration? config = null) : IDispatchTrackingAiTransport, IDisposable
{
    public void Dispose() => http.Dispose();
    public Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct) =>
        SendAsync(model, body, maxResponseBytes, ct, new AiDispatchState());
    public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct, AiDispatchState dispatch)
    {
        if (model.Provider != "OpenAI" || model.Endpoint.AbsoluteUri != AiModel.OpenAiEndpoint.AbsoluteUri ||
            body.Text("model") != model.ModelId)
            throw new AiException(AiFailure.Configuration) { InferenceNotDispatched = true };
        using var request = new HttpRequestMessage(HttpMethod.Post, AiModel.OpenAiEndpoint);
        request.Headers.Authorization = new("Bearer", await credentials.BearerAsync(model.Provider, ct));
        if (dispatch.ClientRequestId is { } clientId) request.Headers.Add("X-Client-Request-Id", clientId);
        request.Content = new StringContent(AiCodecs.SerializeRequest(body), Encoding.UTF8, "application/json");
        if (config is not null && (AiLimits.Read(config).Stopped || !AiLimits.Read(config).LiveOptIn || config["Ai:Mode"] != "Live"))
            throw new AiException(AiFailure.Stopped);
        dispatch.MarkDispatched(ct);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var requestId = response.Headers.TryGetValues("x-request-id", out var values) ? values.FirstOrDefault(RecordJson.IsId) : null;
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var retry = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - clock.GetUtcNow());
            if (retry < TimeSpan.Zero) retry = TimeSpan.Zero;
            throw new AiException(status is 401 or 403 ? AiFailure.Unauthorized : status == 429 ? AiFailure.RateLimited : AiFailure.Unavailable,
                status == 429 || status >= 500, retry, requestId) { ProviderRejected = status is >= 400 and < 500 and not 408 };
        }
        var bytes = await ReadBoundedAsync(response, maxResponseBytes, ct);
        try
        {
            var parsed = JsonNode.Parse(bytes)?.AsObject() ?? throw new JsonException();
            AiUsage? usage = null;
            if (parsed["usage"] is JsonObject u)
            {
                var input = u["prompt_tokens"]?.GetValue<long>();
                var output = u["completion_tokens"]?.GetValue<long>();
                if (input is not >= 0 || output is not >= 0) throw new AiException(AiFailure.SchemaMismatch, requestId: requestId);
                usage = new(input.Value, output.Value, false);
            }
            else if (parsed["usage"] is not null) throw new AiException(AiFailure.SchemaMismatch, requestId: requestId);
            return new(parsed, usage, requestId);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        { throw new AiException(AiFailure.InvalidJson); }
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new AiException(AiFailure.OutputLimit);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var result = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (result.Length + read > max) throw new AiException(AiFailure.OutputLimit);
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }
}
