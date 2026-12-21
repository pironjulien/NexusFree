using System.Text;
using System.Text.Json.Nodes;

namespace NexusFree.Tests;

/// <summary>The SYSTEM dispatcher (<c>NexusFree.exe --dispatch</c>) on a temporary spool, run as the test account.</summary>
public sealed class DispatcherTests : IDisposable
{
    private const string Stranger = "S-1-5-21-1000000001-1000000002-1000000003-1001";

    private readonly string _spool = Directory.CreateTempSubdirectory("nexusfree-dispatch-").FullName;

    public DispatcherTests()
    {
        foreach (string folder in new[] { "inbox", "staging", "outbox", "logs" }) Directory.CreateDirectory(Path.Combine(_spool, folder));
    }

    private string Folder(string name) => Path.Combine(_spool, name);

    private string Request(string id, string json)
    {
        string file = Path.Combine(Folder("inbox"), id + ".json");
        File.WriteAllText(file, json, new UTF8Encoding(false));
        return file;
    }

    private static string RequestJson(string command) => new JsonObject { ["id"] = "x", ["command"] = command }.ToJsonString();

    private JsonObject Answer(string id)
    {
        string file = Path.Combine(Folder("outbox"), id + ".json");
        Assert.True(File.Exists(file), $"No answer {file}.");
        return Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(file, Encoding.UTF8)));
    }

    private Dispatcher For(params string[] owners) => new(_spool, owners, Dispatcher.FindPowerShell());

    [Fact]
    public async Task Request_Of_An_Allowed_Owner_Runs_And_Is_Answered_Atomically()
    {
        string request = Request("req-run", RequestJson("Write-Output 'été \"quoted\"'; cmd.exe /c echo native; [Console]::Error.WriteLine('on stderr'); exit 3"));
        var dispatcher = For(Dispatcher.OwnerOf(request));

        Assert.Equal(0, await dispatcher.RunAsync());

        var answer = Answer("req-run");
        Assert.Equal("req-run", answer["id"]?.ToString());
        Assert.False(answer["success"]?.GetValue<bool>());
        Assert.Equal(3, answer["exitCode"]?.GetValue<int>());
        string output = answer["output"]?.ToString() ?? "";
        Assert.Contains("été \"quoted\"", output, StringComparison.Ordinal); // UTF-8 and quotes kept
        Assert.Contains("native", output, StringComparison.Ordinal);
        Assert.Contains("on stderr", output, StringComparison.Ordinal);
        Assert.True(output.IndexOf("native", StringComparison.Ordinal) < output.IndexOf("on stderr", StringComparison.Ordinal));
        Assert.Equal("", answer["error"]?.ToString());
        Assert.True(DateTimeOffset.Parse(answer["started"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture)
            <= DateTimeOffset.Parse(answer["finished"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture));

        Assert.Empty(Directory.GetFiles(Folder("inbox")));
        Assert.Empty(Directory.GetFiles(Folder("staging")));
        Assert.Single(Directory.GetFiles(Folder("outbox"))); // no temporary answer left beside it

        string log = File.ReadAllText(Path.Combine(Folder("logs"), "elevation.log"), Encoding.UTF8);
        Assert.Contains("Running request req-run", log, StringComparison.Ordinal);
        Assert.Contains("ExitCode: 3", log, StringComparison.Ordinal);
        Assert.DoesNotContain("quoted", log, StringComparison.Ordinal); // never the command itself
    }

    [Fact]
    public async Task Successful_Command_Reports_Success()
    {
        string request = Request("req-ok", RequestJson("'fine'"));
        Assert.Equal(0, await For(Dispatcher.OwnerOf(request)).RunAsync());

        var answer = Answer("req-ok");
        Assert.True(answer["success"]?.GetValue<bool>());
        Assert.Equal(0, answer["exitCode"]?.GetValue<int>());
        Assert.Equal("fine", answer["output"]?.ToString().Trim());
    }

    /// <summary>A command longer than a Windows command line holds once encoded (it failed with "PowerShell could not be
    /// started") runs from a script in staging, with the same output and exit code, and leaves nothing there.</summary>
    [Fact]
    public async Task Command_Longer_Than_A_Command_Line_Runs_All_The_Same()
    {
        string command = $"$x = '{new string('a', 40_000)}'; \"été $($x.Length)\"; exit 7";
        string request = Request("req-long", RequestJson(command));
        Assert.Equal(0, await For(Dispatcher.OwnerOf(request)).RunAsync());

        var answer = Answer("req-long");
        Assert.Equal("", answer["error"]?.ToString());
        Assert.Equal(7, answer["exitCode"]?.GetValue<int>());
        Assert.Equal("été 40000", answer["output"]?.ToString().Trim());
        Assert.Empty(Directory.GetFiles(Folder("staging")));
    }

    /// <summary>What a dispatcher ended before its answer left in staging (a command's text) is removed by the next run;
    /// what a live dispatcher is working on stays.</summary>
    [Fact]
    public async Task Staging_Left_By_An_Interrupted_Run_Is_Removed()
    {
        string deadRequest = Path.Combine(Folder("staging"), "req-dead.json");
        string deadScript = Path.Combine(Folder("staging"), "req-dead.ps1");
        string live = Path.Combine(Folder("staging"), "req-live.json");
        foreach (string file in new[] { deadRequest, deadScript, live }) File.WriteAllText(file, RequestJson("'secret'"));
        string staleMarker = Path.Combine(Folder("outbox"), "req-dead" + Engine.RunningExtension);
        File.WriteAllBytes(staleMarker, []);

        using (new FileStream(Path.Combine(Folder("outbox"), "req-live" + Engine.RunningExtension), FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose))
        {
            Assert.Equal(0, await For(Stranger).RunAsync());
        }

        Assert.False(File.Exists(deadRequest));
        Assert.False(File.Exists(deadScript));
        Assert.True(File.Exists(live));
        Assert.Empty(Directory.GetFiles(Folder("outbox"))); // nothing was run or answered
    }

    [Fact]
    public async Task Request_Of_Another_Owner_Is_Refused_Without_Running()
    {
        string marker = Path.Combine(_spool, "ran.txt");
        Request("req-foreign", RequestJson($"Set-Content -LiteralPath '{marker}' -Value x"));

        Assert.Equal(0, await For(Stranger).RunAsync());

        var answer = Answer("req-foreign");
        Assert.False(answer["success"]?.GetValue<bool>());
        Assert.Equal(1, answer["exitCode"]?.GetValue<int>());
        Assert.Contains("S-1-5-", answer["error"]?.ToString() ?? "", StringComparison.Ordinal); // names the file's owner
        Assert.False(File.Exists(marker));
        Assert.Empty(Directory.GetFiles(Folder("staging")));
    }

    [Theory]
    [InlineData("{\"id\":\"x\"}")]
    [InlineData("{\"id\":\"x\",\"command\":\"   \"}")]
    [InlineData("{\"id\":\"x\",\"command\":42}")]
    [InlineData("not json")]
    public async Task Request_Without_A_Usable_Command_Is_Answered_With_An_Error(string json)
    {
        string request = Request("req-bad", json);
        Assert.Equal(0, await For(Dispatcher.OwnerOf(request)).RunAsync());

        var answer = Answer("req-bad");
        Assert.False(answer["success"]?.GetValue<bool>());
        Assert.Equal(1, answer["exitCode"]?.GetValue<int>());
        Assert.NotEqual("", answer["error"]?.ToString());
        Assert.Empty(Directory.GetFiles(Folder("staging")));
    }

    [Fact]
    public async Task Incomplete_Spool_Returns_1_And_Creates_Nothing()
    {
        Directory.Delete(Folder("staging"));
        string request = Request("req-wait", RequestJson("'x'"));

        Assert.Equal(1, await For(Dispatcher.OwnerOf(request)).RunAsync());

        Assert.False(Directory.Exists(Folder("staging"))); // never recreated without SystemSetup's ACLs
        Assert.True(File.Exists(request));
    }

    [Fact]
    public async Task Empty_Inbox_Returns_0()
    {
        Assert.Equal(0, await For(Stranger).RunAsync());
        Assert.Empty(Directory.GetFiles(Folder("outbox")));
    }

    [Fact]
    public void Output_Reads_Utf8_Lines_And_Falls_Back_To_The_Oem_Page_Per_Line()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(850);
        byte[] bytes = [.. new byte[] { 0xEF, 0xBB, 0xBF }, .. Encoding.UTF8.GetBytes("é utf8\r\n"), .. oem.GetBytes("é oem\r\n"), .. Encoding.UTF8.GetBytes("fin")];

        Assert.Equal("é utf8\r\né oem\r\nfin", Dispatcher.DecodeOutput(bytes, oem, Encoding.GetEncoding(1252)));
        Assert.Equal("", Dispatcher.DecodeOutput([], oem, Encoding.GetEncoding(1252)));
    }

    /// <summary>Some native programs write the ANSI page instead of the OEM one (appcmd.exe: "╔chec de l'exÚcution" was
    /// returned for "Échec de l'exécution"): each line that is not UTF-8 is read in whichever of the two reads as text.</summary>
    [Theory]
    [InlineData(1252, "Échec de l'exécution de la commande")]
    [InlineData(1252, "l’opération a réussi à 100 %")]
    [InlineData(850, "Tentative d'arrêt du service")]
    [InlineData(850, "Déjà à jour, succès")]
    [InlineData(850, "ÉCHEC : accès refusé")]
    public void Output_Lines_In_The_Ansi_Or_The_Oem_Page_Are_Both_Read(int codePage, string line)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(850);
        var ansi = Encoding.GetEncoding(1252);
        byte[] bytes = [.. Encoding.GetEncoding(codePage).GetBytes(line + "\r\n"), .. Encoding.UTF8.GetBytes("utf8 é")];

        Assert.Equal(line + "\r\nutf8 é", Dispatcher.DecodeOutput(bytes, oem, ansi));
    }

    /// <summary>A native program's output captured by PowerShell (a variable, a pipe) is decoded by PowerShell itself
    /// with <c>[Console]::OutputEncoding</c>: it was UTF-8 while sc.exe and iisreset write the OEM page, and came back as
    /// "Tentative d'arr�t", replacement characters nothing could read back. The child here writes the OEM page as they do.</summary>
    [Fact]
    public async Task Native_Output_Captured_By_PowerShell_Is_Read_In_The_Page_It_Was_Written_In()
    {
        string bytes = Convert.ToBase64String(Dispatcher.OemEncoding().GetBytes("Tentative d'arrêt"));
        string child = Convert.ToBase64String(Encoding.Unicode.GetBytes(
            $"$b = [Convert]::FromBase64String('{bytes}'); $o = [Console]::OpenStandardOutput(); $o.Write($b, 0, $b.Length); $o.Flush()"));
        string shell = Dispatcher.FindPowerShell();
        var (exitCode, output, _, _) = await For().RunCommandAsync(
            $"$x = & '{shell}' -NoProfile -NonInteractive -EncodedCommand {child}; \"variable: $x\"; & '{shell}' -NoProfile -NonInteractive -EncodedCommand {child} | ForEach-Object {{ \"pipe: $_\" }}; 'été ✓'");

        Assert.Equal(0, exitCode);
        Assert.Contains("variable: Tentative d'arrêt", output, StringComparison.Ordinal);
        Assert.Contains("pipe: Tentative d'arrêt", output, StringComparison.Ordinal);
        Assert.Contains("été ✓", output, StringComparison.Ordinal); // PowerShell's own output stays UTF-8
    }

    /// <summary>Errors and warnings come back as text: sent with -EncodedCommand, PowerShell wrote them to standard
    /// error as a "#&lt; CLIXML &lt;Objs…&gt;" block.</summary>
    [Fact]
    public async Task Errors_And_Warnings_Come_Back_As_Text_Not_Clixml()
    {
        var (_, output, _, _) = await For().RunCommandAsync("Write-Warning 'attention'; Write-Error 'échec voulu ✓'; 'fin'");

        Assert.DoesNotContain("CLIXML", output, StringComparison.Ordinal);
        Assert.DoesNotContain("<Objs", output, StringComparison.Ordinal);
        Assert.Contains("attention", output, StringComparison.Ordinal);
        Assert.Contains("échec voulu ✓", output, StringComparison.Ordinal); // standard error in UTF-8 too
        Assert.Contains("fin", output, StringComparison.Ordinal);
    }

    /// <summary>PowerShell reduces the last program's exit code to 0 or 1: an installer's 3010 came back as 1. A failure
    /// of PowerShell's own is still 1, never the code of a program that ran before it.</summary>
    [Theory]
    [InlineData("cmd /c exit 3010", 3010)]
    [InlineData("cmd /c exit 3010 # a comment", 3010)]
    [InlineData("cmd /c exit 3010 `", 3010)]
    [InlineData("$x = cmd /c exit 8", 8)]
    [InlineData("Set-StrictMode -Version Latest; cmd /c exit 5", 5)]
    [InlineData("Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue; cmd /c exit 3010", 3010)]
    [InlineData("Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue\ncmd /c exit 3010", 3010)]
    [InlineData("cmd /c exit 3010; Get-Item C:\\nexusfree-absent", 1)]
    [InlineData("cmd /c exit 3010\nGet-Item C:\\nexusfree-absent", 1)]
    [InlineData("cmd /c exit 3010; Get-NetAdapter nexusfree-absent", 1)]
    [InlineData("cmd /c exit 3010; throw 'x'", 1)]
    [InlineData("Set-StrictMode -Version Latest; Get-Item C:\\nexusfree-absent", 1)]
    [InlineData("nexusfree-no-such-command", 1)]
    [InlineData("cmd /c exit 5; 'then fine'", 0)]
    [InlineData("cmd /c exit 5; exit 0", 0)]
    [InlineData("exit 12", 12)]
    public async Task The_Exit_Code_Of_The_Last_Program_Is_Kept(string command, int expected)
    {
        Assert.Equal(expected, (await For().RunCommandAsync(command)).ExitCode);
        // The same from a script, as a command too long for a command line runs.
        string script = Path.Combine(Folder("staging"), "long.ps1");
        Assert.Equal(expected, (await For().RunCommandAsync($"# {new string('a', 20_000)}\n{command}", scriptFile: script)).ExitCode);
        Assert.True(File.Exists(script));
    }

    /// <summary>The same with Windows PowerShell, used when PowerShell 7 is not installed.</summary>
    [Theory]
    [InlineData("cmd /c exit 3010", 3010)]
    [InlineData("cmd /c exit 3010; Get-Item C:\\nexusfree-absent", 1)]
    [InlineData("cmd /c exit 5; 'then fine'", 0)]
    public async Task The_Exit_Code_Is_Kept_In_Windows_PowerShell_Too(string command, int expected)
    {
        var dispatcher = new Dispatcher(_spool, [], Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        Assert.Equal(expected, (await dispatcher.RunCommandAsync(command)).ExitCode);
    }

    /// <summary>An error on the way of a command that ends well came back as an unmarked success.</summary>
    [Fact]
    public async Task An_Error_Before_A_Successful_End_Is_Pointed_Out()
    {
        string id = Engine.NewRequestId();
        string request = Request(id, RequestJson("Get-Item C:\\nexusfree-absent; 'the end'"));
        await For(Dispatcher.OwnerOf(request)).RunAsync();
        var result = Engine.ReadResult(Folder("inbox"), Folder("outbox"), id).Result!;
        Assert.True(result.Success);
        string text = McpServer.FormatResult(result);
        Assert.Contains(Strings.ErrorOutputWarning, text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("the end", StringComparison.Ordinal) < text.LastIndexOf(Strings.ErrorOutputHeader, StringComparison.Ordinal));
        Assert.True(text.LastIndexOf(Strings.ErrorOutputHeader, StringComparison.Ordinal) < text.IndexOf("nexusfree-absent", StringComparison.Ordinal));

        id = Engine.NewRequestId();
        Request(id, RequestJson("'only this'"));
        await For(Dispatcher.OwnerOf(Path.Combine(Folder("inbox"), id + ".json"))).RunAsync();
        text = McpServer.FormatResult(Engine.ReadResult(Folder("inbox"), Folder("outbox"), id).Result!);
        Assert.DoesNotContain(Strings.ErrorOutputWarning, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Strings.ErrorOutputHeader, text, StringComparison.Ordinal);

        Assert.Contains("3010", McpServer.FormatResult(new CommandResult { Id = id, ExitCode = 3010 }).Split('\n')[1], StringComparison.Ordinal);
    }

    /// <summary>No ANSI colour codes ("[33;1mAVERTISSEMENT") in what an AI reads.</summary>
    [Fact]
    public async Task Output_Has_No_Ansi_Colour_Codes()
    {
        string shell = Dispatcher.FindPowerShell();
        var (_, output, _, _) = await For().RunCommandAsync("Write-Warning 'attention' 3>&1 | Out-String; Write-Error 'échec voulu' 2>&1 | Out-String; "
            + $"Write-Error 'sur stderr'; & '{shell}' -NoProfile -NonInteractive -Command 'Write-Warning enfant; Write-Error erreurenfant'");

        Assert.DoesNotContain("\u001b", output, StringComparison.Ordinal);
        Assert.Contains("attention", output, StringComparison.Ordinal);
        Assert.Contains("sur stderr", output, StringComparison.Ordinal);
        Assert.Contains("enfant", output, StringComparison.Ordinal); // a PowerShell it starts writes no colour either
        Assert.Contains("erreurenfant", output, StringComparison.Ordinal);
    }

    /// <summary>The shell runs under SYSTEM: a <c>pwsh.exe</c> found through PATH counts only where no ordinary account
    /// can write (it was taken from any PATH folder, this test's own temporary one included).</summary>
    [Fact]
    public void Shell_Is_Never_Taken_From_A_Path_Folder_An_Ordinary_Account_Can_Change()
    {
        string windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string writable = Folder("tools");
        Directory.CreateDirectory(writable);
        File.WriteAllText(Path.Combine(writable, "pwsh.exe"), "planted");
        string absent = Path.Combine(_spool, "absent", "pwsh.exe");

        Assert.False(Dispatcher.OnlyAdministratorsCanChange(writable));
        Assert.False(Dispatcher.OnlyAdministratorsCanChange(Path.Combine(writable, "pwsh.exe")));
        Assert.False(Dispatcher.OnlyAdministratorsCanChange(absent));
        Assert.True(Dispatcher.OnlyAdministratorsCanChange(Path.GetDirectoryName(windowsPowerShell)!));
        Assert.True(Dispatcher.OnlyAdministratorsCanChange(windowsPowerShell));

        Assert.Equal(windowsPowerShell, Dispatcher.FindPowerShell(absent, writable + Path.PathSeparator + "relative"));
        Assert.Equal(Path.Combine(writable, "pwsh.exe"), Dispatcher.FindPowerShell(Path.Combine(writable, "pwsh.exe"), "")); // the machine-wide one, as given

        // A real machine-wide PowerShell 7, reached through PATH alone, is still found.
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7");
        if (File.Exists(Path.Combine(installed, "pwsh.exe")))
            Assert.Equal(Path.Combine(installed, "pwsh.exe"), Dispatcher.FindPowerShell(absent, writable + Path.PathSeparator + installed));
    }

    [Fact]
    public void Authorized_Account_Comes_From_A_Valid_Sid_Only()
    {
        string config = Path.Combine(_spool, "config.json");
        Assert.Null(Dispatcher.ReadAuthorizedSid(config)); // missing

        File.WriteAllText(config, "{\"userSid\":\"" + Stranger + "\"}");
        Assert.Equal(Stranger, Dispatcher.ReadAuthorizedSid(config));

        File.WriteAllText(config, "{\"userSid\":\"Everyone\"}");
        Assert.Null(Dispatcher.ReadAuthorizedSid(config));

        File.WriteAllText(config, "{\"userSid\":12}");
        Assert.Null(Dispatcher.ReadAuthorizedSid(config));

        File.WriteAllText(config, "{");
        Assert.Null(Dispatcher.ReadAuthorizedSid(config));
    }

    public void Dispose() => TestEnvironment.DeleteOwnTemporary(_spool);
}
