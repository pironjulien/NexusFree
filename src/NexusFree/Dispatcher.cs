using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NexusFree;

/// <summary>
/// The SYSTEM side of NexusFree (<c>NexusFree.exe --dispatch</c>), the only action of the scheduled task "NexusFree".
/// For each request of the inbox: moved to staging (out of the authorized account's reach), refused unless its file
/// belongs to the authorized account, Administrators or SYSTEM, run in PowerShell, and answered in the outbox under a
/// temporary name renamed once complete. The spool is never created here: without the ACLs of SystemSetup, any
/// account could write to it.
/// </summary>
internal sealed class Dispatcher
{
    internal const string SystemSid = "S-1-5-18";
    internal const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>After the shell exits, how long its output pipes may stay open (a background grandchild that inherited
    /// them) before the answer is written with what arrived.</summary>
    internal static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(5);

    // Sent before the command: no progress records, no ANSI colour codes (this session's, and NO_COLOR for the programs
    // it starts, PowerShell 7 included), and PowerShell's own output written in UTF-8 to standard output and error.
    // [Console]::OutputEncoding, which PowerShell uses to decode a native program's output captured in a variable or a
    // pipe, keeps the console code page: the OEM page that sc.exe, iisreset and the other native programs write (forced
    // to UTF-8, it turned their accents into replacement characters nobody could read back).
    private const string Prelude = "$ProgressPreference = 'SilentlyContinue'; $env:NO_COLOR = '1'; if ($PSStyle) { $PSStyle.OutputRendering = 'PlainText' }; "
        + "$OutputEncoding = [Text.UTF8Encoding]::new($false); & { $utf8 = [Text.UTF8Encoding]::new($false); "
        + "$out = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8); $out.AutoFlush = $true; [Console]::SetOut($out); "
        + "$err = [IO.StreamWriter]::new([Console]::OpenStandardError(), $utf8); $err.AutoFlush = $true; [Console]::SetError($err) }; ";

    /// <summary>
    /// Added after the command, whose exit code PowerShell alone would reduce to 0 or 1: an installer's 3010 ("done,
    /// restart needed") came back as 1. Reached only when the command ends by itself without its own <c>exit</c>, and
    /// does something only when its last statement failed: the native program's code is passed on, unless the failure
    /// is that statement's own PowerShell error (then 1, as before: <c>$LASTEXITCODE</c> would be an earlier program's).
    /// The error is located against the last statement of <paramref name="ast"/>, the parsed command, this one excluded.
    /// Two line breaks first: they end a trailing comment and a trailing backtick.
    /// </summary>
    private static string Epilogue(string ast) =>
        "\n\nif (-not $?) { Set-StrictMode -Off; $nfLast = " + ast + ".EndBlock.Statements; $nfLast = $nfLast[$nfLast.Count - 2].Extent; "
        + "$nfError = if ($Error.Count) { $Error[0] }; $nfAt = $nfError.InvocationInfo; "
        + "if ($LASTEXITCODE -and (-not $nfError -or $nfError.FullyQualifiedErrorId -like 'NativeCommandError*' -or $nfAt.ScriptName -like '*.ps1' "
        + "-or $nfAt.ScriptLineNumber -lt $nfLast.StartLineNumber "
        + "-or ($nfAt.ScriptLineNumber -eq $nfLast.StartLineNumber -and $nfAt.OffsetInLine -lt $nfLast.StartColumnNumber))) { exit $LASTEXITCODE }; exit 1 }";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>The longest a command may run. The SYSTEM task itself has no time limit any more (its 30 minutes ended
    /// the dispatcher without an answer): the dispatcher ends a command that is still running after this time, and
    /// answers it as such. A result is kept as long (<see cref="Engine.AnswerLifetime"/>).</summary>
    internal static readonly TimeSpan CommandLimit = TimeSpan.FromHours(24);

    /// <summary>The exit code of a command ended at <see cref="CommandLimit"/> (128 + 9, as a killed process reports).</summary>
    internal const int LimitExitCode = 137;

    /// <summary>The longest command line Windows starts a process with.</summary>
    internal const int CommandLineLimit = 32767;

    /// <summary>The size past which <c>elevation.log</c> is renamed <c>elevation.log.1</c> (replacing the previous one) and
    /// a new log is started: the two files keep at most about twice this.</summary>
    internal const long LogLimit = 1024 * 1024;

    private readonly string _inbox, _staging, _outbox, _logs, _logFile;
    private readonly HashSet<string> _owners;
    private readonly string _shell;
    private readonly TimeSpan _commandLimit;
    private readonly long _logLimit;
    private readonly string? _userSid;

    internal Dispatcher(string spoolDir, IEnumerable<string> allowedOwners, string shell, TimeSpan? commandLimit = null, long? logLimit = null, string? userSid = null)
    {
        _userSid = userSid;
        _commandLimit = commandLimit ?? CommandLimit;
        _logLimit = logLimit ?? LogLimit;
        _inbox = Path.Combine(spoolDir, "inbox");
        _staging = Path.Combine(spoolDir, "staging");
        _outbox = Path.Combine(spoolDir, "outbox");
        _logs = Path.Combine(spoolDir, "logs");
        _logFile = Path.Combine(_logs, "elevation.log");
        _owners = new HashSet<string>(allowedOwners, StringComparer.OrdinalIgnoreCase);
        _shell = shell;
    }

    /// <summary>
    /// The installed dispatcher: the real spool, the account authorized in the <c>config.json</c> next to the engine
    /// (%ProgramFiles%\NexusFree, writable by SYSTEM and Administrators only), Administrators and SYSTEM (the owner of
    /// a file created from an elevated session). Returns 1 without running anything when no account is authorized.
    /// </summary>
    internal static async Task<int> RunInstalledAsync()
    {
        string configFile = Path.Combine(AppContext.BaseDirectory, "config.json");
        string? authorized = ReadAuthorizedSid(configFile);
        var dispatcher = new Dispatcher(Engine.SpoolDir, authorized is null ? [] : [authorized, AdministratorsSid, SystemSid], FindPowerShell(), userSid: authorized);
        if (!dispatcher.SpoolReady()) return 1;
        if (authorized is null)
        {
            dispatcher.Log($"No authorized account in {configFile}: run install.ps1 -Apply again.", "ERROR");
            return 1;
        }
        return await dispatcher.RunAsync();
    }

    /// <summary>The authorized account's SID from <c>config.json</c> (<c>{"userSid": "S-1-5-21-..."}</c>), or null when
    /// the file is missing, unreadable or does not hold a valid SID.</summary>
    internal static string? ReadAuthorizedSid(string configFile)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(configFile, Encoding.UTF8)) is not JsonObject config) return null;
            if (config["userSid"] is not JsonValue value || value.GetValueKind() != JsonValueKind.String) return null;
            return new SecurityIdentifier(value.GetValue<string>()).Value; // throws on a malformed SID
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    /// <summary>PowerShell 7 when installed (its machine-wide folder, then the system PATH), else Windows PowerShell.</summary>
    internal static string FindPowerShell() => FindPowerShell(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"),
        Environment.GetEnvironmentVariable("PATH") ?? "");

