using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace NexusFree.Tests;

/// <summary>
/// The installation in the engine (<c>--install</c>, <c>--setup-system</c>), which replaced install.ps1's logic and
/// daemon\setup-system.ps1 in 1.4.0: the SYSTEM task's definition and rights, the spool ACLs, the command sent through an
/// installed NexusFree, Antigravity's plugin. The real registration runs only elevated (CI runners), into its own
/// folders and task, never the installed NexusFree.
/// </summary>
public sealed class SetupTests : IDisposable
{
    private const string Account = "S-1-5-21-1000000001-1000000002-1000000003-1001";
    private static readonly SecurityIdentifier User = new(Account);

    private readonly string root = Directory.CreateTempSubdirectory("nexusfree-setup-").FullName;

    public void Dispose() => TestEnvironment.DeleteOwnTemporary(root);

    [Fact]
    public void Task_runs_the_installed_engine_under_SYSTEM_on_demand_in_parallel()
    {
        string xml = SystemSetup.TaskXml(@"C:\Program Files\A&B\NexusFree.exe");
        Assert.Contains(@"<Command>C:\Program Files\A&amp;B\NexusFree.exe</Command><Arguments>--dispatch</Arguments>", xml, StringComparison.Ordinal);
        Assert.Contains("<UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel>", xml, StringComparison.Ordinal);
        Assert.Contains("<Triggers />", xml, StringComparison.Ordinal);
        Assert.Contains("<MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>", xml, StringComparison.Ordinal);
        // Without it, Windows gives 7: the commands ran at a below-normal processor and low disk priority.
        Assert.Contains("<Priority>4</Priority>", xml, StringComparison.Ordinal);
        // No limit of the task's own: it ended the dispatcher without an answer; the dispatcher keeps the limit itself.
        Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml, StringComparison.Ordinal);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_SYSTEM_Administrators_and_the_authorized_account_may_see_and_start_the_task() =>
        Assert.Equal($"D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;{Account})", SystemSetup.TaskSddl(User));

    [Theory]
    [InlineData(FileSystemRights.Modify)]
    [InlineData(null)]
    public void Spool_folders_are_protected_and_owned_by_Administrators(FileSystemRights? userRights)
    {
        DirectorySecurity acl = SystemSetup.SpoolSecurity(User, userRights);
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(SystemSetup.Administrators, acl.GetOwner(typeof(SecurityIdentifier)));
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .ToDictionary(r => (SecurityIdentifier)r.IdentityReference, r => r);
        Assert.All(rules.Values, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.All(rules.Values, r => Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, r.InheritanceFlags));
        Assert.Equal(FileSystemRights.FullControl, rules[SystemSetup.System].FileSystemRights);
        Assert.Equal(FileSystemRights.FullControl, rules[SystemSetup.Administrators].FileSystemRights);
        if (userRights is null) Assert.Equal(2, rules.Count);
        else Assert.Equal(userRights | FileSystemRights.Synchronize, rules[User].FileSystemRights | FileSystemRights.Synchronize);
    }

