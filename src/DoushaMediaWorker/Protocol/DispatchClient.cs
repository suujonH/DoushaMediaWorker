using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace DoushaMediaWorker.Protocol;

/// <summary>The server no longer accepts the token (401): register again.</summary>
public sealed class UnauthorizedException() : Exception("令牌无效，需要重新注册");

/// <summary>The job is no longer this worker's (409: canceled or reclaimed): stop and discard it.</summary>
public sealed class JobGoneException(string jobId) : Exception($"任务 {jobId} 已被取消或收回");

/// <summary>HTTP client of the MediaCenter dispatch API (ARCHITECTURE §4).</summary>
public sealed class DispatchClient(HttpClient http, string server)
{
    readonly string root = server.TrimEnd('/') + "/api/dispatch/v1/";

    public string? Token { get; set; }

    public async Task<RegisterResponse> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        using var response = await SendAsync("workers/register", request, ct, auth: false).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<RegisterResponse>(Json.Options, ct).ConfigureAwait(false))!;
    }

    public async Task<HeartbeatResponse?> HeartbeatAsync(HeartbeatRequest request, CancellationToken ct)
    {
        using var response = await SendAsync("workers/heartbeat", request, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength == 0) return null;
        return await response.Content.ReadFromJsonAsync<HeartbeatResponse>(Json.Options, ct).ConfigureAwait(false);
    }

    /// <summary>A job, or null when there is none (204).</summary>
    public async Task<Job?> ClaimAsync(int freeSlots, CancellationToken ct)
    {
        using var response = await SendAsync("jobs/claim", new ClaimRequest(freeSlots), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<Job>(Json.Options, ct).ConfigureAwait(false);
    }

    public async Task ProgressAsync(string jobId, ProgressRequest request, CancellationToken ct)
    {
        using var _ = await SendAsync($"jobs/{Uri.EscapeDataString(jobId)}/progress", request, ct, jobId).ConfigureAwait(false);
    }

    public async Task CompleteAsync(string jobId, Manifest manifest, CancellationToken ct)
    {
        using var _ = await SendAsync($"jobs/{Uri.EscapeDataString(jobId)}/complete", new CompleteRequest(manifest), ct, jobId).ConfigureAwait(false);
    }

    public async Task FailAsync(string jobId, FailRequest request, CancellationToken ct)
    {
        using var _ = await SendAsync($"jobs/{Uri.EscapeDataString(jobId)}/fail", request, ct, jobId).ConfigureAwait(false);
    }

    async Task<HttpResponseMessage> SendAsync<T>(string path, T body, CancellationToken ct, string? jobId = null, bool auth = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, root + path)
        {
            // Buffered with a Content-Length; some servers do not read chunked request bodies.
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body, Json.Options), System.Text.Encoding.UTF8, "application/json"),
        };
        if (auth && Token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        var status = response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        response.Dispose();
        if (status == HttpStatusCode.Unauthorized && auth) throw new UnauthorizedException();
        if (jobId is not null && status is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new JobGoneException(jobId);
        throw new HttpRequestException($"{path}: {(int)status} {text}", null, status);
    }
}
