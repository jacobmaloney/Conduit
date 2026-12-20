using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using System.Text;
using Conduit.Connectors.ActiveDirectory;
using Microsoft.Win32.SafeHandles;

namespace Conduit.Web.Services;

/// <summary>
/// Starts one process as a named Windows account, for <see cref="PowerShellProcess"/>. Windows only.
/// <para>The account is signed in first, as a batch job and in no other way (an account without the batch sign-in
/// right on this server is refused, and the reason names the right); the secret is copied into one unmanaged buffer for that call and
/// the buffer is zeroed before it is freed. With the token, the process is created directly (CreateProcessAsUser),
/// suspended: its own environment block for that account, the account's profile loaded where Windows allows it, a
/// window station of its own, the system folder as its working folder, and ONLY the three pipe handles inherited, so
/// nothing else this service holds open reaches a process of another account. It is put into a job object that kills
/// every process in it when the job's last handle closes, before its first instruction runs; so every process the
/// script started ends when the run ends, times out or is cancelled, when the started process is disposed, and when
/// this service itself stops. Making the pipes through creating the process is done under
/// <see cref="PowerShellProcess.ProcessCreationLock"/>, so no other process this service starts can inherit them.</para>
/// <para>A service that is not allowed to create a process with another account's token (it is not LocalSystem and
/// lacks the privilege) falls back to the Windows secondary sign-in service, through <see cref="Process"/>. That
/// process cannot be created suspended: it is put into a kill-on-close job of its own right after it starts, and when
/// Windows refuses that it is stopped and the start is refused.</para>
/// <para>The account in the result is read from the token of the process that was started, never from the request.
/// Nothing here logs, and no message made here holds the secret: a failure is a Windows error code put into words.</para>
/// </summary>
public sealed class WindowsAccountProcessStarter : IAccountProcessStarter
{
    public static readonly WindowsAccountProcessStarter Instance = new();

    public const string NotWindows = "A process is started as another account only on Windows.";
    public const string AccountNotConfirmed = "The account the process was started under could not be read, so the process was stopped.";
    public const string NotContained =
        "The process could not be contained (Windows refused to put it in a job that ends every process it starts), so it was stopped.";

    /// <summary>The Windows error for an account without the right to the kind of sign-in asked for.</summary>
    public const int ErrorLogonTypeNotGranted = 1385;

    private const int ErrorPrivilegeNotHeld = 1314;
    private const int ErrorLogonFailure = 1326;

    public AccountProcessStart Start(ProcessStartInfo startInfo, PowerShellAccount account)
    {
        if (!OperatingSystem.IsWindows()) return new AccountProcessStart(null, null, NotWindows);

        var token = SignIn(account, out var signInError);
        if (token is null) return new AccountProcessStart(null, SignInReason(signInError), null);

        using (token)
        {
            try
            {
                return new AccountProcessStart(StartWithToken(token, startInfo, loadProfile: true), null, null);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorPrivilegeNotHeld)
            {
                // This service may not hand another account's token to a new process: the secondary sign-in service can.
            }
            catch (Exception ex) when (ex is Win32Exception or SecurityException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                return new AccountProcessStart(null, null, ex.Message);
            }
        }
        return StartWithSecondarySignIn(startInfo, account);
    }

    // ── Signing the account in ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The Windows reasons that are a refusal of the sign-in itself, put into words by <see cref="SignInReason"/>.</summary>
    private static bool IsSignInRefusal(int error) =>
        error is ErrorLogonFailure or 1327 or 1328 or 1329 or 1330 or 1331 or ErrorLogonTypeNotGranted or 1311 or 1793 or 1907 or 1909;

