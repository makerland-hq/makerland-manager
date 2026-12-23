namespace MakerlandManager.Core.Inventory;

/// <summary>
/// The last inventory read, shared by everything that shows it. A refresh replaces the snapshot whole; refreshes asked
/// for while one is running share it. Events are raised on thread-pool threads.
/// </summary>
public sealed class InventoryStore(IInventorySource source)
{
    private readonly Lock gate = new();
    private Task<InventorySnapshot>? running;
    private volatile InventorySnapshot? current;
    private volatile InventoryProgress? progress;
    private volatile Exception? error;

    /// <summary>Raised when a refresh has finished, whether it worked or not.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when a refresh starts, and as each host answers.</summary>
    public event EventHandler? ProgressChanged;

    public InventorySnapshot? Current => current;

    /// <summary>The hosts known before any is read; see <see cref="IInventorySource.GetKnown"/>.</summary>
    public InventorySnapshot? Known { get; } = source.GetKnown();

    /// <summary>How far the running refresh has got, or null when none is running.</summary>
    public InventoryProgress? Progress => progress;

    /// <summary>Why the last refresh failed, or null if it worked.</summary>
    public Exception? Error => error;

    /// <summary>Reads the hosts, or joins the read already running. Cancelling stops the wait, not the read.</summary>
    public Task<InventorySnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        Task<InventorySnapshot> read;
        var started = false;
        lock (gate)
        {
            if (running is null)
            {
                progress = new InventoryProgress(0, 0, []);
                running = Task.Run(ReadAsync, CancellationToken.None);
                started = true;
            }

            read = running;
        }

        if (started)
        {
            ProgressChanged?.Invoke(this, EventArgs.Empty);
        }

        return read.WaitAsync(cancellationToken);
    }

    /// <summary>Reads the hosts as they are from now on: a read already running may have missed what just changed.</summary>
    public async Task<InventorySnapshot> RefreshAgainAsync(CancellationToken cancellationToken = default)
    {
        Task? before;
        lock (gate)
        {
            before = running;
        }

        if (before is not null)
        {
            await before.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await RefreshAsync(cancellationToken);
    }

    private async Task<InventorySnapshot> ReadAsync()
    {
        try
        {
            var snapshot = await source.GetAsync(new Reporter(this));
            (current, error) = (snapshot, null);
            return snapshot;
        }
        catch (Exception e)
        {
            error = e;
            throw;
        }
        finally
        {
            lock (gate)
            {
                running = null;
                progress = null;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Not <see cref="Progress{T}"/>, which would post to whatever context started the read.</summary>
    private sealed class Reporter(InventoryStore store) : IProgress<InventoryProgress>
    {
        public void Report(InventoryProgress value)
        {
            store.progress = value;
            store.ProgressChanged?.Invoke(store, EventArgs.Empty);
        }
    }
}
