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

    /// <summary>A scanner that opens a new file for a moment keeps it from being renamed. The request was then left in the
    /// inbox, unanswered, until some later call ran it; the answer of a command that had run was lost.</summary>
    [Theory]
    [InlineData("inbox", ".json")]
    [InlineData("outbox", ".json.tmp")]
    public async Task A_File_Held_For_A_Moment_Loses_Neither_The_Request_Nor_The_Answer(string folder, string extension)
    {
        string request = Request("req-held", RequestJson("'fine'"));
        string owner = Dispatcher.OwnerOf(request);
        var scanner = new FileStream(Path.Combine(Folder(folder), "req-held" + extension), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
        Task released = Task.Run(async () =>
        {
            await Task.Delay(folder == "inbox" ? 700 : 2500);
            await scanner.DisposeAsync();
        }, TestContext.Current.CancellationToken);
        Assert.Equal(0, await For(owner).RunAsync());
        await released;

        Assert.Equal("fine", Answer("req-held")["output"]?.ToString().Trim());
        Assert.Empty(Directory.GetFiles(Folder("inbox")));
        Assert.Single(Directory.GetFiles(Folder("outbox")));
    }

    /// <summary>A request no dispatcher took (the PC went off, the task did not start) stayed in the inbox: the next call,
    /// days later, ran its command under SYSTEM too.</summary>
    [Fact]
    public async Task A_Request_Left_Over_From_Another_Day_Never_Runs()
    {
        string marker = Path.Combine(_spool, "ran.txt");
        string command = $"Add-Content -LiteralPath '{marker}' -Value x";
        string request = Request("req-old", RequestJson(command));
        string owner = Dispatcher.OwnerOf(request);
        File.SetLastWriteTimeUtc(request, DateTime.UtcNow - Engine.AnswerLifetime - TimeSpan.FromMinutes(1));
        File.SetLastWriteTimeUtc(Request("req-recent", RequestJson(command)), DateTime.UtcNow - TimeSpan.FromHours(23));
        Assert.Equal(0, await For(owner).RunAsync());

        Assert.Single(File.ReadAllLines(marker)); // the recent one's
        Assert.True(Answer("req-recent")["success"]!.GetValue<bool>());
        Assert.False(Answer("req-old")["success"]!.GetValue<bool>());
        Assert.NotEqual("", Answer("req-old")["error"]!.ToString());
        Assert.Contains("Request req-old refused", File.ReadAllText(Path.Combine(Folder("logs"), "elevation.log")), StringComparison.Ordinal);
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

        // A dispatcher of this version holds the claim, one of 1.7.0 or earlier the marker alone.
        string claimed = Path.Combine(Folder("staging"), "req-claimed.json");
        File.WriteAllText(claimed, RequestJson("'secret'"));
        using (new FileStream(Path.Combine(Folder("staging"), "req-claimed" + Dispatcher.ClaimExtension), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
        using (new FileStream(Path.Combine(Folder("outbox"), "req-live" + Engine.RunningExtension), FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose))
        {
            Assert.Equal(0, await For(Stranger).RunAsync());
        }

        Assert.False(File.Exists(deadRequest));
        Assert.False(File.Exists(deadScript));
        Assert.True(File.Exists(live));
        Assert.True(File.Exists(claimed));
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
    [InlineData(850, "├───Dossier")] // drawn lines
    [InlineData(850, "│   └───Sous-dossier")]
    [InlineData(850, "┌──┐ ├──┤ └──┘ ╔══╗ ╠══╣ ╚══╝")] // "─┐" is also a UTF-8 character
    [InlineData(1252, "À vérifier")]
    [InlineData(850, "17\u00A0635 octets")] // the no-break space alone came back as "ÿ"
    [InlineData(850, "0 Rép(s)  402\u00A0110\u00A0173\u00A0184 octets libres")]
    [InlineData(850, "suffixes\u00A0DNS propres à la connexion\u00A0:")]
    public void Output_Lines_In_The_Ansi_Or_The_Oem_Page_Are_Both_Read(int codePage, string line)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(850);
        var ansi = Encoding.GetEncoding(1252);
        byte[] bytes = [.. Encoding.GetEncoding(codePage).GetBytes(line + "\r\n"), .. Encoding.UTF8.GetBytes("utf8 é")];

        Assert.Equal(line + "\r\nutf8 é", Dispatcher.DecodeOutput(bytes, oem, ansi));
    }

    /// <summary>The start of a line written by PowerShell lost its accents when a native program wrote its end, and so did
    /// a line cut inside a character.</summary>
    [Fact]
    public void A_Line_Written_In_Two_Encodings_Keeps_Its_Accents()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(850);
        var ansi = Encoding.GetEncoding(1252);
        Assert.Equal("Résultat ✓ : déjà\u00A0fait\r\n", Dispatcher.DecodeOutput([.. Encoding.UTF8.GetBytes("Résultat ✓ : "), .. oem.GetBytes("déjà\u00A0fait\r\n")], oem, ansi));
        Assert.StartsWith("Début ", Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes("Début é")[..^1], oem, ansi), StringComparison.Ordinal);
        Assert.Equal("│   ├───déjà", Dispatcher.DecodeOutput(oem.GetBytes("│   ├───déjà"), oem, ansi)); // drawn lines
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

    /// <summary>Past 166 million characters, no answer could be written: the command was said to be interrupted.</summary>
    [Fact]
    public async Task Output_Past_The_Limit_Is_Counted_And_The_Command_Ends_By_Itself()
    {
        var dispatcher = new Dispatcher(_spool, [], Dispatcher.FindPowerShell(), outputLimit: 1000);
        var (exitCode, output, _, errorAt) = await dispatcher.RunCommandAsync("[Console]::Out.Write('a' * 300000); [Console]::Error.Write('short'); exit 7");

        Assert.Equal(7, exitCode);
        Assert.Equal(new string('a', 1000) + "\n" + Strings.OutputCut(299000), output[..errorAt].TrimEnd('\n'));
        Assert.Equal("short", output[errorAt..]);
    }

    /// <summary>A limit inside a character made the last line unreadable as UTF-8: "Aé" cut after two bytes ended with a
    /// stray sign. The answer is read back as its caller does.</summary>
    [Theory]
    [InlineData(2, "A", 6)]
    [InlineData(3, "Aé", 4)]
    [InlineData(5, "Aé", 4)]
    [InlineData(6, "Aé✓", 1)]
    public async Task Output_Cut_Inside_A_Character_Drops_It_Whole(int limit, string kept, int omitted)
    {
        var dispatcher = new Dispatcher(_spool, [], Dispatcher.FindPowerShell(), outputLimit: limit);
        var (exitCode, output, _, _) = await dispatcher.RunCommandAsync("[Console]::Out.Write('Aé✓b')");
        string id = Engine.NewRequestId();
        dispatcher.WriteAnswer(id, true, exitCode, output, "", DateTimeOffset.Now, DateTimeOffset.Now);
        Assert.Equal(kept + "\n" + Strings.OutputCut(omitted), Engine.ReadResult(Path.Combine(_spool, "inbox"), Path.Combine(_spool, "outbox"), id).Result!.Output);
    }

    /// <summary>"é" in the ANSI code page, last before the limit, was taken for the start of a UTF-8 character and dropped.</summary>
    [Fact]
    public async Task Output_Cut_After_A_Code_Page_Character_Keeps_It()
    {
        var dispatcher = new Dispatcher(_spool, [], Dispatcher.FindPowerShell(), outputLimit: 2);
        var (_, output, _, _) = await dispatcher.RunCommandAsync("[byte[]]$b = 0x41, 0xE9, 0x62; $o = [Console]::OpenStandardOutput(); $o.Write($b, 0, 3); $o.Flush()");
        Assert.EndsWith("\n" + Strings.OutputCut(1), output, StringComparison.Ordinal);
        Assert.Equal(2, output.IndexOf('\n', StringComparison.Ordinal));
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
    [InlineData("if ($true) { Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue; cmd /c exit 3010 }", 3010)]
    [InlineData("foreach ($i in 1, 2) { try { Get-Item C:\\nexusfree-absent -ErrorAction Stop } catch { }; cmd /c exit 3010 }", 3010)]
    [InlineData("try { Get-Item C:\\nexusfree-absent -ErrorAction Stop } catch { cmd /c exit 3010 }", 3010)]
    [InlineData("cmd /c exit 3010; if ($true) { Get-Item C:\\nexusfree-absent }", 1)]
    [InlineData("if (-not (Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue)) { cmd /c exit 3010 }", 3010)]
    [InlineData("if (Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue) { 1 } else { cmd /c exit 3010 }", 3010)]
    [InlineData("while (-not (Get-Item C:\\nexusfree-absent -ErrorAction SilentlyContinue)) { cmd /c exit 3010; break }", 3010)]
    [InlineData("cmd /c exit 5; foreach ($i in (Get-Item C:\\nexusfree-absent)) { 1 }", 1)]
    [InlineData("if (", 1)]
    [InlineData("Set-StrictMode -Version Latest; $ErrorActionPreference = 'Stop'; 'done'; return", 0)]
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
        Assert.Empty(Directory.GetFiles(Folder("staging")));
    }

    /// <summary>A script block and a function always "work" for PowerShell: their last program's failure came back as an
    /// unmarked success. So did a script that leaves with <c>return</c>.</summary>
    [Theory]
    [InlineData("& { cmd /c exit 5 }", true)]
    [InlineData("function Step { cmd /c exit 5 }; Step", true)]
    [InlineData("$b = { cmd /c exit 5 }; & $b", true)]
    [InlineData("cmd /c exit 5; return", true)]
    [InlineData("& { cmd /c exit 0 }", false)]
    [InlineData("cmd /c exit 5; 'handled'", false)]
    [InlineData("return", false)]
    [InlineData("Set-StrictMode -Version Latest; 'done'; return", false)]
    public async Task A_Program_That_Fails_Out_Of_PowerShells_Sight_Is_Pointed_Out(string command, bool noted)
    {
        var (exitCode, output, _, errorAt) = await For().RunCommandAsync(command);
        Assert.Equal(0, exitCode);
        Assert.True(noted == errorAt >= 0, output);
        Assert.Equal(noted, output.Contains("exit code 5", StringComparison.Ordinal));
    }

    /// <summary>A command's own first statement stays first: "using namespace" was refused and param() run as a command.</summary>
    [Theory]
    [InlineData("using namespace System.IO\n[Path]::GetFileName('C:\\a\\été')", "été")]
    [InlineData("param($a = 'z')\n$a", "z")]
    public async Task A_Script_Runs_As_It_Is_Written(string command, string expected)
    {
        var (exitCode, output, _, _) = await For().RunCommandAsync(command);
        Assert.Equal((0, expected), (exitCode, output.Trim()));
    }

    /// <summary>The command was on PowerShell's command line, which Windows' event logs keep when a command fails, readable
    /// by the PC's other accounts.</summary>
    [Fact]
    public async Task The_Command_Is_Never_On_The_Command_Line()
    {
        var (_, output, _, _) = await For().RunCommandAsync("'MARK' + 'ER-42'; (Get-CimInstance Win32_Process -Filter \"ProcessId=$PID\").CommandLine");
        string[] lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("MARKER-42", lines[0]);
        string started = Encoding.Unicode.GetString(Convert.FromBase64String(lines[1].Split(' ')[^1].Trim('"')));
        Assert.Contains("Invoke-Expression", started, StringComparison.Ordinal);
        Assert.DoesNotContain("ER-42", started, StringComparison.Ordinal);
    }

    /// <summary>Calls made at once each start a dispatcher, and every one of them lists the whole inbox: two could take the
    /// same request, and its command ran twice under SYSTEM; or a third removed it as an orphan before it ran.</summary>
    [Fact]
    public async Task Each_Request_Runs_Exactly_Once_Whatever_The_Number_Of_Dispatchers()
    {
        const int Requests = 24, Dispatchers = 12;
        string ran = Folder("ran");
        Directory.CreateDirectory(ran);
        string owner = "";
        var ids = Enumerable.Range(0, Requests).Select(_ => Engine.NewRequestId()).ToArray();
        foreach (string id in ids) owner = Dispatcher.OwnerOf(Request(id, RequestJson($"$null = New-Item (Join-Path '{ran}' ('{id}.' + [Guid]::NewGuid()))")));
        using var together = new Barrier(Dispatchers);
        var threads = Enumerable.Range(0, Dispatchers).Select(_ => Task.Factory.StartNew(() =>
        {
            together.SignalAndWait();
            return For(owner).RunAsync().GetAwaiter().GetResult();
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        Assert.All(await Task.WhenAll(threads), code => Assert.Equal(0, code));

        Assert.Equal(ids.Order(StringComparer.Ordinal), Directory.GetFiles(ran).Select(f => Path.GetFileName(f)[..36]).Order(StringComparer.Ordinal));
        Assert.All(ids, id => Assert.True(Answer(id)["success"]!.GetValue<bool>()));
        Assert.Empty(Directory.GetFiles(Folder("staging")));
        Assert.DoesNotContain("ERROR", File.ReadAllText(Path.Combine(Folder("logs"), "elevation.log")), StringComparison.Ordinal); // a request taken by another is no error
    }

    /// <summary>sfc.exe and wsl.exe write UTF-16: it came back with a NUL between letters and wrong accents, directly or
    /// captured by PowerShell.</summary>
    [Theory]
    [InlineData("Начато сканирование системы.", 866, 1251)]
    [InlineData("Windows リソース保護は、整合性違反を検出しませんでした。", 932, 932)]
    public void Utf16_Output_Is_Read_In_Other_Languages(string text, int oem, int ansi)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Assert.Equal(text + "\r\n", Dispatcher.DecodeOutput(Encoding.Unicode.GetBytes(text + "\r\n"), Encoding.GetEncoding(oem), Encoding.GetEncoding(ansi)));
        if (oem == 866) Assert.Equal(text + "\r\n", Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes(Encoding.GetEncoding(oem).GetString(Encoding.Unicode.GetBytes(text)) + "\r\n"), Encoding.GetEncoding(oem), Encoding.GetEncoding(ansi)));
    }

    /// <summary>A last line in Chinese or Japanese, without a line break, has no NUL: "東京" came back as "qg¬N".</summary>
    [Theory]
    [InlineData("\uFEFF東京", "東京")]
    [InlineData("\uFEFF日本語", "日本語")]
    [InlineData("\uFEFF上海は晴れ\r\nBonjour", "上海は晴れ\r\nBonjour")]
    [InlineData("Windows の状態\r\n東京", "Windows の状態\r\n東京")]
    [InlineData("Bonjour\r\n你好", "Bonjour\r\n你好")] // bytes that are all ASCII: "`O}Y"
    [InlineData("Bonjour\r\n安装完成。", "Bonjour\r\n安装完成。")]
    [InlineData("Bonjour\r\n日本語", "Bonjour\r\n日本語")]
    [InlineData("Bonjour\r\n警告", "Bonjour\r\n警告")]
    [InlineData("Bonjour\r\n确定", "Bonjour\r\n确定")]
    [InlineData("Bonjour\r\n关闭", "Bonjour\r\n关闭")]
    [InlineData("Bonjour\r\n失败", "Bonjour\r\n失败")]
    [InlineData("Bonjour\r\n结束", "Bonjour\r\n结束")]
    [InlineData("Bonjour\r\n安装已完成…", "Bonjour\r\n安装已完成…")]
    [InlineData("Bonjour\r\n“完成”", "Bonjour\r\n“完成”")]
    [InlineData("Bonjour\r\n完成 — 100", "Bonjour\r\n完成 — 100")]
    [InlineData("Bonjour\r\n※東京 → 完了 ✔ 🎉", "Bonjour\r\n※東京 → 完了 ✔ 🎉")]
    [InlineData("Bonjour", "Bonjour")]
    public void Utf16_Output_Without_A_Last_Line_Break_Is_Read(string written, string expected)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (int page in new[] { 850, 932, 936 })
            Assert.Equal(expected, Dispatcher.DecodeOutput(Encoding.Unicode.GetBytes(written), Encoding.GetEncoding(page), Encoding.GetEncoding(page == 850 ? 1252 : page)));
    }

    /// <summary>A French program that ends the output of one in UTF-16 keeps its accents.</summary>
    [Fact]
    public void An_Ansi_Last_Line_After_Utf16_Is_Left_As_It_Is()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] bytes = [.. Encoding.Unicode.GetBytes("Bonjour\r\n"), .. Encoding.GetEncoding(1252).GetBytes("Terminé, déjà installé")];
        Assert.Equal("Bonjour\r\nTerminé, déjà installé", Dispatcher.DecodeOutput(bytes, Encoding.GetEncoding(850), Encoding.GetEncoding(1252)));
        // An even number of bytes, or ASCII alone: read as "慰獳⇩" and "潄敮" in UTF-16.
        foreach (string last in new[] { "passé!", "passés", "été!", "DÉJÀ", "Done", "C:\\>", "OK", "100%", "déjà fait", "[OK]", "[done]", "[pass]", "{}", "[]", "#1", "*a", "a = 1!", "A|B|", "a|b|c|" })
        {
            bytes = [.. Encoding.Unicode.GetBytes("Bonjour\r\n"), .. Encoding.GetEncoding(1252).GetBytes(last)];
            Assert.Equal("Bonjour\r\n" + last, Dispatcher.DecodeOutput(bytes, Encoding.GetEncoding(850), Encoding.GetEncoding(1252)));
        }
        bytes = [.. Encoding.Unicode.GetBytes("Bonjour\r\n"), .. Encoding.UTF8.GetBytes("déjà")];
        Assert.Equal("Bonjour\r\ndéjà", Dispatcher.DecodeOutput(bytes, Encoding.GetEncoding(850), Encoding.GetEncoding(1252)));
    }

    /// <summary>A list separated by NULs (git ls-files -z) keeps them.</summary>
    [Theory]
    [InlineData("src/a.txt\0src/b.txt\0")]
    [InlineData("été.txt\0b.txt\0\r\n")]
    public void Nul_Separated_Output_Is_Left_As_It_Is(string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Assert.Equal(text, Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes(text), Encoding.GetEncoding(850), Encoding.GetEncoding(1252)));
    }

    /// <summary>Each line with a NUL was looked at as UTF-16 with the 64 KB that follow it: a megabyte of them took ten
    /// seconds to answer, on a command already ended.</summary>
    [Fact]
    public void Many_Lines_With_A_Nul_Are_Read_At_Once()
    {
        string text = string.Concat(Enumerable.Repeat("name\0value of it\n", 60_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string read = Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes(text), Dispatcher.OemEncoding(), Dispatcher.AnsiEncoding());
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 2);
        Assert.Equal(text, read);
    }

    /// <summary>The same when the wide line break found belongs to no line: a NUL that starts a line, at an odd place.</summary>
    [Fact]
    public void Many_Lines_Starting_With_A_Nul_Are_Read_At_Once()
    {
        string text = string.Concat(Enumerable.Repeat("\0name value of it\n", 60_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string read = Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes(text), Dispatcher.OemEncoding(), Dispatcher.AnsiEncoding());
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 2);
        Assert.Equal(text, read);
    }

    /// <summary>U+010A, U+020A and U+040A hold the byte of a line break: on a last line without its own break, or one longer than
    /// the part looked at, the text must still be read as UTF-16.</summary>
    [Theory]
    [InlineData("Name \u010Abc is here")]
    [InlineData("Name \u020Abc is here")]
    [InlineData("first line\r\nName \u040Abc is here")]
    [InlineData("Name \u010Abc is here\r\nlast line\r\n")]
    public void A_Utf16_Character_Holding_A_Line_Break_Byte_Is_Read(string text) =>
        Assert.Equal(text, Dispatcher.DecodeOutput(Encoding.Unicode.GetBytes(text), Dispatcher.OemEncoding(), Dispatcher.AnsiEncoding()));

    [Fact]
    public void A_Utf16_Line_Longer_Than_The_Limit_Is_Read()
    {
        string text = new string('x', 100_000) + "\r\nend\r\n";
        Assert.Equal(text, Dispatcher.DecodeOutput(Encoding.Unicode.GetBytes(text), Dispatcher.OemEncoding(), Dispatcher.AnsiEncoding()));
    }

    /// <summary>Writing the answer then renaming it could each take ten seconds: whoever waits for it gives up after fifteen.</summary>
    [Fact]
    public async Task An_Answer_Held_Twice_Is_Given_Up_While_Its_Caller_Still_Waits()
    {
        Assert.True(Dispatcher.AnswerLimit < Installer.LostAfter);
        Assert.True(Dispatcher.AnswerLimit + Dispatcher.OutputGrace + Dispatcher.StopPoll < Engine.StopGrace);

        string temporary = Path.Combine(Folder("outbox"), "req-twice.json.tmp");
        using var keepsItsName = new FileStream(temporary, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);
        var keepsItsText = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task released = Task.Run(async () =>
        {
            await Task.Delay(5000);
            await keepsItsText.DisposeAsync();
        }, TestContext.Current.CancellationToken);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        For().WriteAnswer("req-twice", true, 0, "", "", DateTimeOffset.Now, DateTimeOffset.Now);
        TimeSpan took = clock.Elapsed;
        await released;
        Assert.InRange(took, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(12));
        Assert.Contains("Could not write the answer to req-twice", File.ReadAllText(Path.Combine(Folder("logs"), "elevation.log")), StringComparison.Ordinal);
    }

    [Fact]
    public void Utf16_Output_Is_Read_Directly_And_Once_Captured()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var oem = Encoding.GetEncoding(850);
        var ansi = Encoding.GetEncoding(1252);
        const string Text = "Vérification terminée à 100 %.\r\n\r\nRéussi\r\n";
        byte[] wide = Encoding.Unicode.GetBytes(Text);
        Assert.Equal("été\r\n" + Text + "fin é", Dispatcher.DecodeOutput([.. Encoding.UTF8.GetBytes("été\r\n"), .. wide, .. Encoding.UTF8.GetBytes("fin é")], oem, ansi));

        // As PowerShell passes it on: read in the OEM page, cut at each line break character, written in UTF-8.
        string captured = string.Join("\r\n", oem.GetString(wide).Split('\r', '\n')) + "\r\n";
        string read = Dispatcher.DecodeOutput(Encoding.UTF8.GetBytes(captured), oem, ansi);
        Assert.Contains("Vérification terminée à 100 %.\r\n", read, StringComparison.Ordinal);
        Assert.Contains("Réussi\r\n", read, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", read, StringComparison.Ordinal);

        Assert.Equal(Encoding.UTF8, Dispatcher.PageOrUtf8(1)); // a page .NET does not know
    }

    [Fact]
    public async Task A_Regional_Format_Without_A_Code_Page_Changes_Nothing()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("hi-IN");
        try { Assert.Equal((0, "fine"), await For().RunCommandAsync("'fine'").ContinueWith(t => (t.Result.ExitCode, t.Result.Output.Trim()), TaskScheduler.Default)); }
        finally { System.Globalization.CultureInfo.CurrentCulture = before; }
    }

    /// <summary>What a command writes is what PowerShell alone writes, in the same order. 1.7.1 and 1.7.2 lost every table
    /// of objects with fewer than five properties, and all that came after it, with exit code 0.</summary>
    [Theory]
    [InlineData("Get-Service Spooler, W32Time | Select-Object Name, StartType")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; 'after'")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; Get-Item C:\\nexusfree-absent")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; cmd /c exit 0")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; return")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }\nthrow 'x'")]
    [InlineData("[pscustomobject]@{ A = 1; B = 2; C = 3; D = 4; E = 5; F = 6 }")]
    [InlineData("1..3 | Group-Object { $_ % 2 } | Select-Object Name, Count; Get-ChildItem C:\\Windows\\System32\\drivers\\etc")]
    [InlineData("Write-Warning 'w'; @{ k = 'v' }; Write-Host 'host'; [Console]::WriteLine('console'); Write-Output 'été' 'ß'; $null; ''; 'fin'")]
    [InlineData("function F($n) { if ($n) { $n; F ($n - 1) } }; F 3; $x = @'\nhere $x\n'@; $x")]
    [InlineData("1..2000 | ForEach-Object { \"line $_\" }")]
    public async Task Output_Is_The_Same_As_PowerShell_Alone(string command)
    {
        foreach (string shell in new[] { Dispatcher.FindPowerShell(), Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe") })
        {
            var (exitCode, output, _, errorAt) = await new Dispatcher(_spool, [], shell).RunCommandAsync(command);
            var start = new System.Diagnostics.ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Dispatcher.Prelude + command)) }) start.ArgumentList.Add(argument);
            using var alone = System.Diagnostics.Process.Start(start)!;
            alone.StandardInput.Close();
            Task<string> errors = alone.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            string expected = await alone.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            bool failed = (await errors).Trim().Length > 0;
            await alone.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(failed || expected.Trim().Length > 0); // a thrown error drops the table, there too
            Assert.Equal(expected.Trim(), (errorAt < 0 ? output : output[..errorAt]).Trim());
            Assert.Equal(failed, errorAt >= 0);
            Assert.Equal(alone.ExitCode, exitCode);
        }
    }

    [Theory]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; cmd /c exit 3010", 3010)]
    [InlineData("[pscustomobject]@{ A = 1; B = 2 }; & cmd /c exit -1978335140", -1978335140)]
    public async Task A_Table_And_The_Programs_Exit_Code_Both_Come_Back(string command, int expected)
    {
        var (exitCode, output, _, _) = await For().RunCommandAsync(command);
        Assert.Equal(expected, exitCode);
        Assert.Contains("1 2", output, StringComparison.Ordinal);
    }

    /// <summary>A long script with a missing bracket came back without saying where.</summary>
    [Fact]
    public async Task A_Syntax_Error_Names_Its_Line()
    {
        var (exitCode, output, _, _) = await For().RunCommandAsync("$a = 1\r\nforeach ($i in 1..3) {\r\n  if ($i -eq 2 { 'x' }\r\n}");
        Assert.Equal(1, exitCode);
        Assert.Contains("Line 3: if ($i -eq 2 { 'x' }", output, StringComparison.Ordinal);
    }

    /// <summary>A command cut short took NexusFree's own ending for its last part, and ran with exit code 0.</summary>
    [Theory]
    [InlineData("[Console]::WriteLine('ran'); 1 |")]
    [InlineData("[Console]::WriteLine('ran'); $x =")]
    [InlineData("[Console]::WriteLine('ran')\n$l = @(1, 2")]
    [InlineData("[Console]::WriteLine('ran'); if (")]
    public async Task A_Command_Cut_Short_Does_Not_Run(string command)
    {
        var (exitCode, output, _, errorAt) = await For().RunCommandAsync(command);
        Assert.Equal((1, 0), (exitCode, errorAt));
        Assert.DoesNotContain("NexusFreeEnd", output, StringComparison.Ordinal);
        Assert.Contains($"Line {command.Count(c => c == '\n') + 1}: ", output, StringComparison.Ordinal);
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
        Assert.DoesNotContain("NexusFreeEnd", (await dispatcher.RunCommandAsync("Write-Error 'zz'")).Output, StringComparison.Ordinal); // 5.1 quotes the invoking text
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
