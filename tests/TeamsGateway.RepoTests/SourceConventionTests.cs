using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Sync;

namespace TeamsGateway.RepoTests;

/// <summary>原始碼的寫法規則。每條失敗時都說明為什麼、怎麼改，所以不用另外寫進 AGENTS.md。</summary>
public partial class SourceConventionTests
{
    // 其他測試都靠語法樹判斷：編譯器出了新語法而解析器還不認得時，樹會是錯的，要先在這裡停下來
    [Fact]
    public void Sources_parse_without_errors()
    {
        var errors = Repo.ProductionSources.Concat(Repo.TestSources)
            .SelectMany(t => t.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => $"{d.Location.GetLineSpan().Path}:{d.Location.GetLineSpan().StartLinePosition.Line + 1}: {d.GetMessage()}");

        Assert.True(!errors.Any(),
            "Microsoft.CodeAnalysis.CSharp cannot parse these files; bump it in Directory.Packages.props to the SDK's compiler version:\n"
            + string.Join('\n', errors));
    }

    [Fact]
    public void Runtime_strings_are_english()
    {
        var offenders = Repo.ProductionSources
            .SelectMany(t => t.GetRoot().DescendantTokens())
            .Where(t => IsStringContent(t) && Repo.Cjk().IsMatch(t.Text))
            .Select(t => $"{Repo.Where(t)}: {t.Text}");

        Assert.True(!offenders.Any(),
            "Strings in services/, packages/ and tools/ reach logs, API responses, OpenAPI/MCP descriptions or Slack, so they are English. "
            + "Traditional Chinese belongs in comments and docs only (Teams text is relayed as is, it never appears as a literal):\n"
            + string.Join('\n', offenders));
    }

    // 沒有子類別的 class 都要 sealed：看得出來沒有被繼承的設計，JIT 也能去虛擬化
    [Fact]
    public void Classes_that_are_never_inherited_are_sealed()
    {
        var classes = Repo.ProductionSources.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()).ToList();
        var bases = classes.SelectMany(c => c.BaseList?.Types ?? default).Select(b => SimpleName(b.Type)).ToHashSet();

