using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace NexusFree.Tests;

/// <summary><c>as_user</c>: a command elevated as the signed-in account instead of SYSTEM. Taking that account's token
/// needs SYSTEM: those tests run on a workstation through <c>free</c> (AGENTS.md), and are skipped elsewhere.</summary>
public sealed class AsUserTests : IDisposable
{
    private readonly string _spool = Directory.CreateTempSubdirectory("nexusfree-user-").FullName;

    public void Dispose() => TestEnvironment.DeleteOwnTemporary(_spool);

    private static string SignedInUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        Assert.SkipUnless(identity.IsSystem, "Needs SYSTEM and a signed-in user.");
        return Dispatcher.ReadAuthorizedSid(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NexusFree", "config.json"))!;
    }

    public AsUserTests() => Directory.CreateDirectory(Path.Combine(_spool, "staging"));

    private Dispatcher For(string userSid) => new(_spool, [], Dispatcher.FindPowerShell(), userSid: userSid);

    [Fact]
    public void The_Two_Kinds_Of_Request_Are_Told_Apart()
    {
        Assert.Equal(("a", false), Dispatcher.ReadCommand("""{"command":"a"}"""));
        Assert.Equal(("a", true), Dispatcher.ReadCommand("""{"userCommand":"a"}"""));
        foreach (string refused in new[] { """{"command":"a","userCommand":"b"}""", """{"userCommand":null}""", """{"userCommand":" "}""", """{"userCommand":1}""", "{}" })
            Assert.ThrowsAny<Exception>(() => Dispatcher.ReadCommand(refused));
        Assert.Null(Program.UnknownArgument(["--exec", "whoami", "--as-user"]));
    }

    [Fact]
    public async Task A_Misspelled_Argument_Is_Refused_Instead_Of_Running_As_System()
    {
        var answer = await McpServer.HandleRequestAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "free", ["arguments"] = new JsonObject { ["command"] = " ", ["asUser"] = true } }, // blank: nothing could run
        }, TestContext.Current.CancellationToken);
        Assert.True(answer!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("asUser", answer["result"]!["content"]![0]!["text"]!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_Runs_Elevated_As_The_Signed_In_User_With_Their_Profile()
    {
        string user = SignedInUser();
        var (exitCode, output, _, errorAt) = await For(user).RunCommandAsync(
            "$i = [Security.Principal.WindowsIdentity]::GetCurrent(); $i.User.Value; ([Security.Principal.WindowsPrincipal]$i).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator); "
            + "$env:USERPROFILE; (Get-ItemProperty 'HKCU:\\Volatile Environment').USERPROFILE; (Get-Process -Id $PID).SessionId; \"été ✓\"; [Console]::Error.WriteLine('on stderr'); cmd /c exit 3010", asUser: true);
        string[] lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(user, lines[0]);
        Assert.Equal("True", lines[1]);
        Assert.Equal(lines[2], lines[3]);
        Assert.DoesNotContain("systemprofile", lines[2], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Process.GetCurrentProcess().SessionId.ToString(System.Globalization.CultureInfo.InvariantCulture), lines[4]); // never the user's desktop
        Assert.Equal("été ✓", lines[5]);
        Assert.Contains("on stderr", output[errorAt..], StringComparison.Ordinal);
        Assert.Equal(3010, exitCode);
    }

    [Fact]
    public async Task It_Reads_No_Input_Runs_A_Long_Command_And_Stops_With_Its_Tree()
    {
        var dispatcher = For(SignedInUser());
        // A console program that reads its input ends at once.
        Assert.Equal(0, (await dispatcher.RunCommandAsync("$null = cmd /c more; 'done'", asUser: true).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).ExitCode);

        var (code, output, _, _) = await dispatcher.RunCommandAsync($"# {new string('a', 20_000)}\n'long'; exit 7", asUser: true);
        Assert.Equal((7, "long"), (code, output.Trim()));

        string pidFile = Path.Combine(_spool, "child.pid");
        int child = 0;
        var run = await dispatcher.RunCommandAsync($"$p = Start-Process ping.exe -ArgumentList '-n','300','127.0.0.1' -NoNewWindow -PassThru; Set-Content -LiteralPath '{pidFile}' -Value $p.Id; Start-Sleep 300",
            () => { try { return int.TryParse(File.ReadAllText(pidFile), out child); } catch (IOException) { return false; } }, asUser: true)
            .WaitAsync(TimeSpan.FromSeconds(40), TestContext.Current.CancellationToken);
        Assert.True(run.Stopped);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.ThrowsAny<ArgumentException>(() => Process.GetProcessById(child));
    }

    [Fact]
    public async Task An_Account_That_Is_Not_Signed_In_Is_Refused()
    {
        SignedInUser();
        var refused = await Assert.ThrowsAsync<UserProcess.UnavailableException>(() => For("S-1-5-21-1000000001-1000000002-1000000003-1001").RunCommandAsync("'x'", asUser: true));
        Assert.Equal(Strings.UserNotSignedIn, refused.Message);
    }
}
