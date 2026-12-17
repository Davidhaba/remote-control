using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RemoteControlHost;

/// <summary>
/// A process created with CreateProcess so it can start on a chosen desktop (FFmpeg on Winlogon) or inside
/// another session (the SYSTEM agent in the user's session). Dispose kills it and releases all handles.
/// </summary>
internal sealed class LaunchedProcess : IDisposable
{
    private readonly nint process;
    private readonly ChildProcessJob? job;
    private readonly FileStream? stderrStream;
    private readonly Queue<string> errors = new();
    private readonly TaskCompletionSource<int> exitCode = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEvent waitHandle;
    private readonly RegisteredWaitHandle registration;
    private readonly Task stderrTask = Task.CompletedTask;
    private int disposed;

    internal LaunchedProcess(nint process, int processId, ChildProcessJob? job, nint stderrRead)
    {
        this.process = process;
        ProcessId = processId;
        this.job = job;
        if (stderrRead != 0)
        {
            stderrStream = new FileStream(new SafeFileHandle(stderrRead, ownsHandle: true), FileAccess.Read, 1, isAsync: false);
            stderrTask = Task.Factory.StartNew(DrainStderr, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        waitHandle = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(process, ownsHandle: false) };
        registration = ThreadPool.RegisterWaitForSingleObject(
            waitHandle, static (state, _) => ((LaunchedProcess)state!).OnExited(), this, Timeout.Infinite, executeOnlyOnce: true);
        Exited = WaitForOutputAsync();
    }

    internal int ProcessId { get; }

    /// <summary>The exit code, available as soon as the process ends.</summary>
    internal Task<int> ExitCode => exitCode.Task;

    /// <summary>Completes after the process ended and its error output was read.</summary>
    internal Task Exited { get; }

    internal string ErrorDetail { get { lock (errors) return string.Join(" | ", errors); } }

    internal bool HasExited => exitCode.Task.IsCompleted;

    private void OnExited()
    {
        exitCode.TrySetResult(GetExitCodeProcess(process, out var code) ? unchecked((int)code) : -1);
    }

    private async Task WaitForOutputAsync()
    {
        await exitCode.Task.ConfigureAwait(false);
        try { await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
        catch { /* Diagnostics are best effort. */ }
    }

    private void DrainStderr()
    {
        var buffer = new byte[1024];
        try
        {
            int n;
            while ((n = stderrStream!.Read(buffer, 0, buffer.Length)) > 0)
            {
                var message = Encoding.UTF8.GetString(buffer, 0, n).Trim();
                if (message.Length == 0) continue;
                lock (errors)
                {
                    errors.Enqueue(message);
                    while (errors.Count > 8) errors.Dequeue();
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    internal void Kill()
    {
        if (Volatile.Read(ref disposed) != 0 || HasExited) return;
        TerminateProcess(process, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (!exitCode.Task.IsCompleted) TerminateProcess(process, 1);
        registration.Unregister(waitHandle);
        waitHandle.Dispose();
        // Closing the job last also ends any helper the process started.
        job?.Dispose();
        CloseHandle(process);
        try { stderrStream?.Dispose(); } catch (IOException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(nint process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

internal static class Win32Process
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint MaximumAllowed = 0x02000000;
    private const uint TokenAssignPrimary = 0x1, TokenDuplicate = 0x2, TokenImpersonate = 0x4, TokenQuery = 0x8,
        TokenAdjustPrivileges = 0x20, TokenAdjustDefault = 0x80, TokenAdjustSessionId = 0x100;
    private const int SecurityImpersonation = 2, TokenPrimary = 1, TokenImpersonation = 2, TokenSessionId = 12;

    /// <summary>Starts a process with this process's token on a specific desktop of WinSta0.</summary>
    internal static LaunchedProcess StartOnDesktop(string commandLine, string desktop, bool captureStandardError, string? workingDirectory = null) =>
        Create(commandLine, @"winsta0\" + desktop, captureStandardError, workingDirectory, token: 0);

    /// <summary>
    /// Starts a copy of this SYSTEM service's token inside another session. Only a service holds the
    /// privileges required (SeTcb, SeAssignPrimaryToken, SeIncreaseQuota).
    /// </summary>
    internal static LaunchedProcess StartAsSystemInSession(string commandLine, int sessionId, string? workingDirectory = null)
    {
        EnablePrivilege("SeTcbPrivilege");
        EnablePrivilege("SeAssignPrimaryTokenPrivilege");
        EnablePrivilege("SeIncreaseQuotaPrivilege");
        if (!OpenProcessToken(GetCurrentProcess(),
                TokenDuplicate | TokenAssignPrimary | TokenQuery | TokenAdjustDefault | TokenAdjustSessionId, out var own))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the service token.");
        nint primary = 0;
        try
        {
            if (!DuplicateTokenEx(own, MaximumAllowed, 0, SecurityImpersonation, TokenPrimary, out primary))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot duplicate the service token.");
            var session = (uint)sessionId;
            if (!SetTokenInformation(primary, TokenSessionId, ref session, sizeof(uint)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot assign the token to the user's session.");
            return Create(commandLine, @"winsta0\default", captureStandardError: false, workingDirectory, primary);
        }
        finally
        {
            if (primary != 0) CloseHandle(primary);
            CloseHandle(own);
        }
    }

    /// <summary>An impersonation copy of this service's token that belongs to another session (for SendSAS).</summary>
    internal static SafeAccessTokenHandle DuplicateTokenForSession(int sessionId)
    {
        EnablePrivilege("SeTcbPrivilege");
        if (!OpenProcessToken(GetCurrentProcess(),
                TokenDuplicate | TokenImpersonate | TokenQuery | TokenAdjustDefault | TokenAdjustSessionId, out var own))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the service token.");
        try
        {
            if (!DuplicateTokenEx(own, MaximumAllowed, 0, SecurityImpersonation, TokenImpersonation, out var copy))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot duplicate the service token.");
            var token = new SafeAccessTokenHandle(copy);
            var session = (uint)sessionId;
            if (!SetTokenInformation(copy, TokenSessionId, ref session, sizeof(uint)))
            {
                var error = Marshal.GetLastWin32Error();
                token.Dispose();
                throw new Win32Exception(error, "Cannot assign the token to the user's session.");
            }
            return token;
        }
        finally { CloseHandle(own); }
    }

    private static LaunchedProcess Create(string commandLine, string desktop, bool captureStandardError, string? workingDirectory, nint token)
    {
        var inheritable = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        nint stderrRead = 0, stderrWrite = 0, nul = 0;
        var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = desktop };
        try
        {
            if (captureStandardError)
            {
                if (!CreatePipe(out stderrRead, out stderrWrite, ref inheritable, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create the output pipe.");
                // Only the child's end may be inherited.
                SetHandleInformation(stderrRead, HandleFlagInherit, 0);
                nul = CreateFileW("NUL", GenericRead | GenericWrite, FileShareReadWrite, ref inheritable, OpenExisting, 0, 0);
                if (nul == -1) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot open the null device.");
                startup.dwFlags = StartfUseStdHandles;
                startup.hStdInput = nul;
                startup.hStdOutput = nul;
                startup.hStdError = stderrWrite;
            }
            var line = new StringBuilder(commandLine);
            var flags = CreateSuspended | CreateNoWindow;
            PROCESS_INFORMATION info;
            var created = token == 0
                ? CreateProcessW(null, line, 0, 0, captureStandardError, flags, 0, workingDirectory, ref startup, out info)
                : CreateProcessAsUserW(token, null, line, 0, 0, captureStandardError, flags, 0, workingDirectory, ref startup, out info);
            if (!created)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot start " + commandLine.Split(' ')[0].Trim('"') + ".");
            ChildProcessJob? job = null;
            try
            {
                // Join the kill-on-close job before the first instruction runs.
                job = new ChildProcessJob(info.hProcess);
                if (ResumeThread(info.hThread) == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot resume the new process.");
            }
            catch
            {
                TerminateProcess(info.hProcess, 1);
                job?.Dispose();
                CloseHandle(info.hProcess);
                throw;
            }
            finally { CloseHandle(info.hThread); }
            var readEnd = stderrRead;
            stderrRead = 0; // Ownership moves to the LaunchedProcess.
            return new LaunchedProcess(info.hProcess, info.dwProcessId, job, readEnd);
        }
        finally
        {
            if (stderrRead != 0) CloseHandle(stderrRead);
            if (stderrWrite != 0) CloseHandle(stderrWrite);
            if (nul != 0 && nul != -1) CloseHandle(nul);
        }
    }

    /// <summary>Enables a privilege that the process token already holds.</summary>
    internal static bool EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x2 };
            AdjustTokenPrivileges(token, false, ref privileges, 0, 0, 0);
            return Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES { public int nLength; public nint lpSecurityDescriptor; public int bInheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, nint environment,
        string? currentDirectory, ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(nint token, string? application, StringBuilder commandLine,
        nint processAttributes, nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags, nint environment, string? currentDirectory, ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out nint readPipe, out nint writePipe, ref SECURITY_ATTRIBUTES attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(string name, uint access, uint share, ref SECURITY_ATTRIBUTES attributes,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(nint token, uint access, nint attributes, int impersonationLevel,
        int tokenType, out nint newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(nint token, int informationClass, ref uint information, uint length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(nint token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TOKEN_PRIVILEGES newState, uint bufferLength, nint previousState, nint returnLength);
}
