using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace RemoteControlHost;

internal enum ServiceInstallState { Unknown, NotInstalled, Stopped, Running }

internal enum SetupOutcome { Success, Cancelled, Failed }

internal sealed record SetupResult(SetupOutcome Outcome, string Message);

/// <summary>
/// Installs the full-control service into Program Files (a location only administrators can modify, so the
/// SYSTEM service never runs code a standard user could replace) and removes it again.
/// </summary>
internal static class ServiceInstaller
{
    private const string PolicySavedValue = "SavedSoftwareSASGeneration";
    private const string NoPolicy = "absent";

    internal static string InstallDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteControlHost");

    internal static string InstalledExecutable => Path.Combine(InstallDirectory, AgentProtocol.InstalledExecutableName);

    /// <summary>Queries the Service Control Manager; works for standard users.</summary>
    internal static ServiceInstallState QueryState()
    {
        var manager = Scm.OpenSCManagerW(null, null, Scm.ManagerConnect);
        if (manager == 0) return ServiceInstallState.Unknown;
        try
        {
            var service = Scm.OpenServiceW(manager, AgentProtocol.ServiceName, Scm.QueryStatus);
            if (service == 0)
                return Marshal.GetLastWin32Error() == Scm.ErrorServiceDoesNotExist
                    ? ServiceInstallState.NotInstalled : ServiceInstallState.Unknown;
            try
            {
                return Scm.QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<Scm.ServiceStatusProcess>(), out _)
                    ? status.CurrentState == Scm.Running ? ServiceInstallState.Running : ServiceInstallState.Stopped
                    : ServiceInstallState.Unknown;
            }
            finally { Scm.CloseServiceHandle(service); }
        }
        finally { Scm.CloseServiceHandle(manager); }
    }

    /// <summary>Starts an elevated copy of this executable that installs or removes the service.</summary>
    internal static async Task<SetupResult> RunElevatedAsync(bool uninstall, IEnumerable<string> allowedUsers, string? ffmpegPath)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The host executable path is unknown.");
        var resultFile = Path.Combine(Path.GetTempPath(), $"remote-control-setup-{Guid.NewGuid():N}.txt");
        var arguments = new List<string> { uninstall ? "--uninstall-service" : "--install-service", "--result-file", resultFile };
        foreach (var user in allowedUsers) arguments.AddRange(["--allow-user", user]);
        if (!uninstall && ffmpegPath is not null) arguments.AddRange(["--ffmpeg", ffmpegPath]);
        try
        {
            var code = await Elevation.RunElevatedAsync(executable, arguments);
            var message = File.Exists(resultFile) ? File.ReadAllText(resultFile).Trim() : "";
            return code switch
            {
                null => new SetupResult(SetupOutcome.Cancelled, "Administrator approval was declined."),
                0 => new SetupResult(SetupOutcome.Success, message),
                _ => new SetupResult(SetupOutcome.Failed, message.Length != 0 ? message : $"The setup failed (exit code {code})."),
            };
        }
        finally
        {
            try { File.Delete(resultFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static int RunInstallCommand(string[] args) => RunCommand(args, uninstall: false);

    internal static int RunUninstallCommand(string[] args) => RunCommand(args, uninstall: true);

    private static int RunCommand(string[] args, bool uninstall)
    {
        string? resultFile = null, ffmpeg = null;
        var users = new List<string>();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--result-file": resultFile = args[++i]; break;
                    case "--ffmpeg": ffmpeg = args[++i]; break;
                    case "--allow-user": users.Add(args[++i]); break;
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
            return 2;
        }
        try
        {
            if (!Elevation.IsElevated()) throw new InvalidOperationException("Administrator rights are required.");
            using var mutex = new Mutex(false, @"Global\RemoteControlHostSetup");
            if (!mutex.WaitOne(TimeSpan.FromSeconds(60))) throw new TimeoutException("Another setup is already running.");
            try
            {
                SecureDirectory.Reset(SecureDirectory.DataRoot);
                Directory.CreateDirectory(AgentProtocol.LogDirectory);
                HostLog.Start(true, AgentProtocol.LogDirectory, uninstall ? "uninstall" : "install");
                var message = uninstall ? Uninstall() : Install(users, ffmpeg);
                HostLog.Info(message);
                Report(resultFile, message);
                return 0;
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            HostLog.Error("Setup failed", ex);
            Report(resultFile, ex.Message);
            return 2;
        }
        finally { HostLog.StopAsync().GetAwaiter().GetResult(); }
    }

    private static void Report(string? resultFile, string message)
    {
        if (resultFile is null) return;
        try { File.WriteAllText(resultFile, message, Encoding.UTF8); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Install(IReadOnlyList<string> requestedUsers, string? ffmpegPath)
    {
        var source = Environment.ProcessPath ?? throw new InvalidOperationException("The host executable path is unknown.");
        if (string.Equals(Path.GetFileName(source), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the published host executable, not dotnet.exe.");
        if (string.Equals(Path.GetDirectoryName(source), InstallDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the setup from the downloaded host, not from the installed copy.");
        foreach (var user in requestedUsers)
            if (!ServiceConfiguration.IsAccountSid(user)) throw new ArgumentException("Invalid Windows account.");
        if (requestedUsers.Count == 0) throw new ArgumentException("At least one Windows account must be authorized.");
        ffmpegPath = ResolveFfmpeg(ffmpegPath);

        HostLog.Info($"Installing full control from '{source}' to '{InstallDirectory}'.");
        StopAndDelete(deleteService: false);
        ReplaceDirectory(InstallDirectory);
        CopyPayload(source, ffmpegPath);
        var users = ServiceConfiguration.LoadAllowedUsers();
        foreach (var user in requestedUsers) users.Add(user);
        WriteRegistry(users);
        EnableSoftwareSas();
        CreateOrUpdateService();
        StartAndVerify();
        return $"Full control is installed for {users.Count} Windows account(s).";
    }

    private static string Uninstall()
    {
        HostLog.Info("Removing full control.");
        StopAndDelete(deleteService: true);
        DeleteDirectory(InstallDirectory);
        RestoreSoftwareSas();
        using (var machine = ServiceConfiguration.OpenLocalMachine())
            machine.DeleteSubKeyTree(ServiceConfiguration.KeyPath, throwOnMissingSubKey: false);
        return "Full control was removed.";
    }

    private static string ResolveFfmpeg(string? requested)
    {
        var candidates = new List<string?> { requested, Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe") };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(directory.Trim('"'), "ffmpeg.exe"));
        var found = candidates.FirstOrDefault(path => !string.IsNullOrEmpty(path) && File.Exists(path));
        return found is null ? throw new FileNotFoundException("ffmpeg.exe was not found next to the host.") : Path.GetFullPath(found);
    }

    private static void ReplaceDirectory(string directory)
    {
        DeleteDirectory(directory);
        // Program Files children inherit the administrator-only ACL; setting it explicitly documents the intent.
        SecureDirectory.CreateSecurity().CreateDirectory(directory);
    }

    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void CopyPayload(string hostExecutable, string ffmpegPath)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [AgentProtocol.InstalledExecutableName] = hostExecutable,
            ["ffmpeg.exe"] = ffmpegPath,
        };
        // Shared FFmpeg builds need their DLLs; a framework-dependent host needs its assemblies.
        var ffmpegFolder = Path.GetDirectoryName(ffmpegPath)!;
        var windowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!ffmpegFolder.StartsWith(windowsFolder, StringComparison.OrdinalIgnoreCase))
            foreach (var library in Directory.EnumerateFiles(ffmpegFolder, "*.dll")) files.TryAdd(Path.GetFileName(library), library);
        // A framework-dependent host (development builds) keeps its assemblies beside the executable.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, typeof(ServiceInstaller).Assembly.GetName().Name + ".dll")))
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
                if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    files.TryAdd(Path.GetFileName(file), file);
        foreach (var (name, path) in files)
            CopyWithRetry(path, Path.Combine(InstallDirectory, name));
        var licenses = Path.Combine(AppContext.BaseDirectory, "LICENSE");
        if (File.Exists(licenses)) CopyWithRetry(licenses, Path.Combine(InstallDirectory, "LICENSE"));
        var licenseFolder = Path.Combine(AppContext.BaseDirectory, "licenses");
        if (Directory.Exists(licenseFolder))
            foreach (var file in Directory.EnumerateFiles(licenseFolder, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(InstallDirectory, "licenses", Path.GetRelativePath(licenseFolder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyWithRetry(file, target);
            }
    }

    private static void CopyWithRetry(string source, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(500); // Antivirus scanners briefly lock new executables.
            }
        }
    }

    private static void WriteRegistry(IEnumerable<string> users)
    {
        using var machine = ServiceConfiguration.OpenLocalMachine();
        using var key = machine.CreateSubKey(ServiceConfiguration.KeyPath);
        key.SetValue(ServiceConfiguration.AllowedUsersValue, users.ToArray(), RegistryValueKind.MultiString);
        key.SetValue("Version", typeof(ServiceInstaller).Assembly.GetName().Version?.ToString() ?? "", RegistryValueKind.String);
        key.SetValue("InstallDirectory", InstallDirectory, RegistryValueKind.String);
    }

    /// <summary>
    /// Windows only lets services send Ctrl+Alt+Del when the "Disable or enable software Secure Attention
    /// Sequence" policy allows it. The previous value is saved and restored on uninstall.
    /// </summary>
    private static void EnableSoftwareSas()
    {
        using var machine = ServiceConfiguration.OpenLocalMachine();
        using var policy = machine.CreateSubKey(ServiceConfiguration.SasPolicyKey);
        var current = policy.GetValue(ServiceConfiguration.SasPolicyValue);
        using (var own = machine.CreateSubKey(ServiceConfiguration.KeyPath))
            if (own.GetValue(PolicySavedValue) is null)
                own.SetValue(PolicySavedValue, current is int value ? value.ToString() : NoPolicy, RegistryValueKind.String);
        if (current is 1 or 3) return;
        policy.SetValue(ServiceConfiguration.SasPolicyValue, current is 2 ? 3 : 1, RegistryValueKind.DWord);
        HostLog.Info("Enabled the software Secure Attention Sequence policy for services.");
    }

    private static void RestoreSoftwareSas()
    {
        using var machine = ServiceConfiguration.OpenLocalMachine();
        using var own = machine.OpenSubKey(ServiceConfiguration.KeyPath);
        if (own?.GetValue(PolicySavedValue) is not string saved) return;
        using var policy = machine.CreateSubKey(ServiceConfiguration.SasPolicyKey);
        if (saved == NoPolicy) policy.DeleteValue(ServiceConfiguration.SasPolicyValue, throwOnMissingValue: false);
        else if (int.TryParse(saved, out var value)) policy.SetValue(ServiceConfiguration.SasPolicyValue, value, RegistryValueKind.DWord);
    }

    private static void CreateOrUpdateService()
    {
        var binaryPath = Elevation.QuoteArgument(InstalledExecutable) + " --service";
        var manager = Scm.OpenSCManagerW(null, null, Scm.ManagerAllAccess);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the Service Control Manager.");
        try
        {
            var service = Scm.OpenServiceW(manager, AgentProtocol.ServiceName, Scm.ServiceAllAccess);
            if (service == 0)
            {
                if (Marshal.GetLastWin32Error() != Scm.ErrorServiceDoesNotExist)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the service.");
                service = Scm.CreateServiceW(manager, AgentProtocol.ServiceName, AgentProtocol.ServiceDisplayName, Scm.ServiceAllAccess,
                    Scm.OwnProcess, Scm.AutoStart, Scm.ErrorNormal, binaryPath, null, 0, null, null, null);
                if (service == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create the service.");
            }
            else if (!Scm.ChangeServiceConfigW(service, Scm.NoChange, Scm.AutoStart, Scm.NoChange, binaryPath, null, 0, null, null, null,
                         AgentProtocol.ServiceDisplayName))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot update the service.");
            try
            {
                var description = new Scm.ServiceDescription
                {
                    Description = "Lets Remote Control Host show and control UAC prompts, Ctrl+Alt+Del, the lock screen and administrator windows for authorized Windows accounts.",
                };
                Scm.ChangeServiceDescription(service, 1, ref description);
                // Restart automatically if the service ever crashes.
                var actions = Marshal.AllocHGlobal(3 * Marshal.SizeOf<Scm.ScAction>());
                try
                {
                    for (var i = 0; i < 3; i++)
                        Marshal.StructureToPtr(new Scm.ScAction { Type = 1, Delay = 5000 }, actions + i * Marshal.SizeOf<Scm.ScAction>(), false);
                    var failure = new Scm.ServiceFailureActions { ResetPeriod = 86400, ActionsCount = 3, Actions = actions };
                    Scm.ChangeServiceFailureActions(service, 2, ref failure);
                }
                finally { Marshal.FreeHGlobal(actions); }
            }
            finally { Scm.CloseServiceHandle(service); }
        }
        finally { Scm.CloseServiceHandle(manager); }
    }

    private static void StartAndVerify()
    {
        var manager = Scm.OpenSCManagerW(null, null, Scm.ManagerConnect);
        var service = manager == 0 ? 0 : Scm.OpenServiceW(manager, AgentProtocol.ServiceName, Scm.ServiceAllAccess);
        if (service == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the installed service.");
        try
        {
            if (!Scm.StartServiceW(service, 0, 0) && Marshal.GetLastWin32Error() != Scm.ErrorServiceAlreadyRunning)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot start the service.");
            WaitForState(service, Scm.Running, TimeSpan.FromSeconds(30));
        }
        finally
        {
            Scm.CloseServiceHandle(service);
            Scm.CloseServiceHandle(manager);
        }
        // The service is running; make sure its control pipe answers.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", AgentProtocol.ControlPipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
                pipe.Connect(1000);
                var channel = new FrameChannel(pipe);
                channel.SendJsonAsync(new { op = "hello" }).GetAwaiter().GetResult();
                if (channel.ReceiveAsync().GetAwaiter().GetResult() is not null) return;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException) { }
            Thread.Sleep(250);
        }
        throw new TimeoutException("The service started but its control pipe did not answer.");
    }

    private static void StopAndDelete(bool deleteService)
    {
        var manager = Scm.OpenSCManagerW(null, null, Scm.ManagerConnect);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the Service Control Manager.");
        try
        {
            var service = Scm.OpenServiceW(manager, AgentProtocol.ServiceName, Scm.ServiceAllAccess);
            if (service == 0)
            {
                if (Marshal.GetLastWin32Error() == Scm.ErrorServiceDoesNotExist) return;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the service.");
            }
            try
            {
                if (Scm.ControlService(service, 1, out _) || Marshal.GetLastWin32Error() == Scm.ErrorServiceNotActive
                    || Marshal.GetLastWin32Error() == Scm.ErrorServiceMarkedForDelete)
                    WaitForState(service, Scm.Stopped, TimeSpan.FromSeconds(30));
                if (deleteService && !Scm.DeleteService(service)
                    && Marshal.GetLastWin32Error() != Scm.ErrorServiceMarkedForDelete)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot delete the service.");
            }
            finally { Scm.CloseServiceHandle(service); }
        }
        finally { Scm.CloseServiceHandle(manager); }
    }

    private static void WaitForState(nint service, int wanted, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < timeout)
        {
            if (Scm.QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<Scm.ServiceStatusProcess>(), out _)
                && status.CurrentState == wanted) return;
            Thread.Sleep(250);
        }
        throw new TimeoutException($"The service did not reach state {wanted} in time.");
    }

    /// <summary>Win32 Service Control Manager functions.</summary>
    internal static class Scm
    {
        internal const uint ManagerConnect = 0x1, ManagerAllAccess = 0xF003F, ServiceAllAccess = 0xF01FF, QueryStatus = 0x4;
        internal const uint OwnProcess = 0x10, AutoStart = 0x2, ErrorNormal = 0x1, NoChange = 0xFFFFFFFF;
        internal const int Stopped = 1, Running = 4;
        internal const int ErrorServiceDoesNotExist = 1060, ErrorServiceAlreadyRunning = 1056,
            ErrorServiceNotActive = 1062, ErrorServiceMarkedForDelete = 1072;

        [StructLayout(LayoutKind.Sequential)]
        internal struct ServiceStatusProcess
        {
            public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint,
                ProcessId, ServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ServiceStatusBasic
        {
            public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct ServiceDescription { public string? Description; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ScAction { public int Type; public uint Delay; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct ServiceFailureActions
        {
            public uint ResetPeriod;
            public string? RebootMessage;
            public string? Command;
            public uint ActionsCount;
            public nint Actions;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint OpenSCManagerW(string? machine, string? database, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint OpenServiceW(nint manager, string name, uint access);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern nint CreateServiceW(nint manager, string name, string displayName, uint access, uint type,
            uint startType, uint errorControl, string binaryPath, string? loadOrderGroup, nint tagId, string? dependencies,
            string? account, string? password);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ChangeServiceConfigW(nint service, uint type, uint startType, uint errorControl,
            string? binaryPath, string? loadOrderGroup, nint tagId, string? dependencies, string? account, string? password,
            string? displayName);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ChangeServiceConfig2W")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ChangeServiceDescription(nint service, uint level, ref ServiceDescription info);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ChangeServiceConfig2W")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ChangeServiceFailureActions(nint service, uint level, ref ServiceFailureActions info);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool StartServiceW(nint service, uint argc, nint argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ControlService(nint service, uint control, out ServiceStatusBasic status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryServiceStatusEx(nint service, int infoLevel, out ServiceStatusProcess status,
            uint size, out uint bytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteService(nint service);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseServiceHandle(nint handle);
    }
}
