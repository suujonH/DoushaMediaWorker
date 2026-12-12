using System.Net.Http.Headers;

namespace DoushaMediaWorker.Protocol;

/// <summary>HTTP client of the backend report API: delivers job results while MediaCenter is unreachable.</summary>
public sealed class ReportClient(HttpClient http, string baseUrl, string token)
{
    readonly string root = baseUrl.TrimEnd('/') + "/report/v1/";

    public async Task CompleteAsync(string jobId, ReportCompleteRequest request, CancellationToken ct)
    {
        using var _ = await SendAsync($"jobs/{Uri.EscapeDataString(jobId)}/complete", request, ct).ConfigureAwait(false);
    }

    public async Task FailAsync(string jobId, ReportFailRequest request, CancellationToken ct)
    {
        using var _ = await SendAsync($"jobs/{Uri.EscapeDataString(jobId)}/fail", request, ct).ConfigureAwait(false);
    }

    async Task<HttpResponseMessage> SendAsync<T>(string path, T body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, root + path)
        {
            // Buffered with a Content-Length; some servers do not read chunked request bodies.
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body, Json.Options), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        var status = response.StatusCode;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        response.Dispose();
        throw new HttpRequestException($"report: {(int)status} {text}", null, status);
    }
}
