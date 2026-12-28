using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NexusFree;

public static partial class Journal
{
    private static readonly object Gate = new();

    private static readonly HashSet<string> KnownExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "dism", "sfc", "whoami", "chkdsk", "schtasks", "net", "reg", "sc", "cmd",
        "taskkill", "tasklist", "robocopy", "bcdedit", "wbadmin", "attrib", "takeown",
        "icacls", "cipher", "diskpart", "gpupdate", "gpresult", "powershell", "pwsh"
    };

    // What may quote a path or a value starts here. An apostrophe inside a word is no quote: French causes were cut to "L".
    [GeneratedRegex(@"[«""“(\[:{]|(?<!\p{L})['’]|['’](?!\p{L})")]
    private static partial Regex CutRegex();

    public static string IdentifyAgent(string? client)
    {
        var configured = McpServer.ConfiguredAgent;
        if (!string.IsNullOrWhiteSpace(configured)) return NormalizeAgent(configured);

        var env = Environment.GetEnvironmentVariable("NEXUS_AGENT");
        if (!string.IsNullOrWhiteSpace(env)) return NormalizeAgent(env);

        var name = (client ?? "").ToLowerInvariant();
        if (name.Contains("codex")) return "codex";
        if (name.Contains("claude")) return "claude";
        if (name.Contains("antigravity") || name.Contains("gemini") || name.Contains("jetski")) return "antigravity";

        // Never counted as one of the three: another MCP client's calls would be read as Antigravity's.
        return UnknownAgent;
    }

    /// <summary>The journal's agent for a client that is none of the three AI apps.</summary>
    public const string UnknownAgent = "unknown";

    /// <summary>The journal's issue for an outcome not known: not yet (a wait that ran out, a command still running), or
    /// not for sure (<see cref="RestartCause"/>).</summary>
    public const string Unknown = "~";

    /// <summary>The journal's <c>erreur</c> for exit codes 3010 and 1641: only usually a success, so neither <c>✓</c> nor <c>✗</c>.</summary>
    internal const string RestartCause = "redémarrage nécessaire";

    public static string NormalizeAgent(string agent)
    {
        var lower = agent.Trim().ToLowerInvariant();
        return lower switch
        {
            "claude" or "claude-code" or "claudecode" => "claude",
            "codex" or "chatgpt" => "codex",
            "antigravity" or "gemini" or "jetski" => "antigravity",
            _ => UnknownAgent
        };
    }

    public static string? ExtractApp(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        if (trimmed.StartsWith('&')) trimmed = trimmed[1..].TrimStart();

        string firstToken;
        if (trimmed.StartsWith('"'))
        {
            int nextQuote = trimmed.IndexOf('"', 1);
            firstToken = nextQuote > 1 ? trimmed[1..nextQuote] : trimmed[1..];
        }
        else if (trimmed.StartsWith('\''))
        {
            int nextQuote = trimmed.IndexOf('\'', 1);
            firstToken = nextQuote > 1 ? trimmed[1..nextQuote] : trimmed[1..];
        }
        else
        {
            int end = trimmed.IndexOfAny([' ', '\t', '\r', '\n', ';', '|', '&']);
            firstToken = end >= 0 ? trimmed[..end] : trimmed;
        }

        firstToken = Path.GetFileName(firstToken).Trim().ToLowerInvariant();
        // Only a program's plain name: anything else ("$p='...'") is the command's text, which the journal never holds.
        if (firstToken.Length == 0 || !firstToken.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+' or ' ')) return "powershell.exe";

        if (firstToken.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return firstToken;
        }

        if (KnownExecutables.Contains(firstToken))
        {
            return firstToken + ".exe";
        }

        return "powershell.exe";
    }

    private static readonly char[] LineBreaks = ['\r', '\n'];

    public static string? CleanError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split(LineBreaks, StringSplitOptions.RemoveEmptyEntries);
        var firstLine = parts.Length > 0 ? parts[0].Trim() : text.Trim();
        var debut = CutRegex().Split(firstLine, 2)[0].Trim(' ', '.', ',', ';', '-');
        return debut.Length == 0 ? "error" : (debut.Length <= 80 ? debut : debut[..80]);
    }

    /// <summary>One journal line. <paramref name="issue"/>, when given (<see cref="Unknown"/>), replaces the
    /// <c>✓</c> / <c>✗</c> that <paramref name="success"/> gives, or the <c>~</c> of a restart code.</summary>
    public static void Write(string agent, string action, string? command, string? reqId, bool success, int exitCode, double ms, string? error = null, string? issue = null, bool asUser = false)
    {
        if (Environment.GetEnvironmentVariable("NEXUS_JOURNAL") is "0" or "off" or "false" or "no") return;

        try
        {
            var now = DateTimeOffset.UtcNow;
            string? app = action == "free" ? ExtractApp(command) : null;
            if (issue is null && exitCode is (3010 or 1641)) (issue, error) = (Unknown, RestartCause);
            issue ??= success ? "✓" : "✗";
            // An empty error (a command that failed without writing to stderr) falls back to its exit code.
            string? errClean = issue == "✓" ? null : CleanError(string.IsNullOrWhiteSpace(error) ? (exitCode != 0 ? $"exit code {exitCode}" : null) : error);

            var row = new JsonObject
            {
                ["v"] = 1,
                ["ts"] = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["agent"] = agent,
                ["outil"] = McpServer.ServerVersion,
                ["appel"] = reqId ?? Guid.NewGuid().ToString("N"),
                ["app"] = app,
                ["cadre"] = null,
                ["action"] = action,
                ["technique"] = action != "free" ? null : asUser ? "elevation:user" : "elevation:system",
                ["issue"] = issue,
                ["ms"] = (int)Math.Round(ms),
                ["premier_plan"] = false,
                ["erreur"] = errClean
            };

            string root = Environment.GetEnvironmentVariable("NEXUS_JOURNAL_HOME")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexus", "journal");
            string dir = Path.Combine(root, "free", agent);
            string file = Path.Combine(dir, $"{now:yyyy-MM}.jsonl");

            lock (Gate)
            {
                Directory.CreateDirectory(dir);
                string line = row.ToJsonString() + "\n";
                for (int attempt = 0; ; attempt++)
                {
                    try { File.AppendAllText(file, line, new UTF8Encoding(false)); break; }
                    catch (IOException) when (attempt < 40) { Thread.Sleep(5); } // another AI session is writing its own line
                }
            }
        }
        catch (Exception)
        {
            // Journaling must never block or throw
        }
    }
}
