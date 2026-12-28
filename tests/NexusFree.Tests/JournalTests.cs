using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace NexusFree.Tests;

public class JournalTests
{
    [Theory]
    [InlineData("antigravity", "antigravity")]
    [InlineData("jetski", "antigravity")]
    [InlineData("Claude Code", "claude")]
    [InlineData("claude-desktop", "claude")]
    [InlineData("codex-cli", "codex")]
    [InlineData(null, "unknown")]
    [InlineData("some-other-mcp-client", "unknown")]
    public void IdentifyAgent_RecognizesAgents(string? client, string expected)
    {
        McpServer.ConfiguredAgent = null;
        var identified = Journal.IdentifyAgent(client);
        Assert.Equal(expected, identified);
    }

    /// <summary>--agent with any other name was counted as Antigravity.</summary>
    [Theory]
    [InlineData("Claude", "claude")]
    [InlineData("chatgpt", "codex")]
    [InlineData("gemini", "antigravity")]
    [InlineData("cursor", "unknown")]
    public void NormalizeAgent_CountsOnlyTheThreeApps(string agent, string expected)
    {
        Assert.Equal(expected, Journal.NormalizeAgent(agent));
    }

    [Theory]
    [InlineData("dism /online /cleanup-image /checkhealth", "dism.exe")]
    [InlineData("sfc /scannow", "sfc.exe")]
    [InlineData("whoami", "whoami.exe")]
    [InlineData("& 'C:\\Windows\\System32\\cmd.exe' /c dir", "cmd.exe")]
    [InlineData("\"C:\\Program Files\\app.exe\" --arg", "app.exe")]
    [InlineData("Restart-Service wuauserv", "powershell.exe")]
    [InlineData("whoami.exe;hostname.exe", "whoami.exe")]
    [InlineData("whoami.exe\nhostname.exe", "whoami.exe")]
    [InlineData("whoami|more.exe", "whoami.exe")]
    [InlineData("&'C:\\Tools\\app.exe' /s", "app.exe")]
    [InlineData("$p='secret';app.exe", "powershell.exe")]
    [InlineData("$p=secret.exe", "powershell.exe")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ExtractApp_ReturnsProperBinary(string? cmd, string? expected)
    {
        var app = Journal.ExtractApp(cmd);
        Assert.Equal(expected, app);
    }

    [Fact]
    public void CleanError_SanitizesAndLimitsLength()
    {
        string raw = "Accès refusé: [Détail sensible à l'écran]";
        var cleaned = Journal.CleanError(raw);
        Assert.Equal("Accès refusé", cleaned);

        string longText = new string('A', 120);
        var truncated = Journal.CleanError(longText);
        Assert.NotNull(truncated);
        Assert.Equal(80, truncated.Length);
    }

    [Theory]
    [InlineData("L'utilisateur n'a pas de session Windows ouverte : as_user en a besoin", "L'utilisateur n'a pas de session Windows ouverte")]
    [InlineData("L’opération a échoué", "L’opération a échoué")]
    [InlineData("Could not find file 'C:\\private\\name.txt'.", "Could not find file")]
    public void CleanError_KeepsApostrophesAndCutsAtQuotes(string raw, string expected) => Assert.Equal(expected, Journal.CleanError(raw));

    /// <summary>Two AI sessions writing at once: the second line was dropped without a word.</summary>
    [Fact]
    public async Task Write_WaitsForAnotherSessionWritingItsLine()
    {
        Journal.Write("codex", "free", "whoami", "req-first", true, 0, 1);
        string file = Path.Combine(TestEnvironment.JournalHome, "free", "codex", $"{DateTime.UtcNow:yyyy-MM}.jsonl");
        Task written;
        using (new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            written = Task.Run(() => Journal.Write("codex", "free", "whoami", "req-second", true, 0, 1), TestContext.Current.CancellationToken);
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        await written;
        Assert.Contains("req-second", File.ReadLines(file).Last(), StringComparison.Ordinal);
    }

    [Fact]
    public void Write_CreatesStandardJsonlRow()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "nexusfree-journal-test-" + Guid.NewGuid().ToString("N"));
        string prevHome = Environment.GetEnvironmentVariable("NEXUS_JOURNAL_HOME") ?? "";
        Environment.SetEnvironmentVariable("NEXUS_JOURNAL_HOME", tempDir);

        try
        {
            Journal.Write("antigravity", "free", "dism /online", "req-test-1", true, 0, 42.4, null);

            string nowMonth = DateTime.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            string expectedFile = Path.Combine(tempDir, "free", "antigravity", $"{nowMonth}.jsonl");

            Assert.True(File.Exists(expectedFile), $"Le fichier {expectedFile} doit exister.");
            string[] lines = File.ReadAllLines(expectedFile);
            Assert.Single(lines);

            var json = JsonNode.Parse(lines[0]) as JsonObject;
            Assert.NotNull(json);
            Assert.Equal(1, json["v"]?.GetValue<int>());
            Assert.Equal("antigravity", json["agent"]?.ToString());
            Assert.Equal(McpServer.ServerVersion, json["outil"]?.ToString());
            Assert.Equal("req-test-1", json["appel"]?.ToString());
            Assert.Equal("dism.exe", json["app"]?.ToString());
            Assert.Null(json["cadre"]);
            Assert.Equal("free", json["action"]?.ToString());
            Assert.Equal("elevation:system", json["technique"]?.ToString());
            Assert.Equal("✓", json["issue"]?.ToString());
            Assert.Equal(42, json["ms"]?.GetValue<int>());
            Assert.False(json["premier_plan"]?.GetValue<bool>());
            Assert.Null(json["erreur"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NEXUS_JOURNAL_HOME", string.IsNullOrEmpty(prevHome) ? null : prevHome);
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void Write_FailureWithEmptyErrorKeepsTheExitCode()
    {
        // 25/11/2026: a SYSTEM command that failed without writing to stderr was journaled with no cause at all.
        string tempDir = Path.Combine(Path.GetTempPath(), "nexusfree-journal-test-" + Guid.NewGuid().ToString("N"));
        string prevHome = Environment.GetEnvironmentVariable("NEXUS_JOURNAL_HOME") ?? "";
        Environment.SetEnvironmentVariable("NEXUS_JOURNAL_HOME", tempDir);
        try
        {
            Journal.Write("codex", "free", "sc query x", "req-test-2", false, 1, 10, "");
            string nowMonth = DateTime.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            var json = JsonNode.Parse(File.ReadAllLines(Path.Combine(tempDir, "free", "codex", $"{nowMonth}.jsonl"))[0]) as JsonObject;
            Assert.Equal("✗", json!["issue"]?.ToString());
            Assert.Equal("exit code 1", json["erreur"]?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("NEXUS_JOURNAL_HOME", string.IsNullOrEmpty(prevHome) ? null : prevHome);
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
