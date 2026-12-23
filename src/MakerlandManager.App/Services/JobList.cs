using System.Collections.ObjectModel;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.App.Services;

/// <summary>The app's jobs, shown in every window. Used on the UI thread only.</summary>
public sealed class JobList
{
    public ObservableCollection<JobViewModel> Items { get; } = [];

    /// <summary>Raised when a job is added, finishes or is cleared.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when a job finishes.</summary>
    public event EventHandler<JobViewModel>? Finished;

    public int Running => Items.Count(j => j.Running);

    public void Add(JobViewModel job)
    {
        Items.Insert(0, job);
        job.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(JobViewModel.Finished) && job.Finished)
            {
                Changed?.Invoke(this, EventArgs.Empty);
                Finished?.Invoke(this, job);
            }
        };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearFinished()
    {
        foreach (var job in Items.Where(j => j.Finished).ToList())
        {
            Items.Remove(job);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
