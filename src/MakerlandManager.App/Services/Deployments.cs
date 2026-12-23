using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Deployment;

namespace MakerlandManager.App.Services;

/// <summary>The deployments the app is running. Each is the app's until it ends, whatever windows open or close. UI thread only.</summary>
public sealed class Deployments(IDeployer deployer, JobList jobs, TimeProvider time)
{
    private readonly List<Deployment> running = [];

    public IReadOnlyList<Deployment> Running => running;

    public Deployment Start(DeployRequest request)
    {
        var deployment = new Deployment(request, time);
        jobs.Add(deployment.Job);
        running.Add(deployment);
        deployment.Completion = RunAsync(deployment, request);
        return deployment;
    }

    /// <summary>Stops every running deployment and waits, up to <paramref name="wait"/>, for each to end.</summary>
    public async Task StopAllAsync(TimeSpan wait)
    {
        var stopping = running.ToList();
        foreach (var deployment in stopping)
        {
            deployment.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(stopping.Select(d => d.Completion ?? Task.CompletedTask)), Task.Delay(wait, time));
    }

    private async Task RunAsync(Deployment deployment, DeployRequest request)
    {
        try
        {
            deployment.Finish(await deployer.DeployAsync(request, new UiProgress<StepUpdate>(deployment.Apply), deployment.Token));
        }
        catch (DeployException e)
        {
            deployment.Finish(e);
        }
        catch (OperationCanceledException e) when (deployment.Token.IsCancellationRequested)
        {
            deployment.Finish(new DeployException(deployment.CurrentStep, "Stopped.", e) { Canceled = true });
        }
        catch (Exception e)
        {
            // IDeployer promises DeployException; anything else is a bug, still shown on the deployment.
            deployment.Finish(new DeployException(deployment.CurrentStep, e.Message, e));
        }
        finally
        {
            running.Remove(deployment);
        }
    }
}
