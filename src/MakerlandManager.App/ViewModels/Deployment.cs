using System.Collections.ObjectModel;
using System.Globalization;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;

namespace MakerlandManager.App.ViewModels;

/// <summary>
/// One VM being made, and how it went. The app owns it, not the window that started it: closing that window leaves
/// it running, and any window can show it. Used on the UI thread only.
/// </summary>
public sealed class Deployment : ViewModelBase
{
    private readonly CancellationTokenSource cancel = new();
    private readonly TimeProvider time;
    private DateTimeOffset? ended;
    private DeployResult? result;
    private DeployException? failure;

    public Deployment(DeployRequest request, TimeProvider time)
    {
        this.time = time;
        var (spec, host) = (request.Spec, request.Host);
        Spec = spec;
        InitScript = request.InitScript;
        Host = host;
        Started = time.GetUtcNow();
        var plan = DeployPlan.Steps(spec);
        foreach (var step in plan)
        {
            Steps.Add(new DeployStepViewModel(step) { IsLast = step == plan[^1] });
        }

        Job = new JobViewModel { Title = $"Create {spec.Name}", Steps = Steps.Count, Detail = $"{host.Name} · starting", Trailer = $"0 / {Steps.Count}", Deployment = this };
        CancelCommand = Command(_ => { Cancel(); return Task.CompletedTask; }, _ => IsRunning);
    }

    /// <summary>A copy of the spec as it was when the deployment started.</summary>
    public VmSpec Spec { get; }

    public byte[]? InitScript { get; }

    public HostRef Host { get; }

    /// <summary>The cluster or host chosen.</summary>
    public string Target => Spec.Target.Name;

    public bool IsCluster => Spec.Target.IsCluster;

    public ObservableCollection<DeployStepViewModel> Steps { get; } = [];

    public JobViewModel Job { get; }

    public RelayCommand CancelCommand { get; }

    public DateTimeOffset Started { get; }

    public DeployResult? Result => result;

    public bool IsRunning => ended is null;

    public bool Succeeded => result is not null;

    public bool Failed => failure is not null;

    public bool Canceled => failure?.Canceled == true;

    /// <summary>The step running now, or the first not yet done.</summary>
    internal DeployStep CurrentStep =>
        (Steps.FirstOrDefault(s => s.IsRunning) ?? Steps.FirstOrDefault(s => !s.IsDone))?.Step ?? DeployStep.CheckTarget;

    public string? Error => failure is null ? null : Canceled ? "Stopped." : failure.Message;

    /// <summary>What a failed or stopped deployment left in place, or null.</summary>
    public string? Leftovers => failure?.Leftovers is { Any: true } leftovers ? leftovers.ToString() : null;

    public string State => Succeeded ? "Complete" : Canceled ? "Stopped" : Failed ? "Failed" : $"Live · {Host.Name}";

    public string Title => Succeeded ? $"{Spec.Name} deployed" : Canceled ? $"{Spec.Name} stopped" : Failed ? $"{Spec.Name} failed" : $"Deploying {Spec.Name}";

    public string Elapsed => Clock((ended ?? time.GetUtcNow()) - Started);

    public string StepCount => $"{Steps.Count(s => s.IsDone)} of {Steps.Count}";

    internal CancellationToken Token => cancel.Token;

    internal Task? Completion { get; set; }

    public void Cancel()
    {
        if (IsRunning)
        {
            cancel.Cancel();
        }
    }

    public void Tick() => OnPropertyChanged(nameof(Elapsed));

    internal void Apply(StepUpdate update)
    {
        var step = Steps.FirstOrDefault(s => s.Step == update.Step);
        if (step is null)
        {
            return;
        }

        step.State = update.State;
        if (update.Detail.Length > 0)
        {
            step.Detail = update.Detail;
        }

        step.Took = update.Took is { } took ? Duration(took) : "";
        var done = Steps.Count(s => s.IsDone);
        Job.Step = done;
        Job.Trailer = $"{done} / {Steps.Count}";
        if (update.State == StepState.Running)
        {
            Job.Detail = $"{Host.Name} · {step.Title.ToLowerInvariant()} · step {Steps.IndexOf(step) + 1} of {Steps.Count}";
        }

        OnPropertyChanged(nameof(StepCount));
    }

    internal void Finish(DeployResult done)
    {
        result = done;
        Job.Detail = $"{done.Host} · completed · {Spec.Name} {(Spec.Provision ? "provisioned" : "started")}";
        End();
    }

    internal void Finish(DeployException e)
    {
        failure = e;
        if (Steps.FirstOrDefault(s => s.Step == e.Step) is { } step)
        {
            step.State = StepState.Failed;
            step.Detail = Error!;
        }

        Job.Failed = !e.Canceled;
        Job.Detail = $"{Host.Name} · {(e.Canceled ? "stopped" : "failed")} · {Error}";
        End();
    }

    private void End()
    {
        ended = time.GetUtcNow();
        Job.Finished = true;
        Job.Trailer = ended.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        CancelCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(string.Empty);
        cancel.Dispose();
    }

    private static string Duration(TimeSpan span) => span < TimeSpan.FromMinutes(1) ? $"{Math.Max(1, (int)Math.Round(span.TotalSeconds))} s" : Clock(span);

    private static string Clock(TimeSpan span) => span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
}
