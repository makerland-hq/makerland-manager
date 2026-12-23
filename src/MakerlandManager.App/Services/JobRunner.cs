using System.Globalization;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.App.Services;

/// <param name="Percent">Null when there's no telling how far it is.</param>
public sealed record JobProgress(string Detail, double? Percent = null);

/// <summary>Runs work as jobs the app owns, whatever windows open or close. UI thread only.</summary>
public sealed class JobRunner(JobList jobs, TimeProvider time)
{
    private readonly List<Running> running = [];

    private sealed record Running(CancellationTokenSource Cancel, Task Completion);

    public int Count => running.Count;

    /// <summary>Starts <paramref name="work"/>, whose result is the line its finished job shows. A failure shows on the job.</summary>
    /// <param name="where">The host it runs on, which starts each line the job shows.</param>
    /// <returns>Whether it succeeded, once it ends; it never throws.</returns>
    public Task<bool> Start(string title, string where, string detail, Func<IProgress<JobProgress>, CancellationToken, Task<string>> work, bool canStop = false)
    {
        var cancel = new CancellationTokenSource();
        var job = new JobViewModel(canStop ? cancel.Cancel : null) { Title = title, Detail = $"{where} · {detail}", Percent = null };
        jobs.Add(job);
        var completion = RunAsync();
        if (!completion.IsCompleted)
        {
            var entry = new Running(cancel, completion);
            running.Add(entry);
            _ = ForgetAsync(entry);
        }

        return completion;

        async Task<bool> RunAsync()
        {
            var succeeded = false;
            try
            {
                var progress = new UiProgress<JobProgress>(p =>
                {
                    if (!job.Finished)
                    {
                        job.Detail = $"{where} · {p.Detail}";
                        job.Percent = p.Percent;
                    }
                });
                job.Detail = $"{where} · {await work(progress, cancel.Token)}";
                succeeded = true;
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                job.Detail = $"{where} · stopped";
            }
            catch (Exception e)
            {
                job.Detail = $"{where} · failed · {e.Message}";
                job.Failed = true;
            }

            job.Trailer = time.GetUtcNow().ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            job.Finished = true;
            return succeeded;
        }

        async Task ForgetAsync(Running entry)
        {
            await entry.Completion;
            running.Remove(entry);
            entry.Cancel.Dispose();
        }
    }

    /// <summary>Stops every job and waits, up to <paramref name="wait"/>, for each to end.</summary>
    public async Task StopAllAsync(TimeSpan wait)
    {
        var stopping = running.ToList();
        foreach (var job in stopping)
        {
            job.Cancel.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(stopping.Select(j => j.Completion)), Task.Delay(wait, time));
    }
}
