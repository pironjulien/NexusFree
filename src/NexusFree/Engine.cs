using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

namespace NexusFree;

public sealed class CommandResult
{
    public required string Id { get; init; }
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public string Error { get; init; } = "";

    /// <summary>Where standard error starts in <see cref="Output"/> (standard output, then standard error), or -1 when
    /// the command wrote nothing there.</summary>
    public int ErrorOutputAt { get; init; } = -1;
    public string Started { get; init; } = "";
    public string Finished { get; init; } = "";

    /// <summary>The command was stopped at its caller's request (never a success).</summary>
    public bool Stopped { get; init; }

    /// <summary>The request was taken back before any dispatcher had it: nothing ran, and nothing will.</summary>
    internal bool NotStarted { get; init; }

    /// <summary>A stop was asked and its end could not be confirmed: the command may still be running.</summary>
    internal bool StopUncertain { get; init; }

    /// <summary>Nothing took the request in time and it could not be taken back: it may still run, and was not stopped.</summary>
    internal bool NotTakenBack { get; init; }

    /// <summary>No answer came within the wait: the command may still be running.</summary>
    internal bool WaitTimedOut { get; init; }

    /// <summary>The wait itself was cancelled; nothing is known about the command.</summary>
    internal bool WaitCancelled { get; init; }
}

/// <summary>Where a request is, read from the spool by its id.</summary>
internal enum RequestState
{
    /// <summary>Answered: the result is there.</summary>
    Done,
    /// <summary>A dispatcher holds it: its command is running.</summary>
    Running,
    /// <summary>Still in the inbox: nothing ran yet.</summary>
    Queued,
    /// <summary>Neither answered nor running: unknown id, answer removed, or dispatcher interrupted.</summary>
    Unknown,
    /// <summary>Not a request id.</summary>
    Invalid,
}

internal sealed record RequestStatus(RequestState State, CommandResult? Result = null, DateTime? SinceUtc = null);

public sealed class Engine
{
    public const string TaskName = "NexusFree";
    public static readonly string SpoolDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexusFree");
    public static readonly string InboxDir = Path.Combine(SpoolDir, "inbox");
    public static readonly string OutboxDir = Path.Combine(SpoolDir, "outbox");
    public static readonly string LogDir = Path.Combine(SpoolDir, "logs");
    public static readonly string LogFile = Path.Combine(LogDir, "elevation.log");

    /// <summary>An answer nobody collected (it arrived after the client's timeout) is removed after this time.</summary>
    internal static readonly TimeSpan AnswerLifetime = TimeSpan.FromHours(24);

    /// <summary>A temporary answer lives milliseconds; one this old was left by an interrupted dispatcher.</summary>
    internal static readonly TimeSpan TemporaryLifetime = TimeSpan.FromHours(1);

    /// <summary>Status JSON as people read it (console and MCP text, never HTML): accents and "+" kept, not escaped.</summary>
    internal static readonly JsonSerializerOptions ReadableJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>How many lines of <c>elevation.log</c> <see cref="GetStatus"/> shows at most.</summary>
    internal const int LogLinesShown = 30;

    /// <summary>How much of the end of a log file is read: enough for <see cref="LogLinesShown"/> lines, and for a whole
    /// rotated file (<see cref="Dispatcher.LogLimit"/>) when one request's lines are looked for.</summary>
    private const int TailBytes = 64 * 1024;
    private const long SearchBytes = 2 * Dispatcher.LogLimit;

    /// <summary>The state of the bridge, with the last lines of <c>elevation.log</c>, or only those of request
    /// <paramref name="requestId"/> (in the rotated log too).</summary>
    public static JsonObject GetStatus(string? requestId = null)
    {
        JsonObject status = GetTaskStatus();
        AddLog(status, LogFile, requestId);
        return status;
    }

