using System.Text.Encodings.Web;
using System.Text.Json;
using MakerlandManager.Core.Hosts;

namespace MakerlandManager.Cli;

internal static class ExitCode
{
    public const int Failed = 1;
    public const int Usage = 2;
    public const int NotFound = 3;
    public const int SignInRequired = 4;
    public const int Canceled = 130;
}

internal static class Fail
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Says what went wrong on stderr, as text in a terminal and as one line of JSON when redirected.</summary>
    public static int With(int exitCode, string message)
    {
        var code = exitCode switch
        {
            ExitCode.Usage => "usage",
            ExitCode.NotFound => "notFound",
            ExitCode.SignInRequired => "signInRequired",
            ExitCode.Canceled => "canceled",
            _ => "failed",
        };
        Console.Error.WriteLine(Console.IsErrorRedirected ? JsonSerializer.Serialize(new { error = new { code, message } }, Json) : message);
        return exitCode;
    }

    public static int With(Exception e) => e switch
    {
        SignInRequiredException s => With(ExitCode.SignInRequired, SignIn.Explain(s)!),
        OperationCanceledException => With(ExitCode.Canceled, "Canceled."),
        InvalidDataException => With(ExitCode.Usage, e.Message),
        _ => With(ExitCode.Failed, e.Message),
    };
}