    /// <summary>A Windows sign-in refusal in words. Built from the error code alone; nothing of the request is in it.</summary>
    public static string SignInReason(int error) => error switch
    {
        ErrorLogonFailure => "the user name or password is incorrect",
        1327 => "a restriction on the account prevents the sign-in",
        1328 => "the account is not allowed to sign in at this time",
        1329 => "the account is not allowed to sign in to this computer",
        1330 => "the account's password has expired",
        1331 => "the account is disabled",
        ErrorLogonTypeNotGranted => "the account is not allowed to sign in as a batch job on this job server (grant it Log on as a batch job)",
        1311 => "no domain controller could be reached to sign the account in",
        1793 => "the account has expired",
        1907 => "the account's password must be changed before it can sign in",
        1909 => "the account is locked out",
        _ => $"Windows refused the sign-in (error {error})",
    };

    private const int Logon32LogonBatch = 4;
    private const int Logon32ProviderDefault = 0;

    /// <summary>
    /// The account's primary token from a batch sign-in, or null with Windows' error. One attempt, one kind: no other
    /// kind of sign-in is tried. The secret lives in one unmanaged buffer for the call and the buffer is zeroed before
    /// it is freed, whatever happened.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static SafeAccessTokenHandle? SignIn(PowerShellAccount account, out int error)
    {
        error = 0;
        var (user, domain) = AdLdapBinder.SplitDownLevelLogonName(account.Username);
        var secret = account.Secret;
        var bytes = (secret.Length + 1) * sizeof(char);
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            for (var i = 0; i < secret.Length; i++) Marshal.WriteInt16(buffer, i * sizeof(char), secret[i]);
            Marshal.WriteInt16(buffer, secret.Length * sizeof(char), 0);

            if (LogonUser(user, domain, buffer, Logon32LogonBatch, Logon32ProviderDefault, out var token))
                return token;
            error = Marshal.GetLastWin32Error();
            token?.Dispose();
            return null;
        }
        finally
        {
            for (var i = 0; i < bytes; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ── The fallback: the secondary sign-in service ─────────────────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private static AccountProcessStart StartWithSecondarySignIn(ProcessStartInfo startInfo, PowerShellAccount account)
    {
        var (user, domain) = AdLdapBinder.SplitDownLevelLogonName(account.Username);
        using var secure = new SecureString();
        foreach (var c in account.Secret) secure.AppendChar(c);
        secure.MakeReadOnly();

        startInfo.UserName = user;
        startInfo.Domain = domain ?? "";
        startInfo.Password = secure;
        startInfo.LoadUserProfile = true;
        startInfo.WorkingDirectory = Environment.SystemDirectory;

        SafeKernelHandle job;
        try
        {
            job = CreateKillOnCloseJob();
        }
        catch (Win32Exception)
        {
            startInfo.Password = null;
            return new AccountProcessStart(null, null, NotContained);
        }

        var process = new Process { StartInfo = startInfo };
        try
        {
            lock (PowerShellProcess.ProcessCreationLock) process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            job.Dispose();
            return IsSignInRefusal(ex.NativeErrorCode)
                ? new AccountProcessStart(null, SignInReason(ex.NativeErrorCode), null)
                : new AccountProcessStart(null, null, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or SecurityException)
        {
            process.Dispose();
            job.Dispose();
            return new AccountProcessStart(null, null, ex.Message);
        }
        finally
        {
            startInfo.Password = null;
        }

        // Not created suspended (the secondary sign-in service cannot be asked to), so contained at once: from here on
        // every process it starts is in the job too, and all of them end when the job's handle closes.
        if (!AssignProcessToJobObject(job, process.Handle))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            process.Dispose();
            job.Dispose();
            return new AccountProcessStart(null, null, NotContained);
        }

        var ranAs = AccountOf(process.Handle);
        if (ranAs is null)
        {
            TerminateJobObject(job, 1);
            process.Dispose();
            job.Dispose();
            return new AccountProcessStart(null, null, AccountNotConfirmed);
        }
        return new AccountProcessStart(new JobStartedProcess(process, job, ranAs), null, null);
    }

    /// <summary>
    /// A job object that ends every process in it when its last handle is closed: when the run disposes it, and when
    /// this service's own process ends for any reason, since Windows closes the handle then.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static SafeKernelHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return job;
    }

    /// <summary>
    /// Puts a running process into the same kind of job both starts use (<see cref="CreateKillOnCloseJob"/>) and
    /// hands back the job's handle: disposing it ends the process and every process it started after this call.
    /// Null when Windows refuses. The starts above do this themselves; this is how the tests hold the job to it with a
    /// process of this same account.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SafeHandle? ContainInKillOnCloseJob(Process process)
    {
        SafeKernelHandle job;
        try
        {
            job = CreateKillOnCloseJob();
        }
        catch (Win32Exception)
        {
            return null;
        }
        if (AssignProcessToJobObject(job, process.Handle)) return job;
        job.Dispose();
        return null;
    }

    /// <summary>A process from the secondary sign-in service, held in its kill-on-close job.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class JobStartedProcess : IStartedProcess
    {
        private readonly Process _process;
        private readonly SafeKernelHandle _job;

        public JobStartedProcess(Process process, SafeKernelHandle job, string ranAs)
        {
            _process = process;
            _job = job;
            RanAs = ranAs;
        }

        public string? RanAs { get; }
        public StreamWriter StandardInput => _process.StandardInput;
        public StreamReader StandardOutput => _process.StandardOutput;
        public StreamReader StandardError => _process.StandardError;
        public int ExitCode => _process.ExitCode;
        public Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);
        public void KillTree() => TerminateJobObject(_job, 1);
        public void WaitForExit(int milliseconds) => _process.WaitForExit(milliseconds);

        public void Dispose()
        {
            // The run has waited for (or stopped) the main process by now. Closing the job ends whatever is still in
            // it: a process the script left running, or the main process itself if it somehow still runs.
            _job.Dispose();
            _process.Dispose();
        }
    }