    /// <summary>Adds <c>logFile</c> and <c>logLines</c> (oldest first, <see cref="LogLinesShown"/> at most) to
    /// <paramref name="status"/>, or <c>logError</c> when the log cannot be read. The log is read as the calling
    /// account (read-only for the authorized account) and never holds a command, only ids, exit codes, durations
    /// and causes.</summary>
    internal static void AddLog(JsonObject status, string logFile, string? requestId)
    {
        status["logFile"] = logFile;
        var lines = new JsonArray();
        try
        {
            IEnumerable<string> found = requestId is null
                ? ReadTail(logFile, TailBytes)
                : ReadTail(logFile + ".1", SearchBytes).Concat(ReadTail(logFile, SearchBytes)).Where(line => line.Contains(requestId, StringComparison.Ordinal));
            foreach (string line in found.TakeLast(LogLinesShown)) lines.Add((JsonNode)line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status["logError"] = ex.Message;
        }
        status["logLines"] = lines;
    }

    /// <summary>The complete lines of the last <paramref name="bytes"/> of <paramref name="file"/> (none when it does not
    /// exist). Shared for writing and deleting: reading never blocks a dispatcher writing or rotating the log.</summary>
    private static List<string> ReadTail(string file, long bytes)
    {
        var lines = new List<string>();
        FileStream stream;
        try { stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return lines; }
        using (stream)
        {
            bool cut = stream.Length > bytes;
            if (cut) stream.Seek(-bytes, SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            if (cut) reader.ReadLine(); // the first line read may be the end of a line cut in two
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 0) lines.Add(line);
            }
        }
        return lines;
    }

    private static JsonObject GetTaskStatus()
    {
        bool inboxReady = Directory.Exists(InboxDir);
        bool taskFound = false;
        string? dispatcher = SystemSetup.DispatcherVersion();
        string taskStatus;
        JsonNode? lastRun = null, lastResult = null;

        try
        {
            var task = SystemTask.Query(TaskName);
            taskFound = task.Found;
            taskStatus = task.Found ? Strings.TaskStateName(task.State) : Strings.TaskMissing;
            if (task.LastRun is DateTime run) lastRun = new DateTimeOffset(DateTime.SpecifyKind(run, DateTimeKind.Local)).ToString("o", CultureInfo.InvariantCulture);
            if (task.LastResult is int code) lastResult = code;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException or FileNotFoundException)
        {
            taskStatus = Strings.TaskError(ex.Message);
        }

        return new JsonObject
        {
            ["installed"] = taskFound && inboxReady && dispatcher is not null,
            ["dispatcherVersion"] = dispatcher,
            ["taskName"] = TaskName,
            ["taskStatus"] = taskStatus,
            ["lastRun"] = lastRun,
            ["lastResult"] = lastResult,
            ["spoolDir"] = SpoolDir,
            ["inboxReady"] = inboxReady
        };
    }

    /// <summary>The exit code of a wait cancelled by its caller, and of a command stopped at its caller's request.</summary>
    internal const int CancelledExitCode = 130;

    /// <summary>After a stop request, how long the dispatcher's answer (the command's end) is waited for.</summary>
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(15);

    /// <summary>After the task did not start, how long the request is tried to be taken back: longer than
    /// another call's dispatcher tries to take it (<see cref="Dispatcher.TakeLimit"/>).</summary>
    internal static readonly TimeSpan WithdrawLimit = TimeSpan.FromSeconds(5);

    /// <summary>The dispatcher's sign that a command is running: <c>outbox\&lt;id&gt;.running</c>, held open while it runs.</summary>
    internal const string RunningExtension = ".running";

    /// <summary>The caller's stop request: <c>inbox\&lt;id&gt;.cancel</c>, honoured by the dispatcher running that request.</summary>
    internal const string CancelExtension = ".cancel";

    internal static string NewRequestId() => "req-" + Guid.NewGuid().ToString("N");

