using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NexusFree;

/// <summary>
/// A command started elevated as the signed-in authorized account instead of SYSTEM, for what belongs to that account:
/// winget, <c>HKCU</c>, its profile. SYSTEM takes the account's own elevated token (the one a UAC prompt would give it)
/// from its open session, so no password is asked or stored. The process runs in the dispatcher's own session: no window
/// can appear on the user's desktop. It is created suspended, for its caller to hold its process tree first.
/// </summary>
internal sealed unsafe partial class UserProcess : IDisposable
{
    private readonly SafeProcessHandle _process;
    private readonly AnonymousPipeServerStream _output, _error;
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ProcessWaitHandle _wait;
    private readonly RegisteredWaitHandle _registration;
    private nint _thread;
    private bool _resumed;

    /// <summary>Why the account's elevated token cannot be had; <see cref="LogCause"/> is for <c>elevation.log</c>.</summary>
    internal sealed class UnavailableException(string message, string logCause) : Exception(message)
    {
        internal string LogCause { get; } = logCause;
    }

    private UserProcess(ProcessInformation created, AnonymousPipeServerStream output, AnonymousPipeServerStream error)
    {
        _process = new SafeProcessHandle(created.Process, ownsHandle: true);
        _thread = created.Thread;
        _output = output;
        _error = error;
        _wait = new ProcessWaitHandle(_process);
        _registration = ThreadPool.RegisterWaitForSingleObject(_wait, (_, _) => _exited.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    internal nint Handle => _process.DangerousGetHandle();
    internal Stream Output => _output;
    internal Stream Error => _error;
    internal Task Exited => _exited.Task;

    internal int ExitCode => GetExitCodeProcess(_process, out uint code) ? unchecked((int)code) : throw new Win32Exception();

    internal bool Kill() => TerminateProcess(_process, (uint)Engine.CancelledExitCode) || Exited.IsCompleted;

    internal void Resume()
    {
        if (ResumeThread(_thread) == uint.MaxValue) throw new Win32Exception();
        _resumed = true;
    }

    /// <summary>Starts <paramref name="application"/> suspended, elevated as the account <paramref name="userSid"/>, its
    /// standard input closed and its outputs redirected.</summary>
    internal static UserProcess Start(string userSid, string application, IEnumerable<string> arguments)
    {
        nint token = ElevatedToken(userSid), environment = 0;
        AnonymousPipeServerStream? input = null, output = null, error = null;
        try
        {
            if (!CreateEnvironmentBlock(out environment, token, false)) throw new Win32Exception();
            input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            ProcessInformation created = Create(token, environment, application, CommandLine(application, arguments), ProfileOf(token),
                input.ClientSafePipeHandle.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle());
            UserProcess process;
            try { process = new UserProcess(created, output, error); }
            catch
            {
                TerminateProcess(created.Process, (uint)Engine.CancelledExitCode); // never left suspended
                throw;
            }
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            output = error = null; // owned by the process now
            return process;
        }
        finally
        {
            // The command's input ends at once, as for a command run under SYSTEM. The child's ends are closed first: once
            // read, Dispose leaves them open, and they are inheritable.
            foreach (AnonymousPipeServerStream? pipe in new[] { input, output, error })
            {
                pipe?.DisposeLocalCopyOfClientHandle();
                pipe?.Dispose();
            }
            if (environment != 0) DestroyEnvironmentBlock(environment);
            CloseHandle(token);
        }
    }

    /// <summary>Quoted as the C runtime reads them back; the arguments here hold no quote.</summary>
    private static string CommandLine(string application, IEnumerable<string> arguments)
    {
        var line = new StringBuilder().Append('"').Append(application).Append('"');
        foreach (string argument in arguments)
        {
            if (argument.AsSpan().ContainsAny(" \t\"")) throw new ArgumentException("An argument would need quoting.", nameof(arguments));
            line.Append(' ').Append(argument);
        }
        return line.ToString();
    }

    private static ProcessInformation Create(nint token, nint environment, string application, string commandLine, string? directory, nint input, nint output, nint error)
    {
        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        nint attributes = Marshal.AllocHGlobal(size);
        bool initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size)) throw new Win32Exception();
            initialized = true;
            // Only these three handles are inherited, whatever else the dispatcher has open.
            nint* handles = stackalloc nint[] { input, output, error };
            if (!UpdateProcThreadAttribute(attributes, 0, HandleList, handles, 3 * sizeof(nint), 0, 0)) throw new Win32Exception();
            char* line = stackalloc char[commandLine.Length + 1];
            commandLine.CopyTo(new Span<char>(line, commandLine.Length));
            line[commandLine.Length] = '\0';
            // An empty desktop name, not none: the account gets a hidden desktop of its own, SYSTEM's being closed to it.
            char desktop = '\0';
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo { Size = sizeof(StartupInfoEx), Desktop = &desktop, Flags = UseStandardHandles, Input = input, Output = output, Error = error },
                Attributes = attributes,
            };
            ProcessInformation created;
            if (!CreateProcessAsUserW(token, application, line, 0, 0, true, Suspended | UnicodeEnvironment | NoWindow | ExtendedStartup, environment, directory, &startup, &created))
                throw new Win32Exception();
            return created;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
        }
    }

    /// <summary>The elevated token of <paramref name="userSid"/>, from its open Windows session, moved to this process's
    /// session. The caller closes it.</summary>
    private static nint ElevatedToken(string userSid)
    {
        nint user = SessionToken(userSid);
        nint linked = 0;
        try
        {
            int type;
            if (!GetTokenInformation(user, TokenElevationType, &type, sizeof(int), out _)) throw new Win32Exception();
            nint source = user;
            if (type == ElevationTypeLimited)
            {
                if (!GetTokenInformation(user, TokenLinkedToken, &linked, sizeof(nint), out _)) throw new Win32Exception();
                source = linked;
            }
            // Administrator Protection elevates through a separate hidden account: its token is not this account's.
            if (SidOf(source) != userSid || !IsElevated(source)) throw new UnavailableException(Strings.NoElevatedToken, "the account has no elevated token of its own");
            if (!DuplicateTokenEx(source, MaximumAllowed, 0, SecurityImpersonation, TokenPrimary, out nint token)) throw new Win32Exception();
            uint session;
            if (!ProcessIdToSessionId((uint)Environment.ProcessId, &session) || !SetTokenInformation(token, TokenSessionId, &session, sizeof(uint)))
            {
                var failure = new Win32Exception();
                CloseHandle(token);
                throw failure;
            }
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");
            return token;
        }
        finally
        {
            if (linked != 0) CloseHandle(linked);
            CloseHandle(user);
        }
    }

    /// <summary>The token of the session <paramref name="userSid"/> is signed in to, open or locked or disconnected.</summary>
    private static nint SessionToken(string userSid)
    {
        if (!WTSEnumerateSessionsW(0, 0, 1, out SessionInfo* sessions, out int count)) throw new Win32Exception();
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (!WTSQueryUserToken(sessions[i].Id, out nint token)) continue; // nobody signed in to that one
                if (SidOf(token) == userSid) return token;
                CloseHandle(token);
            }
        }
        finally { WTSFreeMemory((nint)sessions); }
        throw new UnavailableException(Strings.UserNotSignedIn, "the authorized account is not signed in to Windows");
    }

    private static string? SidOf(nint token)
    {
        using var identity = new WindowsIdentity(token);
        return identity.User?.Value;
    }

    private static bool IsElevated(nint token)
    {
        uint elevated;
        return GetTokenInformation(token, TokenElevation, &elevated, sizeof(uint), out _) && elevated != 0;
    }

    private static string? ProfileOf(nint token)
    {
        char* path = stackalloc char[1024];
        uint length = 1024;
        return GetUserProfileDirectoryW(token, path, ref length) ? new string(path) : null;
    }

    private static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), AdjustPrivileges | QueryToken, out nint token)) return;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out long luid)) return;
            var state = new TokenPrivilege { Count = 1, Luid = luid, Attributes = PrivilegeEnabled };
            AdjustTokenPrivileges(token, false, &state, 0, 0, 0); // missing: CreateProcessAsUser says so
        }
        finally { CloseHandle(token); }
    }

    public void Dispose()
    {
        if (!_resumed) Kill(); // nothing else would ever end a process left suspended
        _registration.Unregister(null);
        _wait.Dispose();
        _output.Dispose();
        _error.Dispose();
        if (_thread != 0) CloseHandle(_thread);
        _thread = 0;
        _process.Dispose();
    }

    private sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(SafeProcessHandle process) => SafeWaitHandle = new SafeWaitHandle(process.DangerousGetHandle(), ownsHandle: false);
    }

    private const int TokenSessionId = 12, TokenElevationType = 18, TokenLinkedToken = 19, TokenElevation = 20;
    private const int ElevationTypeLimited = 3, SecurityImpersonation = 2, TokenPrimary = 1;
    private const uint MaximumAllowed = 0x02000000, AdjustPrivileges = 0x0020, QueryToken = 0x0008, PrivilegeEnabled = 2;
    private const uint Suspended = 0x4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000, UseStandardHandles = 0x100;
    private const nint HandleList = 0x00020002;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size; public char* Reserved, Desktop, Title;
        public uint X, Y, Width, Height, CharsX, CharsY, Fill, Flags; public ushort Show, Reserved2Size; public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public nint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilege { public int Count; public long Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo { public uint Id; public char* Station; public int State; }

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSEnumerateSessionsW(nint server, int reserved, int version, out SessionInfo* sessions, out int count);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint session, out nint token);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out nint environment, nint token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [LibraryImport("userenv.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint environment);

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetUserProfileDirectoryW(nint token, char* path, ref uint length);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(nint token, int kind, void* value, int length, out int needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetTokenInformation(nint token, int kind, void* value, int length);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateTokenEx(nint token, uint access, nint security, int level, int type, out nint copy);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(nint token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, TokenPrivilege* state, int length, nint previous, nint needed);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(nint token, string application, char* commandLine, nint processSecurity, nint threadSecurity,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string? directory, StartupInfoEx* startup, ProcessInformation* created);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, void* value, nint size, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint process, uint* session);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint ResumeThread(nint thread);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint code);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(nint process, uint code);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
