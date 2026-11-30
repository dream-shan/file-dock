using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace FileDockDemo;

// Cancelling an icon request completes it through TrySetResult(null), which leaves the
// task RanToCompletion rather than Canceled. The STA worker must therefore skip any
// request that is already finished instead of running disk/COM icon extraction for it.
internal static class ApplicationIconLoaderVerification
{
    internal static async Task Run(Action<bool, string> check)
    {
        using var gate = new ManualResetEventSlim(false);
        using var started = new CountdownEvent(2);
        Task<ImageSource?> Blocking() => ApplicationIconLoader.EnqueueForVerification(
            () => { started.Signal(); gate.Wait(5000); return null; }, CancellationToken.None);

        var blockers = new[] { Blocking(), Blocking() };
        bool bothStarted = started.Wait(5000);

        using var cancelled = new CancellationTokenSource();
        bool ran = false;
        var probe = ApplicationIconLoader.EnqueueForVerification(() => { ran = true; return null; }, cancelled.Token);
        cancelled.Cancel();
        bool probeReturnedNull = await probe == null;
        gate.Set();
        await Task.WhenAll(blockers);

        // Two markers behind the probe guarantee both workers drained the cancelled item.
        var markers = new[]
        {
            ApplicationIconLoader.EnqueueForVerification(() => null, CancellationToken.None),
            ApplicationIconLoader.EnqueueForVerification(() => null, CancellationToken.None)
        };
        await Task.WhenAll(markers);
        await Task.Delay(200);

        check(bothStarted && probeReturnedNull && !ran,
            "Cancelled icon requests never run disk or COM icon extraction on the STA workers");

        string missing = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"filedock-missing-{Guid.NewGuid():N}.exe");
        using var cancelBeforeQueue = new CancellationTokenSource();
        cancelBeforeQueue.Cancel();
        check(await ApplicationIconLoader.LoadAsync(missing, null, cancelBeforeQueue.Token) == null,
            "A pre-cancelled icon request returns immediately without touching the queue");
    }
}
