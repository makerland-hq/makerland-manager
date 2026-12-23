using MakerlandManager.App.Services;
using MakerlandManager.App.ViewModels;

namespace MakerlandManager.Tests.Fixtures;

public static class SampleLab
{
    /// <summary>The app's services on the sample inventory, with the mock-up's jobs.</summary>
    public static AppServices Services(double pace = 1, Func<SampleInventory, SimulatedVms>? vms = null)
    {
        var sample = new SampleInventory();
        var services = new AppServices(sample, sample, new SimulatedDeployer(sample) { Pace = pace }, vms?.Invoke(sample) ?? new SimulatedVms(sample), new NoImports());
        foreach (var job in SampleInventory.Jobs())
        {
            services.Jobs.Add(job);
        }

        return services;
    }

    public static MainViewModel Main(double pace = 1) => new(Services(pace));
}
