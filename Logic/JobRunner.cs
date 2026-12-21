namespace DataCompressor.Logic;

/// <summary>Runs one background job at a time. Stopping never blocks the calling thread (the framework thread, which a
/// job may be waiting on): it cancels and returns, and the cancellation sources are disposed only after the job has
/// ended, so a job that is still unwinding never meets a disposed token.</summary>
internal sealed class JobRunner : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? jobCancel;
    private Task? job;
    private volatile bool disposed;

    public JobRunner() => Lifetime = lifetime.Token;

    /// <summary>Cancelled when the app stops; safe to read after <see cref="Dispose"/>.</summary>
    public CancellationToken Lifetime { get; }

    public bool Busy => job is { IsCompleted: false };

    public bool Stopping => disposed;

    public Task? Current => job;

    /// <summary>Starts <paramref name="work"/> on the thread pool, unless a job is running or the runner is stopping.</summary>
    public bool Start(Func<CancellationToken, Task> work)
    {
        if (Busy || disposed)
            return false;
        jobCancel?.Dispose(); // the previous job has ended
        jobCancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = jobCancel.Token;
        job = Task.Run(() => work(token), CancellationToken.None);
        return true;
    }

    public void Cancel()
    {
        if (!disposed)
            jobCancel?.Cancel();
    }

    /// <summary>Cancels and returns at once. Cancellation callbacks run on the thread pool (CancelAsync), so job code
    /// waiting on the token never resumes on the caller's thread.</summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        var cancelled = lifetime.CancelAsync();
        var running = job is { IsCompleted: false } j ? j : Task.CompletedTask;
        Task.WhenAll(cancelled, running).ContinueWith(_ =>
        {
            jobCancel?.Dispose();
            lifetime.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
