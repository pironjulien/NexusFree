using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace NexusFree.Tests;

/// <summary>
/// Stopping a command at its caller's request, and reading a late answer by its id: the engine (client side) and the
/// dispatcher together on a temporary spool, run as the test account. Nothing here goes through the SYSTEM task.
/// </summary>
public sealed class StopAndResultTests : IDisposable
{
    private readonly string _spool = Directory.CreateTempSubdirectory("nexusfree-stop-").FullName;

    public StopAndResultTests()
    {
        foreach (string folder in new[] { "inbox", "staging", "outbox", "logs" }) Directory.CreateDirectory(Path.Combine(_spool, folder));
    }

    private string Inbox => Path.Combine(_spool, "inbox");
    private string Outbox => Path.Combine(_spool, "outbox");
    private string PidFile => Path.Combine(_spool, "child.pid");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Request(string id, string command)
    {
        string file = Path.Combine(Inbox, id + ".json");
        File.WriteAllText(file, new JsonObject { ["id"] = id, ["command"] = command }.ToJsonString(), new UTF8Encoding(false));
        return file;
    }

    private Dispatcher DispatcherFor(string request) => new(_spool, [Dispatcher.OwnerOf(request)], Dispatcher.FindPowerShell());

    /// <summary>A command that starts a child process (its id written to <see cref="PidFile"/>), then waits far longer
    /// than any test: only a stop ends it.</summary>
    private string LongCommandWithChild() =>
        $"$p = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32\\ping.exe') -ArgumentList '-n','300','127.0.0.1' -NoNewWindow -PassThru; " +
        $"Set-Content -LiteralPath '{PidFile}' -Value $p.Id; Start-Sleep -Seconds 300";

    private async Task<int> ChildStartedAsync()
    {
        for (int i = 0; i < 300; i++)
        {
            if (File.Exists(PidFile) && int.TryParse(ReadShared(PidFile).Trim(), out int pid)) return pid;
            await Task.Delay(100, Token);
        }
        throw new TimeoutException("The command did not start its child process within 30 s.");
    }

    private static string ReadShared(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
    }

