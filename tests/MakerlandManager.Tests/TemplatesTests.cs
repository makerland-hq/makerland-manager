using MakerlandManager.Core;

namespace MakerlandManager.Tests;

public class TemplatesTests
{
    [Theory]
    [InlineData(Templates.LinuxUserData)]
    [InlineData(Templates.WindowsProvision)]
    public void EveryTemplateIsEmbedded(string name) => Assert.NotEmpty(Templates.Read(name));
}
