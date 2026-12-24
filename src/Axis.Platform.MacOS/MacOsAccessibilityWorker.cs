namespace Axis.Platform.MacOS;

// Native accessibility providers can block. Keep each worker slot occupied
// until the native call returns, even if the caller stops waiting.
internal static class MacOsAccessibilityWorker
{
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

    internal static Task<T> Run<T>(Func<CancellationToken, T> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Slots.Wait(0)) throw new InvalidOperationException("Accessibility workers are busy.");
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(Deadline);
                deadline.Token.ThrowIfCancellationRequested();
                completion.TrySetResult(operation(deadline.Token));
            }
            catch (OperationCanceledException) { completion.TrySetCanceled(); }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { Slots.Release(); }
        }) { IsBackground = true, Name = "Axis accessibility" };
        try { worker.Start(); }
        catch { Slots.Release(); throw; }
        // A dispatched native action may finish after the caller times out.
        return completion.Task.WaitAsync(Deadline, token);
    }
}