    private static async Task<bool> ExitedAsync(int pid)
    {
        for (int i = 0; i < 100; i++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return true;
            }
            catch (ArgumentException) { return true; } // no such process any more
            await Task.Delay(100, Token);
        }
        return false;
    }

    private static void EndLeftover(int pid)
    {
        try { using var process = Process.GetProcessById(pid); process.Kill(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    [Fact]
    public async Task Stop_Request_Ends_The_Whole_Process_Tree_And_Is_Answered_As_Stopped()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, "'before the stop'; " + LongCommandWithChild());
        Task<int> run = DispatcherFor(request).RunAsync();
        int child = await ChildStartedAsync();
        try
        {
            Assert.Equal(RequestState.Running, Engine.ReadResult(Inbox, Outbox, id).State);

            string stopRequest = Path.Combine(Inbox, id + Engine.CancelExtension);
            File.WriteAllBytes(stopRequest, []);
            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), Token));

            Assert.True(await ExitedAsync(child), "The child process of the stopped command is still running.");
            var answer = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(Path.Combine(Outbox, id + ".json"), Encoding.UTF8)));
            Assert.True(answer["stopped"]?.GetValue<bool>());
            Assert.False(answer["success"]?.GetValue<bool>());
            Assert.Equal(Engine.CancelledExitCode, answer["exitCode"]?.GetValue<int>());
            Assert.Contains("before the stop", answer["output"]?.ToString() ?? "", StringComparison.Ordinal); // what it wrote is kept
            Assert.NotEqual("", answer["error"]?.ToString());

            Assert.False(File.Exists(stopRequest)); // consumed
            Assert.Empty(Directory.GetFiles(Path.Combine(_spool, "staging")));
            Assert.Single(Directory.GetFiles(Outbox)); // the running marker went with the run
            string log = File.ReadAllText(Path.Combine(_spool, "logs", "elevation.log"), Encoding.UTF8);
            Assert.Contains($"Request {id} stopped at its caller's request", log, StringComparison.Ordinal);
            Assert.DoesNotContain("finished", log, StringComparison.Ordinal); // never logged as a normal end

            // The same answer, read by its id as often as needed.
            for (int i = 0; i < 2; i++)
            {
                var status = Engine.ReadResult(Inbox, Outbox, id);
                Assert.Equal(RequestState.Done, status.State);
                Assert.True(status.Result!.Stopped);
                Assert.False(status.Result.Success);
            }
        }
        finally { EndLeftover(child); }
    }

    /// <summary>The dispatcher keeps the time limit itself and answers: the SYSTEM task's own limit ended it without an
    /// answer, so the caller never learned what became of a long command.</summary>
    [Fact]
    public async Task Command_Still_Running_At_The_Limit_Is_Ended_And_Answered_As_Such()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, "'before the limit'; " + LongCommandWithChild());
        var dispatcher = new Dispatcher(_spool, [Dispatcher.OwnerOf(request)], Dispatcher.FindPowerShell(), TimeSpan.FromSeconds(8));
        Task<int> run = dispatcher.RunAsync();
        int child = await ChildStartedAsync();
        try
        {
            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(40), Token));

            Assert.True(await ExitedAsync(child), "The child process of the command ended at the limit is still running.");
            var answer = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(Path.Combine(Outbox, id + ".json"), Encoding.UTF8)));
            Assert.True(answer["limitReached"]?.GetValue<bool>());
            Assert.Null(answer["stopped"]); // not its caller's doing
            Assert.False(answer["success"]?.GetValue<bool>());
            Assert.Equal(Dispatcher.LimitExitCode, answer["exitCode"]?.GetValue<int>());
            Assert.Contains("before the limit", answer["output"]?.ToString() ?? "", StringComparison.Ordinal);
            Assert.Contains("8 s", answer["error"]?.ToString() ?? "", StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(Path.Combine(_spool, "staging")));
            string log = File.ReadAllText(Path.Combine(_spool, "logs", "elevation.log"), Encoding.UTF8);
            Assert.Contains($"Request {id} stopped at the limit of 8 s", log, StringComparison.Ordinal);

            var status = Engine.ReadResult(Inbox, Outbox, id);
            Assert.Equal(RequestState.Done, status.State);
            Assert.False(status.Result!.Success);
            Assert.False(status.Result.Stopped);
            Assert.Equal(Strings.LimitReached("24 h"), status.Result.Error); // said in the reader's language
        }
        finally { EndLeftover(child); }
    }

    [Fact]
    public void Installed_Dispatcher_Lets_A_Command_Run_As_Long_As_Its_Result_Is_Kept() =>
        Assert.Equal(Engine.AnswerLifetime, Dispatcher.CommandLimit);

    [Fact]
    public async Task Cancelling_The_Callers_Wait_Stops_The_Command_And_Says_So()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, LongCommandWithChild());
        Task<int> run = DispatcherFor(request).RunAsync();
        using var stop = new CancellationTokenSource();
        Task<CommandResult> waiting = Engine.WaitOrStopAsync(Inbox, Outbox, id, TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(30), CancellationToken.None, stop.Token);
        int child = await ChildStartedAsync();
        try
        {
            Assert.False(waiting.IsCompleted);
            await stop.CancelAsync();
            CommandResult result = await waiting.WaitAsync(TimeSpan.FromSeconds(40), Token);

            Assert.True(result.Stopped);
            Assert.False(result.Success);
            Assert.Equal(Engine.CancelledExitCode, result.ExitCode);
            Assert.Equal(Strings.Stopped, result.Error);
            Assert.True(await ExitedAsync(child));
            Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), Token));
            Assert.Empty(Directory.GetFiles(Inbox));
            Assert.Empty(Directory.GetFiles(Outbox)); // answer collected, marker gone
        }
        finally { EndLeftover(child); }
    }

    [Fact]
    public async Task A_Stop_Request_Already_There_Keeps_The_Command_From_Starting()
    {
        string id = Engine.NewRequestId();
        string marker = Path.Combine(_spool, "ran.txt");
        string request = Request(id, $"Set-Content -LiteralPath '{marker}' -Value x");
        File.WriteAllBytes(Path.Combine(Inbox, id + Engine.CancelExtension), []);

        Assert.Equal(0, await DispatcherFor(request).RunAsync());

        Assert.False(File.Exists(marker));
        var status = Engine.ReadResult(Inbox, Outbox, id);
        Assert.Equal(RequestState.Done, status.State);
        Assert.True(status.Result!.Stopped);
        Assert.Equal(Engine.CancelledExitCode, status.Result.ExitCode);
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    [Fact]
    public async Task A_Request_Still_In_The_Inbox_Is_Withdrawn_And_Never_Runs()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, "'never'");

        CommandResult result = await Engine.StopAsync(Inbox, Path.Combine(Outbox, id + ".json"), id, TimeSpan.FromSeconds(5));

        Assert.True(result.Stopped);
        Assert.False(result.Success);
        Assert.Equal(Strings.StoppedBeforeStart, result.Error);
        Assert.False(File.Exists(request));
        Assert.Empty(Directory.GetFiles(Inbox)); // no stop request left for nobody
    }

    [Fact]
    public async Task A_Stop_Nobody_Confirms_Is_Not_Reported_As_Stopped_And_Stays_Asked()
    {
        string id = Engine.NewRequestId(); // taken by a dispatcher that never answers

        CommandResult result = await Engine.StopAsync(Inbox, Path.Combine(Outbox, id + ".json"), id, TimeSpan.FromMilliseconds(400));

        Assert.False(result.Stopped);
        Assert.False(result.Success);
        Assert.Contains(id, result.Error, StringComparison.Ordinal);
        Assert.Contains("free_result", result.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(Inbox, id + Engine.CancelExtension)));
    }

    [Fact]
    public async Task A_Command_That_Ended_By_Itself_Before_The_Stop_Keeps_Its_Real_Result()
    {
        string id = Engine.NewRequestId();
        string outFile = Path.Combine(Outbox, id + ".json");
        File.WriteAllText(outFile, new JsonObject { ["id"] = id, ["success"] = true, ["exitCode"] = 0, ["output"] = "done", ["error"] = "" }.ToJsonString());

        CommandResult result = await Engine.StopAsync(Inbox, outFile, id, TimeSpan.FromSeconds(5));

        Assert.False(result.Stopped);
        Assert.True(result.Success);
        Assert.Equal("done", result.Output);
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    [Fact]
    public async Task A_Wait_That_Times_Out_Stops_Nothing_And_Names_How_To_Read_The_Result()
    {
        string id = Engine.NewRequestId();

        CommandResult result = await Engine.WaitOrStopAsync(Inbox, Outbox, id, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5), CancellationToken.None, CancellationToken.None);

        Assert.True(result.WaitTimedOut);
        Assert.Equal(124, result.ExitCode);
        Assert.Contains(id, result.Error, StringComparison.Ordinal);
        Assert.Contains("free_result", result.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Inbox)); // no stop request: the command keeps running
    }

    [Fact]
    public async Task An_Abandoned_Wait_Stops_Nothing()
    {
        string id = Engine.NewRequestId();
        using var abandon = new CancellationTokenSource(200);

        CommandResult result = await Engine.WaitOrStopAsync(Inbox, Outbox, id, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), abandon.Token, CancellationToken.None);

        Assert.True(result.WaitCancelled);
        Assert.Equal(Engine.CancelledExitCode, result.ExitCode);
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    [Fact]
    public async Task Late_Answer_Is_Read_By_Its_Id_With_Each_State_On_The_Way()
    {
        string id = Engine.NewRequestId();
        Assert.Equal(RequestState.Unknown, Engine.ReadResult(Inbox, Outbox, id).State);

        string gate = Path.Combine(_spool, "gate.txt");
        string request = Request(id, $"'late answer'; while (-not (Test-Path -LiteralPath '{gate}')) {{ Start-Sleep -Milliseconds 100 }}; exit 7");
        Assert.Equal(RequestState.Queued, Engine.ReadResult(Inbox, Outbox, id).State);

        Task<int> run = DispatcherFor(request).RunAsync();
        // The caller gave up long before the end.
        CommandResult waited = await Engine.WaitOrStopAsync(Inbox, Outbox, id, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5), CancellationToken.None, CancellationToken.None);
        Assert.True(waited.WaitTimedOut);
        var running = Engine.ReadResult(Inbox, Outbox, id);
        Assert.Equal(RequestState.Running, running.State);
        Assert.NotNull(running.SinceUtc);

        File.WriteAllText(gate, "go");
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30), Token));

        var done = Engine.ReadResult(Inbox, Outbox, id);
        Assert.Equal(RequestState.Done, done.State);
        Assert.Equal(7, done.Result!.ExitCode);
        Assert.False(done.Result.Success);
        Assert.False(done.Result.Stopped);
        Assert.Contains("late answer", done.Result.Output, StringComparison.Ordinal);
        Assert.Equal(RequestState.Done, Engine.ReadResult(Inbox, Outbox, id).State); // still there for a second read
    }

    [Theory]
    [InlineData("")]
    [InlineData("req-test")]
    [InlineData("..\\..\\logs\\elevation")]
    [InlineData("req-0123456789abcdef0123456789abcdeF")]
    [InlineData("req-0123456789abcdef0123456789abcde/")]
    [InlineData("xxx-0123456789abcdef0123456789abcdef")]
    public void Only_A_Request_Id_Names_A_File_Of_The_Spool(string id)
    {
        Assert.False(Engine.IsRequestId(id));
        Assert.Equal(RequestState.Invalid, Engine.ReadResult(Inbox, Outbox, id).State);
    }

    [Fact]
    public void A_Running_Marker_Nobody_Holds_Is_Not_Running_And_Is_Removed()
    {
        string id = Engine.NewRequestId();
        string marker = Path.Combine(Outbox, id + Engine.RunningExtension);
        File.WriteAllBytes(marker, []); // left by an interrupted dispatcher

        Assert.Equal(RequestState.Unknown, Engine.ReadResult(Inbox, Outbox, id).State);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void Prune_Removes_Stale_Stop_Requests_And_Abandoned_Running_Markers_Only()
    {
        string Make(string folder, string name, TimeSpan age)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, []);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
            return path;
        }
        string staleStop = Make(Inbox, "req-old.cancel", Engine.AnswerLifetime + TimeSpan.FromMinutes(5));
        string freshStop = Make(Inbox, "req-new.cancel", TimeSpan.FromMinutes(5));
        string request = Make(Inbox, "req-old.json", Engine.AnswerLifetime + TimeSpan.FromMinutes(5));
        string staleMarker = Make(Outbox, "req-gone.running", Engine.TemporaryLifetime + TimeSpan.FromMinutes(5));
        string heldMarker = Make(Outbox, "req-live.running", Engine.TemporaryLifetime + TimeSpan.FromMinutes(5));

        using (new FileStream(heldMarker, FileMode.Open, FileAccess.Write, FileShare.Read)) // a live dispatcher's hold
        {
            Assert.Equal(1, Engine.PruneStopRequests(Inbox, DateTime.UtcNow));
            Assert.Equal(1, Engine.PruneOutbox(Outbox, DateTime.UtcNow));
            Assert.True(File.Exists(heldMarker));
        }
        Assert.False(File.Exists(staleStop));
        Assert.True(File.Exists(freshStop));
        Assert.True(File.Exists(request)); // a request is never pruned here
        Assert.False(File.Exists(staleMarker));
    }

    [Fact]
    public async Task Cancelled_Notification_Cancels_Only_Its_Request_Which_Gets_No_Response()
    {
        var input = new LineFeed();
        var text = new StringWriter();
        var output = TextWriter.Synchronized(text);
        string Written() { lock (output) return text.ToString(); } // the synchronized writer locks itself
        var cancelledSeen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<JsonObject?> Handle(JsonObject request, CancellationToken ct)
        {
            string id = request["id"]!.ToJsonString();
            try { await release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) { cancelledSeen.TrySetResult(id); }
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = new JsonObject() };
        }

        Task server = McpServer.RunAsync(input, output, Handle, Token);
        input.Send("""{"jsonrpc":"2.0","id":1,"method":"tools/call"}""");
        input.Send("""{"jsonrpc":"2.0","id":"1","method":"tools/call"}""");
        input.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99}}"""); // unknown: ignored
        input.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1,"reason":"user"}}""");

        Assert.Equal("1", await cancelledSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), Token)); // the number 1, not the string "1"
        release.SetResult();
        for (int i = 0; i < 100 && !Written().Contains("\"id\":\"1\"", StringComparison.Ordinal); i++) await Task.Delay(50, Token);
        input.Close();
        await server.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await Task.Delay(200, Token);

        string written = Written();
        Assert.Contains("\"id\":\"1\"", written, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\":1", written, StringComparison.Ordinal); // a cancelled request is not answered
    }

    /// <summary>Antigravity cancels a tool call after 180 s, which stopped the command: the wait ends before, whatever wait was
    /// asked for, and the command goes on. A cancel sent before that still stops it.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(3600, false)]
    [InlineData(null, true)]
    public async Task An_App_Giving_Up_At_Its_Own_Limit_Never_Stops_The_Command(int? asked, bool cancelledByUser)
    {
        const int AppLimit = 180;
        var original = McpServer.DirectCall;
        string previous = McpServer.CurrentAgent;
        string id = Engine.NewRequestId(), gate = Path.Combine(_spool, "gate.txt");
        string file = Path.Combine(Inbox, id + ".json");
        var run = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new LineFeed();
        var text = new StringWriter();
        var output = TextWriter.Synchronized(text);
        string Written() { lock (output) return text.ToString(); }
        // The real call on the test's spool. A wait that would outlast the app lasts until its cancel.
        McpServer.DirectCall = (command, seconds, asUser, stop) => Engine.ExecuteOrTakeBackAsync(Inbox, Outbox,
            () => run.SetResult(DispatcherFor(file).RunAsync()), command, id,
            seconds < AppLimit && !cancelledByUser ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(120), Engine.StartLimit, asUser, stop);
        try
        {
            Task server = McpServer.RunAsync(input, output, McpServer.HandleRequestAsync, Token);
            input.Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"clientInfo":{"name":"antigravity-client"}}}""");
            for (int i = 0; i < 100 && !Written().Contains("serverInfo", StringComparison.Ordinal); i++) await Task.Delay(50, Token);
            var arguments = new JsonObject { ["command"] = $"while (-not (Test-Path -LiteralPath '{gate}')) {{ Start-Sleep -Milliseconds 100 }}; 'the end'" };
            if (asked is { } wait) arguments["timeout_seconds"] = wait;
            input.Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "free", ["arguments"] = arguments } }.ToJsonString());

            Task<int> dispatcher = await run.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            for (int i = 0; i < 100 && Engine.ReadResult(Inbox, Outbox, id).State != RequestState.Running; i++) await Task.Delay(50, Token);
            bool Answered() => Written().Contains("\"id\":2", StringComparison.Ordinal);
            for (int i = 0; i < 100 && !cancelledByUser && !Answered(); i++) await Task.Delay(50, Token);
            if (!Answered()) input.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""");

            if (cancelledByUser)
            {
                Assert.Equal(0, await dispatcher.WaitAsync(TimeSpan.FromSeconds(30), Token)); // ended, its gate never opened
                Assert.False(Answered());
                Assert.Contains($"Request {id} stopped at its caller's request", File.ReadAllText(Path.Combine(_spool, "logs", "elevation.log")), StringComparison.Ordinal);
            }
            else
            {
                Assert.True(Answered(), "The app gave up on the call before it was answered.");
                Assert.Contains("free_result", Written().Split('\n')[1], StringComparison.Ordinal);
                Assert.Equal(RequestState.Running, Engine.ReadResult(Inbox, Outbox, id).State);
                File.WriteAllText(gate, "go");
                Assert.Equal(0, await dispatcher.WaitAsync(TimeSpan.FromSeconds(30), Token));
                Assert.Contains("the end", Engine.ReadResult(Inbox, Outbox, id).Result!.Output, StringComparison.Ordinal);
            }
            input.Close();
            await server.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        finally
        {
            File.WriteAllText(gate, "go");
            // Ended before its spool is deleted, even when the test fails: a command without its gate would never end.
            if (run.Task.IsCompletedSuccessfully) await (await run.Task).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            McpServer.DirectCall = original;
            McpServer.CurrentAgent = previous;
        }
    }

    /// <summary>The wait passed on for the default (600 s), a short and a very long <c>timeout_seconds</c>: only an app's own
    /// limit shortens it.</summary>
    [Theory]
    [InlineData("antigravity", 165, 20, 165)]
    [InlineData("claude-code", 600, 20, 1785)]
    [InlineData("codex-mcp-client", 600, 20, 3585)]
    [InlineData("another app", 600, 20, 7200)]
    public async Task The_Wait_Is_Shortened_Only_By_The_Apps_Own_Limit(string client, int byDefault, int shortWait, int longWait)
    {
        var original = McpServer.DirectCall;
        string previous = McpServer.CurrentAgent;
        var waits = new List<int>();
        McpServer.DirectCall = (_, seconds, _, _) => { waits.Add(seconds); return Task.FromResult(new CommandResult { Id = Engine.NewRequestId(), Success = true }); };
        try
        {
            await McpServer.HandleRequestAsync(new JsonObject { ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = client } } }, Token);
            foreach (int? asked in new int?[] { null, 20, 7200 })
            {
                var arguments = new JsonObject { ["command"] = "whoami" };
                if (asked is { } wait) arguments["timeout_seconds"] = wait;
                await McpServer.HandleRequestAsync(new JsonObject { ["id"] = 2, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "free", ["arguments"] = arguments } }, Token);
            }
        }
        finally
        {
            McpServer.DirectCall = original;
            McpServer.CurrentAgent = previous;
        }
        Assert.Equal([byDefault, shortWait, longWait], waits);
    }

    /// <summary>A background task ended as failed at the wait's limit while its command was still running. It now follows
    /// the command to its end, and gives up only on a request nobody holds or takes.</summary>
    [Fact]
    public async Task A_Followed_Command_Is_Waited_For_To_Its_End()
    {
        TimeSpan slice = TimeSpan.FromMilliseconds(200);
        Task<CommandResult> Follow(string id, TimeSpan queueLimit) => Engine.FollowAsync(Inbox, Outbox, id, slice, queueLimit, TimeSpan.FromSeconds(1), Token);

        string id = Engine.NewRequestId();
        string request = Request(id, "Start-Sleep -Seconds 3; 'the end'");
        Task<int> run = DispatcherFor(request).RunAsync();
        var result = await Follow(id, TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.True(result.Success);
        Assert.Contains("the end", result.Output, StringComparison.Ordinal);
        await run;
        // Still there for free_result, or for a restarted server: the task's own reading had removed it.
        Assert.Equal(RequestState.Done, Engine.ReadResult(Inbox, Outbox, id).State);

        // Neither answered, nor running, nor waiting: its dispatcher was interrupted.
        string lost = Engine.NewRequestId();
        result = await Follow(lost, TimeSpan.FromSeconds(30)).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(result.WaitTimedOut);
        Assert.Equal(Strings.Interrupted(lost), result.Error);

        // Never taken: taken back, so that it cannot run once its caller was told that it is over.
        string queued = Engine.NewRequestId();
        string waiting = Request(queued, "'x'");
        result = await Follow(queued, TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.False(result.WaitTimedOut);
        Assert.True(result.NotStarted);
        Assert.Equal(Strings.NeverTaken(queued), result.Error);
        Assert.False(File.Exists(waiting));
        Assert.Equal(RequestState.Unknown, Engine.ReadResult(Inbox, Outbox, queued).State);
    }

    /// <summary>The marker held by another instance that lost the race for the request: it was then missing for the
    /// whole command, whose caller read "unknown".</summary>
    [Fact]
    public async Task The_Running_Marker_Is_Taken_Back_After_A_Race()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, LongCommandWithChild());
        var other = new FileStream(Path.Combine(Outbox, id + Engine.RunningExtension), FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose);
        Task<int> run = DispatcherFor(request).RunAsync();
        await other.DisposeAsync();
        int child = await ChildStartedAsync();
        try { Assert.Equal(RequestState.Running, Engine.ReadResult(Inbox, Outbox, id).State); }
        finally
        {
            File.WriteAllBytes(Path.Combine(Inbox, id + Engine.CancelExtension), []);
            await run.WaitAsync(TimeSpan.FromSeconds(30), Token);
            EndLeftover(child);
        }
    }

    [Fact]
    public async Task FreeResult_Is_Listed_And_Refuses_What_Is_Not_A_Request_Id()
    {
        var list = await McpServer.HandleRequestAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }, Token);
        var tools = Assert.IsType<JsonArray>(list?["result"]?["tools"]);
        var tool = Assert.Single(tools, t => t?["name"]?.ToString() == "free_result");
        Assert.Equal("id", tool!["inputSchema"]?["required"]?[0]?.ToString());

        foreach (string id in new[] { "..\\..\\logs\\elevation", Engine.NewRequestId() }) // not an id, then an id nobody used
        {
            var call = await McpServer.HandleRequestAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "free_result", ["arguments"] = new JsonObject { ["id"] = id } },
            }, Token);
            Assert.True(call?["result"]?["isError"]?.GetValue<bool>());
            Assert.NotEqual("", call?["result"]?["content"]?[0]?["text"]?.ToString());
        }
    }

    [Theory]
    [InlineData("en-US", "Stopped at the caller's request", "is still running")]
    [InlineData("fr-FR", "Arrêtée à la demande de l'appelant", "est encore en cours")]
    public void Stop_And_State_Texts_Follow_The_Windows_Display_Language(string culture, string stopped, string running)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            string id = Engine.NewRequestId();
            var (text, isError) = McpServer.FormatStatus(id, new RequestStatus(RequestState.Done,
                new CommandResult { Id = id, ExitCode = Engine.CancelledExitCode, Stopped = true, Error = Strings.Stopped, Output = "partial" }));
            Assert.True(isError); // a stopped command is never shown as a success
            Assert.Contains(stopped, text, StringComparison.Ordinal);
            Assert.Contains("partial", text, StringComparison.Ordinal);

            (text, isError) = McpServer.FormatStatus(id, new RequestStatus(RequestState.Running, SinceUtc: DateTime.UtcNow));
            Assert.False(isError);
            Assert.Contains(running, text, StringComparison.Ordinal);
            Assert.Contains(id, text, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    /// <summary>Another call's dispatcher takes any request of the inbox. When it had this one while its own task start
    /// failed, the answer was "could not start the task" about a command that was running.</summary>
    [Fact]
    public async Task A_Request_Another_Dispatcher_Took_Is_Never_Said_Not_To_Have_Run()
    {
        string id = Engine.NewRequestId();
        string inFile = Path.Combine(Inbox, id + ".json");
        Task<int>? dispatcher = null;
        void Start()
        {
            string owner = Dispatcher.OwnerOf(inFile);
            dispatcher = Task.Run(() => new Dispatcher(_spool, [owner], Dispatcher.FindPowerShell()).RunAsync(), Token);
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(inFile), TimeSpan.FromSeconds(10)));
            throw new InvalidOperationException("the task did not start");
        }
        var result = await Engine.ExecuteAsync(Inbox, Outbox, Start, "'it ran'", id, TimeSpan.FromSeconds(30), asUser: false, keep: false, Token, CancellationToken.None);
        await dispatcher!;
        Assert.False(result.NotStarted);
        Assert.Equal((true, "it ran"), (result.Success, result.Output.Trim()));
    }

    [Fact]
    public async Task A_Task_That_Does_Not_Start_Leaves_No_Request_Behind()
    {
        var result = await Engine.ExecuteAsync(Inbox, Outbox, () => throw new InvalidOperationException("no"), "'x'", Engine.NewRequestId(), TimeSpan.FromSeconds(30), asUser: false, keep: false, Token, Token);
        Assert.True(result.NotStarted);
        Assert.Empty(Directory.GetFiles(Inbox));

        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        result = await Engine.ExecuteAsync(Inbox, Outbox, () => Assert.Fail("Started."), "'x'", Engine.NewRequestId(), TimeSpan.FromSeconds(30), asUser: false, keep: false, Token, stop.Token);
        Assert.Equal((true, Strings.StoppedBeforeStart), (result.Stopped, result.Error));
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    /// <summary>A direct call whose wait ran out left its request in the inbox: it could run later, a second time if its
    /// caller had sent it again.</summary>
    [Fact]
    public async Task A_Direct_Call_Nothing_Took_Is_Taken_Back()
    {
        string id = Engine.NewRequestId();
        var result = await Engine.ExecuteOrTakeBackAsync(Inbox, Outbox, () => { }, "'x'", id, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(600), asUser: false, Token);
        Assert.Equal((true, false, Strings.NeverTaken(id)), (result.NotStarted, result.WaitTimedOut, result.Error));
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    /// <summary>A stop request was left for a request that could not be taken back: a dispatcher taking it at that moment had
    /// its command ended, by a mere wait that ran out. It is left alone, said as unknown, and its result is read by its id.</summary>
    [Theory]
    [InlineData("direct call")]
    [InlineData("background task")]
    [InlineData("task not started")]
    public async Task A_Request_That_Cannot_Be_Taken_Back_Is_Never_Stopped(string way)
    {
        string id = Engine.NewRequestId();
        TimeSpan limit = TimeSpan.FromMilliseconds(300), wait = TimeSpan.FromMilliseconds(100);
        FileStream? scanner = null;
        void Hold() => scanner = HoldTheRequest(FileShare.Read);
        void Fail() { Hold(); throw new InvalidOperationException("the task did not start"); }
        try
        {
            CommandResult result;
            if (way == "background task")
            {
                Request(id, LeavesATrace);
                Hold();
                result = await Engine.FollowAsync(Inbox, Outbox, id, wait, TimeSpan.Zero, limit, CancellationToken.None);
            }
            else result = await Engine.ExecuteOrTakeBackAsync(Inbox, Outbox, way == "direct call" ? Hold : Fail, LeavesATrace, id, wait, limit, asUser: false, CancellationToken.None, limit);

            Assert.Equal((true, false, false, false), (result.NotTakenBack, result.NotStarted, result.Stopped, result.Success));
            Assert.EndsWith(Strings.NotTakenBack(id), result.Error, StringComparison.Ordinal);
            Assert.Equal(way == "task not started", result.Error.Contains("the task did not start", StringComparison.Ordinal));
            Assert.False(await Engine.TakeBackAsync(Inbox, id, wait)); // what the installer does
            Assert.Empty(Directory.GetFiles(Inbox, "*" + Engine.CancelExtension));

            await scanner!.DisposeAsync();
            await RunALaterDispatcherAsync();
            Assert.True(File.Exists(Ran));
            Assert.True(Engine.ReadResult(Inbox, Outbox, id).Result!.Success);
        }
        finally { scanner?.Dispose(); }
    }

    /// <summary>The caller's own stop still ends a request that cannot be taken back.</summary>
    [Fact]
    public async Task A_Held_Request_Its_Caller_Stops_Never_Runs()
    {
        FileStream? scanner = null;
        try
        {
            string id = Engine.NewRequestId();
            using var stop = new CancellationTokenSource();
            void Start() { scanner = HoldTheRequest(Scanner); stop.Cancel(); throw new InvalidOperationException("the task did not start"); }
            CommandResult result = await Engine.ExecuteAsync(Inbox, Outbox, Start, LeavesATrace, id, TimeSpan.FromSeconds(30), asUser: false, keep: false, Token, stop.Token, TimeSpan.FromMilliseconds(300));
            Assert.True(result.StopUncertain);
            await RunALaterDispatcherAsync(); // this hold lets the request be moved
            Assert.False(File.Exists(Ran));
            Assert.True(Engine.ReadResult(Inbox, Outbox, id).Result!.Stopped);
        }
        finally { scanner?.Dispose(); }
    }

    /// <summary>Taken and answered while it was tried to be taken back: the answer was there, "timed out" was said. The
    /// command, taken, is not asked to stop.</summary>
    [Fact]
    public async Task A_Direct_Call_Answered_At_The_Last_Moment_Gives_Its_Answer()
    {
        string id = Engine.NewRequestId();
        Task answered = Task.CompletedTask;
        void Start()
        {
            var taking = new FileStream(Path.Combine(Inbox, id + ".json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.DeleteOnClose);
            answered = Task.Run(async () =>
            {
                await Task.Delay(1500, Token);
                new Dispatcher(_spool, [], Dispatcher.FindPowerShell()).WriteAnswer(id, true, 0, "the end", "", DateTimeOffset.Now, DateTimeOffset.Now);
                await taking.DisposeAsync(); // out of the inbox
            }, Token);
        }
        // Zero: the wait is over at once, and the request is tried to be taken back until it is gone.
        var result = await Engine.ExecuteOrTakeBackAsync(Inbox, Outbox, Start, "'x'", id, TimeSpan.Zero, TimeSpan.Zero, asUser: false, Token, TimeSpan.FromSeconds(30));
        await answered;
        Assert.Equal((true, "the end"), (result.Success, result.Output));
        Assert.Empty(Directory.GetFiles(Inbox));
    }

    /// <summary>A wait shorter than the SYSTEM task's start leaves the command to run, and its result to be read.</summary>
    [Fact]
    public async Task A_Short_Wait_Leaves_A_Command_Taken_A_Little_Later_To_Run()
    {
        string id = Engine.NewRequestId();
        string inFile = Path.Combine(Inbox, id + ".json");
        Task<int>? dispatcher = null;
        void Start()
        {
            string owner = Dispatcher.OwnerOf(inFile);
            dispatcher = Task.Run(async () =>
            {
                await Task.Delay(1000, Token);
                return await new Dispatcher(_spool, [owner], Dispatcher.FindPowerShell()).RunAsync();
            }, Token);
        }
        var result = await Engine.ExecuteOrTakeBackAsync(Inbox, Outbox, Start, "Start-Sleep -Seconds 3; 'the end'", id, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30), asUser: false, Token);
        Assert.Equal((true, false), (result.WaitTimedOut, result.NotStarted));
        Assert.Empty(Directory.GetFiles(Inbox, "*" + Engine.CancelExtension));
        await dispatcher!;
        Assert.Contains("the end", Engine.ReadResult(Inbox, Outbox, id).Result!.Output, StringComparison.Ordinal);
    }

    private const FileShare Scanner = FileShare.ReadWrite | FileShare.Delete;

    private string Ran => Path.Combine(_spool, "ran.txt");
    private string LeavesATrace => $"Add-Content -LiteralPath '{Ran}' -Value x";

    private Task<CommandResult> Execute(Action start, CancellationToken stop) =>
        Engine.ExecuteAsync(Inbox, Outbox, start, LeavesATrace, Engine.NewRequestId(), TimeSpan.FromSeconds(30), asUser: false, keep: false, Token, stop);

    /// <summary>The request a call has just left in the inbox, opened by someone else.</summary>
    private FileStream HoldTheRequest(FileShare share) =>
        new(Assert.Single(Directory.GetFiles(Inbox, "*.json")), FileMode.Open, FileAccess.Read, share);

    /// <summary>What a later call's dispatcher does with what is left in the inbox.</summary>
    private async Task RunALaterDispatcherAsync()
    {
        string probe = Path.Combine(_spool, "owner.txt");
        File.WriteAllText(probe, "");
        Assert.Equal(0, await DispatcherFor(probe).RunAsync());
    }

    /// <summary>While a scanner held the request, "could not start the task" was answered with the command left in the inbox:
    /// the next call ran it under SYSTEM.</summary>
    [Fact]
    public async Task A_Command_Said_Not_To_Have_Run_Never_Runs_Later()
    {
        Task released = Task.CompletedTask;
        var result = await Execute(() =>
        {
            FileStream scanner = HoldTheRequest(Scanner);
            released = Task.Run(async () => { await Task.Delay(1000); await scanner.DisposeAsync(); }, Token);
            throw new InvalidOperationException("the task did not start");
        }, CancellationToken.None);
        await released;
        Assert.True(result.NotStarted);
        Assert.Empty(Directory.GetFiles(Inbox));
        await RunALaterDispatcherAsync();
        Assert.False(File.Exists(Ran));
    }

    /// <summary>The start fails while another call's dispatcher is taking the request, still visible in the inbox: either one
    /// gets it, and the answer says which.</summary>
    [Fact]
    public async Task A_Start_Failing_While_A_Dispatcher_Takes_The_Request_Tells_What_Happened()
    {
        for (int i = 0; i < 6; i++)
        {
            File.Delete(Ran);
            Task<int>? dispatcher = null;
            Task released = Task.CompletedTask;
            var result = await Execute(() =>
            {
                FileStream scanner = HoldTheRequest(FileShare.ReadWrite); // it cannot be moved: the dispatcher waits
                Dispatcher other = DispatcherFor(scanner.Name);
                dispatcher = Task.Run(() => other.RunAsync(), Token);
                released = Task.Run(async () => { await Task.Delay(300); await scanner.DisposeAsync(); }, Token);
                if (i % 2 == 0) SpinWait.SpinUntil(() => Directory.GetFiles(Path.Combine(_spool, "staging")).Length > 0, TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("the task did not start");
            }, CancellationToken.None);
            await released;
            await dispatcher!;
            Assert.Equal(File.Exists(Ran), !result.NotStarted);
            Assert.Equal(File.Exists(Ran), result.Success);
            Assert.Empty(Directory.GetFiles(Inbox));
        }
    }

    /// <summary>A stop that came before the task start waited for a dispatcher nobody had started, then said that the command
    /// might be running.</summary>
    [Fact]
    public async Task A_Stop_Before_The_Start_Takes_Back_A_Request_Held_For_A_Moment()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, LeavesATrace);
        var scanner = new FileStream(request, FileMode.Open, FileAccess.Read, Scanner);
        Task released = Task.Run(async () => { await Task.Delay(700); await scanner.DisposeAsync(); }, Token);
        CommandResult result = await Engine.StopAsync(Inbox, Path.Combine(Outbox, id + ".json"), id, TimeSpan.FromSeconds(5));
        await released;
        Assert.Equal((true, Strings.StoppedBeforeStart), (result.Stopped, result.Error));
        Assert.Empty(Directory.GetFiles(Inbox)); // neither the request nor a stop request
        await RunALaterDispatcherAsync();
        Assert.False(File.Exists(Ran));
    }

    public void Dispose() => TestEnvironment.DeleteOwnTemporary(_spool);

    /// <summary>The server's input, fed line by line by the test and left open in between, as an AI app's pipe is.</summary>
    private sealed class LineFeed : TextReader
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        internal void Send(string line) => _lines.Writer.TryWrite(line);

        public override void Close() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            while (await _lines.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_lines.Reader.TryRead(out string? line)) return line;
            }
            return null;
        }
    }
}
