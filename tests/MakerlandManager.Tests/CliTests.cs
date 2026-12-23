using System.Text.Json;
using MakerlandManager.Cli;
using MakerlandManager.Core.Deployment;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Tests;

[Collection("Console")]
public class CliTests
{
    /// <summary>Runs <c>mm</c> with no settings, so nothing here can reach a host.</summary>
    private static async Task<(int Code, string Out, string Error)> Run(params string[] args)
    {
        var (output, error, settings) = (Console.Out, Console.Error, Environment.GetEnvironmentVariable("MM_SETTINGS"));
        using var newOutput = new StringWriter();
        using var newError = new StringWriter();
        try
        {
            Console.SetOut(newOutput);
            Console.SetError(newError);
            Environment.SetEnvironmentVariable("MM_SETTINGS", Path.Combine(Path.GetTempPath(), "mm-no-such-settings.json"));
            return (await Commands.RunAsync(args), newOutput.ToString(), newError.ToString());
        }
        finally
        {
            Console.SetOut(output);
            Console.SetError(error);
            Environment.SetEnvironmentVariable("MM_SETTINGS", settings);
        }
    }

    [Theory]
    [InlineData("vm", "show")]
    [InlineData("vm", "list", "--nonsense")]
    [InlineData("vm", "finish", "web01", "--result", "maybe")]
    [InlineData("vm", "create", "--spec", "x.yaml", "--cluster", "a", "--host", "b")]
    [InlineData("vm", "list")]
    public async Task AMistakeInTheCommandExitsWithTwo(params string[] args)
    {
        var (code, output, error) = await Run(args);
        Assert.Equal(ExitCode.Usage, code);
        Assert.Empty(output);
        Assert.NotEmpty(error);
    }

    [Fact]
    public async Task HelpIsNotAMistake() => Assert.Equal(0, (await Run("vm", "delete", "--help")).Code);

    [Fact]
    public async Task AQueryShapesTheOutput()
    {
        var value = new { Name = "web01", State = VmState.Off };
        var (output, writer) = (Console.Out, new StringWriter());
        Console.SetOut(writer);
        try
        {
            Assert.Equal(0, Output.Write("json", "[?state=='off'].name", new[] { value }, [value]));
        }
        finally
        {
            Console.SetOut(output);
        }

        Assert.Equal("web01", JsonDocument.Parse(writer.ToString()).RootElement[0].GetString());
        await Task.CompletedTask;
    }

    [Fact]
    public void ALibraryOneNodeReadsIsDeployedFromThere()
    {
        HostRef hv01 = HostRef.At("hv01.lab.example"), hv02 = HostRef.At("hv02.lab.example");
        var options = new PlacementOptions(new PlacementTarget("cl01", true, [hv01, hv02]), [], [], [], [new(hv01, 10, 40), new(hv02, 20, 40)], new Dictionary<string, string?>(), default);
        ImageLibrary shared = new("shared", @"C:\ClusterStorage\I", "cl01"), local = new("local", @"D:\I", "HV01");
        VmTarget any = VmTarget.OnCluster("cl01"), only01 = VmTarget.OnCluster("cl01", NodeAffinity.Of(["HV01"], [])), only02 = VmTarget.OnCluster("cl01", NodeAffinity.Of(["hv02"], []));
        Assert.Equal(hv02, options.BuildHost(any, shared, out _));
        Assert.Equal(hv01, options.BuildHost(any, local, out _));
        Assert.Equal(hv02, options.BuildHost(any, null, out _));
        Assert.Equal(hv01, options.BuildHost(only01, shared, out _));
        Assert.Null(options.BuildHost(only02, local, out var problem));
        Assert.Contains("local is only available on hv01", problem);
        Assert.Null(options.BuildHost(VmTarget.OnCluster("cl01", NodeAffinity.Of(["hv03"], [])), shared, out problem));
        Assert.Contains("allowed hosts answered: hv03", problem);
    }

    [Fact]
    public void ATargetOnTheCommandLineReplacesTheWholeOne()
    {
        var spec = VmTarget.OnCluster("cl01", NodeAffinity.Of(["hv01"], ["hv01"]));
        Assert.Equal("cl02", CreateCommand.TargetOf(spec, "cl02", null, [], []).ToString());
        Assert.Equal(VmTarget.OnHost("hv05"), CreateCommand.TargetOf(spec, null, "hv05", [], []));
        Assert.Equal("cl01; only on hv01, hv02; prefers hv01", CreateCommand.TargetOf(spec, null, null, ["hv01", "hv02"], []).ToString());
        Assert.Same(spec, CreateCommand.TargetOf(spec, null, null, [], []));
    }
}
