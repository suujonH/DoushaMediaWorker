using System.Net;
using DoushaMediaWorker.Jobs;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Tests;

public class JobRunnerRetryTests : IDisposable
{
    sealed class FakeHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(respond(request.RequestUri!.AbsolutePath));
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

    static HttpResponseMessage Status(HttpStatusCode code) => new(code) { Content = new StringContent("{}") };

    static readonly Func<int, TimeSpan> FastBackoff = _ => TimeSpan.FromMilliseconds(20);

    (JobRunner Runner, FakeHandler Center) Create(Func<string, HttpResponseMessage> center,
        Func<Job, string, JobRunner.ProgressReporter, CancellationToken, Task<Manifest>> pipeline)
    {
        var handler = new FakeHandler(center);
        var dispatch = new DispatchClient(new HttpClient(handler), "http://center:8780") { Token = "t" };
        var pending = new PendingCompletions(dispatch, () => null, root);
        return (new JobRunner(dispatch, new HttpClient(), new Media.FfmpegPaths("ffmpeg", "ffprobe"), pending) { Backoff = FastBackoff, Pipeline = pipeline }, handler);
    }

    static Manifest MakeManifest() => new() { JobId = "job-1", SourceSha256 = "sha" };

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Transient_MediaCenterUnreachable_StaysRunning_RetriesAndCompletes()
    {
        var reachable = false;
        var attempts = 0;
        var gate = new TaskCompletionSource();
        var (runner, center) = Create(
            path => reachable ? Status(HttpStatusCode.OK) : throw new HttpRequestException("refused"),
            async (_, _, _, _) =>
            {
                var n = Interlocked.Increment(ref attempts);
                if (n < 3) throw new HttpRequestException("storage down");
                await gate.Task;
                return MakeManifest();
            });
        var dir = Path.Combine(root, "job");

        var run = runner.RunAsync(MakeJob(), dir, CancellationToken.None);
        await WaitUntil(() => Volatile.Read(ref attempts) >= 3);
        // Still "running" (the host keeps it in the heartbeat list and keeps its slot) while it is being retried.
        Assert.False(run.IsCompleted);
        Assert.True(Directory.Exists(dir));
        Assert.DoesNotContain(center.Requests, r => r.EndsWith("/complete"));

        reachable = true;
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, attempts);
        Assert.Single(center.Requests, r => r.EndsWith("/complete"));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Transient_DuringRetry_Conflict_DropsJob()
    {
        var attempts = 0;
        var (runner, center) = Create(
            path => path.EndsWith("/progress") && attempts >= 2 ? Status(HttpStatusCode.Conflict) : throw new HttpRequestException("refused"),
            async (_, _, reporter, ct) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) throw new HttpRequestException("storage down");
                reporter.Report(JobPhase.Downloading, 0, null, force: true);
                await reporter.FlushAsync();
                ct.ThrowIfCancellationRequested();
                return MakeManifest();
            });
        var dir = Path.Combine(root, "job");

        await runner.RunAsync(MakeJob(), dir, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, attempts);
        Assert.False(Directory.Exists(dir));
        Assert.DoesNotContain(center.Requests, r => r.EndsWith("/complete"));
    }

    [Fact]
    public async Task Transient_DuringRetry_FailConflict_DropsJobAndDirectory()
    {
        // The retry fails again before any progress call learns of the cancel; the 409 arrives on /fail instead.
        var attempts = 0;
        var (runner, center) = Create(
            path => path.EndsWith("/fail") && attempts >= 2 ? Status(HttpStatusCode.Conflict) : throw new HttpRequestException("refused"),
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new HttpRequestException("storage down");
            });
        var dir = Path.Combine(root, "job");

        await runner.RunAsync(MakeJob(), dir, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, attempts);
        Assert.Equal(2, center.Requests.Count(r => r.EndsWith("/fail")));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Transient_MediaCenterReachable_ReportsFailOnce_KeepsDirectory_NoRetry()
    {
        var attempts = 0;
        var (runner, center) = Create(_ => Status(HttpStatusCode.OK),
            (_, _, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                throw new HttpRequestException("storage down");
            });
        var dir = Path.Combine(root, "job");

        await runner.RunAsync(MakeJob(), dir, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, attempts);
        Assert.Single(center.Requests, r => r.EndsWith("/fail"));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task Stopping_DuringBackoff_EndsRunAndKeepsDirectory()
    {
        using var cts = new CancellationTokenSource();
        var (runner, _) = Create(_ => throw new HttpRequestException("refused"),
            (_, _, _, _) => throw new HttpRequestException("storage down"));
        var dir = Path.Combine(root, "job");

        var run = runner.RunAsync(MakeJob(), dir, cts.Token);
        await Task.Delay(50);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void IsTransient_ClassifiesErrors()
    {
        var none = CancellationToken.None;
        Assert.True(JobRunner.IsTransient(new HttpRequestException("x"), none));
        Assert.True(JobRunner.IsTransient(new IOException(), none));
        Assert.True(JobRunner.IsTransient(new Amazon.Runtime.AmazonServiceException("x"), none));
        Assert.True(JobRunner.IsTransient(new TimeoutException(), none));
        // An HttpClient / SDK timeout surfaces as a cancellation that is not ours.
        Assert.True(JobRunner.IsTransient(new TaskCanceledException(), none));
        Assert.True(JobRunner.IsTransient(new OperationCanceledException(), none));
        Assert.False(JobRunner.IsTransient(new InvalidOperationException(), none));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(JobRunner.IsTransient(new TaskCanceledException(), cts.Token));
        Assert.False(JobRunner.IsTransient(new OperationCanceledException(cts.Token), cts.Token));
    }

    [Fact]
    public void DefaultBackoff_DoublesAndCapsAtFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), JobRunner.DefaultBackoff(0));
        Assert.Equal(TimeSpan.FromSeconds(60), JobRunner.DefaultBackoff(1));
        Assert.Equal(TimeSpan.FromSeconds(120), JobRunner.DefaultBackoff(2));
        Assert.Equal(TimeSpan.FromSeconds(300), JobRunner.DefaultBackoff(4));
        Assert.Equal(TimeSpan.FromSeconds(300), JobRunner.DefaultBackoff(50));
    }
}