    [Fact]
    public void Setup_sent_through_NexusFree_quotes_the_engine_and_passes_its_exit_code()
    {
        Assert.Equal($"& 'C:\\Users\\O''Brien\\.nexus\\nexus-free\\NexusFree.exe' --setup-system --user-sid {Account}; exit $LASTEXITCODE",
            Installer.SetupCommand(@"C:\Users\O'Brien\.nexus\nexus-free\NexusFree.exe", Account));
        Assert.DoesNotContain('"', Installer.SetupCommand(@"C:\x\NexusFree.exe", Account));
        Assert.Throws<ArgumentException>(() => Installer.SetupCommand(@"C:\x\NexusFree.exe", "S-1-5-18; Remove-Item C:\\"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-sid")]
    [InlineData("S-1-5-18")] // SYSTEM is not an account to authorize
    public void Setup_refuses_anything_but_an_account_SID_before_touching_anything(string? sid) =>
        Assert.Equal(2, SystemSetup.Run(sid));

    [Fact]
    public void Setup_refuses_to_run_without_elevation()
    {
        Assert.SkipWhen(SystemSetup.IsElevated(), "Elevated: the refusal cannot be observed (and Run would install for real).");
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(5, SystemSetup.Run(identity.User!.Value));
    }

    [Fact]
    public void Dispatcher_end_line_is_found_in_the_log_tail()
    {
        string log = Path.Join(root, "elevation.log");
        File.WriteAllText(log, new string('x', 100_000) + "\n[2026-11-08 12:00:00] [INFO] Request req-abc finished (ExitCode: 0)\n", Encoding.UTF8);
        Assert.True(Installer.LogEnded(log, "req-abc"));
        Assert.False(Installer.LogEnded(log, "req-ab"));
        Assert.False(Installer.LogEnded(Path.Join(root, "missing.log"), "req-abc"));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Antigravity_plugin_is_written_from_the_engine_in_English(string culture)
    {
        CultureInfo before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try
        {
            string engine = @"C:\Users\x\.nexus\nexus-free\NexusFree.exe";
            var (plugin, activation) = Installer.WriteAntigravityPlugin(engine, root);
            Assert.Equal("enabled in Antigravity's config.json", activation);
            Assert.Equal(Path.Join(root, ".gemini", "config", "plugins", "nexus-free"), plugin);
            string repo = GetScriptTests.Repository();
            Assert.Equal(File.ReadAllBytes(Path.Join(repo, "plugin", "plugin.json")), File.ReadAllBytes(Path.Join(plugin, "plugin.json")));
            Assert.Equal(File.ReadAllBytes(Path.Join(repo, "plugin", "logo.png")), File.ReadAllBytes(Path.Join(plugin, "logo.png")));
            string skill = File.ReadAllText(Path.Join(plugin, "skills", "nexus-free", "SKILL.md"));
            Assert.Contains("Direct route", skill, StringComparison.Ordinal);
            var mcp = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(Path.Join(plugin, "mcp_config.json"))));
            Assert.Equal(engine, mcp["mcpServers"]?["nexus-free"]?["command"]?.GetValue<string>());
            Assert.Equal("--mcp", mcp["mcpServers"]?["nexus-free"]?["args"]?[0]?.GetValue<string>());
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    [Fact]
    public void Antigravity_plugin_is_enabled_in_config_json_unless_the_user_disabled_it()
    {
        // 15/12/2026: the plugin was written to ~\.gemini\config\plugins without plugins.nexus-free.enabled, so
        // Antigravity never loaded it.
        string config = Path.Join(root, ".gemini", "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, """{"theme":"dark","plugins":{"gmail":{"enabled":true}}}""");
        string engine = @"C:\Users\x\.nexus\nexus-free\NexusFree.exe";
        Assert.Equal("enabled in Antigravity's config.json", Installer.WriteAntigravityPlugin(engine, root).Activation);
        var json = Assert.IsType<JsonObject>(JsonNode.Parse(File.ReadAllText(config)));
        Assert.True(json["plugins"]?["nexus-free"]?["enabled"]?.GetValue<bool>());
        Assert.True(json["plugins"]?["gmail"]?["enabled"]?.GetValue<bool>());
        Assert.Equal("dark", json["theme"]?.GetValue<string>());
        Assert.Equal("already enabled", Installer.WriteAntigravityPlugin(engine, root).Activation);

        json["plugins"]!["nexus-free"]!["enabled"] = false;
        File.WriteAllText(config, json.ToJsonString());
        Assert.Equal("disabled by the user, choice kept", Installer.WriteAntigravityPlugin(engine, root).Activation);
        Assert.False(JsonNode.Parse(File.ReadAllText(config))?["plugins"]?["nexus-free"]?["enabled"]?.GetValue<bool>());

        File.WriteAllText(config, "{ broken");
        Assert.Throws<Installer.InstallException>(() => Installer.WriteAntigravityPlugin(engine, root));
        Assert.Equal("{ broken", File.ReadAllText(config));
    }

    [Fact]
    public void Replace_overwrites_the_target_and_removes_older_copies_set_aside()
    {
        string source = Path.Join(root, "new.exe");
        string target = Path.Join(root, "NexusFree.exe");
        File.WriteAllText(source, "new");
        File.WriteAllText(target, "old");
        File.WriteAllText(target + ".old-12345678", "older");
        SystemSetup.Replace(source, target);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(source));
        Assert.False(File.Exists(target + ".old-12345678"));
    }

    /// <summary>PowerShell also takes the typographic apostrophes for quotes: an update from such a folder was a syntax
    /// error, and the end of the folder's name was read as a command.</summary>
    [Theory]
    [InlineData('\'')]
    [InlineData('\u2018')]
    [InlineData('\u2019')]
    [InlineData('\u201A')]
    [InlineData('\u201B')]
    public async Task The_Setup_Command_Runs_From_A_Folder_With_An_Apostrophe(char apostrophe)
    {
        string folder = Directory.CreateDirectory(Path.Join(root, $"O{apostrophe}Brien")).FullName;
        Directory.CreateDirectory(Path.Join(root, "staging"));
        string engine = Path.Join(folder, "engine.cmd");
        File.WriteAllText(engine, "@echo %1 %3\r\n@exit /b 7\r\n");
        var (exitCode, output, _, _) = await new Dispatcher(root, [], Dispatcher.FindPowerShell()).RunCommandAsync(Installer.SetupCommand(engine, Account));
        Assert.Equal((7, "--setup-system " + Account), (exitCode, output.Trim()));
    }

    /// <summary>An update rewrote config.json in place: a dispatcher starting at that moment found no authorized account and
    /// left its request unanswered, one reading it made the update fail, and a power cut could leave it empty.</summary>
    [Fact]
    public async Task The_Authorized_Account_Is_Never_Missing_During_An_Update()
    {
        string config = Path.Join(root, "config.json");
        SystemSetup.WriteConfig(config, User);
        using (new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read))
            SystemSetup.WriteConfig(config, User); // an update while a dispatcher reads it
        Assert.Equal(User.Value, Dispatcher.ReadAuthorizedSid(config));

        // Another account: waits for whoever reads the file, then replaces it whole.
        var reader = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task released = Task.Run(async () =>
        {
            await Task.Delay(400);
            await reader.DisposeAsync();
        }, TestContext.Current.CancellationToken);
        SystemSetup.WriteConfig(config, SystemSetup.System);
        await released;
        Assert.Equal(SystemSetup.System.Value, Dispatcher.ReadAuthorizedSid(config));
        Assert.Single(Directory.GetFiles(root));
    }

    /// <summary>A copy that failed left no dispatcher at all: the old one was already gone.</summary>
    [Fact]
    public void Replace_leaves_the_target_in_place_when_the_new_file_cannot_be_copied()
    {
        string source = Path.Join(root, "new.exe");
        string target = Path.Join(root, "NexusFree.exe");
        File.WriteAllText(source, "new");
        File.WriteAllText(target, "old");
        using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => SystemSetup.Replace(source, target));
        Assert.Equal("old", File.ReadAllText(target));

        // In use without being renamable: nothing is lost either.
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => SystemSetup.Replace(source, target, TimeSpan.FromMilliseconds(200)));
        Assert.Equal("old", File.ReadAllText(target));

        // Running, as a program is: renamed aside, the new one in place.
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            SystemSetup.Replace(source, target);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(root, "*.new-*"));
    }

    /// <summary>An antivirus reading the new file for a moment failed the installation, with "file not found" on a first one;
    /// so did one reading the installed file.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_file_held_for_a_moment_does_not_stop_the_new_one(bool installedBefore, bool installedHeld)
    {
        (string copy, string target) = NewAndInstalled(installedBefore);
        Task placed;
        using (new FileStream(installedHeld ? target : copy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            placed = PlaceUntilItWaits(copy, target);
            Assert.False(placed.IsCompleted);
            Assert.Equal(installedBefore, File.Exists(target)); // the program is never missing meanwhile
        }
        await placed;
        Assert.Equal("new", File.ReadAllText(target));
    }

    /// <summary>An antivirus that opened the new file once the installed one was aside left no program for up to ten seconds.
    /// Rights stand in for it: the new file can be read alone, not renamed.</summary>
    [Fact]
    public async Task The_installed_file_is_back_while_the_new_one_cannot_take_its_place()
    {
        (string copy, string target) = NewAndInstalled(true);
        var me = WindowsIdentity.GetCurrent().User!;
        var folder = new DirectoryInfo(root);
        var file = new FileInfo(copy);
        var noDelete = new FileSystemAccessRule(me, FileSystemRights.Delete, AccessControlType.Deny);
        var noDeleteInside = new FileSystemAccessRule(me, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        FileSecurity fileRights = file.GetAccessControl(AccessControlSections.Access);
        DirectorySecurity folderRights = folder.GetAccessControl(AccessControlSections.Access);
        fileRights.AddAccessRule(noDelete);
        folderRights.AddAccessRule(noDeleteInside);
        Task placed;
        try
        {
            file.SetAccessControl(fileRights);
            folder.SetAccessControl(folderRights);
            placed = PlaceUntilItWaits(copy, target);
            Assert.False(placed.IsCompleted);
            Assert.True(SpinWait.SpinUntil(() => File.Exists(target), TimeSpan.FromSeconds(3)));
        }
        finally
        {
            folderRights.RemoveAccessRuleSpecific(noDeleteInside);
            folder.SetAccessControl(folderRights);
            fileRights.RemoveAccessRuleSpecific(noDelete);
            if (file.Exists) file.SetAccessControl(fileRights);
        }
        await placed;
        Assert.Equal("new", File.ReadAllText(target));
    }

    private (string Copy, string Target) NewAndInstalled(bool installedBefore)
    {
        string copy = Path.Join(root, "NexusFree.exe.new-1");
        string target = Path.Join(root, "NexusFree.exe");
        File.WriteAllText(copy, "new");
        if (installedBefore) File.WriteAllText(target, "old");
        return (copy, target);
    }

    /// <summary>Starts putting the new file in place, and returns once a try has failed and the next one is waited for (or all
    /// is over).</summary>
    private static Task PlaceUntilItWaits(string copy, string target)
    {
        var placed = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                SystemSetup.PutInPlace(copy, target, target + ".old-1", TimeSpan.FromSeconds(30));
                placed.SetResult();
            }
            catch (Exception ex) { placed.SetException(ex); }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(() => placed.Task.IsCompleted || thread.ThreadState.HasFlag(System.Threading.ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(20)));
        return placed.Task;
    }

    private string Junction(string name, string target)
    {
        string link = Path.Join(root, name);
        Directory.CreateDirectory(target);
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Join(Environment.SystemDirectory, "cmd.exe"), $"/c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "The junction was not created.");
        return link;
    }

    /// <summary>%ProgramData% lets every account create folders: a spool folder already there is kept only when it is
    /// a real folder of a trusted owner (any existing folder or link was accepted and given the spool's ACL).</summary>
    [Fact]
    public void Spool_folder_left_by_someone_else_is_refused_untouched()
    {
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier me = identity.User!;
        SecurityIdentifier owner = (SecurityIdentifier)new DirectoryInfo(root).GetAccessControl().GetOwner(typeof(SecurityIdentifier))!;

        // Created here, or already there and owned by a trusted account: kept.
        Assert.True(SystemSetup.OwnSpoolFolder(Path.Join(root, "new"), owner, me).Exists);
        Assert.True(SystemSetup.OwnSpoolFolder(Path.Join(root, "new"), owner, me).Exists);

        // Already there and owned by an account that is not trusted: refused.
        var foreign = Assert.Throws<InvalidOperationException>(() => SystemSetup.OwnSpoolFolder(Path.Join(root, "new"), User));
        Assert.Contains(owner.Value, foreign.Message, StringComparison.Ordinal);

        // A link, even one a trusted account owns: refused, and what it points to is left alone.
        string elsewhere = Path.Join(root, "elsewhere");
        string link = Junction("link", elsewhere);
        Assert.Throws<InvalidOperationException>(() => SystemSetup.OwnSpoolFolder(link, owner, me));
        Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
    }

    /// <summary>The real setup refuses a spool planted before it, and installs nothing (elevated runs only).</summary>
    [Theory]
    [InlineData("")]
    [InlineData("inbox")]
    public void Setup_refuses_a_spool_planted_as_a_link_before_installing_anything(string planted)
    {
        Assert.SkipUnless(SystemSetup.IsElevated(), "Needs an elevated run (the CI runners are).");
        string task = "NexusFree-Test-" + Guid.NewGuid().ToString("N")[..8];
        var layout = new SystemSetup.Layout(Path.Join(root, "install"), Path.Join(root, "spool"), task);
        string engine = Path.Join(root, "engine.exe");
        File.WriteAllText(engine, "engine");
        string elsewhere = Path.Join(root, "elsewhere");
        if (planted.Length > 0) Directory.CreateDirectory(layout.SpoolDir);
        Junction(Path.Join("spool", planted).TrimEnd(Path.DirectorySeparatorChar), elsewhere);
        try
        {
            Assert.Throws<InvalidOperationException>(() => SystemSetup.Install(layout, User, engine));
            Assert.False(Directory.Exists(layout.InstallDir));
            Assert.False(SystemTask.Query(task).Found);
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        }
        finally { SystemTask.Delete(task); }
    }

    /// <summary>The whole privileged setup, for real, into this test's own folders and task (elevated runs only).</summary>
    [Fact]
    public void Setup_registers_the_task_and_protects_the_spool()
    {
        Assert.SkipUnless(SystemSetup.IsElevated(), "Needs an elevated run (the CI runners are).");
        string task = "NexusFree-Test-" + Guid.NewGuid().ToString("N")[..8];
        var layout = new SystemSetup.Layout(Path.Join(root, "install"), Path.Join(root, "spool"), task);
        string engine = Path.Join(root, "engine.exe");
        File.WriteAllText(engine, "engine");
        // A stand-in account: elevated runs may be SYSTEM itself, whose own rules would hide the account's.
        SecurityIdentifier user = User;
        try
        {
            SystemSetup.Install(layout, user, engine);
            SystemSetup.Install(layout, user, engine); // an update runs the same steps

            Assert.Equal("engine", File.ReadAllText(Path.Join(layout.InstallDir, "NexusFree.exe")));
            Assert.Equal(user.Value, Dispatcher.ReadAuthorizedSid(Path.Join(layout.InstallDir, "config.json")));

            foreach (var (folder, rights) in new (string, FileSystemRights?)[]
            {
                ("", FileSystemRights.ReadAndExecute), ("inbox", FileSystemRights.Modify), ("outbox", FileSystemRights.Modify),
                ("logs", FileSystemRights.ReadAndExecute), ("staging", null),
            })
            {
                var acl = new DirectoryInfo(Path.Join(layout.SpoolDir, folder)).GetAccessControl();
                Assert.True(acl.AreAccessRulesProtected, folder);
                Assert.Equal(SystemSetup.Administrators, acl.GetOwner(typeof(SecurityIdentifier)));
                var explicitRules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
                var userRules = explicitRules.Where(r => user.Equals(r.IdentityReference)).ToList();
                if (rights is null) Assert.Empty(userRules);
                else Assert.Equal(rights | FileSystemRights.Synchronize, Assert.Single(userRules).FileSystemRights | FileSystemRights.Synchronize);
                Assert.Equal(rights is null ? 2 : 3, explicitRules.Count);
            }

            string xml = SystemTask.Xml(task)!;
            Assert.Contains($"<Command>{Path.Join(layout.InstallDir, "NexusFree.exe")}</Command>", xml, StringComparison.Ordinal);
            Assert.Contains("<Arguments>--dispatch</Arguments>", xml, StringComparison.Ordinal);
            Assert.Contains("<UserId>S-1-5-18</UserId>", xml, StringComparison.Ordinal);
            Assert.Contains("<MultipleInstancesPolicy>Parallel</MultipleInstancesPolicy>", xml, StringComparison.Ordinal);
            Assert.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", xml, StringComparison.Ordinal);
            Assert.True(SystemTask.Query(task).Found);

            // Allow entries only, merged by account (Task Scheduler adds its own read entry for SYSTEM).
            var aces = new RawSecurityDescriptor(SystemTask.SecurityDescriptor(task)!).DiscretionaryAcl!.Cast<CommonAce>().ToList();
            Assert.All(aces, a => Assert.Equal(AceQualifier.AccessAllowed, a.AceQualifier));
            var dacl = aces.GroupBy(a => a.SecurityIdentifier).ToDictionary(g => g.Key, g => g.Aggregate(0, (mask, a) => mask | a.AccessMask));
            Assert.Equal(3, dacl.Count);
            Assert.Equal(0x1F01FF, dacl[SystemSetup.System]);        // FILE_ALL_ACCESS
            Assert.Equal(0x1F01FF, dacl[SystemSetup.Administrators]);
            Assert.Equal(0x1200A9, dacl[user]);                       // FILE_GENERIC_READ | FILE_GENERIC_EXECUTE
        }
        finally
        {
            SystemTask.Delete(task);
        }
        Assert.False(SystemTask.Query(task).Found);
    }
}
