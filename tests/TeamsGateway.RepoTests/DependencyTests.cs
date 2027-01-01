using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;

namespace TeamsGateway.RepoTests;

/// <summary>
/// Unneeded NuGet references: pins that upstream has caught up with, and packages no code uses. It looks at what the build produced: the restored dependency tree
/// (<c>obj/project.assets.json</c>) and what the compiled assemblies reference.
/// </summary>
public class DependencyTests
{
    private const string LocalOnly = "Checked locally by task check; an upgrade that catches up with a pin must not be blocked in CI";

    // Packages that work just by being referenced and never show up among the assembly references (analyzers, build tools and the like). Say why when adding one
    private static readonly HashSet<string> UsedWithoutCode = new(StringComparer.OrdinalIgnoreCase);

    public static bool InCi => Environment.GetEnvironmentVariable("CI") is "true";

    // A direct reference that only raises a transitive dependency (Dependabot's security updates do this) should go once upstream requires that version itself.
    // Skipped in CI: what makes it obsolete is an upgrade PR for the upstream package, which is not wrong itself and shouldn't be held up until someone cleans up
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

    [Fact]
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

    [Fact]
    public void Central_package_versions_are_referenced()
    {
        var referenced = Projects().SelectMany(p => p.Direct).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orphans = XDocument.Parse(Repo.Read("Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Select(e => (string)e.Attribute("Include")!)
            .Where(id => !referenced.Contains(id));

        Fail(orphans, "No project references these packages. Remove them from Directory.Packages.props:");
    }

    // If the dependency tree or the references can't be read, the tests above find nothing and always pass
    [Fact]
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
        // With equal numbers, a stable version is newer than a pre-release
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
        // Package name → its restored version, the packages it requires with their minimum versions, and its compile-time assemblies
        private readonly Dictionary<string, Package> _tree;
        private readonly HashSet<string> _assemblyReferences;

        private Project(string path, IReadOnlyList<string> direct, Dictionary<string, Package> tree, HashSet<string> assemblyReferences) =>
            (Path, Direct, _tree, _assemblyReferences) = (path, direct, tree, assemblyReferences);

        public string Path { get; }

        /// <summary>Packages the csproj references directly, without those the SDK adds.</summary>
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
            // The first target has no RID
            var tree = json.RootElement.GetProperty("targets").EnumerateObject().First().Value.EnumerateObject()
                .Select(p => (Id: p.Name.Split('/'), p.Value))
                .Where(p => p.Value.GetProperty("type").GetString() == "package")
                .ToDictionary(p => p.Id[0], p => new Package(
                    p.Id[1],
                    Children(p.Value, "dependencies").ToDictionary(d => d.Name, d => MinimumVersion(d.Value.GetString()!), StringComparer.OrdinalIgnoreCase),
                    [.. Children(p.Value, "compile").Select(c => System.IO.Path.GetFileNameWithoutExtension(c.Name))]), StringComparer.OrdinalIgnoreCase);

            // The same kind of output path as this test project (bin/<configuration>/<tfm>)
            var output = System.IO.Path.GetRelativePath(System.IO.Path.Combine(Repo.Root, "tests/TeamsGateway.RepoTests"), AppContext.BaseDirectory);
            using var pe = new PEReader(File.OpenRead(System.IO.Path.Combine(directory, output, System.IO.Path.GetFileNameWithoutExtension(path) + ".dll")));
            var metadata = pe.GetMetadataReader();
            var references = metadata.AssemblyReferences
                .Select(r => metadata.GetString(metadata.GetAssemblyReference(r).Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return new(path, direct, tree, references);
        }

        public string Resolved(string package) => _tree[package].Version;

        /// <summary>Whether the code uses this package's own assemblies. The compiler only records those really used.</summary>
        public bool Uses(string package) => _tree[package].Assemblies.Any(_assemblyReferences.Contains);

        public bool UsesAnyOf(IEnumerable<string> packages) => packages.Any(Uses);

        /// <summary>The highest version another package requires of it; <c>null</c> when no package needs it.</summary>
        public (string By, string Version)? HighestRequirement(string package)
        {
            (string By, string Version)? highest = null;
            foreach (var (id, other) in _tree)
                if (other.Requires.TryGetValue(package, out var version) && (highest is null || IsNewer(version, highest.Value.Version)))
                    highest = (id, version);
            return highest;
        }

        /// <summary>The package itself and everything it brings in. Some, like xunit.v3, have no assembly of their own, so what they bring in counts.</summary>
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

        // "1.2.3" or "[1.2.3, 2.0.0)": takes the lower bound
        private static string MinimumVersion(string range)
        {
            var minimum = range.TrimStart('[', '(').Split(',')[0].TrimEnd(']', ')').Trim();
            return minimum == "" ? "0.0.0" : minimum;
        }

        private sealed record Package(string Version, Dictionary<string, string> Requires, string[] Assemblies);
    }
}
