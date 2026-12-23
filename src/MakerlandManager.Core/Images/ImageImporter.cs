using System.Diagnostics;
using System.Globalization;
using MakerlandManager.Core.Hosts;
using MakerlandManager.Core.Inventory;

namespace MakerlandManager.Core.Images;

public sealed record ImportProgress(long SentBytes, long TotalBytes)
{
    public double Percent => TotalBytes == 0 ? 0 : 100.0 * SentBytes / TotalBytes;
}

public interface IImageImporter
{
    /// <summary>
    /// Copies a VHDX on this machine into <paramref name="library"/> through <paramref name="host"/>. It appears under
    /// its own name only once it's whole; a failed or canceled import leaves nothing in the library.
    /// </summary>
    Task ImportAsync(string file, ImageLibrary library, HostRef host, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>Sends one file to a host.</summary>
public interface IFileUpload
{
    /// <exception cref="IOException">It didn't all arrive.</exception>
    Task UploadAsync(string file, HostRef host, string destination, CancellationToken cancellationToken = default);
}

public sealed class ImageImporter(IHostSessions sessions, IFileUpload upload) : IImageImporter
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    public async Task ImportAsync(string file, ImageLibrary library, HostRef host, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(file);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"There's no file at {file}.");
        }

        if (!string.Equals(info.Extension, ".vhdx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("An image must be a .vhdx file.");
        }

        await sessions.CheckSignInAsync(cancellationToken);
        await using var session = await sessions.OpenAsync(host.Address, cancellationToken);
        var destination = $@"{library.Path.TrimEnd('\\')}\{info.Name}";
        var partial = $"{destination}.{Guid.NewGuid():N}.partial";
        await session.InvokeAsync(Check, new Dictionary<string, object?> { ["Folder"] = library.Path, ["Destination"] = destination, ["Size"] = info.Length }, cancellationToken);
        progress?.Report(new ImportProgress(0, info.Length));
        try
        {
            using var stopPolling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var polling = PollAsync(session, partial, info.Length, progress, stopPolling.Token);
            try
            {
                await upload.UploadAsync(file, host, partial, cancellationToken);
            }
            finally
            {
                await stopPolling.CancelAsync();
                await polling;
            }

            await session.InvokeAsync(Finish, new Dictionary<string, object?> { ["Partial"] = partial, ["Destination"] = destination, ["Size"] = info.Length }, CancellationToken.None);
        }
        catch
        {
            await RemoveAsync(host, partial);
            throw;
        }

        progress?.Report(new ImportProgress(info.Length, info.Length));
    }

    private async Task PollAsync(IHostSession session, string partial, long total, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        try
        {
            while (progress is not null)
            {
                await Task.Delay(PollInterval, cancellationToken);
                var size = (await session.InvokeAsync(Size, new Dictionary<string, object?> { ["Path"] = partial }, cancellationToken)).SingleOrDefault();
                if (size is not null)
                {
                    progress.Report(new ImportProgress(Convert.ToInt64(size.BaseObject, CultureInfo.InvariantCulture), total));
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or HostCommandException)
        {
            // Progress is a nicety; the upload says how it went.
        }
    }

    /// <summary>On a session of its own, since the import's may be why it failed.</summary>
    private async Task RemoveAsync(HostRef host, string partial)
    {
        try
        {
            await using var session = await sessions.OpenAsync(host.Address, CancellationToken.None);
            await session.InvokeAsync(Remove, new Dictionary<string, object?> { ["Path"] = partial }, CancellationToken.None);
        }
        catch (HostCommandException)
        {
        }
    }

    private const string Check = """
        param([string]$Folder, [string]$Destination, [long]$Size)
        $ErrorActionPreference = 'Stop'
        if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "There's no folder $Folder." }
        if (Test-Path -LiteralPath $Destination) { throw "$Destination already exists." }
        $volume = Get-Volume -FilePath $Folder -ErrorAction SilentlyContinue
        if ($volume -and $volume.SizeRemaining -lt $Size + 10GB) { throw "$Folder has $([math]::Round($volume.SizeRemaining / 1GB)) GB free, too little for this image." }
        """;

    private const string Size = """
        param([string]$Path)
        (Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue).Length
        """;

    private const string Finish = """
        param([string]$Partial, [string]$Destination, [long]$Size)
        $ErrorActionPreference = 'Stop'
        $arrived = (Get-Item -LiteralPath $Partial).Length
        if ($arrived -ne $Size) { throw "Only $arrived of $Size bytes arrived." }
        Move-Item -LiteralPath $Partial -Destination $Destination
        """;

    private const string Remove = """
        param([string]$Path)
        Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
        """;
}

/// <summary>Uploads with the system's <c>sftp</c>, which signs in as <c>ssh</c> does.</summary>
public sealed class SftpUpload(Func<string?> userName) : IFileUpload
{
    public async Task UploadAsync(string file, HostRef host, string destination, CancellationToken cancellationToken = default)
    {
        if (destination.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new IOException("Images can't be imported to a library on a network share.");
        }

        var start = new ProcessStartInfo("sftp")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(userName(), host))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Start(start);
        await using var stop = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        });
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.StandardInput.WriteAsync(Batch(file, destination));
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended before reading its commands; its exit code and error say why.
        }

        await process.WaitForExitAsync(CancellationToken.None);
        await output;
        var said = (await error).Trim();
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            throw new IOException($"{host.Name}: the upload failed. {(said.Length > 0 ? said : $"sftp exited with {process.ExitCode}.")}");
        }
    }

    public static IReadOnlyList<string> Arguments(string? user, HostRef host) =>
        ["-b", "-", "-o", "BatchMode=yes", .. user is { Length: > 0 } ? new[] { "-o", $"User={user}" } : [], host.Address];

    /// <summary>sftp's own command, in which a Windows path is <c>/C:/folder/file</c>.</summary>
    public static string Batch(string file, string destination) =>
        $"put {Quote(file)} {Quote("/" + destination.Replace('\\', '/'))}\n";

    private static string Quote(string path) => "\"" + path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static Process Start(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new IOException($"Couldn't run sftp: {e.Message}", e);
        }
    }
}