    /// <summary><paramref name="machineWide"/> when it exists, else the first <c>pwsh.exe</c> of <paramref name="path"/>
    /// that only administrators can change, else Windows PowerShell. The shell runs under SYSTEM: a PATH folder where
    /// an ordinary account can write (a tool installed at the root of a drive, for instance) never provides it.</summary>
    internal static string FindPowerShell(string machineWide, string path)
    {
        if (File.Exists(machineWide)) return machineWide;
        foreach (string entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue; // never a relative PATH entry under SYSTEM
            string candidate = Path.Combine(directory, "pwsh.exe");
            if (File.Exists(candidate) && OnlyAdministratorsCanChange(directory) && OnlyAdministratorsCanChange(candidate)) return candidate;
        }
        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    // Changing a file or a folder's content, or the rights that protect it; the last two are GENERIC_WRITE and GENERIC_ALL.
    private const FileSystemRights ChangeRights = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x40000000 | (FileSystemRights)0x10000000;

    /// <summary>True when the file or folder belongs to SYSTEM, Administrators or TrustedInstaller and its ACL lets no
    /// other account change it (entries that only apply to what is created inside are not about it). False when its
    /// rights cannot be read.</summary>
    internal static bool OnlyAdministratorsCanChange(string path)
    {
        try
        {
            FileSystemSecurity acl = Directory.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            static bool Trusted(string? sid) => sid is SystemSid or AdministratorsSid or TrustedInstallerSid;
            if (!Trusted(acl.GetOwner(typeof(SecurityIdentifier))?.Value)) return false;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
                if ((rule.FileSystemRights & ChangeRights) != 0 && !Trusted(rule.IdentityReference.Value)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            return false;
        }
    }

    internal bool SpoolReady() =>
        Directory.Exists(_inbox) && Directory.Exists(_staging) && Directory.Exists(_outbox) && Directory.Exists(_logs);

    /// <summary>Answers every request waiting in the inbox. Returns 1 when the spool is incomplete, else 0.</summary>
    internal async Task<int> RunAsync()
    {
        if (!SpoolReady()) return 1;
        RemoveOrphans();
        string[] pending;
        try { pending = Directory.GetFiles(_inbox, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Inbox unreadable ({ex.GetType().Name}): {ex.Message}", "ERROR");
            return 1;
        }

        foreach (string request in pending)
        {
            if (!request.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            await HandleAsync(request);
        }
        return 0;
    }

    /// <summary>Removes from staging what a dispatcher ended before its answer (a shutdown) left there: a request, or
    /// its script, holds a command's text and nobody would ever remove it. A file is an orphan when no dispatcher holds
    /// the running marker of its request.</summary>
    internal int RemoveOrphans()
    {
        int removed = 0;
        string[] staged;
        try { staged = Directory.GetFiles(_staging); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        foreach (string file in staged)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (Engine.RunningSince(Path.Combine(_outbox, id + Engine.RunningExtension)) is not null) continue;
            try
            {
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (removed > 0) Log($"Removed {removed} file(s) left in staging by an interrupted run");
        return removed;
    }

    private async Task HandleAsync(string request)
    {
        string id = Path.GetFileNameWithoutExtension(request);
        string staged = Path.Combine(_staging, id + ".json");
        string stopRequest = Path.Combine(_inbox, id + Engine.CancelExtension);
        // Held from before the request leaves the inbox until after its answer: its caller reads "running" from it.
        FileStream? marker = HoldRunningMarker(id);
        try
        {
            // Out of the inbox first: the authorized account can no longer change or replace it.
            File.Move(request, staged, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another dispatcher instance took it (the task runs instances in parallel), its caller withdrew it, or it
            // is still being written.
            marker?.Dispose();
            Log($"Could not move {Path.GetFileName(request)} to staging ({ex.GetType().Name}): {ex.Message}", "ERROR");
            return;
        }
        // Held by another instance that lost the race for this request, and lets go of it at once: taken then, or the
        // command would run while its caller reads "interrupted".
        for (int attempt = 0; marker is null && attempt < 40; attempt++)
        {
            await Task.Delay(25);
            marker = HoldRunningMarker(id);
        }
        using FileStream? running = marker;

        DateTimeOffset started = DateTimeOffset.Now;
        bool success = false, stopped = false, limitReached = false;
        string script = Path.Combine(_staging, id + ".ps1");
        int exitCode = 1;
        string output = "", error = "";
        int errorOutputAt = -1;
        try
        {
            string owner = OwnerOf(staged);
            if (!_owners.Contains(owner)) throw new DispatchException(Strings.RequestRefused(owner), $"its file belongs to {owner}, not to the authorized account");

            string command;
            bool asUser;
            try { (command, asUser) = ReadCommand(File.ReadAllText(staged, Encoding.UTF8)); }
            // Logged by position only: the parser's message can quote the request's text.
            catch (JsonException ex) { throw new DispatchException(Strings.RequestUnreadable(ex.Message), $"unreadable JSON (line {ex.LineNumber}, byte {ex.BytePositionInLine})"); }

            // Never the command itself: it can hold credentials or private administrative data.
            if (StopRequested(stopRequest))
            {
                stopped = true;
                Log($"Request {id} stopped at its caller's request before it started");
            }
            else
            {
                Log(asUser ? $"Running request {id} as the signed-in user" : $"Running request {id}");
                var clock = Stopwatch.StartNew();
                (exitCode, output, stopped, errorOutputAt) = await RunCommandAsync(command, () =>
                {
                    if (StopRequested(stopRequest)) return true;
                    return limitReached = clock.Elapsed >= _commandLimit;
                }, script, asUser);
                success = !stopped && exitCode == 0;
                string duration = DurationText(clock.Elapsed);
                Log(!stopped ? $"Request {id} finished (ExitCode: {exitCode}) in {duration}"
                    : limitReached ? $"Request {id} stopped at the limit of {LimitText(_commandLimit)} in {duration}"
                    : $"Request {id} stopped at its caller's request in {duration}");
            }
            if (stopped && limitReached)
            {
                stopped = false; // not its caller's doing
                exitCode = LimitExitCode;
                error = Strings.LimitReached(LimitText(_commandLimit));
            }
            else if (stopped)
            {
                exitCode = Engine.CancelledExitCode;
                error = Strings.Stopped;
            }
            else limitReached = false; // it ended by itself as the limit came
        }
        catch (Exception ex) when (ex is DispatchException or UserProcess.UnavailableException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            success = false;
            exitCode = 1;
            error = ex is System.ComponentModel.Win32Exception ? Strings.ShellNotStarted(ex.Message) : ex.Message;
            // The cause stays in the log after the answer is removed: never the command, which none of these name.
            string? refusal = (ex as DispatchException)?.LogCause ?? (ex as UserProcess.UnavailableException)?.LogCause;
            Log(refusal is not null ? $"Request {id} refused: {refusal}"
                : $"Request {id} failed ({ex.GetType().Name}) after {DurationText(DateTimeOffset.Now - started)}: {ex.Message}", "ERROR");
        }
        finally
        {
            WriteAnswer(id, success, exitCode, output, error, started, DateTimeOffset.Now, stopped, limitReached, errorOutputAt);
            TryDelete(staged);
            TryDelete(script);
            TryDelete(stopRequest);
        }
    }

    /// <summary>How often a running command's stop request is looked for.</summary>
    internal static readonly TimeSpan StopPoll = TimeSpan.FromMilliseconds(250);

    /// <summary><c>outbox\&lt;id&gt;.running</c>, open for writing and deleted when closed, so it disappears with this
    /// dispatcher whatever ends it. Null when it cannot be created: the request still runs, its state is just not shown.</summary>
    private FileStream? HoldRunningMarker(string id)
    {
        try
        {
            return new FileStream(Path.Combine(_outbox, id + Engine.RunningExtension), FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>True when the caller left a stop request for this request. Like a request, it counts only when its file
    /// belongs to the authorized account, Administrators or SYSTEM; any other is removed and ignored.</summary>
    private bool StopRequested(string stopRequest)
    {
        try
        {
            if (!File.Exists(stopRequest)) return false;
            if (_owners.Contains(OwnerOf(stopRequest))) return true;
            Log($"Stop request {Path.GetFileName(stopRequest)} ignored: its file does not belong to the authorized account.", "ERROR");
            TryDelete(stopRequest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    internal static string OwnerOf(string file)
    {
        var owner = new FileInfo(file).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner?.Value ?? "";
    }

    /// <summary>The command of a request, and whether it runs as the signed-in user (<c>userCommand</c>, a name of its own
    /// so that an earlier dispatcher refuses it instead of running it under SYSTEM) or under SYSTEM (<c>command</c>); a
    /// <see cref="DispatchException"/> when there is none, or both.</summary>
    internal static (string Command, bool AsUser) ReadCommand(string json)
    {
        if (JsonNode.Parse(json) is JsonObject request
            && request.ContainsKey("userCommand") != request.ContainsKey("command")
            && request["userCommand"] is var forUser
            && (forUser ?? request["command"]) is JsonValue value
            && value.GetValueKind() == JsonValueKind.String
            && value.GetValue<string>() is { } command
            && !string.IsNullOrWhiteSpace(command))
        {
            return (command, forUser is not null);
        }
        throw new DispatchException(Strings.RequestWithoutCommand, "no command ('command' missing or empty)");
    }

    /// <summary>Runs the command in PowerShell (encoded, so quotes reach it unchanged) and returns its exit code and
    /// its output, standard output then standard error. When <paramref name="stopRequested"/> turns true while it runs,
    /// its whole process tree is ended and what it wrote until then is returned, marked as stopped.
    /// ErrorOutputAt is where standard error starts in the output, -1 when the command wrote nothing there.</summary>
    internal async Task<(int ExitCode, string Output, bool Stopped, int ErrorOutputAt)> RunCommandAsync(string command, Func<bool>? stopRequested = null, string? scriptFile = null, bool asUser = false)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Prelude + command + Epilogue("$MyInvocation.MyCommand.ScriptBlock.Ast")));
        // A command too long for a command line (about 12,000 characters once encoded) is written to scriptFile, in
        // staging (SYSTEM and Administrators only), and run from there in the same way: same scope, same exit code.
        if (scriptFile is not null && encoded.Length + _shell.Length + 128 > CommandLineLimit)
        {
            string literal = scriptFile.Replace("'", "''", StringComparison.Ordinal);
            string ast = $"[Management.Automation.Language.Parser]::ParseInput([IO.File]::ReadAllText('{literal}', [Text.Encoding]::UTF8), [ref]$null, [ref]$null)";
            File.WriteAllText(scriptFile, command + Epilogue(ast), Utf8NoBom);
            encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Prelude + $"Invoke-Expression ([IO.File]::ReadAllText('{literal}', [Text.Encoding]::UTF8))"));
        }

        string[] arguments = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-OutputFormat", "Text", "-EncodedCommand", encoded];
        if (asUser)
        {
            using var process = UserProcess.Start(_userSid ?? throw new InvalidOperationException("No authorized account."), _shell, arguments);
            using var tree = new ProcessJob(process);
            // Still suspended: refused rather than run with children a stop could not end.
            if (!tree.Holds) throw new InvalidOperationException(Strings.ShellNotStarted("job object"));
            process.Resume();
            return await FollowAsync(tree, process.Exited, () => process.ExitCode, process.Output, process.Error, stopRequested);
        }

        var start = new ProcessStartInfo(_shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true, // closed at once: a command waiting for input ends instead of hanging
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var shell = Process.Start(start) ?? throw new InvalidOperationException(Strings.ShellNotStarted(_shell));
        using var shellTree = new ProcessJob(shell);
        shell.StandardInput.Close();
        return await FollowAsync(shellTree, shell.WaitForExitAsync(), () => shell.ExitCode, shell.StandardOutput.BaseStream, shell.StandardError.BaseStream, stopRequested);
    }

    /// <summary>Reads a started command's outputs until it ends, or ends its tree when <paramref name="stopRequested"/>
    /// turns true.</summary>
    private static async Task<(int ExitCode, string Output, bool Stopped, int ErrorOutputAt)> FollowAsync(ProcessJob tree, Task exit, Func<int> exitCode, Stream standardOutput, Stream standardError, Func<bool>? stopRequested)
    {
        var stdout = new OutputSink(standardOutput);
        var stderr = new OutputSink(standardError);
        bool stopped = false;
        while (stopRequested is not null && !stopped && !exit.IsCompleted)
        {
            await exit.WaitAsync(StopPoll).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (exit.IsCompleted || !stopRequested()) continue;
            if (!tree.Stop()) break; // could not be ended: it runs to its own end and is answered as such
            stopped = true;
        }
        await exit;
        await Task.WhenAll(stdout.Completion, stderr.Completion).WaitAsync(OutputGrace)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        string outText = DecodeOutput(stdout.Snapshot(), OemEncoding(), AnsiEncoding());
        string errText = DecodeOutput(stderr.Snapshot(), OemEncoding(), AnsiEncoding());
        string output = outText.Length > 0 && errText.Length > 0 ? outText + "\n" + errText : outText.Length > 0 ? outText : errText;
        int errorOutputAt = string.IsNullOrWhiteSpace(errText) ? -1 : output.Length - errText.Length;
        return (exitCode(), output, stopped, errorOutputAt);
    }

    /// <summary>The system's OEM code page: the console's, written by most native programs (sc.exe, dism, netsh...).</summary>
    internal static Encoding OemEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
    }

    /// <summary>The system's ANSI code page, written by some native programs instead of the OEM one (appcmd.exe).</summary>
    internal static Encoding AnsiEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
    }

    /// <summary>Output read line by line in strict UTF-8. A line that is not valid UTF-8 comes from a native program
    /// that wrote the OEM or the ANSI code page: it is read in the one that gives text (<see cref="TextScore"/>), the
    /// OEM page when both do as well. A leading byte order mark is dropped.</summary>
    internal static string DecodeOutput(byte[] bytes, Encoding oem, Encoding ansi)
    {
        var utf8 = new UTF8Encoding(false, true);
        var text = new StringBuilder(bytes.Length);
        int start = 0;
        while (start < bytes.Length)
        {
            int end = Array.IndexOf(bytes, (byte)'\n', start);
            if (end < 0) end = bytes.Length - 1;
            int count = end - start + 1;
            try { text.Append(utf8.GetString(bytes, start, count)); }
            catch (DecoderFallbackException)
            {
                string asOem = oem.GetString(bytes, start, count);
                string? asAnsi = ansi.CodePage == oem.CodePage ? null : ansi.GetString(bytes, start, count);
                text.Append(asAnsi is not null && TextScore(asAnsi) > TextScore(asOem) ? asAnsi : asOem);
            }
            start = end + 1;
        }
        return text.ToString().TrimStart('﻿');
    }

    // Typographic signs that are neither a clue nor a fault: both pages decode some of them from the other's letters.
    private const string NeutralSigns = " «»°‘’“”…–—€·";

    /// <summary>How much a line read in the wrong code page would not look like text: each character outside ASCII
    /// counts +1 when it is a letter, -2 when it is a capital inside a lowercase word ("exÚcution", "succŠs"), -1 when it
    /// is another sign (box drawing "╔chec", "d‚j…", control characters), 0 for common typographic signs.</summary>
    internal static int TextScore(string line)
    {
        int score = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c < '\u0080' || NeutralSigns.Contains(c, StringComparison.Ordinal)) continue;
            if (char.IsLower(c)) score++;
            else if (char.IsUpper(c)) score += i > 0 && char.IsLower(line[i - 1]) ? -2 : 1;
            else score--;
        }
        return score;
    }

    /// <summary>The answer under a temporary name, then renamed in the same folder (atomic on one volume): the client
    /// watches only <c>&lt;id&gt;.json</c>, so it never reads a half-written answer.</summary>
    internal static string LimitText(TimeSpan limit) => limit.TotalHours >= 1
        ? limit.TotalHours.ToString("0.#", CultureInfo.InvariantCulture) + " h"
        : limit.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s";

    internal void WriteAnswer(string id, bool success, int exitCode, string output, string error, DateTimeOffset started, DateTimeOffset finished, bool stopped = false, bool limitReached = false, int errorOutputAt = -1)
    {
        var answer = new JsonObject
        {
            ["id"] = id,
            ["success"] = success,
            ["exitCode"] = exitCode,
            ["output"] = output,
            ["error"] = error,
            ["started"] = started.ToString("o", CultureInfo.InvariantCulture),
            ["finished"] = finished.ToString("o", CultureInfo.InvariantCulture),
        };
        if (stopped) answer["stopped"] = true;
        if (limitReached) answer["limitReached"] = true;
        // "output" stays whole: an engine of an earlier version, still open in an AI session, reads it as before.
        if (errorOutputAt >= 0) answer["errorOutputAt"] = errorOutputAt;
        string final = Path.Combine(_outbox, id + ".json");
        string temporary = final + ".tmp";
        try
        {
            File.WriteAllText(temporary, answer.ToJsonString(Engine.ReadableJson), Utf8NoBom);
            File.Move(temporary, final);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not write the answer to {id} ({ex.GetType().Name}): {ex.Message}", "ERROR");
            TryDelete(temporary);
        }
    }

    /// <summary>A duration as the log writes it: seconds, to the millisecond.</summary>
    internal static string DurationText(TimeSpan duration) =>
        Math.Max(0, duration.TotalSeconds).ToString("0.000", CultureInfo.InvariantCulture) + " s";

    /// <summary>
    /// Appends one line to <c>elevation.log</c>. Each writer opens it alone (dispatchers run in parallel): a busy log is
    /// retried briefly instead of losing the line. Past <see cref="LogLimit"/> it is renamed <c>elevation.log.1</c> in
    /// the same folder and a new one is started: both keep the rights the logs folder gives what it holds (inherited,
    /// read-only for the authorized account), as a rename within a folder changes no right.
    /// </summary>
    internal void Log(string message, string level = "INFO")
    {
        byte[] line = Utf8NoBom.GetBytes($"[{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}] [{level}] {message}{Environment.NewLine}");
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                bool rotated = false;
                using (var log = new FileStream(_logFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete))
                {
                    if (log.Length > 0 && log.Length + line.Length > _logLimit)
                    {
                        try
                        {
                            File.Move(_logFile, _logFile + ".1", overwrite: true);
                            rotated = true;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // kept whole: rotated by a later line
                    }
                    if (!rotated)
                    {
                        log.Seek(0, SeekOrigin.End);
                        log.Write(line);
                        return;
                    }
                }
                attempt--; // the rotation is not a failed attempt: the line goes to the new log
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException) { return; } // the answer matters more than its log line
            catch (IOException) { Thread.Sleep(25); } // another dispatcher is writing
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A request that is answered with an error instead of being run: <paramref name="message"/> for its caller
    /// (in SYSTEM's language), <paramref name="logCause"/> for <c>elevation.log</c> (English, never the command).</summary>
    internal sealed class DispatchException(string message, string logCause) : Exception(message)
    {
        internal string LogCause { get; } = logCause;
    }

    /// <summary>Collects a pipe's bytes as they arrive, so the output written so far can be taken even while a
    /// grandchild still holds the pipe open.</summary>
    private sealed class OutputSink
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        private readonly Lock _lock = new();

        internal OutputSink(Stream source) => Completion = PumpAsync(source);

        internal Task Completion { get; }

        private async Task PumpAsync(Stream source)
        {
            byte[] chunk = new byte[8192];
            try
            {
                int read;
                while ((read = await source.ReadAsync(chunk)) > 0)
                {
                    lock (_lock) _buffer.Write(chunk.AsSpan(0, read));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        internal byte[] Snapshot()
        {
            lock (_lock) return _buffer.WrittenSpan.ToArray();
        }
    }
}
