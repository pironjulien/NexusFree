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
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject?>> original = McpServer.BackgroundCall;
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
        McpServer.BackgroundCall = async (call, stop) =>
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
        await Ask(Modern("tasks/cancel", new JsonObject { ["taskId"] = other }));
        Assert.Equal("cancelled", (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = other })))!["result"]!["status"]!.ToString());
        Assert.Equal(-32602, (await Ask(Modern("tasks/get", new JsonObject { ["taskId"] = "free-unknown" })))!["error"]!["code"]!.GetValue<int>());
    }

    /// <summary>Every command became a task to come back to, even one of a second.</summary>
    [Fact]
    public async Task A_short_command_is_answered_directly_and_a_cancelled_one_is_stopped()
    {
        McpServer.DirectAnswer = TimeSpan.FromSeconds(30);
        McpServer.BackgroundCall = (_, _) => Task.FromResult<JsonObject?>(new JsonObject { ["result"] = new JsonObject { ["isError"] = false } });
        JsonObject Call() => Modern("tools/call", new JsonObject { ["name"] = "free", ["arguments"] = new JsonObject { ["command"] = "whoami" } });
        var answer = (await Ask(Call()))!;
        Assert.Equal(4, answer["id"]!.GetValue<int>());
        Assert.Equal("complete", answer["result"]!["resultType"]!.ToString());
        Assert.False(answer["result"]!["isError"]!.GetValue<bool>());

        var stopped = new TaskCompletionSource();
        McpServer.BackgroundCall = async (_, stop) =>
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
        McpServer.BackgroundCall = (_, _) => { called = true; return Task.FromResult<JsonObject?>(null); };
        var answer = await Ask(Modern("tools/call", new JsonObject { ["name"] = "free_status", ["arguments"] = new JsonObject() }, tasks: false));
        Assert.Equal("complete", answer!["result"]!["resultType"]!.ToString());
        Assert.False(called);
    }
}
