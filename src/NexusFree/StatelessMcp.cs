using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace NexusFree;

/// <summary>MCP 2026-07-28, the stateless revision, on this stdio server: server/discover, every result marked
/// resultType, an unknown version refused with the supported ones, and the Tasks extension for <c>free</c>: a client
/// that declares it gets a command still running after a few seconds as a task and reads its outcome with tasks/get
/// (Claude Code resumes on it by itself), instead of a call blocked for the whole command. Initialize-based clients are unchanged.</summary>
internal static class StatelessMcp
{
    public const string Version = "2026-07-28";
    public const string MetaVersion = "io.modelcontextprotocol/protocolVersion";
    public const string MetaClientInfo = "io.modelcontextprotocol/clientInfo";
    public const string MetaClientCapabilities = "io.modelcontextprotocol/clientCapabilities";
    public const string MetaServerInfo = "io.modelcontextprotocol/serverInfo";
    public const string TasksExtension = "io.modelcontextprotocol/tasks";
    public const int UnsupportedProtocolVersion = -32022;

    /// <summary>Every version this server speaks, newest first (named in an unsupported-version error).</summary>
    public static readonly string[] Supported = [Version, "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>The tool list only changes with a new version of the server.</summary>
    public const int ToolsTtlMs = 3_600_000;

    /// <summary>A finished task stays readable this long (ms).</summary>
    public const int TaskTtlMs = 3_600_000;
    public const int PollIntervalMs = 2000;

    public static string? RequestedVersion(JsonObject request) =>
        request["params"]?["_meta"]?[MetaVersion] is JsonValue value && value.TryGetValue<string>(out var version) ? version : null;

    public static string? ClientName(JsonObject request) => request["params"]?["_meta"]?[MetaClientInfo]?["name"]?.ToString();

    public static bool TasksAllowed(JsonObject request) =>
        request["params"]?["_meta"]?[MetaClientCapabilities]?["extensions"]?[TasksExtension] is JsonObject;

    public static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = error };
    }

    public static JsonObject Unsupported(JsonNode? id, string requested)
    {
        var supported = new JsonArray();
        foreach (var version in Supported) supported.Add((JsonNode)JsonValue.Create(version));
        return Error(id, UnsupportedProtocolVersion, "Unsupported protocol version", new JsonObject { ["supported"] = supported, ["requested"] = requested });
    }

    public static JsonObject ServerInfo() => new() { ["name"] = McpServer.ServerName, ["version"] = McpServer.ServerVersion };

    public static JsonObject Discover(string instructions) => new()
    {
        ["supportedVersions"] = new JsonArray(Version),
        ["capabilities"] = new JsonObject
        {
            ["tools"] = new JsonObject(),
            ["extensions"] = new JsonObject { [TasksExtension] = new JsonObject() },
        },
        ["instructions"] = instructions,
    };

    /// <summary>A modern answer: resultType on every result (a task keeps its own), the server in its _meta, and
    /// the tool list's freshness on tools/list and server/discover.</summary>
    public static void Complete(JsonObject response, string? method)
    {
        if (response["result"] is not JsonObject result) return;
        if (result["resultType"] is null) result["resultType"] = "complete";
        var meta = result["_meta"] as JsonObject ?? new JsonObject();
        meta[MetaServerInfo] = ServerInfo();
        result["_meta"] = meta;
        if (method is "tools/list" or "server/discover")
        {
            result["ttlMs"] = ToolsTtlMs;
            result["cacheScope"] = "private";
        }
    }

    private sealed class Entry
    {
        public required string Id { get; init; }
        public required DateTimeOffset Created { get; init; }
        public DateTimeOffset Updated { get; set; }
        public string Status { get; set; } = "working";
        public JsonObject? Result { get; set; }
        public JsonObject? Failure { get; set; }
        public string? Message { get; set; }
        public required CancellationTokenSource Stop { get; init; }
        public readonly object Gate = new();
    }

    private static readonly ConcurrentDictionary<string, Entry> Tasks = new(StringComparer.Ordinal);

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static JsonObject Shape(Entry task)
    {
        lock (task.Gate)
        {
            var shape = new JsonObject
            {
                ["taskId"] = task.Id,
                ["status"] = task.Status,
                ["createdAt"] = Stamp(task.Created),
                ["lastUpdatedAt"] = Stamp(task.Updated),
                ["ttlMs"] = TaskTtlMs,
                ["pollIntervalMs"] = PollIntervalMs,
            };
            if (task.Message is not null) shape["statusMessage"] = task.Message;
            if (task.Status == "completed" && task.Result is not null) shape["result"] = task.Result.DeepClone();
            if (task.Status == "failed" && task.Failure is not null) shape["error"] = task.Failure.DeepClone();
            return shape;
        }
    }

    /// <summary>Runs a tool call in the background and answers request <paramref name="id"/>: with the call's own
    /// response when it ends within <paramref name="direct"/> (the extension lets the server choose), otherwise with a
    /// CreateTaskResult. run answers the call as a JSON-RPC response; its result becomes the task's result, its error
    /// the task's error. Cancelling <paramref name="ct"/> before the answer stops the call.</summary>
    public static async Task<JsonObject> StartTaskAsync(JsonNode id, string message, Func<CancellationToken, Task<JsonObject?>> run, TimeSpan direct, CancellationToken ct)
    {
        Purge();
        var now = DateTimeOffset.UtcNow;
        var task = new Entry { Id = "free-" + Guid.NewGuid().ToString("N"), Created = now, Updated = now, Message = message, Stop = new CancellationTokenSource() };
        var work = Task.Run(async () =>
        {
            string status; JsonObject? result = null, failure = null;
            try
            {
                var response = await run(task.Stop.Token);
                if (response?["error"] is JsonObject error) { status = "failed"; failure = (JsonObject)error.DeepClone(); }
                else { status = "completed"; result = response?["result"]?.DeepClone() as JsonObject ?? new JsonObject(); }
            }
            catch (OperationCanceledException) { status = "cancelled"; }
            catch (Exception ex)
            {
                // Boundary: a failed command becomes a failed task, never a lost thread.
                status = "failed";
                failure = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
            }
            lock (task.Gate)
            {
                if (task.Status == "working")
                {
                    task.Status = task.Stop.IsCancellationRequested ? "cancelled" : status;
                    task.Result = result; task.Failure = failure;
                    if (task.Status == "completed") task.Message = null;
                }
                task.Updated = DateTimeOffset.UtcNow;
            }
        }, CancellationToken.None);
        using (ct.Register(task.Stop.Cancel))
        {
            await Task.WhenAny(work, Task.Delay(direct, ct));
            // Cancelled: the call is being stopped, and its end is waited for (its request gets no answer).
            if (ct.IsCancellationRequested) await work;
        }
        if (work.IsCompleted)
        {
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            if (task.Failure is not null) response["error"] = task.Failure;
            else response["result"] = task.Result ?? new JsonObject();
            task.Stop.Dispose();
            return response;
        }
        Tasks[task.Id] = task;
        var created = Shape(task);
        // Ended in between: the answer still names a working task, and tasks/get gives its end.
        created["status"] = "working";
        created.Remove("result");
        created.Remove("error");
        created["resultType"] = "task";
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = created };
    }

    /// <summary>tasks/get: the task's state, with its result once completed; null for an unknown task.</summary>
    public static JsonObject? GetTask(string? taskId)
    {
        Purge();
        return taskId is not null && Tasks.TryGetValue(taskId, out var task) ? Shape(task) : null;
    }

    /// <summary>tasks/cancel: stops the command as a cancelled request does; false for an unknown task.</summary>
    public static bool CancelTask(string? taskId)
    {
        if (taskId is null || !Tasks.TryGetValue(taskId, out var task)) return false;
        lock (task.Gate)
        {
            if (task.Status == "working") { task.Status = "cancelled"; task.Updated = DateTimeOffset.UtcNow; }
        }
        try { task.Stop.Cancel(); } catch (ObjectDisposedException) { } // already ended
        return true;
    }

    private static void Purge()
    {
        var limit = DateTimeOffset.UtcNow.AddMilliseconds(-TaskTtlMs);
        foreach (var (id, task) in Tasks)
            if (task.Status != "working" && task.Updated < limit && Tasks.TryRemove(id, out _)) task.Stop.Dispose();
    }
}
