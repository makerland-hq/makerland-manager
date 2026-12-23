# Third-party licenses

The Windows installer and the macOS package include other projects' work. Each installs a `licenses` folder with the files here, and with the license and notice files inside each NuGet package it ships, .NET's included, under `packages`.

This table covers the packages that have no license file inside them, as Homebrew's build of .NET doesn't. A build that ships another one fails until the package is added here.

| License | Packages |
| ------- | -------- |
| [ApplicationInsights.txt](ApplicationInsights.txt) | `Microsoft.ApplicationInsights` |
| [Avalonia.txt](Avalonia.txt) | `Avalonia`, `Avalonia.Desktop`, `Avalonia.FreeDesktop`, `Avalonia.FreeDesktop.AtSpi`, `Avalonia.HarfBuzz`, `Avalonia.Native`, `Avalonia.Remote.Protocol`, `Avalonia.Skia`, `Avalonia.Themes.Fluent`, `Avalonia.Win32`, `Avalonia.X11` |
| [Humanizer.txt](Humanizer.txt) | `Humanizer.Core` |
| Apache License 2.0, as in `LICENSE` | `JmesPath.Net`, `JmesPath.Net.Parser`, `Proof.Notes` |
| [Markdig.txt](Markdig.txt) | `Markdig.Signed` |
| [MicroCom.txt](MicroCom.txt) | `MicroCom.Runtime` |
| [Microsoft.Management.Infrastructure.txt](Microsoft.Management.Infrastructure.txt) | `Microsoft.Management.Infrastructure`, `Microsoft.Management.Infrastructure.Runtime.Unix` |
| [PowerShell.txt](PowerShell.txt) | `Microsoft.Management.Infrastructure.CimCmdlets`, `Microsoft.PowerShell.Commands.Diagnostics`, `Microsoft.PowerShell.Commands.Management`, `Microsoft.PowerShell.Commands.Utility`, `Microsoft.PowerShell.ConsoleHost`, `Microsoft.PowerShell.CoreCLR.Eventing`, `Microsoft.PowerShell.MarkdownRender`, `Microsoft.PowerShell.Native`, `Microsoft.PowerShell.SDK`, `Microsoft.PowerShell.Security`, `Microsoft.WSMan.Management`, `Microsoft.WSMan.Runtime`, `System.Management.Automation` |
| [Tmds.DBus.txt](Tmds.DBus.txt) | `Tmds.DBus.Protocol` |
| [YamlDotNet.txt](YamlDotNet.txt) | `YamlDotNet` |
| [dotnet.txt](dotnet.txt) | `Microsoft.AspNetCore.App.Runtime.osx-arm64`, `Microsoft.NETCore.App.Runtime.osx-arm64`, `Microsoft.Security.Extensions`, `Microsoft.Windows.Compatibility`, `System.CommandLine`, `System.Data.SqlClient` |

The app also includes the Poppins font, under the SIL Open Font License in [Poppins-OFL.txt](Poppins-OFL.txt).