        var offenders = classes
            .GroupBy(c => c.Identifier.Text)
            .Where(g => !bases.Contains(g.Key) && !g.Any(c => c.Modifiers.Any(m =>
                m.IsKind(SyntaxKind.SealedKeyword) || m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.AbstractKeyword))))
            .Select(g => $"{Repo.Where(g.First().Identifier)}: class {g.Key}");

        Assert.True(!offenders.Any(), "Classes that nothing derives from are sealed (static or abstract if that is what they are):\n" + string.Join('\n', offenders));
    }

    // 對外 wire DTO 用 record：值相等、with 複製，序列化的形狀就是建構子參數
    [Fact]
    public void Contract_types_are_records()
    {
        var offenders = Repo.ProductionSources
            .Where(t => t.FilePath.StartsWith("packages/TeamsGateway.Contracts/", StringComparison.Ordinal))
            .SelectMany(t => t.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
            .Where(t => t is not RecordDeclarationSyntax and not EnumDeclarationSyntax and not TypeDeclarationSyntax { Keyword.Text: "union" }
                && !t.Modifiers.Any(SyntaxKind.StaticKeyword)
                && !(t.BaseList?.Types.Any(b => SimpleName(b.Type) == "JsonSerializerContext") ?? false))
            .Select(t => $"{Repo.Where(t.Identifier)}: {t.Identifier.Text}");

        Assert.True(!offenders.Any(), "Wire DTOs in TeamsGateway.Contracts are records (sealed record Foo(...)) or unions of them:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Contract_types_are_known_to_the_json_context()
    {
        var missing = typeof(ContractsJsonContext).Assembly.GetExportedTypes()
            .Where(t => !t.IsAbstract && !t.IsSubclassOf(typeof(System.Text.Json.Serialization.JsonSerializerContext)))
            .Where(t => ContractsJsonContext.Default.GetTypeInfo(t) is null)
            .Select(t => t.Name);

        Assert.True(!missing.Any(),
            "Add [JsonSerializable(typeof(T))] to ContractsJsonContext for (the relay is Native AOT and the gateway serializes through the same context):\n"
            + string.Join('\n', missing));
    }

    // 看編譯出來的 IL：PublishedEvent e = new() 這類寫法，光看語法樹不知道建的是什麼
    [Fact]
    public void Published_events_are_only_created_by_the_ingestor()
    {
        var creators = MethodsCreating(typeof(PublishedEvent)).ToLookup(m => Outermost(m.DeclaringType!) == typeof(MessageIngestor));

        // 連 ingestor 自己都沒抓到，就是這條檢查壞了，不能算通過
        Assert.True(creators[true].Any(), $"Found no code in {nameof(MessageIngestor)} that creates a {nameof(PublishedEvent)}; update this test if that moved");
        Assert.True(!creators[false].Any(),
            $"{nameof(PublishedEvent)} rows are created only in {nameof(MessageIngestor)}, under its write lock, so that sequence numbers follow commit order "
            + $"(a reader would otherwise skip a row that commits late). Route new events through {nameof(MessageIngestor)}:\n"
            + string.Join('\n', creators[false].Select(m => $"{m.DeclaringType!.FullName}.{m.Name}")));
    }

    [Fact]
    public void Test_names_are_underscore_separated_sentences()
    {
        var offenders = Repo.TestSources
            .SelectMany(t => t.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(m => m.AttributeLists.SelectMany(a => a.Attributes).Any(a => SimpleName(a.Name) is var n && (n.EndsWith("Fact") || n.EndsWith("Theory"))))
            .Where(m => !TestName().IsMatch(m.Identifier.Text))
            .Select(m => $"{Repo.Where(m.Identifier)}: {m.Identifier.Text}");

        Assert.True(!offenders.Any(), "Test names are English sentences separated by underscores, e.g. Upsert_inserts_then_dedupes_same_version:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Tests_get_databases_from_the_test_helpers()
    {
        string[] helpers = ["tests/TeamsGateway.Gateway.UnitTests/TestDb.cs", "tests/TeamsGateway.Gateway.FunctionalTests/TestDatabase.cs"];
        string[] setup = ["UseSqlite", "UseNpgsql", "SqliteConnection", "NpgsqlConnection"];
        var offenders = Repo.TestSources
            .Where(t => !helpers.Contains(t.FilePath))
            .SelectMany(t => t.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            .Where(n => setup.Contains(n.Identifier.Text))
            .Select(n => $"{Repo.Where(n)}: {n.Identifier.Text}");

        Assert.True(!offenders.Any(), $"Tests get their database from {string.Join(" / ", helpers)}, which migrate the schema and switch providers:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Service_folders_respect_layer_boundaries()
    {
        string[] data = ["Data"];
        string[] entries = ["Apis", "Mcp"];
        string[] orchestration = ["Sync"];

        bool Allowed(string from, string to) =>
            data.Contains(from) ? false
            : entries.Contains(from) ? !entries.Contains(to)
            : orchestration.Contains(from) ? !entries.Contains(to)
            : data.Contains(to);

        var foldersByService = Repo.ProductionSources
            .Select(t => t.FilePath.Split('/'))
            .Where(p => p.Length > 3 && p[0] == "services")
            .GroupBy(p => p[1])
            .ToDictionary(g => g.Key, g => g.Select(p => p[2]).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

        var offenders = new List<string>();
        foreach (var tree in Repo.ProductionSources)
        {
            var parts = tree.FilePath.Split('/');
            if (parts.Length <= 3 || parts[0] != "services")
                continue;
            var (service, folder) = (parts[1], parts[2]);
            var siblings = foldersByService[service];

            foreach (var (node, target) in ReferencedSiblingFolders(tree.GetRoot(TestContext.Current.CancellationToken), service, siblings))
            {
                if (target != folder && !Allowed(folder, target))
                    offenders.Add($"{Repo.Where(node)}: {folder}/ -> {target}/");
            }
        }

        Assert.True(offenders.Count == 0,
            "Service folders follow one-way layering: Data/ has no internal deps, other modules depend only on Data/ (or nothing when a service has no Data/), "
            + "Sync/ cannot depend on Apis/ or Mcp/, and Apis/ and Mcp/ cannot depend on each other. "
            + "Move shared helpers down or orchestrate from Sync/ or the service root:\n"
            + string.Join('\n', offenders));
    }

    private static IEnumerable<(SyntaxNode Node, string Folder)> ReferencedSiblingFolders(SyntaxNode root, string service, HashSet<string> siblings)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
            if (u.Name is not null && ExtractSibling(u.Name.ToString(), service, siblings) is { } folder && seen.Add(folder))
                yield return (u, folder);

        foreach (var n in root.DescendantNodes())
        {
            if (n is not (QualifiedNameSyntax or MemberAccessExpressionSyntax))
                continue;
            if (n.Parent is QualifiedNameSyntax or MemberAccessExpressionSyntax)
                continue;
            if (n.Ancestors().Any(a => a is UsingDirectiveSyntax || (a is BaseNamespaceDeclarationSyntax ns && ns.Name.Span.Contains(n.Span))))
                continue;
            if (ExtractSibling(n.ToString(), service, siblings) is { } folder && seen.Add(folder))
                yield return (n, folder);
        }
    }

    // 完整（TeamsGateway.Gateway.Mcp.X）、省略頂層（Gateway.Mcp.X）與相對（Mcp.X）寫法都要抓到
    private static string? ExtractSibling(string name, string service, HashSet<string> siblings)
    {
        var fullPrefix = service + ".";
        var shortPrefix = service[(service.LastIndexOf('.') + 1)..] + ".";
        string rest;
        if (name.StartsWith("global::", StringComparison.Ordinal))
        {
            name = name["global::".Length..];
            if (!name.StartsWith(fullPrefix, StringComparison.Ordinal))
                return null;
            rest = name[fullPrefix.Length..];
        }
        else if (name.StartsWith(fullPrefix, StringComparison.Ordinal))
            rest = name[fullPrefix.Length..];
        else if (name.StartsWith(shortPrefix, StringComparison.Ordinal))
            rest = name[shortPrefix.Length..];
        else
            rest = name;

        var dot = rest.IndexOf('.');
        var segment = dot < 0 ? rest : rest[..dot];
        return siblings.Contains(segment) ? segment : null;
    }

    private static IEnumerable<MethodBase> MethodsCreating(Type type)
    {
        const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const byte newobj = 0x73; // 後面接 constructor 的 token
        var calls = type.GetConstructors(declared).Select(c => (byte[])[newobj, .. BitConverter.GetBytes(c.MetadataToken)]).ToList();
        return type.Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(declared).Concat<MethodBase>(t.GetConstructors(declared)))
            .Where(m => m.GetMethodBody()?.GetILAsByteArray() is { } il && calls.Any(c => il.AsSpan().IndexOf(c) >= 0));
    }

    // async 方法與 lambda 會編成巢狀的類別
    private static Type Outermost(Type type) => type.DeclaringType is { } outer ? Outermost(outer) : type;

    private static bool IsStringContent(SyntaxToken t) => t.Kind() is SyntaxKind.StringLiteralToken
        or SyntaxKind.Utf8StringLiteralToken
        or SyntaxKind.SingleLineRawStringLiteralToken
        or SyntaxKind.MultiLineRawStringLiteralToken
        or SyntaxKind.Utf8SingleLineRawStringLiteralToken
        or SyntaxKind.Utf8MultiLineRawStringLiteralToken
        or SyntaxKind.InterpolatedStringTextToken
        or SyntaxKind.CharacterLiteralToken;

    private static string SimpleName(SyntaxNode type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        PrimaryConstructorBaseTypeSyntax p => SimpleName(p.Type),
        _ => type.ToString(),
    };

    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*(_[A-Za-z0-9]+)+$")]
    private static partial Regex TestName();
}
