using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace RemoteControlHost;

/// <summary>
/// The LocalSystem service. It owns no screen or input logic: it starts the SYSTEM desktop agent inside the
/// session of an authorized user on request and sends the Secure Attention Sequence (Ctrl+Alt+Del).
/// The Service Control Manager contract is implemented directly so no extra package is required.
/// </summary>
internal sealed class WindowsServiceHost
{
    private const int ServiceWin32OwnProcess = 0x10;
    private const int StateStopped = 1, StateStartPending = 2, StateStopPending = 3, StateRunning = 4;
    private const int AcceptStop = 0x1, AcceptShutdown = 0x4;
    private const int ControlStop = 1, ControlInterrogate = 4, ControlShutdown = 5;
    private const int NoError = 0, ErrorCallNotImplemented = 120;

    // The SCM keeps these function pointers; the delegates must outlive the process.
    private readonly ServiceMainDelegate serviceMain;
    private readonly HandlerExDelegate handler;
    private readonly ManualResetEventSlim stopRequested = new(false);
    private nint statusHandle;
    private int checkpoint;
    private CancellationTokenSource? stop;
    private AgentSupervisor? supervisor;
    private ControlServer? server;

    private WindowsServiceHost()
    {
        serviceMain = ServiceMain;
        handler = Handler;
    }

    /// <summary>Runs the service until the SCM stops it. Fails when not started by the SCM.</summary>
    internal static int Run(string[] args)
    {
        try
        {
            SecureDirectory.Ensure(AgentProtocol.LogDirectory);
            HostLog.Start(args.Contains("--debug"), AgentProtocol.LogDirectory, "service");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Trace.WriteLine("Service logging disabled: " + ex.Message);
        }
        try
        {
            using (var identity = WindowsIdentity.GetCurrent()) _ = identity.User;
            var host = new WindowsServiceHost();
            var table = new[]
            {
                new ServiceTableEntry { Name = AgentProtocol.ServiceName, Proc = Marshal.GetFunctionPointerForDelegate(host.serviceMain) },
                default,
            };
            if (!StartServiceCtrlDispatcherW(table))
            {
                var error = Marshal.GetLastWin32Error();
                HostLog.Error($"The service dispatcher failed (error {error}). Use --install-service; the service is started by Windows.");
                return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            HostLog.Error("The service failed", ex);
            return 1;
        }
        finally { HostLog.StopAsync().GetAwaiter().GetResult(); }
    }

    private void ServiceMain(int argc, nint argv)
    {
        statusHandle = RegisterServiceCtrlHandlerExW(AgentProtocol.ServiceName, handler, 0);
        if (statusHandle == 0) return;
        ReportStatus(StateStartPending, 0, 15000);
        HostLog.Info($"Service {typeof(WindowsServiceHost).Assembly.GetName().Version} starting; protocol {AgentProtocol.Version}.");
        try
        {
            stop = new CancellationTokenSource();
            supervisor = new AgentSupervisor();
            server = new ControlServer(supervisor);
            server.Start(stop.Token);
        }
        catch (Exception ex)
        {
            HostLog.Error("The service could not start", ex);
            ReportStatus(StateStopped, 0, 0, exitCode: 1);
            return;
        }
        ReportStatus(StateRunning, AcceptStop | AcceptShutdown, 0);
        HostLog.Info("Service ready.");
        stopRequested.Wait();
        HostLog.Info("Service stopping.");
        ReportStatus(StateStopPending, 0, 10000);
        stop.Cancel();
        server.Dispose();
        supervisor.Dispose();
        ReportStatus(StateStopped, 0, 0);
    }

    private int Handler(int control, int eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case ControlStop:
            case ControlShutdown:
                stopRequested.Set();
                return NoError;
            case ControlInterrogate:
                return NoError;
            default:
                return ErrorCallNotImplemented;
        }
    }

