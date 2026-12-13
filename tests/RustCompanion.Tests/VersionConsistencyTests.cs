using System.Text.RegularExpressions;
using RustCompanion.Updates;
using Xunit;

namespace RustCompanion.Tests;

/// <summary>Версия Wipe Nexus хранится в одном месте (Directory.Build.props); тесты не дают ей снова разойтись между проектами, документацией и Updater.</summary>
public class VersionConsistencyTests
{
    private static string Root()
    {
        var env = Environment.GetEnvironmentVariable("WIPE_NEXUS_REPO_ROOT");
        if (!string.IsNullOrEmpty(env) && File.Exists(Path.Combine(env, "RustCompanion.slnx"))) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "RustCompanion.slnx"))) return d.FullName;
        throw new InvalidOperationException("Не найден корень репозитория (RustCompanion.slnx). Задайте WIPE_NEXUS_REPO_ROOT.");
    }

    private static string Current(string root)
    {
        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        var m = Regex.Matches(props, @"<Version>(\d+\.\d+\.\d+)</Version>");
        Assert.Single(m);                                                            // ровно одно объявление версии
        return m[0].Groups[1].Value;
    }

    private static IEnumerable<string> FirstPartyProjectFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".csproj") || f.EndsWith(".props") || f.EndsWith(".targets"))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains("ThirdParty"))
            .Where(f => Path.GetFileName(f) != "Directory.Build.props");

    [Fact] public void NumberingStartsAt_1_31_0_OrLater()
    {
        var v = Version.Parse(Current(Root()));
        Assert.True(v >= new Version(1, 31, 0), $"версия {v} ниже начала новой нумерации 1.31.0");
    }

    [Fact] public void NoProjectDeclaresItsOwnVersion()
    {
        var offenders = FirstPartyProjectFiles(Root()).Where(f => Regex.IsMatch(File.ReadAllText(f), @"<(Version|VersionPrefix|VersionSuffix|AssemblyVersion|FileVersion|InformationalVersion|PackageVersion)>")).ToList();
        Assert.Empty(offenders);                                                      // иначе версии снова разойдутся (Updater был 1.0.0, приложение 1.29.0)
    }

    [Fact] public void NoHardcodedAssemblyVersionAttributes_AndNoCiOrPublishScriptsWithOwnVersion()
    {
        var root = Root();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("ThirdParty") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
        Assert.DoesNotContain(sources, f => Regex.IsMatch(File.ReadAllText(f), @"\[assembly:\s*Assembly(File|Informational)?Version"));
        Assert.False(Directory.Exists(Path.Combine(root, ".github")) && Directory.EnumerateFiles(Path.Combine(root, ".github"), "*.yml", SearchOption.AllDirectories).Any(f => Regex.IsMatch(File.ReadAllText(f), @"\b\d+\.\d+\.\d+\b")),
            "В workflow GitHub Actions не должна быть зашита версия: берите её из Directory.Build.props.");
        Assert.DoesNotMatch(@"\b1\.\d+\.\d+\b", File.ReadAllText(Path.Combine(root, "setup.cmd")));
    }

    [Fact] public void ReadmeAndReleaseDocs_StateTheCurrentAndNextVersion()
    {
        var root = Root(); var cur = Current(root); var v = Version.Parse(cur); var next = $"{v.Major}.{v.Minor}.{v.Build + 1}";
        Assert.Contains(cur, File.ReadAllText(Path.Combine(root, "README.md")));
        var rel = File.ReadAllText(Path.Combine(root, "docs", "RELEASES.md"));
        Assert.Contains(cur, rel); Assert.Contains(next, rel);                        // и текущая, и следующая версия названы
        Assert.Contains("Directory.Build.props", rel);
    }

    [Fact] public void UpdaterCompares_NewNumbering_CorrectlyWithOlderInstalls()
    {
        Assert.True(GitHubReleases.TryParseVersion("v1.31.0", out var n)); Assert.True(GitHubReleases.TryParseVersion("1.29.0", out var old)); Assert.True(GitHubReleases.TryParseVersion("v1.31.1", out var next));
        Assert.True(n > old); Assert.True(next > n);                                  // старые копии предложат 1.31.0, а 1.31.0 — 1.31.1
        Assert.Equal(new Version(1, 31, 0, 0), n);
    }

    [Fact] public async Task UserAgents_CarryTheRealAssemblyVersion_NotAHardcodedOne()
    {
        var http = new HttpClient(new Stub());
        using var c = new UpdateClient(http);
        var expected = "RustCompanion-Updater/" + typeof(GitHubReleases).Assembly.GetName().Version!.ToString(3);
        Assert.Equal(expected, http.DefaultRequestHeaders.UserAgent.ToString());
        await Task.CompletedTask;
    }

    private sealed class Stub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
