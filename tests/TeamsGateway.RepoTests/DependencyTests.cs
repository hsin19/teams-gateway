using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;

namespace TeamsGateway.RepoTests;

/// <summary>
/// 多餘的 NuGet 引用：上游已經跟上的定版、沒有程式用到的套件。看的是 build 的產物：還原出來的依賴樹
/// （<c>obj/project.assets.json</c>）與編譯出來的 assembly 參考了誰。
/// </summary>
/// <remarks>CI 跳過，只在本機的 <c>task check</c> 跑：上游跟上的那個升級 PR 本身沒有錯，不該被擋下來等人清理。</remarks>
public class DependencyTests
{
    private const string LocalOnly = "Dependency cleanup is checked locally by task check; it must not block CI";

    // 引用了就有作用、不會出現在 assembly 參考裡的套件（analyzer、build 工具這類）。加進來要寫為什麼
    private static readonly HashSet<string> UsedWithoutCode = new(StringComparer.OrdinalIgnoreCase);

    public static bool InCi => Environment.GetEnvironmentVariable("CI") is "true";

    // 直接引用只是為了把間接依賴拉高（Dependabot 的安全性更新會這樣做）：上游自己要求到那一版就該拿掉
    [Fact(Skip = LocalOnly, SkipWhen = nameof(InCi))]
    public void Version_pins_are_still_ahead_of_upstream()
    {
        var expired =
            from project in Projects()
            from package in project.Direct
            where !project.Uses(package)
            let upstream = project.HighestRequirement(package)
            where upstream is not null && !IsNewer(project.Resolved(package), upstream.Value.Version)
            select $"{project.Path}: {package} {project.Resolved(package)} ({upstream.Value.By} already requires {upstream.Value.Version})";

        Fail(expired, "No code uses these packages and upstream already requires the pinned version, so the pin does nothing. "
            + "Remove the PackageReference, and the PackageVersion when no other project references it:");
    }

    [Fact(Skip = LocalOnly, SkipWhen = nameof(InCi))]
    public void Referenced_packages_are_used()
    {
        var unused =
            from project in Projects()
            from package in project.Direct
            where !UsedWithoutCode.Contains(package)
                && project.HighestRequirement(package) is null
                && !project.UsesAnyOf(project.Closure(package))
            select $"{project.Path}: {package}";

        Fail(unused, "No code uses these packages or anything they bring in. Remove the PackageReference, "
            + $"or add the package to {nameof(UsedWithoutCode)} with the reason if it works without being called:");
    }