    private void ReportStatus(int state, int controlsAccepted, int waitHintMs, int exitCode = 0)
    {
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess, CurrentState = state, ControlsAccepted = controlsAccepted,
            Win32ExitCode = exitCode, CheckPoint = state is StateStartPending or StateStopPending ? ++checkpoint : 0,
            WaitHint = waitHintMs,
        };
        SetServiceStatus(statusHandle, ref status);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ServiceMainDelegate(int argc, nint argv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int HandlerExDelegate(int control, int eventType, nint eventData, nint context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        public nint Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] table);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint RegisterServiceCtrlHandlerExW(string serviceName, HandlerExDelegate handler, nint context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(nint handle, ref ServiceStatus status);
}

/// <summary>Serves hello/open_agent/send_sas requests from user-level hosts on the control pipe.</summary>
internal sealed class ControlServer : IDisposable
{
    private readonly AgentSupervisor supervisor;
    private readonly SemaphoreSlim concurrency = new(8, 8);
    private long lastSas;
    private Task loop = Task.CompletedTask;

    internal ControlServer(AgentSupervisor supervisor) => this.supervisor = supervisor;

    internal void Start(CancellationToken stop)
    {
        // Creating the first instance fails if another process already owns the name, so a squatter
        // cannot pose as the service for hosts that connect later.
        var first = CreatePipe(firstInstance: true);
        loop = Task.Run(() => AcceptLoopAsync(first, stop), CancellationToken.None);
    }

    private static NamedPipeServerStream CreatePipe(bool firstInstance)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(AgentProtocol.ControlPipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (firstInstance ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            16 * 1024, 16 * 1024, security);
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await pipe.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException)
            {
                pipe.Dispose();
                return;
            }
            catch (Exception ex)
            {
                HostLog.Error("Control pipe accept failed", ex);
                pipe.Dispose();
                try { await Task.Delay(500, stop); pipe = CreatePipe(firstInstance: false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            var connected = pipe;
            // Keep a listening instance available at all times.
            pipe = CreatePipe(firstInstance: false);
            if (!concurrency.Wait(0))
            {
                connected.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(connected, stop); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    HostLog.Error("Control request failed: " + ex);
                }
                finally
                {
                    connected.Dispose();
                    concurrency.Release();
                }
            }, CancellationToken.None);
        }
        pipe.Dispose();
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var channel = new FrameChannel(pipe);
        var frame = await channel.ReceiveAsync(timeout.Token);
        if (frame is not { Kind: AgentProtocol.JsonFrame }) return;

        if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var clientSession))
        {
            HostLog.Error($"Could not identify control pipe client (Win32 error {Marshal.GetLastWin32Error()}).");
            return;
        }
        string? sid = null;
        pipe.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            sid = identity.User?.Value;
        });
        var authorized = sid is not null && ServiceConfiguration.LoadAllowedUsers().Contains(sid);

        using var document = AgentProtocol.ParseJson(frame.Value.Payload);
        var op = document.RootElement.ReadText("op");
        object response;
        switch (op)
        {
            case "hello":
                response = new
                {
                    ok = true, version = typeof(ControlServer).Assembly.GetName().Version?.ToString() ?? "",
                    protocol = AgentProtocol.Version, authorized, sas = ServiceConfiguration.SasAllowedForServices,
                    session = (int)clientSession,
                };
                break;
            case "open_agent":
                if (!authorized) response = Failure("not_authorized", "This Windows account is not authorized for full control.");
                else
                {
                    try { response = new { ok = true, pipe = await supervisor.EnsureAgentAsync((int)clientSession, sid!, timeout.Token) }; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        HostLog.Error("Cannot start the desktop agent", ex);
                        response = Failure("agent_unavailable", ex.Message);
                    }
                }
                break;
            case "send_sas":
                if (!authorized) response = Failure("not_authorized", "This Windows account is not authorized for full control.");
                else if (Environment.TickCount64 - Interlocked.Exchange(ref lastSas, Environment.TickCount64) < 1500)
                    response = Failure("rate_limited", "Ctrl+Alt+Del was requested too quickly.");
                else
                {
                    var error = SecureAttention.Send((int)clientSession);
                    response = error is null ? new { ok = true } : Failure(error, "Windows did not accept the secure attention request.");
                }
                break;
            default:
                response = Failure("unknown_operation", "Unknown operation.");
                break;
        }
        await channel.SendJsonAsync(response, timeout.Token);
    }

    private static object Failure(string error, string message) => new { ok = false, error, message };

    public void Dispose()
    {
        try { loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
        concurrency.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint sessionId);
}

