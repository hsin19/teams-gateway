using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TeamsGateway.RepoTests;

/// <summary>寫在不同地方、但要一起升的版本。只改了其中一邊時多半還是 build 得過，要到執行或發版才壞。</summary>
public partial class VersionCouplingTests
{
    private const string ReleaseWorkflow = ".github/workflows/release.yml";

    // 目標 framework、SDK、relay 的 AOT 編譯 image 是同一個 .NET
    [Fact]
    public void Dotnet_version_is_the_same_everywhere()
    {
        var framework = Property("Directory.Build.props", "TargetFramework")["net".Length..];

        AssertSame("The SDK and the relay's build image must support the target framework; move them to the same .NET version",
            [("Directory.Build.props TargetFramework", framework), ("global.json sdk", MajorMinor(Sdk())), .. AotImages().Select(i => ($"{i.Where} sdk image", i.Dotnet))]);
    }

    // TFM 只寫在 Directory.Build.props：專案自己再寫一次，升級時就會漏
    [Fact]
    public void Projects_inherit_the_target_framework()
    {
        var own = Repo.Files
            .Where(f => f.EndsWith(".csproj", StringComparison.Ordinal))
            .Where(f => XDocument.Parse(Repo.Read(f)).Descendants().Any(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks"))
            .ToList();

        Assert.True(own.Count == 0, "Remove TargetFramework from these projects; Directory.Build.props sets it:\n" + string.Join('\n', own));
    }

    [Fact]
    public void Aot_images_are_built_on_the_ubuntu_release_they_run_on() =>
        AssertSame("The relay is native code linked against the build image's glibc and may not start on an older one; build and run on the same Ubuntu release",
            [("services/Directory.Build.props ContainerFamily", Property("services/Directory.Build.props", "ContainerFamily").Split('-')[0]), .. AotImages().Select(i => ($"{i.Where} sdk image", i.Ubuntu))]);

    [Fact]
    public void Ef_core_and_its_tool_have_the_same_version()
    {
        using var tools = JsonDocument.Parse(Repo.Read(".config/dotnet-tools.json"));
        var tool = tools.RootElement.GetProperty("tools").GetProperty("dotnet-ef").GetProperty("version").GetString()!;

        AssertSame("dotnet ef warns when it is older than the EF Core runtime, and migrations should come from the same version; set them to the same version", [(".config/dotnet-tools.json dotnet-ef", tool), .. Packages("Microsoft.EntityFrameworkCore.")]);
    }

    [Fact]
    public void Aspire_hosting_packages_have_the_same_version() =>
        AssertSame("Aspire.Hosting packages are released together; set them to the same version", [.. Packages("Aspire.Hosting.")]);

    [Fact]
    public void Workflows_install_the_same_dprint() =>
        AssertSame("Different versions may format differently, so checks would disagree; install the same dprint version in every workflow", [.. Matches(DprintInstall(), ".yml").Select(m => (m.Where, m.Match.Groups[1].Value))]);

    // 沒裝 global.json 那一版、往上找到別的 SDK 時沒得比
    [Fact]
    public void Roslyn_matches_the_compiler_in_the_sdk()
    {
        var compiler = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../../sdk", Sdk(), "Roslyn/bincore/Microsoft.CodeAnalysis.CSharp.dll"));
        Assert.SkipUnless(File.Exists(compiler), $"SDK {Sdk()} from global.json is not installed here");

        AssertSame("RepoTests parse the sources with this package, and an older one rejects the newest syntax. Dependabot does not update it; set Microsoft.CodeAnalysis.CSharp to the version of the SDK's compiler",
            [($"SDK {Sdk()} compiler", MajorMinor(FileVersionInfo.GetVersionInfo(compiler).ProductVersion!)), .. Packages("Microsoft.CodeAnalysis.CSharp").Select(p => (p.Where, MajorMinor(p.Version)))]);
    }

    // 少於兩個就沒有東西可比：多半是寫法變了、抓不到，不能算通過
    private static void AssertSame(string how, IReadOnlyList<(string Where, string Version)> versions)
    {
        Assert.True(versions.Count > 1, "Expected at least two places to compare; update this test if the version moved. Found: " + string.Join(", ", versions.Select(v => v.Where)));
        Assert.True(versions.Select(v => v.Version).Distinct().Count() == 1, how + ":\n" + string.Join('\n', versions.Select(v => $"{v.Where}: {v.Version}")));
    }

    private static string Sdk()
    {
        using var json = JsonDocument.Parse(Repo.Read("global.json"));
        return json.RootElement.GetProperty("sdk").GetProperty("version").GetString()!;
    }

    private static string Property(string file, string name) => XDocument.Parse(Repo.Read(file)).Descendants(name).Single().Value;

    private static IEnumerable<(string Where, string Version)> Packages(string prefix) =>
        XDocument.Parse(Repo.Read("Directory.Packages.props")).Descendants("PackageVersion")
            .Select(e => (Where: (string)e.Attribute("Include")!, Version: (string)e.Attribute("Version")!))
            .Where(p => p.Where.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>workflow 與文件裡用來編 relay 的 image；<c>release.yml</c> 那個一定要抓得到。</summary>
    private static List<(string Where, string Dotnet, string Ubuntu)> AotImages()
    {
        var images = Matches(AotImage(), ".yml", ".md").Select(m => (m.Where, m.Match.Groups[1].Value, m.Match.Groups[2].Value)).ToList();
        Assert.Contains(images, i => i.Where.StartsWith(ReleaseWorkflow, StringComparison.Ordinal));
        return images;
    }

    // ADR 記的是當時的決定，不跟著升
    private static IEnumerable<(string Where, Match Match)> Matches(Regex pattern, params string[] extensions) =>
        from file in Repo.Files
        where extensions.Any(e => file.EndsWith(e, StringComparison.Ordinal)) && !file.StartsWith("docs/adr/", StringComparison.Ordinal)
        from line in Repo.Read(file).Split('\n').Select((text, index) => (text, number: index + 1))
        from Match match in pattern.Matches(line.text)
        select ($"{file}:{line.number}", match);

    private static string MajorMinor(string version) => string.Join('.', version.Split('.', '-')[..2]);

    [GeneratedRegex(@"\bsdk:(\d+\.\d+)-([a-z]+)-aot\b")]
    private static partial Regex AotImage();

    [GeneratedRegex(@"dprint\.dev/install\.sh \| sh -s (\S+)")]
    private static partial Regex DprintInstall();
}
