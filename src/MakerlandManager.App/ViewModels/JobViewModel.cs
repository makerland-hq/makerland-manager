namespace MakerlandManager.App.ViewModels;

/// <param name="stop">Stops the job; null for one that can't be, or that has its own window to stop it from.</param>
public sealed class JobViewModel(Action? stop = null) : ViewModelBase
{
    private double? percent = 0;
    private bool failed;
    private string detail = "";
    private int step;
    private bool finished;
    private string trailer = "";

    public required string Title { get; init; }

    /// <summary>The deployment the job is, if it is one, so a window can show its steps.</summary>
    public Deployment? Deployment { get; init; }

    public bool HasDeployment => Deployment is not null;
    public int Steps { get; init; } = 1;

    public string Detail
    {
        get => detail;
        set => Set(ref detail, value);
    }

    public int Step
    {
        get => step;
        set
        {
            if (Set(ref step, value))
            {
                Percent = Steps == 0 ? 0 : 100.0 * step / Steps;
            }
        }
    }

    public bool Finished
    {
        get => finished;
        set
        {
            if (Set(ref finished, value))
            {
                OnPropertyChanged(nameof(Running));
                OnPropertyChanged(nameof(CanStop));
            }
        }
    }

    public bool Running => !Finished;
    public bool CanStop => stop is not null && Running;

    public RelayCommand StopCommand => field ??= Command(() =>
    {
        if (CanStop)
        {
            stop!();
        }
    });

    /// <summary>How far it is; null when there's no telling.</summary>
    public double? Percent
    {
        get => percent;
        set
        {
            if (Set(ref percent, value))
            {
                OnPropertyChanged(nameof(Progress));
                OnPropertyChanged(nameof(Indeterminate));
            }
        }
    }

    public double Progress => Percent ?? 0;

    public bool Indeterminate => Percent is null;

    public bool Failed
    {
        get => failed;
        set => Set(ref failed, value);
    }

    /// <summary>"4 / 6" while running, the finish time once done.</summary>
    public string Trailer
    {
        get => trailer;
        set => Set(ref trailer, value);
    }
}
