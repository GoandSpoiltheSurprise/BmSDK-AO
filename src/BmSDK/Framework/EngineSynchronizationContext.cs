using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace BmSDK.Framework;

/// <summary>
/// An implementation of SynchronizationContext that marshals work to the engine's main thread.
/// This is done by queuing requests. Then, callbacks are executed on <code>FEngineLoop::Tick()</code>
/// </summary>
public sealed class EngineSynchronizationContext : SynchronizationContext
{
    /// <summary>
    /// The singleton instance used to call
    /// <see cref="Post(SendOrPostCallback, object?)"/> and <see cref="Send(SendOrPostCallback, object?)"/>
    /// from other threads as the current SynchronizationContext is thread-dependent.
    /// </summary>
    public static readonly EngineSynchronizationContext Instance = new();

    internal static void InitOnThread()
    {
        Instance.MainThreadId = Environment.CurrentManagedThreadId;
        SetSynchronizationContext(Instance);
    }

    /// <summary>
    /// The ID of the game thread. Origins loads the managed host from a delayed
    /// worker, so this is bound on the first ProcessInternal callback.
    /// </summary>
    public int MainThreadId { get; private set; }
    private readonly ConcurrentQueue<(SendOrPostCallback callback, object? state)> _queue = new();
    private int _pendingCount;

    internal bool HasPending => Volatile.Read(ref _pendingCount) > 0;

    private EngineSynchronizationContext() { }

    public override void Post(SendOrPostCallback d, object? state)
    {
        // If already on main thread, execute directly
        if (MainThreadId != 0 && Environment.CurrentManagedThreadId == MainThreadId)
        {
            d(state);
            return;
        }

        Interlocked.Increment(ref _pendingCount);
        _queue.Enqueue((d, state));
    }

    /// <summary>
    /// Executes all the scheduled callbacks on the main thread.
    /// Called from <see cref="Loader.EngineTickDetour(nint)"/>.
    /// </summary>
    internal void ExecutePending()
    {
        while (_queue.TryDequeue(out var work))
        {
            Interlocked.Decrement(ref _pendingCount);
            work.callback(work.state);
        }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        // If already on main thread, execute directly
        if (MainThreadId != 0 && Environment.CurrentManagedThreadId == MainThreadId)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        ExceptionDispatchInfo? capturedException = null;

        // Passthrough callback to main thread
        Post(
            _ =>
            {
                try
                {
                    d(state);
                }
                catch (Exception exception)
                {
                    capturedException = ExceptionDispatchInfo.Capture(exception);
                }
                finally
                {
                    done.Set();
                }
            },
            state: null
        );

        // Block the calling thread until main thread finished
        done.Wait();

        // Re-throw exceptions on calling thread
        capturedException?.Throw();
    }
}
