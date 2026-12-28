using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NexusFree.Tests;

/// <summary>MCP 2026-07-28 on the stdio server: server/discover, resultType, unknown versions refused, and <c>free</c>
/// as a task for a client that declares the Tasks extension (the command itself is a fake here: nothing is elevated).</summary>
[Collection("McpServerStatic")]
public sealed class StatelessMcpTests : IDisposable
{
    private readonly Func<JsonObject, string, CancellationToken, Task<JsonObject?>> original = McpServer.BackgroundCall;
    private readonly TimeSpan direct = McpServer.DirectAnswer;
    public StatelessMcpTests() => McpServer.DirectAnswer = TimeSpan.FromMilliseconds(200);
    public void Dispose() { McpServer.BackgroundCall = original; McpServer.DirectAnswer = direct; }

    private static JsonObject Modern(string method, JsonObject? parameters = null, string version = StatelessMcp.Version, bool tasks = true)
    {
        var caps = new JsonObject();
        if (tasks) caps["extensions"] = new JsonObject { [StatelessMcp.TasksExtension] = new JsonObject() };
        parameters ??= new JsonObject();
        parameters["_meta"] = new JsonObject { [StatelessMcp.MetaVersion] = version, [StatelessMcp.MetaClientCapabilities] = caps };
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 4, ["method"] = method, ["params"] = parameters };
    }

    private static Task<JsonObject?> Ask(JsonObject request) => McpServer.HandleRequestAsync(request, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Discover_and_lists_follow_the_final_revision()
    {
        var discover = (await Ask(Modern("server/discover")))!["result"]!;
        Assert.Equal(StatelessMcp.Version, discover["supportedVersions"]![0]!.ToString());
        Assert.Equal("complete", discover["resultType"]!.ToString());
        Assert.NotNull(discover["capabilities"]!["extensions"]![StatelessMcp.TasksExtension]);
        Assert.Equal("nexus-free", discover["_meta"]![StatelessMcp.MetaServerInfo]!["name"]!.ToString());
        var list = (await Ask(Modern("tools/list")))!["result"]!;
        Assert.Equal("complete", list["resultType"]!.ToString());
        Assert.True(list["ttlMs"]!.GetValue<int>() > 0);
        var refused = (await Ask(Modern("tools/list", version: "2099-01-01")))!["error"]!;
        Assert.Equal(StatelessMcp.UnsupportedProtocolVersion, refused["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Free_runs_as_a_task_and_can_be_cancelled()
    {
        var release = new TaskCompletionSource();
        McpServer.BackgroundCall = async (call, _, stop) =>
        {
            Assert.Null(call["params"]!["_meta"]); // the command runs as an initialize-era call
            await release.Task.WaitAsync(stop);
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 4, ["result"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Exit code: 0" }), ["isError"] = false } };
        };
        JsonObject Call() => Modern("tools/call", new JsonObject { ["name"] = "free", ["arguments"] = new JsonObject { ["command"] = "whoami" } });

        var created = (await Ask(Call()))!["result"]!;
        Assert.Equal("task", created["resultType"]!.ToString());
        string taskId = created["taskId"]!.ToString();
        Assert.Equal("working", (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = taskId })))!["result"]!["status"]!.ToString());

        release.SetResult();
        JsonNode? done = null;
        for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline; await Task.Delay(50, TestContext.Current.CancellationToken))
        {
            done = (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = taskId })))!["result"]!;
            if (done["status"]!.ToString() != "working") break;
        }
        Assert.Equal("completed", done!["status"]!.ToString());
        Assert.Equal("complete", done["resultType"]!.ToString());
        Assert.Equal("Exit code: 0", done["result"]!["content"]![0]!["text"]!.ToString());

        release = new TaskCompletionSource();
        string other = (await Ask(Call()))!["result"]!["taskId"]!.ToString();
        Assert.True(Engine.IsRequestId(other)); // read with free_result should this server be restarted
        await Ask(Modern("tasks/cancel", new JsonObject { ["taskId"] = other }));
        for (int i = 0; i < 100; i++)
        {
            done = (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = other })))!["result"]!;
            if (done["status"]!.ToString() != "working") break;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Equal("cancelled", done["status"]!.ToString());
        Assert.Equal(-32602, (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = "free-unknown" })))!["error"]!["code"]!.GetValue<int>());
    }

    /// <summary>A cancelled task said "cancelled" and "running" at once, and dropped what the stop had given: the command
    /// may still run, or had ended by itself.</summary>
    [Theory]
    [InlineData(true, McpServer.StopConfirmed, "cancelled", "the text")]
    [InlineData(true, McpServer.StopUnconfirmed, "completed", null)] // unless the spool says that it still runs
    [InlineData(true, null, "completed", null)] // it failed by itself first
    [InlineData(false, null, "completed", null)]
    public async Task A_cancelled_task_tells_what_became_of_its_command(bool isError, string? stop, string status, string? message)
    {
        var answer = new TaskCompletionSource();
        McpServer.BackgroundCall = async (_, _, _) =>
        {
            await answer.Task;
            return new JsonObject { ["result"] = McpServer.ToolResult("the text", isError, stop) };
        };
        string id = (await Ask(Modern("tools/call", new JsonObject { ["name"] = "free", ["arguments"] = new JsonObject { ["command"] = "x" } })))!["result"]!["taskId"]!.ToString();
        async Task<JsonNode> Get() => (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = id })))!["result"]!;
        await Ask(Modern("tasks/cancel", new JsonObject { ["taskId"] = id }));
        var waiting = await Get();
        Assert.Equal(("working", Strings.TaskStopping), (waiting["status"]!.ToString(), waiting["statusMessage"]!.ToString()));
        answer.SetResult();
        JsonNode ended = waiting;
        for (int i = 0; i < 100 && ended["status"]!.ToString() == "working"; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            ended = await Get();
        }
        Assert.Equal((status, message), (ended["status"]!.ToString(), ended["statusMessage"]?.ToString()));
        if (status == "completed") Assert.Equal(isError, ended["result"]!["isError"]!.GetValue<bool>());
    }

    /// <summary>After a restart of the server, a command still running under SYSTEM was an "unknown task".</summary>
    [Fact]
    public void A_task_started_before_a_restart_is_read_from_the_spool()
    {
        string id = Engine.NewRequestId();
        var running = StatelessMcp.FromSpool(id, new RequestStatus(RequestState.Running, SinceUtc: DateTime.UtcNow.AddHours(-1)))!;
        Assert.Equal(("working", id), (running["status"]!.ToString(), running["taskId"]!.ToString()));
        Assert.True(running["ttlMs"]!.GetValue<int>() > Dispatcher.CommandLimit.TotalMilliseconds);
        var done = StatelessMcp.FromSpool(id, new RequestStatus(RequestState.Done, new CommandResult { Id = id, Success = true, Output = "the end" }))!;
        Assert.Equal("completed", done["status"]!.ToString());
        Assert.Contains("the end", done["result"]!["content"]![0]!["text"]!.ToString(), StringComparison.Ordinal);
        var stopped = StatelessMcp.FromSpool(id, new RequestStatus(RequestState.Done, new CommandResult { Id = id, Stopped = true, ExitCode = Engine.CancelledExitCode, Error = Strings.Stopped }))!;
        Assert.Equal("cancelled", stopped["status"]!.ToString()); // the verdict it had before the restart
        Assert.Contains(Strings.Stopped, stopped["statusMessage"]!.ToString(), StringComparison.Ordinal);
        Assert.Null(StatelessMcp.FromSpool(id, new RequestStatus(RequestState.Unknown)));
        // Taken back before anything ran: said cancelled, not unknown.
        var withdrawn = StatelessMcp.Shape(StatelessMcp.Withdrawn(id, null));
        Assert.Equal(("cancelled", Strings.StoppedBeforeStart), (withdrawn["status"]!.ToString(), withdrawn["statusMessage"]!.ToString()));
    }

    /// <summary>Every command became a task to come back to, even one of a second.</summary>
    [Fact]
    public async Task A_short_command_is_answered_directly_and_a_cancelled_one_is_stopped()
    {
        McpServer.DirectAnswer = TimeSpan.FromSeconds(30);
        McpServer.BackgroundCall = (_, _, _) => Task.FromResult<JsonObject?>(new JsonObject { ["result"] = new JsonObject { ["isError"] = false } });
        JsonObject Call() => Modern("tools/call", new JsonObject { ["name"] = "free", ["arguments"] = new JsonObject { ["command"] = "whoami" } });
        var answer = (await Ask(Call()))!;
        Assert.Equal(4, answer["id"]!.GetValue<int>());
        Assert.Equal("complete", answer["result"]!["resultType"]!.ToString());
        Assert.False(answer["result"]!["isError"]!.GetValue<bool>());

        var stopped = new TaskCompletionSource();
        McpServer.BackgroundCall = async (_, _, stop) =>
        {
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally { stopped.SetResult(); }
            return null;
        };
        using var cancel = new CancellationTokenSource(200);
        await McpServer.HandleRequestAsync(Call(), cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(stopped.Task.IsCompleted);
    }

    [Fact]
    public async Task A_client_without_the_extension_never_gets_a_task()
    {
        var called = false;
        McpServer.BackgroundCall = (_, _, _) => { called = true; return Task.FromResult<JsonObject?>(null); };
        var answer = await Ask(Modern("tools/call", new JsonObject { ["name"] = "free_status", ["arguments"] = new JsonObject() }, tasks: false));
        Assert.Equal("complete", answer!["result"]!["resultType"]!.ToString());
        Assert.False(called);
    }
}
