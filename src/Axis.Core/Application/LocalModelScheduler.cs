using Axis.Core.Models;

namespace Axis.Core.Application;

public enum ModelCallPriority
{
    Interactive = 0,
    Background = 1
}

/// <summary>
/// Serializes (or bounds) calls to a shared local model while prioritizing interactive conversation turns
/// ahead of background tasks. Non-model work (tool calls, waits, approvals) runs outside the scheduler slot.
/// </summary>
public sealed class LocalModelScheduler
{
    private readonly ILocalModel _innerModel;
    private readonly int _maxConcurrency;
    private readonly object _gate = new();
    private readonly Queue<Waiter> _interactiveWaiters = new();
    private readonly Queue<Waiter> _backgroundWaiters = new();
    private int _inFlight;

    public LocalModelScheduler(ILocalModel innerModel, int maxConcurrency = 1)
    {
        ArgumentNullException.ThrowIfNull(innerModel);
        if (maxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "Max concurrency must be at least 1.");
        _innerModel = innerModel;
        _maxConcurrency = maxConcurrency;
        InteractiveModel = new PriorityModelView(this, ModelCallPriority.Interactive);
        BackgroundModel = new PriorityModelView(this, ModelCallPriority.Background);
    }

    public ILocalModel InteractiveModel { get; }
    public ILocalModel BackgroundModel { get; }

    public async Task<ModelTurn> GenerateAsync(
        ModelRequest request,
        ModelCallPriority priority,
        CancellationToken cancellationToken)
    {
        await AcquireAsync(priority, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await _innerModel.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    private async Task AcquireAsync(ModelCallPriority priority, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_gate)
        {
            if (_inFlight < _maxConcurrency && (priority == ModelCallPriority.Interactive || _interactiveWaiters.Count == 0))
            {
                _inFlight++;
                return;
            }

            waiter = new Waiter();
            if (priority == ModelCallPriority.Interactive)
                _interactiveWaiters.Enqueue(waiter);
            else
                _backgroundWaiters.Enqueue(waiter);
        }

        using var registration = cancellationToken.Register(static state =>
        {
            var (pending, token) = ((Waiter, CancellationToken))state!;
            pending.Completion.TrySetCanceled(token);
        }, (waiter, cancellationToken));

        await waiter.Completion.Task.ConfigureAwait(false);
    }

    private void Release()
    {
        while (true)
        {
            Waiter? next;
            lock (_gate)
            {
                if (_interactiveWaiters.Count > 0)
                {
                    next = _interactiveWaiters.Dequeue();
                }
                else if (_backgroundWaiters.Count > 0)
                {
                    next = _backgroundWaiters.Dequeue();
                }
                else
                {
                    _inFlight--;
                    return;
                }
            }

            if (next.Completion.TrySetResult(true))
                return;
        }
    }

    private sealed class Waiter
    {
        public TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PriorityModelView(LocalModelScheduler scheduler, ModelCallPriority priority) : ILocalModel
    {
        public Task<ModelTurn> GenerateAsync(ModelRequest request, CancellationToken cancellationToken) =>
            scheduler.GenerateAsync(request, priority, cancellationToken);
    }
}
