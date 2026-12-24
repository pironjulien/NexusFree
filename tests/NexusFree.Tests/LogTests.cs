using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace NexusFree.Tests;

/// <summary>
/// What an AI can find on its own after a failure: the SYSTEM log (<c>elevation.log</c>: causes, durations, rotation,
/// read back by <c>free_status</c>) and the journal lines of <c>free</c> and <c>free_result</c>. Temporary spool and
/// journal only.
/// </summary>
public sealed class LogTests : IDisposable
{
    private const string Stranger = "S-1-5-21-1000000001-1000000002-1000000003-1001";

    private readonly string _spool = Directory.CreateTempSubdirectory("nexusfree-log-").FullName;

    public LogTests()
    {
        foreach (string folder in new[] { "inbox", "staging", "outbox", "logs" }) Directory.CreateDirectory(Path.Combine(_spool, folder));
    }

    private string LogFile => Path.Combine(_spool, "logs", "elevation.log");

    private string Request(string id, string json)
    {
        string file = Path.Combine(_spool, "inbox", id + ".json");
        File.WriteAllText(file, json, new UTF8Encoding(false));
        return file;
    }

    private static string RequestJson(string command) => new JsonObject { ["id"] = "x", ["command"] = command }.ToJsonString();

    private string Log() => File.ReadAllText(LogFile, Encoding.UTF8);

