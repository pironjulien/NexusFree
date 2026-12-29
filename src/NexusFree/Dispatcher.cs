using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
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
internal sealed partial class Dispatcher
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
    internal const string Prelude = "$ProgressPreference = 'SilentlyContinue'; $env:NO_COLOR = '1'; if ($PSStyle) { $PSStyle.OutputRendering = 'PlainText' }; "
        + "$OutputEncoding = [Text.UTF8Encoding]::new($false); & { $utf8 = [Text.UTF8Encoding]::new($false); "
        + "$out = [IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8); $out.AutoFlush = $true; [Console]::SetOut($out); "
        + "$err = [IO.StreamWriter]::new([Console]::OpenStandardError(), $utf8); $err.AutoFlush = $true; [Console]::SetError($err) }; ";

    /// <summary>
    /// The functions that give a command its exit code, which PowerShell alone would reduce to 0 or 1: an installer's
    /// 3010 ("done, restart needed") came back as 1. <c>NexusFreeEnd</c> runs after the command's last statement:
    /// <list type="bullet">
    /// <item>it failed: the last program's code, or 1 when the failure is PowerShell's own (<c>NexusFreeErrorIsLast</c>:
    /// the last error is located in the parsed command, and nothing that follows it in its blocks can have run after it;
    /// <c>$LASTEXITCODE</c> would then be an earlier program's);</item>
    /// <item>it worked: 0. A script block or a function always "works" for PowerShell, whatever its last program
    /// answered: that code is written to standard error, which the answer points out.</item>
    /// </list>
    /// </summary>
    private const string Functions = """
        function NexusFreeNote { [Console]::Error.WriteLine("[NexusFree] The last program ended with exit code $global:LASTEXITCODE.") }
        function NexusFreeErrorIsLast($ast) {
            if (-not $global:Error.Count) { return $false }
            $e = $global:Error[0]; $at = $e.InvocationInfo
            if ($e.FullyQualifiedErrorId -like 'NativeCommandError*' -or $at.ScriptName -like '*.ps1') { return $false }
            if (-not $at) { return $true }
            $key = { param($line, $column) [long]$line * 1000000 + $column }
            $here = & $key $at.ScriptLineNumber $at.OffsetInLine
            # In the condition of an if or a loop, or left of ||: that alone is no failure for PowerShell, so what failed ran after it.
            $later = $ast.FindAll({ param($n) $n -is [Management.Automation.Language.IfStatementAst] -or $n -is [Management.Automation.Language.LoopStatementAst] -or $n.GetType().Name -eq 'PipelineChainAst' }, $true) | ForEach-Object {
                if ($_ -is [Management.Automation.Language.IfStatementAst]) { $_.Clauses | ForEach-Object { $_.Item1 } }
                elseif ($_ -is [Management.Automation.Language.LoopStatementAst]) { if ($_ -isnot [Management.Automation.Language.ForEachStatementAst]) { $_.Condition } }
                elseif ("$($_.Operator)" -eq 'OrOr') { $_.LhsPipelineChain }
            }
            foreach ($node in $later) {
                if ($node -and $here -ge (& $key $node.Extent.StartLineNumber $node.Extent.StartColumnNumber) -and $here -lt (& $key $node.Extent.EndLineNumber $node.Extent.EndColumnNumber)) { return $false }
            }
            foreach ($block in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.StatementBlockAst] -or $n -is [Management.Automation.Language.NamedBlockAst] }, $true)) {
                $x = $block.Extent
                if ($here -lt (& $key $x.StartLineNumber $x.StartColumnNumber) -or $here -gt (& $key $x.EndLineNumber $x.EndColumnNumber)) { continue }
                $statements = @($block.Statements); if ($block -eq $ast.EndBlock) { $statements = @($statements | Select-Object -SkipLast 1) }
                if ($statements.Count -and $here -lt (& $key $statements[-1].Extent.StartLineNumber $statements[-1].Extent.StartColumnNumber)) { return $false }
                $try = $block.Parent
                if ($try -is [Management.Automation.Language.TryStatementAst] -and $try.Body -eq $block -and @($try.CatchClauses | Where-Object { $_.Body.Statements.Count }).Count) { return $false }
            }
            return $true
        }
        function NexusFreeReads($command) {
            $wrong = $null; $null = [Management.Automation.Language.Parser]::ParseInput($command, [ref]$null, [ref]$wrong)
            if (-not $wrong) { return $true }
            $at = [Math]::Min($wrong[0].Extent.StartLineNumber, ($command.TrimEnd() -split '\r?\n').Count)
            [Console]::Error.WriteLine("Syntax error, nothing ran. Line ${at}: $(($command -split '\r?\n')[$at - 1].Trim())"); [Console]::Error.WriteLine($wrong[0].Message)
            return $false
        }
        function NexusFreeLeft($read) {
            Set-StrictMode -Off; $ErrorActionPreference = 'Continue'
            if ($global:NexusFreeEnded) { return }
            if ($global:LASTEXITCODE) { NexusFreeNote }
            $Host.SetShouldExit($(if ($read) { 0 } else { 1 }))
        }
        function NexusFreeEnd($worked, $text) {
            $global:NexusFreeEnded = $true
            $Host.SetShouldExit((NexusFreeCode $worked $text))
        }
        function NexusFreeCode($worked, $text) {
            Set-StrictMode -Off; $ErrorActionPreference = 'Continue'
            if (-not $global:LASTEXITCODE) { if ($worked) { return 0 } else { return 1 } }
            $ast = [Management.Automation.Language.Parser]::ParseInput($text, [ref]$null, [ref]$null)
            if (-not $worked) { if (NexusFreeErrorIsLast $ast) { return 1 } else { return $global:LASTEXITCODE } }
            $functions = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object Name)
            $statements = @($ast.EndBlock.Statements)
            $calls = if ($statements.Count -gt 1) { @($statements[-2].FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] }, $false)) } else { @() }
            foreach ($call in $calls) {
                $first = $call.CommandElements[0]
                if ($first -is [Management.Automation.Language.ScriptBlockExpressionAst] -or $first -is [Management.Automation.Language.VariableExpressionAst] -or $functions -contains $call.GetCommandName()) { NexusFreeNote; break }
            }
            return 0
        }

        """;

    /// <summary>Added after the command. Two line breaks first: they end a trailing comment and a trailing backtick. The
    /// code is given to the host, never with <c>exit</c>: PowerShell holds the first rows of a table until the command's
    /// output ends, and <c>exit</c> threw them away with all that followed them (1.7.1 and 1.7.2 answered
    /// <c>Get-Service | Select-Object Name, Status</c> with nothing and exit code 0).</summary>
    private const string Epilogue = "\n\nNexusFreeEnd $? $NexusFreeText";

    /// <summary>What the shell is started with: the command's file, never the command itself, which Windows' event logs
    /// would keep with the command line, readable by the PC's other accounts. The file starts with the functions: Windows
    /// PowerShell 5.1 puts this text before each error the command writes. The command is read by itself first: one
    /// that is cut short ("... |") would otherwise take what follows it for its end, and run. <c>NexusFreeLeft</c> only
    /// acts for a command that left with <c>return</c>.</summary>
    private static string Bootstrap(string scriptFile) => Prelude
        + $"$NexusFreeText = [IO.File]::ReadAllText('{scriptFile.Replace("'", "''", StringComparison.Ordinal)}', [Text.Encoding]::UTF8); "
        + $"Invoke-Expression $NexusFreeText.Substring(0, {Functions.Length}); $NexusFreeText = $NexusFreeText.Substring({Functions.Length}); "
        + $"if (-not (NexusFreeReads $NexusFreeText.Substring(0, $NexusFreeText.Length - {Epilogue.Length - 2}))) {{ exit 1 }}; "
        + "Invoke-Expression $NexusFreeText; NexusFreeLeft $?";

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>The longest a command may run. The SYSTEM task itself has no time limit any more (its 30 minutes ended
    /// the dispatcher without an answer): the dispatcher ends a command that is still running after this time, and
    /// answers it as such. A result is kept as long (<see cref="Engine.AnswerLifetime"/>).</summary>
    internal static readonly TimeSpan CommandLimit = TimeSpan.FromHours(24);

    /// <summary>The exit code of a command ended at <see cref="CommandLimit"/> (128 + 9, as a killed process reports).</summary>
    internal const int LimitExitCode = 137;

    /// <summary>The size past which <c>elevation.log</c> is renamed <c>elevation.log.1</c> (replacing the previous one) and
    /// a new log is started: the two files keep at most about twice this.</summary>
    internal const long LogLimit = 1024 * 1024;

    /// <summary>How much of each output is kept. A JSON text holds at most 166 million characters: past it, the answer to a
    /// command that had run could not be written at all.</summary>
    internal const int OutputLimit = 64 * 1024 * 1024;

    private readonly string _inbox, _staging, _outbox, _logs, _logFile;
    private readonly HashSet<string> _owners;
    private readonly string _shell;
    private readonly TimeSpan _commandLimit;
    private readonly long _logLimit;
    private readonly int _outputLimit;
    private readonly string? _userSid;

    internal Dispatcher(string spoolDir, IEnumerable<string> allowedOwners, string shell, TimeSpan? commandLimit = null, long? logLimit = null, string? userSid = null, int outputLimit = OutputLimit)
    {
        _userSid = userSid;
        _commandLimit = commandLimit ?? CommandLimit;
        _logLimit = logLimit ?? LogLimit;
        _outputLimit = outputLimit;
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
    /// the claim of its request (nor its running marker: a dispatcher of 1.7.0 or earlier has only that one).</summary>
    internal int RemoveOrphans()
    {
        int removed = 0;
        string[] staged;
        try { staged = Directory.GetFiles(_staging); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        foreach (string file in staged)
        {
            if (file.EndsWith(ClaimExtension, StringComparison.OrdinalIgnoreCase)) continue;
            string id = Path.GetFileNameWithoutExtension(file);
            using FileStream? claim = Claim(id);
            if (claim is null || Engine.RunningSince(Path.Combine(_outbox, id + Engine.RunningExtension)) is not null) continue;
            try
            {
                if (!File.Exists(file)) continue; // its dispatcher has just ended with it
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (removed > 0) Log($"Removed {removed} file(s) left in staging by an interrupted run");
        return removed;
    }

    internal const string ClaimExtension = ".claim";

    /// <summary>How long a request that someone else holds open is tried to be taken.</summary>
    internal static readonly TimeSpan TakeLimit = TimeSpan.FromSeconds(3);

    /// <summary>How long an answer may take to be written and renamed, both together: its caller, who has asked for a stop
    /// (<see cref="Engine.StopGrace"/>) or read in the log that the command ended (<see cref="Installer.LostAfter"/>), must
    /// still be waiting for it.</summary>
    internal static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(8);

    /// <summary>The exclusive right to a request: <c>staging\&lt;id&gt;.claim</c>, open by one dispatcher alone from before
    /// it takes the request until after its answer, and gone with it. Moving the request is no such right: two
    /// dispatchers moving the same file at once can both succeed, and both ran the command. Null when another holds it.</summary>
    private FileStream? Claim(string id)
    {
        try { return new FileStream(Path.Combine(_staging, id + ClaimExtension), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task HandleAsync(string request)
    {
        string id = Path.GetFileNameWithoutExtension(request);
        string staged = Path.Combine(_staging, id + ".json");
        string stopRequest = Path.Combine(_inbox, id + Engine.CancelExtension);
        FileStream? claimed = Claim(id);
        for (int attempt = 0; claimed is null; attempt++)
        {
            // Held by another instance (the task runs them in parallel): it takes the request at once. Still there: that
            // instance could not (its caller was still writing it), so it is tried again rather than left.
            if (!File.Exists(request)) return;
            if (attempt == 200)
            {
                Log($"Could not claim request {id}", "ERROR");
                return;
            }
            await Task.Delay(25);
            claimed = Claim(id);
        }
        using FileStream claim = claimed;
        // Held from before the request leaves the inbox until after its answer: its caller reads "running" from it, and
        // may be looking at it right now.
        FileStream? marker = HoldRunningMarker(id);
        for (int attempt = 0; marker is null && attempt < 40; attempt++)
        {
            await Task.Delay(25);
            marker = HoldRunningMarker(id);
        }
        using FileStream? running = marker;
        try
        {
            // Out of the inbox first: the authorized account can no longer change or replace it.
            WhenFree(TakeLimit, () => File.Move(request, staged, overwrite: true));
        }
        catch (FileNotFoundException) { return; } // answered by another instance, or withdrawn by its caller
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not move {Path.GetFileName(request)} to staging ({ex.GetType().Name}): {ex.Message}", "ERROR");
            return;
        }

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

            // Its caller is long gone (the PC went off, the task did not start): run now, it would surprise whoever sent it.
            DateTime left = File.GetLastWriteTimeUtc(staged);
            if (DateTime.UtcNow - left > Engine.AnswerLifetime) throw new DispatchException(Strings.RequestTooOld, $"left in the inbox since {left.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");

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
        catch (Exception ex) when (ex is DispatchException or UserProcess.UnavailableException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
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

    /// <summary>Runs the command in PowerShell from a file of staging (SYSTEM and Administrators only) and returns its
    /// exit code and its output, standard output then standard error. When <paramref name="stopRequested"/> turns true
    /// while it runs, its whole process tree is ended and what it wrote until then is returned, marked as stopped.
    /// ErrorOutputAt is where standard error starts in the output, -1 when the command wrote nothing there.</summary>
    internal async Task<(int ExitCode, string Output, bool Stopped, int ErrorOutputAt)> RunCommandAsync(string command, Func<bool>? stopRequested = null, string? scriptFile = null, bool asUser = false)
    {
        string script = scriptFile ?? Path.Combine(_staging, "run-" + Guid.NewGuid().ToString("N") + ".ps1");
        try
        {
            File.WriteAllText(script, Functions + command + Epilogue, Utf8NoBom);
            return await RunScriptAsync(script, stopRequested, asUser);
        }
        finally { TryDelete(script); }
    }

    private async Task<(int ExitCode, string Output, bool Stopped, int ErrorOutputAt)> RunScriptAsync(string script, Func<bool>? stopRequested, bool asUser)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap(script)));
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
    private async Task<(int ExitCode, string Output, bool Stopped, int ErrorOutputAt)> FollowAsync(ProcessJob tree, Task exit, Func<int> exitCode, Stream standardOutput, Stream standardError, Func<bool>? stopRequested)
    {
        var stdout = new OutputSink(standardOutput, _outputLimit);
        var stderr = new OutputSink(standardError, _outputLimit);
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

        string outText = ReadSink(stdout);
        string errText = ReadSink(stderr);
        string output = outText.Length > 0 && errText.Length > 0 ? outText + "\n" + errText : outText.Length > 0 ? outText : errText;
        int errorOutputAt = string.IsNullOrWhiteSpace(errText) ? -1 : output.Length - errText.Length;
        return (exitCode(), output, stopped, errorOutputAt);

        static string ReadSink(OutputSink sink)
        {
            (byte[] bytes, long omitted) = sink.Snapshot();
            string text = DecodeOutput(bytes, OemEncoding(), AnsiEncoding());
            return omitted == 0 ? text : text + "\n" + Strings.OutputCut(omitted);
        }
    }

    /// <summary>The system's OEM code page: the console's, written by most native programs (sc.exe, dism, netsh...).</summary>
    internal static Encoding OemEncoding() => PageOrUtf8(GetOEMCP());

    /// <summary>The system's ANSI code page, written by some native programs instead of the OEM one (appcmd.exe).</summary>
    internal static Encoding AnsiEncoding() => PageOrUtf8(GetACP());

    /// <summary>The encoding of a code page of the system, never of the account's regional format, which may have none
    /// (Hindi, Georgian); UTF-8 when .NET does not know it.</summary>
    internal static Encoding PageOrUtf8(uint page)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try { return Encoding.GetEncoding((int)page); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return Encoding.UTF8; }
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetOEMCP();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetACP();

    /// <summary>Output read line by line in strict UTF-8. A line that is not valid UTF-8 comes from a native program
    /// that wrote the OEM or the ANSI code page: it is read in the one that gives text (<see cref="TextScore"/>), the
    /// OEM page when both do as well. A line in UTF-16 (sfc.exe, wsl.exe) is read as such, also when PowerShell had captured
    /// it and read it in the OEM page. A leading byte order mark is dropped.</summary>
    internal static string DecodeOutput(byte[] bytes, Encoding oem, Encoding ansi)
    {
        var utf8 = new UTF8Encoding(false, true);
        var text = new StringBuilder(bytes.Length);
        int start = 0;
        bool wideBefore = false; // the output already gave a line in UTF-16
        int[] wideBreaks = [-1, -1]; // the next wide break at an even and at an odd place
        while (start < bytes.Length)
        {
            int end = Array.IndexOf(bytes, (byte)'\n', start);
            if (end < 0) end = bytes.Length - 1;
            int count = end - start + 1;
            if (bytes.AsSpan(start, count).Contains((byte)0) && MayBeWide() && ReadUtf16Line(bytes.AsSpan(start), out int used) is { } wide)
            {
                text.Append(wide);
                start += used;
                wideBefore = true;
                continue;
            }
            // The last line, without a line break, after lines in UTF-16.
            bool lastAfterWide = wideBefore && end == bytes.Length - 1 && bytes[end] != '\n';
            try
            {
                string line = utf8.GetString(bytes, start, count);
                // Short Chinese can be made of ASCII bytes only: "你好" is "`O}Y".
                if (lastAfterWide && Ascii.IsValid(line) && ReadWideEnd(bytes.AsSpan(start), oem, ansi) is { } wideEnd) line = wideEnd;
                text.Append(line.Contains('\0', StringComparison.Ordinal) ? RepairCaptured(line, oem) : line);
            }
            catch (DecoderFallbackException)
            {
                // Chinese or Japanese has no NUL: UTF-16 is known by its byte order mark, or on the last line, without a line
                // break, by the lines before it.
                if (lastAfterWide && ReadWideEnd(bytes.AsSpan(start), oem, ansi) is { } wideEnd)
                {
                    text.Append(wideEnd);
                    break;
                }
                if (bytes.AsSpan(start).StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) && ReadUtf16Line(bytes.AsSpan(start), out int read, known: true) is { } marked)
                {
                    text.Append(marked);
                    start += read;
                    wideBefore = true;
                    continue;
                }
                string asOem = ReadMixedLine(bytes.AsSpan(start, count), oem);
                string? asAnsi = ansi.CodePage == oem.CodePage ? null : ReadMixedLine(bytes.AsSpan(start, count), ansi);
                text.Append(asAnsi is not null && TextScore(asAnsi) > TextScore(asOem) ? asAnsi : asOem);
            }
            start = end + 1;

            // The first line break byte is not always a UTF-16 line's end: it can belong to a character (U+010A), the wide
            // break coming later, or never on the last line. Without this look, made once for all the lines before a break,
            // each line with a NUL would be read 64 KB far.
            bool MayBeWide()
            {
                if (bytes.Length - start <= Utf16LineLimit) return true;
                ref int wideBreak = ref wideBreaks[start & 1];
                if (wideBreak < start)
                {
                    int at = start;
                    while (true)
                    {
                        int next = bytes.AsSpan(at).IndexOf("\n\0"u8);
                        wideBreak = next < 0 ? int.MaxValue : at + next;
                        if (next < 0 || ((wideBreak - start) & 1) == 0) break;
                        at = wideBreak + 1;
                    }
                }
                return wideBreak == end || wideBreak - start < Utf16LineLimit;
            }
        }
        return text.ToString().TrimStart('﻿');
    }

    /// <summary>A line that is not UTF-8 as a whole: its UTF-8 characters read as such, the other bytes in
    /// <paramref name="page"/>. Such a line has both when PowerShell writes its start and a native program its end, or when
    /// the output was cut inside a character; a code page's own text hardly ever forms a UTF-8 character.</summary>
    private static string ReadMixedLine(ReadOnlySpan<byte> line, Encoding page)
    {
        var text = new StringBuilder(line.Length);
        int from = 0;
        for (int i = 0; i < line.Length;)
        {
            if (line[i] < 0x80 || Rune.DecodeFromUtf8(line[i..], out Rune character, out int length) != OperationStatus.Done
                // The end of a drawn line ("──┐") is one by chance.
                || (length == 2 && i > 0 && page.GetString(line.Slice(i - 1, 3)).All(IsBox)))
            {
                i++;
                continue;
            }
            text.Append(page.GetString(line[from..i])).Append(character);
            i += length;
            from = i;
        }
        return text.Append(page.GetString(line[from..])).ToString();
    }

    /// <summary>The last line of an output already read in UTF-16, when it is one too; null when it is another program's text in
    /// one byte per character ("passé!", which UTF-16 reads as "慰獳⇩"). Two or three characters can be read both ways: UTF-16 is
    /// kept unless it gives no letters of a current script, or the single bytes read as words.</summary>
    private static string? ReadWideEnd(ReadOnlySpan<byte> bytes, Encoding oem, Encoding ansi)
    {
        if (bytes.Length % 2 != 0 || ReadUtf16Line(bytes, out int used, known: true) is not { Length: > 0 } wide || used != bytes.Length) return null;
        // ASCII is ASCII ("Done", "[OK]", "{}"), but for what no program writes: "`O}Y".
        if (Ascii.IsValid(bytes)) return wide.All(IsCurrent) && bytes.Length >= 4 && OddSigns(Encoding.ASCII.GetString(bytes)) * 5 >= bytes.Length * 2 ? wide : null;
        foreach (Encoding page in new[] { oem, ansi })
            if (page.IsSingleByte && IsWords(page.GetString(bytes))) return null;
        return wide.All(c => IsCurrent(c) || IsSign(c)) ? wide : null;

        // The signs such a text holds: “完成…”, 完成 → 100, ※, and what needs two code units (an emoji).
        static bool IsSign(char c) => char.IsSurrogate(c) || c is >= '\u0080' and <= '\u00FF' or >= '\u2010' and <= '\u2027' or >= '\u2030' and <= '\u205E' or >= '\u2190' and <= '\u2193' or >= '\u2460' and <= '\u27BF';

        // Words keep to one case, but for their first letter; the bytes of Chinese or Japanese do not ("sQÝò", "1Y%ì").
        static bool IsWords(string text)
        {
            int lower = 0, upper = 0;
            foreach (char c in text)
            {
                if (char.IsLower(c) || c is ' ' or '\u00A0') lower++;
                else if (char.IsUpper(c)) upper++;
                else if (!char.IsAsciiDigit(c) && !".,:;!?'\"()%/-_…’«»°".Contains(c, StringComparison.Ordinal)) return false;
            }
            return Math.Max(lower, upper) * 4 >= text.Length * 3;
        }

        // Signs outside words, once the pairs of brackets are taken away.
        static int OddSigns(string text)
        {
            foreach (string pair in new[] { "[]", "{}", "<>" })
                if (text.Contains(pair[0], StringComparison.Ordinal) && text.Count(c => c == pair[0]) == text.Count(c => c == pair[1])) text = text.Replace(pair[..1], "", StringComparison.Ordinal).Replace(pair[1..], "", StringComparison.Ordinal);
            return text.Count(c => "`{}[]<>^~".Contains(c, StringComparison.Ordinal));
        }
        // Han without its rare extension A nor the phonetic signs before it, any other letter, and the punctuation of East Asia.
        static bool IsCurrent(char c) => c < '\u0080' || c is >= '\u3000' and <= '\u30FF' or >= '\uFF00' and <= '\uFFEF' || (char.IsLetter(c) && c is not (>= '\u3100' and <= '\u4DBF'));
    }

    private const int Utf16LineLimit = 65536;

    /// <summary>The line of UTF-16 at the start of <paramref name="bytes"/>, line break included, or null when it is not
    /// one. In Latin letters most characters have a NUL as their high byte; in any language, the line ends with a wide line
    /// break and holds no control character. <paramref name="known"/>: something else already says that it is UTF-16.</summary>
    private static string? ReadUtf16Line(ReadOnlySpan<byte> bytes, out int used, bool known = false)
    {
        int pairs = 0, high = 0;
        bool ended = false;
        for (used = 0; used + 1 < bytes.Length && used < Utf16LineLimit; used += 2)
        {
            pairs++;
            if (bytes[used + 1] == 0) high++;
            if (bytes[used] == '\n' && bytes[used + 1] == 0) 
            {
                used += 2;
                ended = used >= 4 && bytes[used - 4] == '\r' && bytes[used - 3] == 0;
                break;
            }
        }
        if (pairs == 0 || (high * 2 < pairs && !ended && !known)) return null;
        try
        {
            string text = new UnicodeEncoding(false, false, true).GetString(bytes[..used]).TrimStart('\uFEFF');
            return IsText(text) ? text : null;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool IsText(string text)
    {
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t' or '\b') continue;
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse) return false;
        }
        return true;
    }

    /// <summary>A line of UTF-16 that PowerShell captured from a program and read in the OEM page, one character per byte
    /// ("r\0Ú\0p\0"): its bytes are taken back and read again. Any other line with a NUL (a NUL-separated list) is
    /// returned as it is.</summary>
    private static string RepairCaptured(string line, Encoding oem)
    {
        string content = line.TrimEnd('\r', '\n');
        string ending = line[content.Length..];
        // The line break itself was cut in two: its second byte starts the next line.
        byte[] bytes = oem.GetBytes(content.StartsWith('\0') ? content[1..] : content);
        if (bytes.Length == 0) return ending;
        if (bytes.Length % 2 != 0) return line;
        if (ReadUtf16Line(bytes, out int used) is { } latin && used == bytes.Length) return latin + ending;
        // Other languages: their high bytes are read as control characters, which a list separated by NULs does not hold.
        if (!content.Any(c => c < ' ' && c is not ('\0' or '\t'))) return line;
        string text = Encoding.Unicode.GetString(bytes);
        return IsText(text) && !text.Contains('\uFFFD', StringComparison.Ordinal) ? text + ending : line;
    }

    // Typographic signs that are neither a clue nor a fault: both pages decode some of them from the other's letters.
    // "ÿ" is one: no French or English line has it, but it is how the ANSI page reads the OEM no-break space (0xFF), which
    // French Windows writes in numbers and before colons ("17ÿ635 octets").
    private const string NeutralSigns = " «»°‘’“”…–—€·ÿ";

    private static bool IsBox(char c) => c is >= '\u2500' and <= '\u259F';

    /// <summary>How much a line read in the wrong code page would not look like text: each character outside ASCII
    /// counts +1 when it is a letter, -2 when it is a capital inside a lowercase word ("exÚcution", "succŠs"), -1 when it
    /// is another sign ("d‚j…", control characters), 0 for common typographic signs. A box-drawing character counts -1 inside
    /// a word ("╔chec"), +1 next to another one ("├───", which the ANSI page reads as letters), else 0.</summary>
    internal static int TextScore(string line)
    {
        int score = 0;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c < '\u0080' || NeutralSigns.Contains(c, StringComparison.Ordinal)) continue;
            if (IsBox(c))
            {
                char before = i > 0 ? line[i - 1] : ' ', after = i + 1 < line.Length ? line[i + 1] : ' ';
                score += IsBox(before) || IsBox(after) ? 1 : char.IsLetter(before) || char.IsLetter(after) ? -1 : 0;
            }
            else if (char.IsLower(c)) score++;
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
            string text = answer.ToJsonString(Engine.ReadableJson);
            var clock = Stopwatch.StartNew();
            WhenFree(AnswerLimit, () => File.WriteAllText(temporary, text, Utf8NoBom));
            WhenFree(AnswerLimit - clock.Elapsed, () => File.Move(temporary, final));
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

    /// <summary>Does <paramref name="act"/> on a file, again for at most <paramref name="limit"/> while someone else holds
    /// it: antivirus and indexing services open a new file for a moment, and it can then be neither renamed nor written.</summary>
    internal static void WhenFree(TimeSpan limit, Action act)
    {
        const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                act();
                return;
            }
            catch (Exception ex) when (clock.Elapsed < limit && ex is (UnauthorizedAccessException or IOException { HResult: SharingViolation or LockViolation }))
            {
                Thread.Sleep(25);
            }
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
    /// grandchild still holds the pipe open. Past the limit they are read and only counted: the command is not held up.</summary>
    private sealed class OutputSink
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        private readonly Lock _lock = new();
        private readonly int _limit;
        private long _omitted;
        private byte _next; // the first byte left out

        internal OutputSink(Stream source, int limit)
        {
            _limit = limit;
            Completion = PumpAsync(source);
        }

        internal Task Completion { get; }

        private async Task PumpAsync(Stream source)
        {
            byte[] chunk = new byte[8192];
            try
            {
                int read;
                while ((read = await source.ReadAsync(chunk)) > 0)
                {
                    lock (_lock)
                    {
                        int kept = Math.Min(read, _limit - _buffer.WrittenCount);
                        _buffer.Write(chunk.AsSpan(0, kept));
                        if (_omitted == 0 && kept < read) _next = chunk[kept];
                        _omitted += read - kept;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        internal (byte[] Bytes, long Omitted) Snapshot()
        {
            lock (_lock)
            {
                int kept = _omitted == 0 || (_next & 0xC0) != 0x80 ? _buffer.WrittenCount : WholeCharacters(_buffer.WrittenSpan);
                return (_buffer.WrittenSpan[..kept].ToArray(), _omitted + _buffer.WrittenCount - kept);
            }
        }

        /// <summary>The length of <paramref name="cut"/> without the UTF-8 character the limit cut in two: its last line
        /// would no longer be read as UTF-8. Only when the first byte left out continues one ("é" in a code page is a whole
        /// character that looks like the start of one). A line in UTF-16 (a NUL) or in a code page is left as it is.</summary>
        private static int WholeCharacters(ReadOnlySpan<byte> cut)
        {
            ReadOnlySpan<byte> line = cut[(cut.LastIndexOf((byte)'\n') + 1)..];
            for (int partial = 1; partial <= Math.Min(3, line.Length); partial++)
            {
                if (Rune.DecodeFromUtf8(line[^partial..], out _, out _) == OperationStatus.NeedMoreData)
                    return System.Text.Unicode.Utf8.IsValid(line[..^partial]) && !line.Contains((byte)0) ? cut.Length - partial : cut.Length;
            }
            return cut.Length;
        }
    }
}
