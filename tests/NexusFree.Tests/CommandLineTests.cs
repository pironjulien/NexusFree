namespace NexusFree.Tests;

/// <summary>The engine's command line: an argument it does not know is refused instead of starting a silent MCP server.</summary>
public sealed class CommandLineTests
{
    private static string[] Split(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Theory]
    [InlineData("")]
    [InlineData("--mcp")]
    [InlineData("--mcp --agent antigravity")]
    [InlineData("--exec --help")]
    [InlineData("--install --apply")]
    [InlineData("--status")]
    [InlineData("--result req-0123456789abcdef0123456789abcdef")]
    [InlineData("-v")]
    public void Known_arguments_are_accepted(string line) => Assert.Null(Program.UnknownArgument(Split(line)));

    [Theory]
    [InlineData("--helpp", "--helpp")]
    [InlineData("--mcp --debug", "--debug")]
    [InlineData("whoami", "whoami")]
    [InlineData("--exec", "--exec")] // a value is missing: refused, never the silent MCP server
    [InlineData("--result", "--result")]
    [InlineData("--mcp --agent", "--agent")]
    public void An_unknown_argument_is_named(string line, string expected) => Assert.Equal(expected, Program.UnknownArgument(Split(line)));

    /// <summary>The state NexusSystem reads: the version installed, never "up to date" since nothing was compared.</summary>
    [Fact]
    public void The_status_file_says_what_is_installed_and_nothing_it_did_not_check()
    {
        string file = Path.Combine(TestEnvironment.StatusHome, "free.json");
        Program.WriteStatusFile();
        try
        {
            var status = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            Assert.Equal((McpServer.ServerVersion, "installed"), (status["version"]!.ToString(), status["message"]!.ToString()));
            Assert.Null(status["latest"]);
        }
        finally { File.Delete(file); }
    }

    /// <summary>Programs that elevate through the command line left no line in the shared journal.</summary>
    [Fact]
    public async Task Result_and_exec_are_journaled_from_the_command_line()
    {
        string previous = McpServer.CurrentAgent;
        string id = Engine.NewRequestId();
        try
        {
            Assert.Equal(1, Program.ShowResult(id));
            Assert.Equal(1, await Program.ExecAsync(" ")); // refused before anything is sent: nothing is elevated
        }
        finally { McpServer.CurrentAgent = previous; }
        var lines = File.ReadLines(Path.Combine(TestEnvironment.JournalHome, "free", Journal.UnknownAgent, $"{DateTime.UtcNow:yyyy-MM}.jsonl")).ToArray();
        Assert.Contains(lines, l => l.Contains(id, StringComparison.Ordinal) && l.Contains("\"free_result\"", StringComparison.Ordinal));
        Assert.Contains("\"action\":\"free\"", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_answers_at_once_instead_of_waiting_on_stdin()
    {
        var output = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(output);
        try { Assert.Equal(0, await Program.Main(["--help"])); }
        finally { Console.SetOut(previous); }
        Assert.Contains("--exec", output.ToString(), StringComparison.Ordinal);
    }
}