    /// <summary>The cause of a refusal stayed only in the answer, removed after 24 hours; the log said "failed
    /// (DispatchException)". It now names the file's owner, never the command.</summary>
    [Fact]
    public async Task A_Refused_Request_Logs_Its_Owner_And_Never_Its_Command()
    {
        Request("req-foreign", RequestJson("Write-Output 'secret-value-123'"));

        Assert.Equal(0, await new Dispatcher(_spool, [Stranger], Dispatcher.FindPowerShell()).RunAsync());

        string log = Log();
        Assert.Contains("Request req-foreign refused: its file belongs to S-1-5-", log, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value-123", log, StringComparison.Ordinal);
        Assert.DoesNotContain("DispatchException", log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"command\":\"secret-value-123\"", "unreadable JSON (line 0, byte")]
    [InlineData("secret-value-123", "unreadable JSON (line 0, byte 0)")]
    [InlineData("{\"id\":\"secret-value-123\"}", "no command")]
    public async Task An_Unusable_Request_Logs_Its_Cause_Without_Its_Text(string json, string cause)
    {
        string request = Request("req-bad", json);

        Assert.Equal(0, await new Dispatcher(_spool, [Dispatcher.OwnerOf(request)], Dispatcher.FindPowerShell()).RunAsync());

        string log = Log();
        Assert.Contains("Request req-bad refused: " + cause, log, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value-123", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Finished_Request_Logs_Its_Duration()
    {
        string request = Request("req-timed", RequestJson("exit 4"));

        Assert.Equal(0, await new Dispatcher(_spool, [Dispatcher.OwnerOf(request)], Dispatcher.FindPowerShell()).RunAsync());

        Assert.Matches(@"Request req-timed finished \(ExitCode: 4\) in \d+\.\d{3} s", Log());
    }

    /// <summary>The log grew without limit. Past its limit it becomes <c>elevation.log.1</c> (one kept) and a new one
    /// starts; nothing is lost in between, and both files keep only the rights the logs folder gives them.</summary>
    [Fact]
    public void The_Log_Rotates_At_Its_Limit_And_Keeps_The_Folder_Rights()
    {
        string logs = Path.Combine(_spool, "logs");
        // A protected folder, as SystemSetup gives it: nothing inherited from above, read for "the authorized account".
        using var me = WindowsIdentity.GetCurrent();
        var folderAcl = new DirectorySecurity();
        folderAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (sid, rights) in new[] { (me.User!, FileSystemRights.FullControl), (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
            (new SecurityIdentifier(Stranger), FileSystemRights.ReadAndExecute) })
        {
            folderAcl.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        new DirectoryInfo(logs).SetAccessControl(folderAcl);

        const long limit = 4096;
        var dispatcher = new Dispatcher(_spool, [Stranger], Dispatcher.FindPowerShell(), logLimit: limit);
        for (int i = 0; i < 300; i++) dispatcher.Log($"line {i:D4}");

        string rotated = LogFile + ".1";
        Assert.True(File.Exists(rotated));
        Assert.False(File.Exists(LogFile + ".2"));
        Assert.True(new FileInfo(LogFile).Length <= limit);
        Assert.True(new FileInfo(rotated).Length <= limit);

        string[] previous = File.ReadAllLines(rotated, Encoding.UTF8), current = File.ReadAllLines(LogFile, Encoding.UTF8);
        Assert.EndsWith("line 0299", current[^1], StringComparison.Ordinal);
        int Number(string line) => int.Parse(line[^4..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Number(previous[^1]) + 1, Number(current[0])); // no line lost at the rotation
        int[] numbers = [.. previous.Select(Number), .. current.Select(Number)];
        Assert.Equal(Enumerable.Range(numbers[0], numbers.Length), numbers);

        var expected = folderAcl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        foreach (string file in new[] { LogFile, rotated })
        {
            var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            Assert.All(rules, r => Assert.True(r.IsInherited, $"{file}: explicit rule for {r.IdentityReference.Value}"));
            Assert.Equal(expected, rules.Select(r => r.IdentityReference.Value).Distinct().OrderBy(s => s, StringComparer.Ordinal).ToArray());
            var strangerRights = rules.Where(r => r.IdentityReference.Value == Stranger).Aggregate((FileSystemRights)0, (all, r) => all | r.FileSystemRights);
            Assert.Equal((FileSystemRights)0, strangerRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions));
        }
    }

    /// <summary>Nothing read <c>elevation.log</c>: <c>free_status</c> now shows its last lines, or those of one request.</summary>
    [Fact]
    public void Status_Shows_The_Last_Log_Lines_Or_Those_Of_One_Request()
    {
        string id = Engine.NewRequestId(), other = Engine.NewRequestId();
        File.WriteAllLines(LogFile + ".1", [$"[a] [INFO] Running request {id}", $"[b] [INFO] Running request {other}"]);
        File.WriteAllLines(LogFile, [.. Enumerable.Range(0, 50).Select(i => $"[c] [INFO] filler {i}"), $"[d] [ERROR] Request {id} refused: its file belongs to {Stranger}, not to the authorized account"]);

        var all = new JsonObject();
        Engine.AddLog(all, LogFile, null);
        var lines = Assert.IsType<JsonArray>(all["logLines"]);
        Assert.Equal(Engine.LogLinesShown, lines.Count);
        Assert.Contains("refused", lines[^1]!.ToString(), StringComparison.Ordinal);
        Assert.Equal(LogFile, all["logFile"]?.ToString());
        Assert.Null(all["logError"]);

        var one = new JsonObject();
        Engine.AddLog(one, LogFile, id);
        var mine = Assert.IsType<JsonArray>(one["logLines"]).Select(n => n!.ToString()).ToArray();
        Assert.Equal(2, mine.Length);
        Assert.Contains("Running request", mine[0], StringComparison.Ordinal); // the rotated log first
        Assert.Contains(Stranger, mine[1], StringComparison.Ordinal);

        var none = new JsonObject();
        Engine.AddLog(none, Path.Combine(_spool, "logs", "absent.log"), null);
        Assert.Empty(Assert.IsType<JsonArray>(none["logLines"]));
        Assert.Null(none["logError"]);
    }

    [Fact]
    public async Task FreeStatus_Takes_An_Optional_Request_Id_And_Refuses_Anything_Else()
    {
        var list = await McpServer.HandleRequestAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }, TestContext.Current.CancellationToken);
        var tool = Assert.Single(Assert.IsType<JsonArray>(list?["result"]?["tools"]), t => t?["name"]?.ToString() == "free_status");
        Assert.NotNull(tool!["inputSchema"]?["properties"]?["id"]);
        Assert.Null(tool["inputSchema"]?["required"]);

        var call = await McpServer.HandleRequestAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "free_status", ["arguments"] = new JsonObject { ["id"] = "..\\..\\logs\\elevation" } },
        }, TestContext.Current.CancellationToken);
        Assert.True(call?["result"]?["isError"]?.GetValue<bool>());
    }

    private static JsonObject LastJournalLine()
    {
        string file = Path.Combine(TestEnvironment.JournalHome, "free", McpServer.CurrentAgent, $"{DateTime.UtcNow:yyyy-MM}.jsonl");
        return Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadLines(file).Last()));
    }

    /// <summary>A wait that ran out was journaled as a failure (✗, code 124) although the command kept running, and its
    /// outcome was never journaled. It is now <c>~</c> "délai dépassé", and free_result journals what it read.</summary>
    [Fact]
    public void A_Timed_Out_Wait_Is_Unknown_And_Free_Result_Journals_The_Outcome()
    {
        string id = Engine.NewRequestId();
        McpServer.JournalFree("dism /online", new CommandResult { Id = id, ExitCode = 124, WaitTimedOut = true, Error = "Timed out (600 s) without an answer" }, 600_000);
        var timedOut = LastJournalLine();
        Assert.Equal("~", timedOut["issue"]?.ToString());
        Assert.Equal("délai dépassé", timedOut["erreur"]?.ToString());
        Assert.Equal(id, timedOut["appel"]?.ToString());
        Assert.Equal("dism.exe", timedOut["app"]?.ToString());

        McpServer.JournalResult(id, new RequestStatus(RequestState.Running, SinceUtc: DateTime.UtcNow), "", 3);
        var running = LastJournalLine();
        Assert.Equal("~", running["issue"]?.ToString());
        Assert.Equal("en cours", running["erreur"]?.ToString());

        McpServer.JournalResult(id, new RequestStatus(RequestState.Done, new CommandResult { Id = id, ExitCode = 5, Error = "" }), "", 3);
        var failed = LastJournalLine();
        Assert.Equal("free_result", failed["action"]?.ToString());
        Assert.Equal(id, failed["appel"]?.ToString());
        Assert.Equal("✗", failed["issue"]?.ToString());
        Assert.Equal("exit code 5", failed["erreur"]?.ToString());

        McpServer.JournalResult(id, new RequestStatus(RequestState.Done, new CommandResult { Id = id, Success = true }), "", 3);
        Assert.Equal("✓", LastJournalLine()["issue"]?.ToString());
    }

    /// <summary>An installer's 3010 or 1641 ("succeeded, restart needed") was journaled as a failure. The cause stays the
    /// same whatever the command wrote to standard error.</summary>
    [Theory]
    [InlineData(3010, "")]
    [InlineData(1641, "some warning")]
    public void A_Restart_Code_Is_Unknown_With_A_Fixed_Cause(int code, string error)
    {
        string id = Engine.NewRequestId();
        var result = new CommandResult { Id = id, ExitCode = code, Error = error };

        McpServer.JournalFree("dism /online", result, 10);
        var free = LastJournalLine();
        Assert.Equal(id, free["appel"]?.ToString());
        Assert.Equal("~", free["issue"]?.ToString());
        Assert.Equal("redémarrage nécessaire", free["erreur"]?.ToString());

        McpServer.JournalResult(id, new RequestStatus(RequestState.Done, result), "", 3);
        var read = LastJournalLine();
        Assert.Equal("free_result", read["action"]?.ToString());
        Assert.Equal("~", read["issue"]?.ToString());
        Assert.Equal("redémarrage nécessaire", read["erreur"]?.ToString());
    }

    public void Dispose() => TestEnvironment.DeleteOwnTemporary(_spool);
}
