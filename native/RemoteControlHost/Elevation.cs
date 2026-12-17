using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace RemoteControlHost;

internal static class Elevation
{
    /// <summary>ERROR_CANCELLED: the user declined the UAC consent prompt.</summary>
    internal const int ErrorCancelled = 1223;

    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool IsSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem;
    }

    internal static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The current Windows user has no SID.");
    }

    /// <summary>Runs an executable with administrator rights after a UAC prompt.</summary>
    /// <returns>The exit code, or null when the user declined the prompt.</returns>
    internal static async Task<int?> RunElevatedAsync(
        string executable, IEnumerable<string> arguments, CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(executable)
        {
            Arguments = JoinArguments(arguments),
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
        };
        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the elevated process.");
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            return null;
        }
    }

    internal static string JoinArguments(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(QuoteArgument));

    /// <summary>Quotes one argument following the CommandLineToArgvW rules.</summary>
    internal static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return argument;
        var quoted = new StringBuilder("\"");
        for (var index = 0; ; index++)
        {
            var backslashes = 0;
            while (index < argument.Length && argument[index] == '\\')
            {
                index++;
                backslashes++;
            }
            if (index == argument.Length)
            {
                quoted.Append('\\', backslashes * 2);
                break;
            }
            if (argument[index] == '"') quoted.Append('\\', backslashes * 2 + 1).Append('"');
            else quoted.Append('\\', backslashes).Append(argument[index]);
        }
        return quoted.Append('"').ToString();
    }
}
