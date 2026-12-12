using System.Net;
using System.Text.Json;
using DoushaMediaWorker.Jobs;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Tests;

public class PendingCompletionsTests : IDisposable
{
    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(respond(request));
        }
    }

    readonly string root = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(root, true);

    static Job MakeJob() => new()
    {
        Id = "job-1", SourceSha256 = "sha", Source = new SourceRef { Url = "u" },
        Output = new OutputTarget { Bucket = "b", AccessKeyId = "a", SecretAccessKey = "s", Prefix = "media/job-1-x/" },
        Plan = new JobPlan(),
    };

    static Manifest MakeManifest() => new() { JobId = "job-1", SourceSha256 = "sha" };

    string MakeDir()
    {
        var dir = Path.Combine(root, "job");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "job.json"), "{}");
        return dir;
    }

    static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("{}") };

    static (PendingCompletions Pending, FakeHandler Center, FakeHandler Backend) Create(
        string jobsRoot, Func<HttpRequestMessage, HttpResponseMessage> center, bool withReport = true)
    {
        var centerHandler = new FakeHandler(center);
        var backendHandler = new FakeHandler(_ => Status(HttpStatusCode.OK));
        var dispatch = new DispatchClient(new HttpClient(centerHandler), "http://center:8780") { Token = "t" };
        var report = withReport ? new ReportClient(new HttpClient(backendHandler), "http://backend", "tok") : null;
        return (new PendingCompletions(dispatch, () => report, jobsRoot), centerHandler, backendHandler);
    }

    [Fact]
    public async Task Unreachable_ReportsOnce_KeepsDirectory_ThenRetrySettles()
    {
        var reachable = false;
        var (pending, center, backend) = Create(root, _ => reachable ? Status(HttpStatusCode.OK) : throw new HttpRequestException("refused"));
        var dir = MakeDir();

        Assert.False(await pending.CompleteAsync(MakeJob(), dir, MakeManifest(), CancellationToken.None));
        Assert.Equal(["/report/v1/jobs/job-1/complete"], backend.Requests);
        Assert.True(Directory.Exists(dir));
        Assert.Contains("job-1", pending.JobIds);
        var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, PendingCompletions.CompleteFile))).RootElement;
        Assert.True(stored.GetProperty("reported").GetBoolean());
        Assert.Equal("media/job-1-x/", stored.GetProperty("prefix").GetString());

        // Still down: no second report.
        await pending.RetryAllAsync(CancellationToken.None);
        Assert.Single(backend.Requests);

        reachable = true;
        await pending.RetryAllAsync(CancellationToken.None);
        Assert.False(Directory.Exists(dir));
        Assert.Empty(pending.JobIds);
        Assert.Equal(3, center.Requests.Count);
    }

    [Fact]
    public async Task Conflict_DiscardsAndDeletesDirectory()
    {
        var (pending, _, backend) = Create(root, _ => Status(HttpStatusCode.Conflict));
        var dir = MakeDir();

        Assert.True(await pending.CompleteAsync(MakeJob(), dir, MakeManifest(), CancellationToken.None));
        Assert.False(Directory.Exists(dir));
        Assert.Empty(pending.JobIds);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public async Task Success_DeletesDirectory()
    {
        var (pending, _, _) = Create(root, _ => Status(HttpStatusCode.OK));
        var dir = MakeDir();

        Assert.True(await pending.CompleteAsync(MakeJob(), dir, MakeManifest(), CancellationToken.None));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task NoReportUrl_KeepsPending_WithoutReporting()
    {
        var (pending, _, backend) = Create(root, _ => throw new HttpRequestException("refused"), withReport: false);
        var dir = MakeDir();

        Assert.False(await pending.CompleteAsync(MakeJob(), dir, MakeManifest(), CancellationToken.None));
        Assert.Null(pending.Report);
        Assert.Empty(backend.Requests);
        Assert.True(Directory.Exists(dir));
        var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, PendingCompletions.CompleteFile))).RootElement;
        Assert.False(stored.GetProperty("reported").GetBoolean());
        Assert.Contains("job-1", pending.JobIds);
    }

    [Fact]
    public async Task Restore_LoadsFromDisk_AndSettlesAfterwards()
    {
        var down = new HttpRequestException("refused");
        var (first, _, _) = Create(root, _ => throw down, withReport: false);
        var dir = MakeDir();
        await first.CompleteAsync(MakeJob(), dir, MakeManifest(), CancellationToken.None);

        var (second, center, _) = Create(root, _ => Status(HttpStatusCode.OK), withReport: false);
        Assert.Empty(second.JobIds);
        second.Restore();
        Assert.Equal(["job-1"], second.JobIds);

        await second.RetryAllAsync(CancellationToken.None);
        Assert.Equal(["/api/dispatch/v1/jobs/job-1/complete"], center.Requests);
        Assert.False(Directory.Exists(dir));
        Assert.Empty(second.JobIds);
    }

    [Fact]
    public void IsUnreachable_ClassifiesErrors()
    {
        var ct = CancellationToken.None;
        Assert.False(Transport.IsUnreachable(new HttpRequestException("x", null, HttpStatusCode.BadRequest), ct));
        Assert.True(Transport.IsUnreachable(new HttpRequestException("x", null, HttpStatusCode.BadGateway), ct));
        Assert.True(Transport.IsUnreachable(new HttpRequestException("x"), ct));
        Assert.True(Transport.IsUnreachable(new TaskCanceledException(), ct));
        Assert.True(Transport.IsUnreachable(new IOException(), ct));
        Assert.False(Transport.IsUnreachable(new InvalidOperationException(), ct));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(Transport.IsUnreachable(new TaskCanceledException(), cts.Token));
    }
}
