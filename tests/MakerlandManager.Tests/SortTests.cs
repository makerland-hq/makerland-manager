using MakerlandManager.App.ViewModels;
using MakerlandManager.Core.Inventory;
using MakerlandManager.Tests.Fixtures;

namespace MakerlandManager.Tests;

public class SortTests
{
    private static VmSummary Vm(string name, string host = "hv01", string? ip = null, long memoryGb = 4, Provisioning provisioning = Provisioning.None, VmState state = VmState.Running) =>
        new(name, Guid.NewGuid(), state, host, null, 2, memoryGb << 30, ip, null, provisioning);

    private static string[] Sorted(VmSort sort, params VmSummary[] vms) => vms.Order(sort).Select(v => v.Name).ToArray();

    [Fact]
    public void NamesSortByTheValueOfTheirNumbers() =>
        Assert.Equal(["hv2", "hv10", "HV11"], Sorted(new VmSort(), Vm("hv10"), Vm("HV11"), Vm("hv2")));

    [Fact]
    public void AddressesSortByValueWithBlanksLastEitherWay()
    {
        VmSummary[] vms = [Vm("a", ip: "10.20.0.10"), Vm("b"), Vm("c", ip: "10.20.0.9"), Vm("d", ip: "10.21.0.2")];
        Assert.Equal(["c", "a", "d", "b"], Sorted(new VmSort(VmColumn.IPv4), vms));
        Assert.Equal(["d", "a", "c", "b"], Sorted(new VmSort(VmColumn.IPv4, Descending: true), vms));
    }

    [Fact]
    public void TiesFallBackToTheName() =>
        Assert.Equal(["a", "b", "c"], Sorted(new VmSort(VmColumn.Host, Descending: true), Vm("c"), Vm("a"), Vm("b")));

    [Fact]
    public void ProvisioningPutsFailuresFirst() =>
        Assert.Equal(["f", "p", "i", "c", "n"], Sorted(new VmSort(VmColumn.Provisioning),
            Vm("n"), Vm("c", provisioning: Provisioning.Complete), Vm("i", provisioning: Provisioning.IdentityOnly),
            Vm("p", provisioning: Provisioning.Pending), Vm("f", provisioning: Provisioning.Failed)));

    [Fact]
    public void ClickingAColumnSortsByItThenTurnsItRound()
    {
        var sort = new VmSort();
        Assert.Equal(new VmSort(VmColumn.Size), sort = sort.By(VmColumn.Size));
        Assert.Equal(new VmSort(VmColumn.Size, true), sort = sort.By(VmColumn.Size));
        Assert.Equal(new VmSort(VmColumn.Host), sort.By(VmColumn.Host));
    }

    [Fact]
    public async Task TheTableFollowsTheSortAndKeepsItAcrossRefreshes() => await Headless.Session.Dispatch(async () =>
    {
        var model = SampleLab.Main();
        await model.RefreshAsync();
        Assert.True(model.Headers.Name.Ascending);

        model.SortCommand.Execute("Size");
        model.SortCommand.Execute("Size");
        Assert.Equal((true, false), (model.Headers.Size.Descending, model.Headers.Name.IsActive));
        Assert.Equal(16L << 30, model.Vms[0].Vm.MemoryBytes);

        await model.RefreshAsync();
        var memory = model.Vms.Select(v => v.Vm.MemoryBytes).ToList();
        Assert.Equal(memory.OrderDescending(), memory);
        return true;
    }, CancellationToken.None);
}

public class ShowCommandTests
{
    [Theory]
    [InlineData("web-01", "web-01", "web-01")]
    [InlineData("my vm; $(id)", "'my vm; $(id)'", "'my vm; $(id)'")]
    [InlineData("it's", @"'it'\''s'", "'it''s'")]
    [InlineData("a\u2019; b", "'a\u2019; b'", "'a\u2019\u2019; b'")]
    public void TheCopiedCommandQuotesTheName(string name, string unix, string powerShell)
    {
        var row = new VmRowViewModel(new VmSummary(name, Guid.Empty, VmState.Running, "hv01", null, 2, 2L << 30, null, null, Provisioning.None));
        Assert.Equal($"mm vm show --name {unix} -o json", row.ShowCommand(powerShell: false));
        Assert.Equal($"mm vm show --name {powerShell} -o json", row.ShowCommand(powerShell: true));
    }
}

public class ImageInfoTests
{
    [Theory]
    [InlineData(@"linux-server\1a2b3c4\Virtual Hard Disks\linux-server.vhdx", "linux-server", "1a2b3c4")]
    [InlineData(@"windows-server\5d6e7f8-dirty\windows-server.vhdx", "windows-server", "5d6e7f8-dirty")]
    [InlineData(@"linux-server\Virtual Hard Disks\linux-server.vhdx", "linux-server", null)]
    [InlineData("linux-server.vhdx", "linux-server", null)]
    public void NamesAndVersionsComeFromPackersFolders(string path, string name, string? version)
    {
        var image = new MakerlandManager.Core.Inventory.ImageInfo(path, null, 0, DateTimeOffset.UnixEpoch, null);
        Assert.Equal((name, version), (image.Name, image.Version));
    }
}
