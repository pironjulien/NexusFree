using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NexusFree.Tests;

public class ProtocolTests
{
    [Fact]
    public async Task Initialize_Returns_ValidCapabilities_And_ServerInfo()
    {
        var initReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2025-11-25"
            }
        };

        var resp = await McpServer.HandleRequestAsync(initReq, CancellationToken.None);
        Assert.NotNull(resp);
        Assert.Equal("2.0", resp["jsonrpc"]?.ToString());
        Assert.Equal(1, resp["id"]?.GetValue<int>());

        var result = resp["result"] as JsonObject;
        Assert.NotNull(result);
        Assert.Equal("nexus-free", result["serverInfo"]?["name"]?.ToString());
        Assert.NotNull(result["capabilities"]?["tools"]);
    }

    [Fact]
    public async Task ToolsList_Contains_Free_And_FreeStatus()
    {
        var listReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/list"
        };

        var resp = await McpServer.HandleRequestAsync(listReq, CancellationToken.None);
        Assert.NotNull(resp);

        var tools = resp["result"]?["tools"] as JsonArray;
        Assert.NotNull(tools);
        Assert.True(tools.Count >= 2);

        bool hasFree = false;
        bool hasStatus = false;

        foreach (var t in tools)
        {
            string name = t?["name"]?.ToString() ?? "";
            if (name == "free") hasFree = true;
            if (name == "free_status") hasStatus = true;
        }

        Assert.True(hasFree, "L'outil 'free' doit être présent.");
        Assert.True(hasStatus, "L'outil 'free_status' doit être présent.");
    }

    [Fact]
    public async Task Ping_Returns_EmptyObject()
    {
        var pingReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = "test-ping",
            ["method"] = "ping"
        };

        var resp = await McpServer.HandleRequestAsync(pingReq, CancellationToken.None);
        Assert.NotNull(resp);
        Assert.NotNull(resp["result"]);
    }

    /// <summary>A malformed message (a method or params of the wrong JSON type) is skipped: it ended the server loop
    /// with an exception, and with it the AI session's NexusFree.</summary>
    [Fact]
    public async Task Malformed_Messages_Are_Skipped_And_The_Server_Keeps_Answering()
    {
        var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"method":5}""",
            """{"jsonrpc":"2.0","id":2,"method":{"name":"ping"}}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":[1]}""",
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":"1"}""",
            """{"jsonrpc":"2.0","id":1,"id":1,"method":"ping"}""", // a key written twice ended the server
            """{"jsonrpc":"2.0","id":1,"method":"\ud800"}""", // so did half a character
            """{"jsonrpc":"2.0","method":"notifications/roots/list_changed"}""", // a notification is never answered
            """{"jsonrpc":"2.0","method":"ping"}""",
            """{"jsonrpc":"2.0","id":3,"method":"ping"}"""));
        var text = new StringWriter();
        var output = TextWriter.Synchronized(text);
        string Written() { lock (output) return text.ToString(); }

        await McpServer.RunAsync(input, output, McpServer.HandleRequestAsync, TestContext.Current.CancellationToken);

        for (int i = 0; i < 100 && !Written().Contains("\"id\":3", StringComparison.Ordinal); i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        string written = Written();
        Assert.Contains("\"id\":3", written, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\":1", written, StringComparison.Ordinal);
        Assert.DoesNotContain("\"id\":2", written, StringComparison.Ordinal);
        Assert.Single(written.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>A request with a field of the wrong type was never answered: the AI app waited for nothing.</summary>
    [Fact]
    public async Task A_Request_With_A_Wrong_Field_Type_Is_Answered_With_An_Error()
    {
        var input = new StringReader(string.Join('\n',
            """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":5}}""",
            """{"jsonrpc":"2.0","id":12,"method":"tools/list","params":[1]}"""));
        var text = new StringWriter();
        var output = TextWriter.Synchronized(text);
        string Written() { lock (output) return text.ToString(); }
        await McpServer.RunAsync(input, output, McpServer.HandleRequestAsync, TestContext.Current.CancellationToken);
        for (int i = 0; i < 100 && Written().Count(c => c == '\n') < 2; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        var answers = Written().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).OrderBy(a => a["id"]!.GetValue<int>()).ToArray();
        Assert.Equal([11, 12], answers.Select(a => a["id"]!.GetValue<int>()));
        Assert.All(answers, a => Assert.Equal(-32602, a["error"]!["code"]!.GetValue<int>()));
    }

    /// <summary>A failure of the disk (a stop request that cannot be written) left the AI app without an answer too.</summary>
    [Fact]
    public async Task A_Request_That_Fails_Is_Answered_With_An_Error()
    {
        var text = new StringWriter();
        var output = TextWriter.Synchronized(text);
        string Written() { lock (output) return text.ToString(); }
        await McpServer.RunAsync(new StringReader("""{"jsonrpc":"2.0","id":13,"method":"tasks/cancel"}"""), output, (_, _) => throw new IOException("disk full"), TestContext.Current.CancellationToken);
        for (int i = 0; i < 40 && Written().Length == 0; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        var answer = JsonNode.Parse(Written())!;
        Assert.Equal(13, answer["id"]!.GetValue<int>());
        Assert.Equal(-32603, answer["error"]!["code"]!.GetValue<int>());
        Assert.Contains("disk full", answer["error"]!["message"]!.ToString(), StringComparison.Ordinal);
    }

    /// <summary>free_status(request_id=...) showed every request's lines as if they were that one's.</summary>
    [Theory]
    [InlineData("free_status")]
    [InlineData("free_result")]
    public async Task A_Misspelled_Argument_Is_Named(string tool)
    {
        var answer = await McpServer.HandleRequestAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = new JsonObject { ["request_id"] = "x" } },
        }, CancellationToken.None);
        Assert.True(answer!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("request_id", answer["result"]!["content"]![0]!["text"]!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_The_Tools_That_Run_Nothing_Are_Declared_Read_Only()
    {
        var list = await McpServer.HandleRequestAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }, CancellationToken.None);
        var readOnly = ((JsonArray)list!["result"]!["tools"]!).Where(t => t!["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true).Select(t => t!["name"]!.ToString());
        Assert.Equal(["free_result", "free_status"], readOnly);
    }

    [Fact]
    public async Task FreeStatus_ToolCall_Returns_Json_Status()
    {
        Assert.Equal(TestEnvironment.JournalHome, Environment.GetEnvironmentVariable("NEXUS_JOURNAL_HOME"));
        var callReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "free_status"
            }
        };

        var resp = await McpServer.HandleRequestAsync(callReq, CancellationToken.None);
        Assert.NotNull(resp);
        var content = resp["result"]?["content"] as JsonArray;
        Assert.NotNull(content);
        Assert.NotEmpty(content);
        string text = content[0]?["text"]?.ToString() ?? "";
        Assert.Contains("taskName", text);
        var journal = Path.Combine(TestEnvironment.JournalHome, "free", McpServer.CurrentAgent, $"{DateTime.UtcNow:yyyy-MM}.jsonl");
        Assert.True(File.Exists(journal), "The real tool call must journal only inside the test host's temporary home.");
        Assert.Contains(File.ReadLines(journal), line => JsonNode.Parse(line)?["action"]?.GetValue<string>() == "free_status");
    }
}