    // ── The direct start with a token ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates the process of <paramref name="startInfo"/> under <paramref name="token"/> (a primary token) with
    /// redirected standard handles. Throws <see cref="Win32Exception"/> when Windows refuses a step; nothing is left
    /// running then. Public so the start itself can be exercised with a token the caller already holds.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IStartedProcess StartWithToken(SafeAccessTokenHandle token, ProcessStartInfo startInfo, bool loadProfile)
    {
        var identity = new WindowsIdentity(token.DangerousGetHandle());   // holds its own copy of the token
        var profile = IntPtr.Zero;
        SafeFileHandle? inRead = null, inWrite = null, outRead = null, outWrite = null, errRead = null, errWrite = null;
        SafeProcessHandle? process = null;
        SafeKernelHandle? job = null;
        IntPtr environment = IntPtr.Zero, attributes = IntPtr.Zero, handleList = IntPtr.Zero, desktop = IntPtr.Zero;
        var attributesReady = false;
        var information = default(PROCESS_INFORMATION);
        var started = false;
        try
        {
            if (loadProfile)
            {
                var slash = identity.Name.LastIndexOf('\\');
                var info = new PROFILEINFO { dwSize = Marshal.SizeOf<PROFILEINFO>(), dwFlags = ProfileNoUi, lpUserName = identity.Name[(slash + 1)..] };
                // Without the profile Windows PowerShell still starts, on the default one; so a refusal here is not the end.
                if (LoadUserProfile(identity.AccessToken, ref info)) profile = info.hProfile;
            }

            // The job every process of this run will be in; closing its handle ends them all.
            job = CreateKillOnCloseJob();

            // The account's own environment. Never this service's: its variables are not that account's to read.
            if (!CreateEnvironmentBlock(out environment, token, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            // From the first inheritable pipe end to closing this service's copies of the child's ends, no other
            // process of this service is created: none can inherit what is meant for this one.
            lock (PowerShellProcess.ProcessCreationLock)
            {
                try
                {
                    CreateInheritablePipe(out inRead, out inWrite, parentEnd: 1);
                    CreateInheritablePipe(out outRead, out outWrite, parentEnd: 0);
                    CreateInheritablePipe(out errRead, out errWrite, parentEnd: 0);

                    // Only these three handles are inherited, whatever else this service has open and inheritable.
                    handleList = Marshal.AllocHGlobal(3 * IntPtr.Size);
                    Marshal.WriteIntPtr(handleList, 0, inRead.DangerousGetHandle());
                    Marshal.WriteIntPtr(handleList, IntPtr.Size, outWrite.DangerousGetHandle());
                    Marshal.WriteIntPtr(handleList, 2 * IntPtr.Size, errWrite.DangerousGetHandle());
                    var size = IntPtr.Zero;
                    InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                    attributes = Marshal.AllocHGlobal(size);
                    if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    attributesReady = true;
                    if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)ProcThreadAttributeHandleList, handleList, (IntPtr)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    // An empty desktop name: Windows gives the account's sign-in session a window station of its own
                    // instead of this service's, which that account may not open.
                    desktop = Marshal.StringToHGlobalUni("");
                    var startup = new STARTUPINFOEX();
                    startup.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
                    startup.StartupInfo.lpDesktop = desktop;
                    startup.StartupInfo.dwFlags = StartfUseStdHandles;
                    startup.StartupInfo.hStdInput = inRead.DangerousGetHandle();
                    startup.StartupInfo.hStdOutput = outWrite.DangerousGetHandle();
                    startup.StartupInfo.hStdError = errWrite.DangerousGetHandle();
                    startup.lpAttributeList = attributes;

                    // The same file and the same arguments as the service-account start; nothing of the account is added.
                    var commandLine = new StringBuilder(startInfo.FileName.Length + startInfo.Arguments.Length + 4)
                        .Append('"').Append(startInfo.FileName).Append("\" ").Append(startInfo.Arguments);

                    if (!CreateProcessAsUser(token, startInfo.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                            CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent,
                            environment, Environment.SystemDirectory, ref startup, out information))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    process = new SafeProcessHandle(information.hProcess, ownsHandle: true);
                }
                finally
                {
                    // This service's copies of the child's ends: the child holds its own now, or was never made.
                    inRead?.Dispose();
                    outWrite?.Dispose();
                    errWrite?.Dispose();
                }
            }

            // In the job before its first instruction runs, so every process it ever starts is in it too.
            if (!AssignProcessToJobObject(job, information.hProcess)) throw new Win32Exception(Marshal.GetLastWin32Error());

            // Whose process this is, from the process itself; the token it was created with says the same.
            var ranAs = AccountOf(information.hProcess) ?? identity.Name;

            var result = new TokenStartedProcess(process, job, ranAs,
                new StreamWriter(new FileStream(inWrite, FileAccess.Write, 4096, false), new UTF8Encoding(false)) { AutoFlush = true },
                new StreamReader(new FileStream(outRead, FileAccess.Read, 4096, false), Encoding.UTF8),
                new StreamReader(new FileStream(errRead, FileAccess.Read, 4096, false), Encoding.UTF8),
                identity, profile);
            if (ResumeThread(information.hThread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            started = true;
            return result;
        }
        finally
        {
            if (information.hThread != IntPtr.Zero) CloseHandle(information.hThread);
            if (attributesReady) DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (desktop != IntPtr.Zero) Marshal.FreeHGlobal(desktop);
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (!started)
            {
                if (process is not null)
                {
                    TerminateProcess(information.hProcess, 1);
                    process.Dispose();
                }
                job?.Dispose();
                inWrite?.Dispose();
                outRead?.Dispose();
                errRead?.Dispose();
                if (profile != IntPtr.Zero) UnloadUserProfile(identity.AccessToken, profile);
                identity.Dispose();
            }
        }
    }

    /// <summary>The account a running process belongs to, read from its token; null when it cannot be read.</summary>
    [SupportedOSPlatform("windows")]
    private static string? AccountOf(IntPtr process)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
        {
            token?.Dispose();
            return null;
        }
        using (token)
        {
            try
            {
                using var owner = new WindowsIdentity(token.DangerousGetHandle());
                return string.IsNullOrWhiteSpace(owner.Name) ? null : owner.Name;
            }
            catch (Exception ex) when (ex is SecurityException or ArgumentException or UnauthorizedAccessException or IdentityNotMappedException)
            {
                return null;
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateInheritablePipe(out SafeFileHandle read, out SafeFileHandle write, int parentEnd)
    {
        var security = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        if (!CreatePipe(out read, out write, ref security, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        // The end this service keeps is not for the child.
        if (!SetHandleInformation(parentEnd == 0 ? read : write, HandleFlagInherit, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>A process created with a token: its handle, its job, its three pipes, and the profile loaded for it.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class TokenStartedProcess : IStartedProcess
    {
        private readonly SafeProcessHandle _process;
        private readonly SafeKernelHandle _job;
        private readonly WindowsIdentity _identity;
        private readonly IntPtr _profile;

        public TokenStartedProcess(SafeProcessHandle process, SafeKernelHandle job, string ranAs,
            StreamWriter standardInput, StreamReader standardOutput, StreamReader standardError, WindowsIdentity identity, IntPtr profile)
        {
            _process = process;
            _job = job;
            RanAs = ranAs;
            StandardInput = standardInput;
            StandardOutput = standardOutput;
            StandardError = standardError;
            _identity = identity;
            _profile = profile;
        }

        public string? RanAs { get; }
        public StreamWriter StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }

        public int ExitCode => GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1;

        public async Task WaitForExitAsync(CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var wait = new ProcessWaitHandle(_process);
            var registration = ThreadPool.RegisterWaitForSingleObject(wait, (_, _) => done.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                using var cancelled = ct.Register(() => done.TrySetCanceled(ct));
                await done.Task;
            }
            finally
            {
                registration.Unregister(null);
            }
        }

        public void KillTree() => TerminateJobObject(_job, 1);

        public void WaitForExit(int milliseconds) => WaitForSingleObject(_process, (uint)Math.Max(0, milliseconds));

        public void Dispose()
        {
            try { StandardInput.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* the pipe is gone */ }
            StandardOutput.Dispose();
            StandardError.Dispose();
            // The run has waited for (or stopped) the main process by now. Closing the job ends whatever is still in
            // it: a process the script left running, or the main process itself if it somehow still runs. The
            // profile is unloaded only once the process is gone.
            _job.Dispose();
            WaitForSingleObject(_process, 5000);
            _process.Dispose();
            if (_profile != IntPtr.Zero) UnloadUserProfile(_identity.AccessToken, _profile);
            _identity.Dispose();
        }

        private sealed class ProcessWaitHandle : WaitHandle
        {
            public ProcessWaitHandle(SafeProcessHandle process) =>
                SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
        }
    }

    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeKernelHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    // ── Windows ─────────────────────────────────────────────────────────────────────────────────────────────────

    private const int HandleFlagInherit = 1;
    private const int StartfUseStdHandles = 0x100;
    private const uint CreateSuspended = 0x4, CreateUnicodeEnvironment = 0x400, ExtendedStartupInfoPresent = 0x00080000, CreateNoWindow = 0x08000000;
    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const uint TokenQuery = 0x0008;
    private const int ProfileNoUi = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    /// <summary>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE: every process in the job ends when the job's last handle closes.</summary>
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROFILEINFO
    {
        public int dwSize, dwFlags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpUserName, lpProfilePath, lpDefaultPath, lpServerName, lpPolicyPath;
        public IntPtr hProfile;
    }

    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(string lpszUsername, string? lpszDomain, IntPtr lpszSecret, int dwLogonType, int dwLogonProvider, out SafeAccessTokenHandle phToken);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUser(SafeAccessTokenHandle hToken, string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, SafeAccessTokenHandle hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("userenv.dll", EntryPoint = "LoadUserProfileW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LoadUserProfile(SafeAccessTokenHandle hToken, ref PROFILEINFO lpProfileInfo);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnloadUserProfile(SafeAccessTokenHandle hToken, IntPtr hProfile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle hObject, int dwMask, int dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeKernelHandle CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeKernelHandle hJob, int jobObjectInfoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeKernelHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeKernelHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr hThread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