/// <summary>Starts, tracks and stops one SYSTEM desktop agent per user session.</summary>
internal sealed class AgentSupervisor : IDisposable
{
    private sealed record Agent(LaunchedProcess Process, string PipeName, string UserSid);

    private readonly object sync = new();
    private readonly Dictionary<int, Agent> agents = [];
    private readonly string executable = Environment.ProcessPath
        ?? throw new InvalidOperationException("The service executable path is unknown.");

    internal async Task<string> EnsureAgentAsync(int sessionId, string userSid, CancellationToken cancellationToken)
    {
        if (sessionId <= 0) throw new InvalidOperationException("Full control needs an interactive Windows session.");
        var directory = new DirectoryInfo(Path.GetDirectoryName(executable)!);
        if (!SecureDirectory.IsLockedDown(directory))
            throw new UnauthorizedAccessException($"'{directory.FullName}' can be modified by non-administrators; reinstall the service.");

        Agent agent;
        lock (sync)
        {
            agents.TryGetValue(sessionId, out Agent? existing);
            if (existing is not null
                && (existing.Process.HasExited || !string.Equals(existing.UserSid, userSid, StringComparison.OrdinalIgnoreCase)))
            {
                existing.Process.Dispose();
                agents.Remove(sessionId);
                existing = null;
            }
            if (existing is null)
            {
                existing = Launch(sessionId, userSid);
                agents[sessionId] = existing;
            }
            agent = existing;
        }
        await WaitUntilListeningAsync(agent, cancellationToken);
        return agent.PipeName;
    }

    private Agent Launch(int sessionId, string userSid)
    {
        var pipeName = AgentProtocol.AgentPipePrefix + sessionId + "." + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var commandLine = Elevation.JoinArguments([executable, "--desktop-agent", "--pipe", pipeName, "--user-sid", userSid])
            + (HostLog.DebugEnabled ? " --debug" : "");
        var process = Win32Process.StartAsSystemInSession(commandLine, sessionId, Path.GetDirectoryName(executable));
        HostLog.Info($"Started desktop agent {process.ProcessId} in session {sessionId}.");
        return new Agent(process, pipeName, userSid);
    }

    private static async Task WaitUntilListeningAsync(Agent agent, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(20))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (agent.Process.HasExited)
                throw new IOException("The desktop agent exited before it was ready (see the service and agent logs).");
            if (WaitNamedPipeW(@"\\.\pipe\" + agent.PipeName, 50)) return;
            await Task.Delay(50, cancellationToken);
        }
        throw new TimeoutException("The desktop agent did not become ready.");
    }

    public void Dispose()
    {
        lock (sync)
        {
            foreach (var agent in agents.Values) agent.Process.Dispose();
            agents.Clear();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipeW(string name, uint timeout);
}

/// <summary>
/// Simulates Ctrl+Alt+Del. Only a service may do this, and only when the "Disable or enable software Secure
/// Attention Sequence" policy allows services. The call is made on behalf of the requesting session.
/// </summary>
internal static class SecureAttention
{
    /// <returns>Null on success, otherwise a short error code.</returns>
    internal static string? Send(int sessionId)
    {
        if (!ServiceConfiguration.SasAllowedForServices) return "sas_policy_disabled";
        try
        {
            using var token = Win32Process.DuplicateTokenForSession(sessionId);
            WindowsIdentity.RunImpersonated(token, () => SendSAS(false));
            HostLog.Info($"Sent the secure attention sequence to session {sessionId}.");
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostLog.Error("Cannot send the secure attention sequence", ex);
            return "sas_failed";
        }
    }

    [DllImport("sas.dll")]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}
