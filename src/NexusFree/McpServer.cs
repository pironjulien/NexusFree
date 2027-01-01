using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexusFree;

public sealed class McpServer
{
    public const string ServerName = "nexus-free";
    public const string ServerVersion = "1.7.12";
    public static string? ConfiguredAgent { get; set; }
    public static string CurrentAgent { get; set; } = Journal.UnknownAgent;
    private static readonly HashSet<string> Protocols = ["2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25"];

    public static async Task RunStdioAsync(CancellationToken ct = default)
    {
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(Console.OpenStandardInput(), utf8);
        using var writer = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        await RunAsync(reader, writer, HandleRequestAsync, ct);
    }

    /// <summary>
    /// The server loop: one JSON-RPC message per line, each request handled on its own task. A
    /// <c>notifications/cancelled</c> cancels the token of the request it names, which stops a running <c>free</c>
    /// command; as MCP asks, a cancelled request gets no response (its outcome is in the journal and the SYSTEM log).
    /// </summary>
    internal static async Task RunAsync(TextReader reader, TextWriter writer, Func<JsonObject, CancellationToken, Task<JsonObject?>> handle, CancellationToken ct)
    {
        var lockObj = new object();
        var inFlight = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);

        while (!ct.IsCancellationRequested && await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            // A malformed message (not JSON, a method that is not a string, a key written twice, which is only seen when it
            // is read) is skipped: it never ends the server.
            JsonObject? request;
            string? method, key, cancelledKey;
            try
            {
                request = JsonNode.Parse(line) as JsonObject;
                if (request?["method"] is not JsonValue methodValue || !methodValue.TryGetValue(out method) || string.IsNullOrEmpty(method)) continue;
                key = request["id"]?.ToJsonString();
                // The id as written (1 and "1" are two requests).
                cancelledKey = method == "notifications/cancelled" && request["params"] is JsonObject notice ? notice["requestId"]?.ToJsonString() : null;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
            {
                continue;
            }

            if (method == "notifications/cancelled")
            {
                if (cancelledKey is not null && inFlight.TryGetValue(cancelledKey, out var target))
                {
                    try { target.Cancel(); } catch (ObjectDisposedException) { } // it has just ended
                }
                continue;
            }
            if (key is null) continue; // any other notification: never answered, and it runs nothing

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            inFlight[key] = cancellation;

            _ = Task.Run(async () =>
            {
                try
                {
                    JsonObject? response;
                    try { response = await handle(request, cancellation.Token); }
                    // A field of the wrong type (params that is a list, a tool name that is a number): answered as an
                    // error, instead of leaving the AI app waiting for an answer that never comes.
                    catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
                    {
                        response = StatelessMcp.Error(request["id"], -32602, Strings.InvalidRequest);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        response = StatelessMcp.Error(request["id"], -32603, Strings.RequestFailed(ex.Message));
                    }
                    if (response != null && !cancellation.IsCancellationRequested)
                    {
                        string json = response.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
                        lock (lockObj)
                        {
                            writer.WriteLine(json);
                        }
                    }
                }
                finally
                {
                    inFlight.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, cancellation));
                    cancellation.Dispose();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>A command's result as the tools show it: exit code, output, then the error if any.</summary>
    internal static string FormatResult(CommandResult res)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Strings.ExitCodeLine(res.ExitCode));
        if (res.ExitCode is 3010 or 1641) sb.AppendLine(Strings.RestartCode(res.ExitCode));
        bool wroteErrors = res.ErrorOutputAt >= 0 && res.ErrorOutputAt < res.Output.Length;
        if (wroteErrors && res.Success) sb.AppendLine(Strings.ErrorOutputWarning);
        string output = wroteErrors ? res.Output[..res.ErrorOutputAt] : res.Output;
        if (!string.IsNullOrWhiteSpace(output))
        {
            sb.AppendLine(output.TrimEnd());
        }
        if (wroteErrors)
        {
            sb.AppendLine(Strings.ErrorOutputHeader);
            sb.AppendLine(res.Output[res.ErrorOutputAt..].Trim());
        }
        if (!string.IsNullOrWhiteSpace(res.Error))
        {
            sb.AppendLine(Strings.ErrorLine(res.Error.TrimEnd()));
        }
        return sb.ToString();
    }

    /// <summary>What <c>free_result</c> and <c>--result</c> show for a request, and whether it is an error.</summary>
    internal static (string Text, bool IsError) FormatStatus(string id, RequestStatus status) => status.State switch
    {
        RequestState.Done => (FormatResult(status.Result!), !status.Result!.Success),
        RequestState.Running => (Strings.StillRunning(id, (status.SinceUtc ?? DateTime.UtcNow).ToLocalTime()), false),
        RequestState.Queued => (Strings.StillQueued(id), false),
        RequestState.Unknown => (Strings.UnknownRequest(id), true),
        _ => (Strings.InvalidRequestId, true),
    };

    /// <summary>The journal's <c>erreur</c> for a wait that ran out, and for a request still running or waiting.</summary>
    internal const string TimedOutCause = "délai dépassé", RunningCause = "en cours", QueuedCause = "en attente";

    /// <summary>The journal line of a <c>free</c> call. A wait that ran out is <c>~</c>, not a failure: the command keeps
    /// running, and its outcome is journaled when <c>free_result</c> reads it (same <c>appel</c>, the request id).</summary>
    internal static void JournalFree(string command, CommandResult res, double ms, bool asUser = false)
    {
        if (res.WaitTimedOut || res.NotTakenBack) Journal.Write(CurrentAgent, "free", command, res.Id, false, res.ExitCode, ms, TimedOutCause, Journal.Unknown, asUser);
        else Journal.Write(CurrentAgent, "free", command, res.Id, res.Success, res.ExitCode, ms, res.Error, asUser: asUser);
    }

    /// <summary>The journal line of a <c>free_result</c> call: the outcome it read for the command (<c>✓</c>, <c>✗</c>
    /// with its cause, or <c>~</c> for a restart code), <c>~</c> while it still runs or waits, <c>✗</c> for an unknown or invalid id.</summary>
    internal static void JournalResult(string requestId, RequestStatus status, string text, double ms)
    {
        string? appel = status.State == RequestState.Invalid ? null : requestId;
        switch (status.State)
        {
            case RequestState.Done:
                Journal.Write(CurrentAgent, "free_result", null, appel, status.Result!.Success, status.Result.ExitCode, ms, status.Result.Error);
                break;
            case RequestState.Running:
                Journal.Write(CurrentAgent, "free_result", null, appel, false, 0, ms, RunningCause, Journal.Unknown);
                break;
            case RequestState.Queued:
                Journal.Write(CurrentAgent, "free_result", null, appel, false, 0, ms, QueuedCause, Journal.Unknown);
                break;
            default:
                Journal.Write(CurrentAgent, "free_result", null, appel, false, 1, ms, text);
                break;
        }
    }

    /// <summary>What a task runs for a <c>free</c> call: the call as an initialize-era request (replaced in tests).</summary>
    internal static Func<JsonObject, string, CancellationToken, Task<JsonObject?>> BackgroundCall = (call, taskId, stop) => HandleCoreAsync(call, stop, taskId);

    /// <summary>How long a <c>free</c> call that may become a task is waited for first: a command that ends within it
    /// (three out of four on a real PC) is answered at once, with no task to come back to.</summary>
    internal static TimeSpan DirectAnswer = TimeSpan.FromSeconds(10);

    /// <summary>What a <c>free</c> call that is waited for runs (replaced in tests).</summary>
    internal static Func<string, int, bool, CancellationToken, Task<CommandResult>> DirectCall = Engine.ExecuteAsync;

    /// <summary>The longest wait (s) of a direct call: an AI app that reaches its own limit cancels the call, which would stop
    /// the command. The wait ends 15 s before (taking back a request nothing took needs some of them), and the answer names
    /// <c>free_result</c>.</summary>
    internal static int LongestWait(string agent) => agent switch
    {
        "antigravity" => 180 - 15, // 3 minutes per tool call (antigravity.google/docs/mcp)
        "claude" => 1800 - 15, // 30 minutes without an answer from a stdio server (code.claude.com/docs/en/mcp)
        "codex" => 3600 - 15, // tool_timeout_sec in plugin/.codex-mcp.json
        _ => int.MaxValue, // not known
    };

    /// <summary>One request, of either era: a request naming MCP 2026-07-28 in its _meta is answered statelessly
    /// (StatelessMcp), the others as before.</summary>
    public static async Task<JsonObject?> HandleRequestAsync(JsonObject req, CancellationToken ct)
    {
        string? method = req["method"]?.GetValue<string>();
        var id = req["id"];
        var modern = StatelessMcp.RequestedVersion(req);
        if (modern is null) return await HandleCoreAsync(req, ct);
        if (string.IsNullOrEmpty(method) || id is null) return null;
        if (modern != StatelessMcp.Version) return StatelessMcp.Unsupported(id, modern);
        if (CurrentAgent == Journal.UnknownAgent && StatelessMcp.ClientName(req) is { } client)
            CurrentAgent = Journal.IdentifyAgent(client);

        JsonObject? response;
        if (method == "server/discover")
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = StatelessMcp.Discover(Strings.Instructions) };
        else if (method == "tasks/get")
            response = StatelessMcp.GetTask(req["params"]?["taskId"]?.ToString()) is { } shape
                ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = shape }
                : StatelessMcp.Error(id, -32602, Strings.UnknownTask);
        else if (method == "tasks/cancel")
            response = StatelessMcp.CancelTask(req["params"]?["taskId"]?.ToString())
                ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = new JsonObject() }
                : StatelessMcp.Error(id, -32602, Strings.UnknownTask);
        else if (method == "tools/call" && StatelessMcp.TasksAllowed(req) && req["params"]?["name"]?.ToString() is "free" or "nexus_free_exec")
        {
            // A short command is answered here; a longer one goes on as a task, whose outcome tasks/get gives.
            var call = (JsonObject)req.DeepClone();
            (call["params"] as JsonObject)?.Remove("_meta");
            // The task's id is the request's: after a restart of this server, the spool still tells what became of it.
            string taskId = Engine.NewRequestId();
            response = await StatelessMcp.StartTaskAsync(id, taskId, Strings.TaskRunning(taskId), stop => BackgroundCall(call, taskId, stop), DirectAnswer, ct);
        }
        else
            response = await HandleCoreAsync(req, ct);
        if (response is not null) StatelessMcp.Complete(response, method);
        return response;
    }

    private static async Task<JsonObject?> HandleCoreAsync(JsonObject req, CancellationToken ct, string? taskId = null)
    {
        string? method = req["method"]?.GetValue<string>();
        var id = req["id"];

        if (string.IsNullOrEmpty(method)) return null;

        if (method == "initialize")
        {
            string? clientName = req["params"]?["clientInfo"]?["name"]?.ToString();
            CurrentAgent = Journal.IdentifyAgent(clientName);

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = Protocols.Contains(req["params"]?["protocolVersion"]?.ToString() ?? "")
                        ? req["params"]!["protocolVersion"]!.ToString()
                        : "2025-11-25",
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject()
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = ServerName,
                        ["version"] = ServerVersion
                    },
                    ["instructions"] = Strings.Instructions
                }
            };
        }

        if (method == "ping")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject()
            };
        }

        if (method == "tools/list")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["tools"] = GetToolsSchema()
                }
            };
        }

        if (method == "tools/call")
        {
            var paramsObj = req["params"] as JsonObject;
            string toolName = paramsObj?["name"]?.GetValue<string>() ?? "";
            var args = paramsObj?["arguments"] as JsonObject ?? new JsonObject();

            bool isError = false;
            string? stop = null;
            string resultText;
            var sw = Stopwatch.StartNew();

            try
            {
                if (toolName == "free" || toolName == "nexus_free_exec")
                {
                    // An argument it does not know is never dropped in silence: "asUser" would run under SYSTEM.
                    RefuseUnknown(args, "command", "as_user", "timeout_seconds");
                    string command = args["command"]?.GetValue<string>() ?? "";
                    int timeout = args["timeout_seconds"]?.GetValue<int>() ?? 600;

                    bool asUser = args["as_user"]?.GetValue<bool>() ?? false;

                    var res = taskId is not null ? await Engine.ExecuteToEndAsync(command, taskId, asUser, ct) : await DirectCall(command, Math.Min(timeout, LongestWait(CurrentAgent)), asUser, ct);
                    sw.Stop();
                    isError = !res.Success;
                    stop = res.Stopped ? StopConfirmed : res.StopUncertain || res.NotTakenBack ? StopUnconfirmed : null;
                    resultText = FormatResult(res);

                    JournalFree(command, res, sw.Elapsed.TotalMilliseconds, asUser);
                }
                else if (toolName == "free_result")
                {
                    RefuseUnknown(args, "id");
                    string requestId = (args["id"]?.GetValue<string>() ?? "").Trim();
                    var status = Engine.ReadResult(requestId);
                    sw.Stop();
                    (resultText, isError) = FormatStatus(requestId, status);
                    JournalResult(requestId, status, resultText, sw.Elapsed.TotalMilliseconds);
                }
                else if (toolName == "free_status")
                {
                    RefuseUnknown(args, "id");
                    string? requestId = args["id"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrEmpty(requestId)) requestId = null;
                    if (requestId is not null && !Engine.IsRequestId(requestId))
                    {
                        sw.Stop();
                        isError = true;
                        resultText = Strings.InvalidRequestId;
                        Journal.Write(CurrentAgent, "free_status", null, null, false, 1, sw.Elapsed.TotalMilliseconds, resultText);
                    }
                    else
                    {
                        var status = Engine.GetStatus(requestId);
                        sw.Stop();
                        resultText = status.ToJsonString(Engine.ReadableJson);
                        bool installed = status["installed"]?.GetValue<bool>() ?? false;
                        Journal.Write(CurrentAgent, "free_status", null, requestId, installed, installed ? 0 : 1, sw.Elapsed.TotalMilliseconds, null);
                    }
                }
                else
                {
                    sw.Stop();
                    isError = true;
                    resultText = Strings.UnknownTool(toolName);
                    Journal.Write(CurrentAgent, toolName, null, null, false, 1, sw.Elapsed.TotalMilliseconds, "Unknown tool");
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                isError = true;
                resultText = Strings.ToolFailed(toolName, ex.Message);
                Journal.Write(CurrentAgent, toolName, null, null, false, 1, sw.Elapsed.TotalMilliseconds, ex.Message);
            }

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id?.DeepClone(),
                ["result"] = ToolResult(resultText, isError, stop)
            };
        }

        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = Strings.UnsupportedMethod(method)
            }
        };
    }

    internal static JsonObject ToolResult(string text, bool isError, string? stop = null)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = isError,
        };
        if (stop is not null) result["_meta"] = new JsonObject { [MetaStop] = stop };
        return result;
    }

    /// <summary>In a result's _meta, only when a stop was asked and did not come too late: whether the command's end is known
    /// (<see cref="StatelessMcp"/> gives the task its status from it, not from the text).</summary>
    internal const string MetaStop = "io.github.pironjulien/nexus-free-stop", StopConfirmed = "confirmed", StopUnconfirmed = "unconfirmed";

    private static void RefuseUnknown(JsonObject args, params string[] known)
    {
        foreach (var (name, _) in args)
            if (!known.Contains(name)) throw new ArgumentException(Strings.UnknownToolArgument(name, string.Join(", ", known)));
    }

    /// <summary>The annotations of a tool that runs nothing: an AI app may call it without asking its user.</summary>
    private static JsonObject ReadOnly() => new() { ["readOnlyHint"] = true, ["openWorldHint"] = false };

    private static JsonArray GetToolsSchema()
    {
        return new JsonArray(
            new JsonObject
            {
                ["name"] = "free",
                ["description"] = Strings.FreeDescription,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["command"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = Strings.CommandDescription
                        },
                        ["as_user"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = Strings.AsUserDescription
                        },
                        ["timeout_seconds"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = Strings.TimeoutDescription
                        }
                    },
                    ["required"] = new JsonArray("command"),
                    ["additionalProperties"] = false
                }
            },
            new JsonObject
            {
                ["name"] = "free_result",
                ["description"] = Strings.ResultDescription,
                ["annotations"] = ReadOnly(),
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = Strings.ResultIdDescription
                        }
                    },
                    ["required"] = new JsonArray("id"),
                    ["additionalProperties"] = false
                }
            },
            new JsonObject
            {
                ["name"] = "free_status",
                ["description"] = Strings.StatusDescription,
                ["annotations"] = ReadOnly(),
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = Strings.StatusIdDescription
                        }
                    },
                    ["additionalProperties"] = false
                }
            });
    }
}