    /// <summary>True for an id as <see cref="NewRequestId"/> makes them: nothing else ever names a file of the spool.</summary>
    internal static bool IsRequestId(string? id)
    {
        if (id is not { Length: 36 } || !id.StartsWith("req-", StringComparison.Ordinal)) return false;
        foreach (char c in id.AsSpan(4))
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        }
        return true;
    }

    /// <summary>Runs <paramref name="command"/> under SYSTEM and waits for its answer. Cancelling <paramref name="stop"/>
    /// stops the command and the processes it started; a wait that times out leaves it running, or takes back a request that
    /// nothing took. With <paramref name="asUser"/> it runs elevated as the signed-in authorized account instead of SYSTEM.</summary>
    public static Task<CommandResult> ExecuteAsync(string command, int timeoutSeconds = 600, bool asUser = false, CancellationToken stop = default) =>
        ExecuteOrTakeBackAsync(InboxDir, OutboxDir, () => SystemTask.Run(TaskName), command, NewRequestId(), TimeSpan.FromSeconds(timeoutSeconds), StartLimit, asUser, stop);

    /// <summary>How long the SYSTEM task has to take a request, even when its caller waits less: a short wait is a way to
    /// start a command and read its result later.</summary>
    internal static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>Runs <paramref name="command"/> and waits <paramref name="timeout"/> for its answer. A request that nothing took
    /// by then, nor within <paramref name="startLimit"/>, is taken back as in <see cref="FollowAsync"/>: tried for
    /// <paramref name="withdrawLimit"/>, then left as it is, and said so, when something still holds it.</summary>
    internal static async Task<CommandResult> ExecuteOrTakeBackAsync(string inboxDir, string outboxDir, Action startTask, string command, string id, TimeSpan timeout, TimeSpan startLimit, bool asUser, CancellationToken stop, TimeSpan? withdrawLimit = null)
    {
        TimeSpan limit = withdrawLimit ?? WithdrawLimit;
        long from = Environment.TickCount64;
        CommandResult result = await ExecuteAsync(inboxDir, outboxDir, startTask, command, id, timeout, asUser, keep: false, CancellationToken.None, stop);
        if (!result.WaitTimedOut) return result;
        while (ReadResult(inboxDir, outboxDir, id).State == RequestState.Queued)
        {
            if (Environment.TickCount64 - from >= startLimit.TotalMilliseconds)
            {
                Withdrawal request = await WithdrawAsync(inboxDir, id, limit);
                if (request == Withdrawal.Done) return NeverTaken(id);
                if (request == Withdrawal.Held) result = NotTakenBack(id);
                break; // otherwise a dispatcher has just taken it
            }
            CommandResult late = await WaitOrStopAsync(inboxDir, outboxDir, id, TimeSpan.FromMilliseconds(250), StopGrace, CancellationToken.None, stop);
            if (!late.WaitTimedOut) return late;
        }
        return await LastLookAsync(inboxDir, outboxDir, id, StopGrace, keep: false, result, stop);
    }

    /// <summary>The answer that came, or the stop that was asked, since the last wait; <paramref name="otherwise"/> when neither
    /// did.</summary>
    private static async Task<CommandResult> LastLookAsync(string inboxDir, string outboxDir, string id, TimeSpan grace, bool keep, CommandResult otherwise, CancellationToken stop)
    {
        CommandResult last = await WaitOrStopAsync(inboxDir, outboxDir, id, TimeSpan.Zero, grace, CancellationToken.None, stop, keep);
        return last.WaitTimedOut ? otherwise : last;
    }

    private static CommandResult NeverTaken(string id) => new() { Id = id, ExitCode = 1, NotStarted = true, Error = Strings.NeverTaken(id) };

    /// <summary>A request that nothing took and that something holds. No stop request is left: a dispatcher can take it at any
    /// moment, and only its caller may stop a command that runs.</summary>
    private static CommandResult NotTakenBack(string id, string? cause = null) =>
        new() { Id = id, ExitCode = 124, NotTakenBack = true, Error = (cause is null ? "" : cause + "\n") + Strings.NotTakenBack(id) };

    /// <summary>Runs <paramref name="command"/> and waits for its end however long it takes (<see cref="Dispatcher.CommandLimit"/>
    /// at most): for a background task, whose caller is not held by the wait. The answer stays in the outbox, for
    /// <c>free_result</c> or a restarted server, until <see cref="Forget"/> or <see cref="PruneOutbox"/>.</summary>
    internal static async Task<CommandResult> ExecuteToEndAsync(string command, string id, bool asUser, CancellationToken stop)
    {
        CommandResult first = await ExecuteAsync(command, id, FollowSlice, asUser, keep: true, CancellationToken.None, stop);
        return first.WaitTimedOut ? await FollowAsync(InboxDir, OutboxDir, id, FollowSlice, QueueLimit, StopGrace, stop) : first;
    }

    /// <summary>How long each wait of <see cref="FollowAsync"/> lasts before it looks at where the request is.</summary>
    internal static readonly TimeSpan FollowSlice = TimeSpan.FromSeconds(15);

    /// <summary>How long a request may stay in the inbox (each one starts its own dispatcher: it is taken at once, or nothing
    /// takes it) before it is taken back, so that it never runs after its caller was told that it did not.</summary>
    internal static readonly TimeSpan QueueLimit = TimeSpan.FromMinutes(10);

    /// <summary>Waits for the answer to <paramref name="id"/> as long as its command runs. It ends without one only when
    /// no dispatcher holds the request any more (its SYSTEM task was interrupted) or none took it within
    /// <paramref name="queueLimit"/>: it is then taken back. Left there (until 28/12/2026), it was said to be over and could
    /// still run later, a second time if its caller had sent it again.</summary>
    internal static async Task<CommandResult> FollowAsync(string inboxDir, string outboxDir, string id, TimeSpan slice, TimeSpan queueLimit, TimeSpan grace, CancellationToken stop)
    {
        DateTime queuedUntil = DateTime.UtcNow + queueLimit;
        int unknown = 0, held = 0;
        while (true)
        {
            CommandResult result = await WaitOrStopAsync(inboxDir, outboxDir, id, slice, grace, CancellationToken.None, stop, keep: true);
            if (!result.WaitTimedOut) return result;
            RequestState state = ReadResult(inboxDir, outboxDir, id).State;
            if (state == RequestState.Queued && DateTime.UtcNow >= queuedUntil)
            {
                // Not taken back: a dispatcher has just taken it, or something holds it for a moment. It is followed on.
                if (Withdraw(inboxDir, id) == Withdrawal.Done) return NeverTaken(id);
                if (++held > 3 && ReadResult(inboxDir, outboxDir, id).State == RequestState.Queued)
                    return await LastLookAsync(inboxDir, outboxDir, id, grace, keep: true, NotTakenBack(id), stop);
            }
            // Twice in a row: a request between two states is never taken for an interrupted one.
            unknown = state == RequestState.Unknown ? unknown + 1 : 0;
            if (unknown >= 2) return new CommandResult { Id = id, ExitCode = 1, Error = Strings.Interrupted(id) };
        }
    }

    /// <summary>Drops request <paramref name="id"/> in the inbox, starts the SYSTEM task and waits for its answer.
    /// <paramref name="ct"/> only abandons the wait; <paramref name="stop"/> stops the command.</summary>
    internal static Task<CommandResult> ExecuteAsync(string command, string id, TimeSpan timeout, bool asUser, bool keep, CancellationToken ct, CancellationToken stop = default) =>
        ExecuteAsync(InboxDir, OutboxDir, () => SystemTask.Run(TaskName), command, id, timeout, asUser, keep, ct, stop);

    /// <summary>The same on the spool, with the task start and the wait after a stop given by the caller (the tests have
    /// their own).</summary>
    internal static async Task<CommandResult> ExecuteAsync(string inboxDir, string outboxDir, Action startTask, string command, string id, TimeSpan timeout, bool asUser, bool keep, CancellationToken ct, CancellationToken stop, TimeSpan? stopGrace = null)
    {
        TimeSpan grace = stopGrace ?? StopGrace;
        if (string.IsNullOrWhiteSpace(command))
        {
            return new CommandResult { Id = "none", Success = false, ExitCode = 1, Error = Strings.EmptyCommand };
        }

        if (!Directory.Exists(inboxDir))
        {
            return new CommandResult { Id = "none", Success = false, ExitCode = 1, Error = Strings.SpoolMissing(inboxDir) };
        }

        PruneOutbox(outboxDir, DateTime.UtcNow);
        PruneStopRequests(inboxDir, DateTime.UtcNow);

        string inFile = Path.Combine(inboxDir, $"{id}.json");

        var reqObj = new JsonObject
        {
            ["id"] = id,
            // A name of its own: a dispatcher that does not know it refuses the request, never runs it under SYSTEM.
            [asUser ? "userCommand" : "command"] = command,
            ["created"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
        };

        await File.WriteAllTextAsync(inFile, reqObj.ToJsonString(), Encoding.UTF8, ct);
        if (stop.IsCancellationRequested)
        {
            // Stopped before the task was even started: the request is taken back, unless another call's dispatcher has it.
            return await StopAsync(inboxDir, Path.Combine(outboxDir, $"{id}.json"), id, grace, keep);
        }

        // Start the SYSTEM scheduled task.
        try
        {
            startTask();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or InvalidCastException or FileNotFoundException)
        {
            string cause = Strings.TriggerFailed(TaskName, ex.Message);
            Withdrawal request = await WithdrawAsync(inboxDir, id, WithdrawLimit);
            if (request == Withdrawal.Done) return new CommandResult { Id = id, Success = false, ExitCode = 1, NotStarted = true, Error = cause };
            // Neither taken back nor taken by a dispatcher: a later one can run it.
            if (request == Withdrawal.Held) return await LastLookAsync(inboxDir, outboxDir, id, grace, keep, NotTakenBack(id, cause), stop);
            // Gone: another call's dispatcher took it and runs it. Its answer is waited for.
        }

        return await WaitOrStopAsync(inboxDir, outboxDir, id, timeout, grace, ct, stop, keep);
    }

    /// <summary>Waits for the answer to <paramref name="id"/>; when <paramref name="stop"/> is cancelled first, asks the
    /// dispatcher to stop the command and reports what became of it.</summary>
    internal static async Task<CommandResult> WaitOrStopAsync(string inboxDir, string outboxDir, string id, TimeSpan timeout, TimeSpan grace, CancellationToken ct, CancellationToken stop, bool keep = false)
    {
        string outFile = Path.Combine(outboxDir, $"{id}.json");
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
        CommandResult result = await WaitForResultAsync(outFile, id, timeout, either.Token, keep);
        if (!result.WaitCancelled || ct.IsCancellationRequested || !stop.IsCancellationRequested) return result;
        return await StopAsync(inboxDir, outFile, id, grace, keep);
    }

    /// <summary>
    /// Stops request <paramref name="id"/> for its caller. Still in the inbox: it is withdrawn and never runs. Taken by
    /// a dispatcher: a stop request is left in the inbox (the same folder, so the same accounts as a request), the
    /// dispatcher ends the command's process tree and answers; that answer is waited for <paramref name="grace"/>. A
    /// command that ended by itself first keeps its real result. Never reported as a success by this method itself.
    /// </summary>
    internal static async Task<CommandResult> StopAsync(string inboxDir, string outFile, string id, TimeSpan grace, bool keep = false)
    {
        var withdrawn = new CommandResult { Id = id, Success = false, ExitCode = CancelledExitCode, Stopped = true, NotStarted = true, Error = Strings.StoppedBeforeStart };
        Withdrawal request = Withdraw(inboxDir, id);
        if (request == Withdrawal.Done) return withdrawn;

        // Before any other attempt: a dispatcher that takes the request meanwhile finds it.
        string marker = Path.Combine(inboxDir, id + CancelExtension);
        try { await File.WriteAllBytesAsync(marker, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CommandResult { Id = id, Success = false, ExitCode = CancelledExitCode, StopUncertain = true, Error = Strings.StopNotSent(id, ex.Message) };
        }

        if (request == Withdrawal.Held) request = await WithdrawAsync(inboxDir, id, grace);
        if (request == Withdrawal.Done)
        {
            try { File.Delete(marker); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return withdrawn;
        }

        // Still held after the grace: nothing has taken it, so no answer is waited for any longer.
        CommandResult answer = await WaitForResultAsync(outFile, id, request == Withdrawal.Held ? TimeSpan.Zero : grace, CancellationToken.None, keep);
        if (answer.WaitTimedOut)
        {
            // The stop request stays: the dispatcher that gets to the request later honours it.
            return new CommandResult { Id = id, Success = false, ExitCode = CancelledExitCode, StopUncertain = true, Error = Strings.StopUnconfirmed(id, grace.TotalSeconds) };
        }
        try { File.Delete(marker); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return answer;
    }

    private enum Withdrawal
    {
        /// <summary>Taken back: nothing ran, and nothing will.</summary>
        Done,
        /// <summary>No longer in the inbox: a dispatcher has it.</summary>
        Gone,
        /// <summary>Still there, open elsewhere: by a scanner, or by a dispatcher taking it right now. Nothing can be said yet.</summary>
        Held,
    }

    /// <summary>Takes request <paramref name="id"/> back from the inbox. Opened alone and deleted on close: either this takes
    /// the request, or a dispatcher does. A plain deletion would also work on a file being moved, and could not tell.</summary>
    private static Withdrawal Withdraw(string inboxDir, string id)
    {
        try
        {
            new FileStream(Path.Combine(inboxDir, $"{id}.json"), FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose).Dispose();
            return Withdrawal.Done;
        }
        catch (FileNotFoundException) { return Withdrawal.Gone; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Withdrawal.Held; }
    }

    /// <summary><see cref="Withdraw"/>, again while the request is held, for at most <paramref name="limit"/>.</summary>
    private static async Task<Withdrawal> WithdrawAsync(string inboxDir, string id, TimeSpan limit)
    {
        long from = Environment.TickCount64;
        while (true)
        {
            Withdrawal request = Withdraw(inboxDir, id);
            if (request != Withdrawal.Held || Environment.TickCount64 - from >= limit.TotalMilliseconds) return request;
            await Task.Delay(25);
        }
    }

    /// <summary>Takes request <paramref name="id"/> back when nothing took it; false when it runs, ran or may still run. Never
    /// stops a command.</summary>
    internal static async Task<bool> TakeBackAsync(string inboxDir, string id, TimeSpan limit) => await WithdrawAsync(inboxDir, id, limit) == Withdrawal.Done;

    /// <summary>Removes the answer to <paramref name="id"/>, kept for later and given to its caller after all.</summary>
    internal static void Forget(string id)
    {
        try { File.Delete(Path.Combine(OutboxDir, $"{id}.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Asks for request <paramref name="id"/> to be stopped, without waiting for its end (its answer stays to be
    /// read): withdrawn when nothing ran yet (true: nothing ran, and nothing will), otherwise ended by its dispatcher.</summary>
    internal static bool RequestStop(string id) => RequestStop(InboxDir, id);

    internal static bool RequestStop(string inboxDir, string id)
    {
        if (Withdraw(inboxDir, id) == Withdrawal.Done) return true;
        File.WriteAllBytes(Path.Combine(inboxDir, id + CancelExtension), []);
        return false;
    }

    /// <summary>Where request <paramref name="id"/> is, with its result once answered. Reads the spool only, as the
    /// caller's own account: nothing is run and nothing is asked of the SYSTEM side.</summary>
    internal static RequestStatus ReadResult(string id) => ReadResult(InboxDir, OutboxDir, id);

    /// <summary>The answer stays in the outbox (read again at will) until <see cref="PruneOutbox"/> removes it.</summary>
    internal static RequestStatus ReadResult(string inboxDir, string outboxDir, string id)
    {
        if (!IsRequestId(id)) return new RequestStatus(RequestState.Invalid);
        string outFile = Path.Combine(outboxDir, $"{id}.json");

        if (TryReadAnswer(outFile, id) is { } done) return new RequestStatus(RequestState.Done, done);
        // The dispatcher holds its marker from before it takes the request until after it answered: no gap in between.
        DateTime? since = RunningSince(Path.Combine(outboxDir, id + RunningExtension));
        bool queued = File.Exists(Path.Combine(inboxDir, $"{id}.json"));
        if (queued) return new RequestStatus(RequestState.Queued);
        if (since is not null) return new RequestStatus(RequestState.Running, SinceUtc: since);
        // Answered between the two looks.
        if (TryReadAnswer(outFile, id) is { } late) return new RequestStatus(RequestState.Done, late);
        return new RequestStatus(RequestState.Unknown);
    }

    /// <summary>When the dispatcher took the request whose marker is <paramref name="marker"/>, or null when no
    /// dispatcher holds it: a live dispatcher keeps the marker open for writing, so it cannot be opened here; a marker
    /// that opens was left by an interrupted dispatcher and is removed.</summary>
    internal static DateTime? RunningSince(string marker)
    {
        try
        {
            using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) { }
            try { File.Delete(marker); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return File.GetLastWriteTimeUtc(marker); } // sharing violation: held by its dispatcher
    }

    private static CommandResult? TryReadAnswer(string outFile, string id)
    {
        try
        {
            // Shared for writing and deleting: reading never makes a writer still filling the answer fail.
            using var stream = new FileStream(outFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return JsonNode.Parse(reader.ReadToEnd()) is JsonObject node ? ToResult(node, id) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static CommandResult ToResult(JsonObject node, string id)
    {
        bool stopped = node["stopped"]?.GetValue<bool>() ?? false;
        return new CommandResult
        {
            Id = node["id"]?.ToString() ?? id,
            Success = !stopped && (node["success"]?.GetValue<bool>() ?? false),
            ExitCode = node["exitCode"]?.GetValue<int>() ?? 0,
            Output = node["output"]?.ToString() ?? "",
            // Said in the reader's language: the dispatcher writes in SYSTEM's.
            Error = stopped ? Strings.Stopped
                : node["limitReached"]?.GetValue<bool>() == true ? Strings.LimitReached(Dispatcher.LimitText(Dispatcher.CommandLimit))
                : node["error"]?.ToString() ?? "",
            ErrorOutputAt = node["errorOutputAt"]?.GetValue<int>() ?? -1,
            Started = node["started"]?.ToString() ?? "",
            Finished = node["finished"]?.ToString() ?? "",
            Stopped = stopped,
        };
    }

    /// <summary>Removes the stop requests no dispatcher consumed (it ended first) once they are older than
    /// <see cref="AnswerLifetime"/>. Best effort, like <see cref="PruneOutbox"/>.</summary>
    internal static int PruneStopRequests(string inboxDir, DateTime nowUtc)
    {
        int removed = 0;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(inboxDir, "req-*" + CancelExtension); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }

        foreach (string file in files)
        {
            if (!file.EndsWith(CancelExtension, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (nowUtc - File.GetLastWriteTimeUtc(file) < AnswerLifetime) continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    /// <summary>
    /// Removes what no client will ever read from the outbox: answers older than <see cref="AnswerLifetime"/> (they
    /// arrived after their client gave up, or were kept as unreadable for diagnosis) and temporary answers older than
    /// <see cref="TemporaryLifetime"/> (an interrupted write). Best effort: a locked or protected file stays for the
    /// next run. Returns how many files were removed.
    /// </summary>
    internal static int PruneOutbox(string outboxDir, DateTime nowUtc)
    {
        int removed = 0;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(outboxDir, "req-*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }

        foreach (string file in files)
        {
            TimeSpan lifetime;
            if (file.EndsWith(".json.tmp", StringComparison.OrdinalIgnoreCase)) lifetime = TemporaryLifetime;
            // Left by an interrupted dispatcher; a live one holds its marker open, so deleting it fails and it stays.
            else if (file.EndsWith(RunningExtension, StringComparison.OrdinalIgnoreCase)) lifetime = TemporaryLifetime;
            else if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) lifetime = AnswerLifetime;
            else continue;
            try
            {
                if (nowUtc - File.GetLastWriteTimeUtc(file) < lifetime) continue;
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
    /// <summary>
    /// Waits for the dispatcher's answer <paramref name="outFile"/> and returns it once it parses. The dispatcher writes
    /// <c>&lt;id&gt;.json.tmp</c> then renames it, so only the final name is watched; a file that does not parse yet
    /// (an older dispatcher still writing it in place) or is locked is read again until the deadline, and is deleted
    /// only after a successful parse, so an answer is never lost. A FileSystemWatcher wakes the wait at once; polling
    /// stays as the fallback for missed or overflowing notifications.
    /// </summary>
    internal static async Task<CommandResult> WaitForResultAsync(string outFile, string id, TimeSpan timeout, CancellationToken ct, bool keep = false)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        using var signal = new SemaphoreSlim(0);
        using var watcher = CreateWatcher(outFile, signal);
        string lastProblem = "";

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                bool retryingSoon = false;
                if (File.Exists(outFile))
                {
                    try
                    {
                        // Shared for writing and deleting: reading never makes a writer still filling the answer fail.
                        string raw;
                        using (var stream = new FileStream(outFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous))
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                            raw = await reader.ReadToEndAsync(ct);
                        if (JsonNode.Parse(raw) is JsonObject node)
                        {
                            var result = ToResult(node, id);
                            if (!keep) try { File.Delete(outFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                            return result;
                        }
                        lastProblem = Strings.NotAnObject;
                    }
                    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
                    {
                        lastProblem = ex.GetType().Name + ": " + ex.Message;
                    }
                    retryingSoon = true;
                }

                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                TimeSpan pollInterval = retryingSoon ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMilliseconds(500);
                await signal.WaitAsync(remaining < pollInterval ? remaining : pollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new CommandResult
            {
                Id = id,
                Success = false,
                ExitCode = CancelledExitCode,
                Error = Strings.Cancelled,
                WaitCancelled = true
            };
        }

        string detail = lastProblem.Length > 0 ? Strings.Unreadable(outFile, lastProblem) : "";
        return new CommandResult
        {
            Id = id,
            Success = false,
            ExitCode = 124,
            WaitTimedOut = true,
            Error = Strings.TimedOut(timeout.TotalSeconds, id, detail)
        };
    }

    private static FileSystemWatcher? CreateWatcher(string outFile, SemaphoreSlim signal)
    {
        try
        {
            string? directory = Path.GetDirectoryName(outFile);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return null;
            var watcher = new FileSystemWatcher(directory, Path.GetFileName(outFile))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            void Wake(object? sender, EventArgs e)
            {
                if (signal.CurrentCount == 0) { try { signal.Release(); } catch (ObjectDisposedException) { } catch (SemaphoreFullException) { } }
            }
            watcher.Created += Wake;
            watcher.Changed += Wake;
            watcher.Renamed += Wake;
            watcher.Error += Wake;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null; // Polling alone still finds the answer.
        }
    }
}
