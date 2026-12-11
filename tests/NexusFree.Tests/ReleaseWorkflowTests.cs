using System.Text.RegularExpressions;

namespace NexusFree.Tests;

/// <summary>The release workflow packs files named in its Copy-Item lines: each one must exist in the repository, or the
/// Release run fails only on GitHub, after the push (1.6.6 removed the fr folder that release.yml still copied).</summary>
public sealed partial class ReleaseWorkflowTests
{
    [GeneratedRegex(@"^\s*Copy-Item\s+(?<items>[^$\r\n]+?)\s+\$out\b", RegexOptions.Multiline)]
    private static partial Regex PackedItems();

    [Fact]
    public void Every_file_the_release_packs_exists()
    {
        string repo = GetScriptTests.Repository();
        string workflow = File.ReadAllText(Path.Join(repo, ".github", "workflows", "release.yml"));
        var items = PackedItems().Matches(workflow)
            .SelectMany(m => m.Groups["items"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToList();
        Assert.NotEmpty(items);
        Assert.All(items, item => Assert.True(File.Exists(Path.Join(repo, item)) || Directory.Exists(Path.Join(repo, item)),
            $"release.yml packs '{item}', which is not in the repository."));
    }
}
