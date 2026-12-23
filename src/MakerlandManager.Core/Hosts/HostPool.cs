using System.Collections.Concurrent;

namespace MakerlandManager.Core.Hosts;

/// <summary>
/// One open session per host, kept until disposed, for reads. The app keeps one for its lifetime; a CLI command keeps
/// one for the command. Anything that changes a host opens a session of its own instead: see
/// <see cref="ReadAsync{T}"/>.
/// </summary>
public sealed class HostPool(IHostSessions sessions) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<IHostSession>>> open = new(StringComparer.OrdinalIgnoreCase);
    private SignInRequiredException? signedOut;
    private int signOuts;

    /// <summary>
    /// Runs <paramref name="read"/> on the host's session. If the session has dropped, it runs again once on a new
    /// session, so it must change nothing on the host, nor load anything into the session that would outlive the call.
    /// </summary>
    /// <exception cref="SignInRequiredException">The session closed because the user signed out meanwhile.</exception>
    public async Task<T> ReadAsync<T>(string address, Func<IHostSession, Task<T>> read, CancellationToken cancellationToken = default)
    {
        var before = Volatile.Read(ref signOuts);
        var session = await GetAsync(address, cancellationToken);
        try
        {
            return await read(session);
        }
        catch (HostCommandException e) when (e.Disconnected)
        {
            if (Volatile.Read(ref signOuts) != before && signedOut is { } reason)
            {
                throw new SignInRequiredException(reason.Message);
            }

            await DropAsync(address, session);
            return await read(await GetAsync(address, cancellationToken));
        }
    }

    /// <summary>
    /// Checks the user is still signed in. If they aren't, the open sessions close too, so signing out stops every
    /// read and not only those that would open a session. Reads in flight on them fail as disconnected.
    /// </summary>
    /// <exception cref="SignInRequiredException">They aren't.</exception>
    public async Task CheckSignInAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await sessions.CheckSignInAsync(cancellationToken);
        }
        catch (SignInRequiredException e)
        {
            signedOut = e;
            Interlocked.Increment(ref signOuts);
            await CloseAllAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => new(CloseAllAsync());

    /// <summary>Closes every open session. A read in flight on one runs again on a new session.</summary>
    public async Task CloseAllAsync()
    {
        foreach (var (address, entry) in open)
        {
            if (entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
            {
                await DropAsync(address, entry.Value.Result);
            }
            else
            {
                open.TryRemove(new KeyValuePair<string, Lazy<Task<IHostSession>>>(address, entry));
            }
        }
    }

    /// <summary>
    /// Gives up on the host's session, which has stopped answering: the next read opens a new one, without waiting for
    /// this one to close.
    /// </summary>
    public void Abandon(string address)
    {
        if (open.TryGetValue(address, out var entry) && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully
            && open.TryRemove(new KeyValuePair<string, Lazy<Task<IHostSession>>>(address, entry)))
        {
            _ = CloseAsync(entry.Value.Result);
        }

        static async Task CloseAsync(IHostSession session)
        {
            try
            {
                await session.DisposeAsync();
            }
            catch (Exception e)
            {
                System.Diagnostics.Trace.TraceWarning($"Closing the session on {session.Host}: {e.Message}");
            }
        }
    }

    private async Task<IHostSession> GetAsync(string address, CancellationToken cancellationToken)
    {
        // Opening is not tied to one caller's token: another caller may be waiting on the same session.
        var entry = open.GetOrAdd(address, a => new Lazy<Task<IHostSession>>(() => sessions.OpenAsync(a)));
        try
        {
            return await entry.Value.WaitAsync(cancellationToken);
        }
        catch (HostCommandException)
        {
            open.TryRemove(new KeyValuePair<string, Lazy<Task<IHostSession>>>(address, entry));
            throw;
        }
    }

    private async Task DropAsync(string address, IHostSession session)
    {
        if (open.TryGetValue(address, out var entry) && entry.IsValueCreated && entry.Value.IsCompletedSuccessfully && entry.Value.Result == session)
        {
            open.TryRemove(new KeyValuePair<string, Lazy<Task<IHostSession>>>(address, entry));
        }

        await session.DisposeAsync();
    }
}
