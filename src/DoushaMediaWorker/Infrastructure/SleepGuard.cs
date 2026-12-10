using System.Runtime.InteropServices;

namespace DoushaMediaWorker.Infrastructure;

/// <summary>Keeps Windows awake while the worker has work, and lets it sleep again when idle. Elsewhere: no-op.</summary>
public static partial class SleepGuard
{
    const uint EsContinuous = 0x80000000;
    const uint EsSystemRequired = 0x00000001;

    static int started;

    public static void Start(Func<bool> busy)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref started, 1) == 1) return;

        // The execution state belongs to the thread that sets it, so one thread owns it.
        new Thread(() => Loop(busy)) { IsBackground = true, Name = "sleep-guard" }.Start();
    }

    static void Loop(Func<bool> busy)
    {
        var held = false;
        while (true)
        {
            var want = busy();
            if (want != held && SetThreadExecutionState(want ? EsContinuous | EsSystemRequired : EsContinuous) != 0)
            {
                held = want;
                Log.Info(want ? "工作中：阻止系统睡眠" : "空闲：允许系统睡眠");
            }

            Thread.Sleep(TimeSpan.FromSeconds(15));
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}