    [Fact(Skip = LocalOnly, SkipWhen = nameof(InCi))]
    public void Central_package_versions_are_referenced()
    {
        var referenced = Projects().SelectMany(p => p.Direct).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphans = XDocument.Parse(Repo.Read("Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Select(e => (string)e.Attribute("Include")!)
            .Where(id => !referenced.Contains(id));

        Fail(orphans, "No project references these packages. Remove them from Directory.Packages.props:");
    }

    // 讀不到依賴樹或參考時，上面幾條會因為什麼都沒抓到而永遠通過
    [Fact(Skip = LocalOnly, SkipWhen = nameof(InCi))]
    public void Dependency_trees_are_read()
    {
        var gateway = Projects().Single(p => p.Path.EndsWith("/TeamsGateway.Gateway.csproj", StringComparison.Ordinal));

        Assert.Contains("Scalar.AspNetCore", gateway.Direct);
        Assert.True(gateway.Uses("Scalar.AspNetCore"));
        Assert.NotNull(gateway.HighestRequirement("Microsoft.EntityFrameworkCore.Relational"));
    }

    [Theory]
    [InlineData("18.1.2", "18.1.0", true)]
    [InlineData("18.1.2", "18.1.2", false)]
    [InlineData("18.1.2", "18.10.0", false)]
    [InlineData("11.0.0", "11.0.0-rc.1", true)]
    [InlineData("11.0.0-rc.1", "11.0.0", false)]
    [InlineData("4.0.4", "4.0.4.0", false)]
    public void Versions_compare_like_nuget(string version, string other, bool newer) =>
        Assert.Equal(newer, IsNewer(version, other));

    private static void Fail(IEnumerable<string> problems, string how)
    {
        var list = problems.ToList();
        Assert.True(list.Count == 0, how + "\n" + string.Join('\n', list));
    }

    private static bool IsNewer(string version, string other)
    {
        var (a, b) = (Parse(version), Parse(other));
        var order = a.Number.CompareTo(b.Number);
        // 數字一樣時正式版比 pre-release 新
        return order != 0 ? order > 0
            : a.Label == "" || b.Label == "" ? a.Label == "" && b.Label != ""
            : string.CompareOrdinal(a.Label, b.Label) > 0;

        static (Version Number, string Label) Parse(string text)
        {
            var parts = text.Split('+')[0].Split('-', 2);
            var numbers = parts[0].Split('.').Select(int.Parse).Concat([0, 0, 0]).Take(4).ToArray();
            return (new(numbers[0], numbers[1], numbers[2], numbers[3]), parts.Length > 1 ? parts[1] : "");
        }
    }

    private static List<Project> Projects() =>
        [.. Repo.Files.Where(f => f.EndsWith(".csproj", StringComparison.Ordinal)).Select(Project.Load)];

    private sealed class Project
    {
        // 套件名稱 → 還原的版本、它要求的套件與最低版本、給編譯用的 assembly
        private readonly Dictionary<string, Package> _tree;
        private readonly HashSet<string> _assemblyReferences;

        private Project(string path, IReadOnlyList<string> direct, Dictionary<string, Package> tree, HashSet<string> assemblyReferences) =>
            (Path, Direct, _tree, _assemblyReferences) = (path, direct, tree, assemblyReferences);

        public string Path { get; }

        /// <summary>csproj 直接引用的套件，不含 SDK 自己加的。</summary>
        public IReadOnlyList<string> Direct { get; }

        public static Project Load(string path)
        {
            var directory = System.IO.Path.Combine(Repo.Root, System.IO.Path.GetDirectoryName(path)!);
            using var json = JsonDocument.Parse(File.ReadAllText(System.IO.Path.Combine(directory, "obj/project.assets.json")));
            var framework = json.RootElement.GetProperty("project").GetProperty("frameworks").EnumerateObject().Single();
            var direct = Children(framework.Value, "dependencies")
                .Where(d => !(d.Value.TryGetProperty("autoReferenced", out var auto) && auto.GetBoolean()))
                .Select(d => d.Name)
                .ToList();
            // 第一個 target 不分 RID
            var tree = json.RootElement.GetProperty("targets").EnumerateObject().First().Value.EnumerateObject()
                .Select(p => (Id: p.Name.Split('/'), p.Value))
                .Where(p => p.Value.GetProperty("type").GetString() == "package")
                .ToDictionary(p => p.Id[0], p => new Package(
                    p.Id[1],
                    Children(p.Value, "dependencies").ToDictionary(d => d.Name, d => MinimumVersion(d.Value.GetString()!), StringComparer.OrdinalIgnoreCase),
                    [.. Children(p.Value, "compile").Select(c => System.IO.Path.GetFileNameWithoutExtension(c.Name))]), StringComparer.OrdinalIgnoreCase);

            // 跟這個測試專案同一種輸出路徑（bin/<configuration>/<tfm>）
            var output = System.IO.Path.GetRelativePath(System.IO.Path.Combine(Repo.Root, "tests/TeamsGateway.RepoTests"), AppContext.BaseDirectory);
            using var pe = new PEReader(File.OpenRead(System.IO.Path.Combine(directory, output, System.IO.Path.GetFileNameWithoutExtension(path) + ".dll")));
            var metadata = pe.GetMetadataReader();
            var references = metadata.AssemblyReferences
                .Select(r => metadata.GetString(metadata.GetAssemblyReference(r).Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return new(path, direct, tree, references);
        }

        public string Resolved(string package) => _tree[package].Version;

        /// <summary>程式有沒有用到這個套件自己的 assembly。編譯器只記真的用到的。</summary>
        public bool Uses(string package) => _tree[package].Assemblies.Any(_assemblyReferences.Contains);

        public bool UsesAnyOf(IEnumerable<string> packages) => packages.Any(Uses);

        /// <summary>其他套件對它要求的最高版本；沒有套件要它就是 <c>null</c>。</summary>
        public (string By, string Version)? HighestRequirement(string package)
        {
            (string By, string Version)? highest = null;
            foreach (var (id, other) in _tree)
                if (other.Requires.TryGetValue(package, out var version) && (highest is null || IsNewer(version, highest.Value.Version)))
                    highest = (id, version);
            return highest;
        }

        /// <summary>套件本身與它帶進來的全部。xunit.v3 這類自己沒有 assembly，要看它帶進來的。</summary>
        public HashSet<string> Closure(string package)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([package]);
            while (queue.TryDequeue(out var id))
                if (_tree.TryGetValue(id, out var node) && found.Add(id))
                    foreach (var next in node.Requires.Keys)
                        queue.Enqueue(next);
            return found;
        }

        private static IEnumerable<JsonProperty> Children(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) ? value.EnumerateObject() : [];

        // "1.2.3" 或 "[1.2.3, 2.0.0)"：取下限
        private static string MinimumVersion(string range)
        {
            var minimum = range.TrimStart('[', '(').Split(',')[0].TrimEnd(']', ')').Trim();
            return minimum == "" ? "0.0.0" : minimum;
        }

        private sealed record Package(string Version, Dictionary<string, string> Requires, string[] Assemblies);
    }
}
