using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TeamsGateway.RepoTests;

/// <summary>repo 的檔案清單與解析過的原始碼。清單照 git（含還沒 add 的新檔、不含 gitignored），所以 bin / obj、本機 secret 不會被掃到。</summary>
internal static partial class Repo
{
    public static string Root { get; } = FindRoot();

    /// <summary>repo 根目錄起算、用 <c>/</c> 分隔的路徑。</summary>
    public static IReadOnlyList<string> Files { get; } =
        [.. Git("ls-files", "--cached", "--others", "--exclude-standard", "-z")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => File.Exists(Path.Combine(Root, f)))
            .Order(StringComparer.Ordinal)];

    /// <summary>會部署或編排用的程式（服務、共用套件、AppHost），不含 EF 產生的 migration。</summary>
    public static IReadOnlyList<SyntaxTree> ProductionSources { get; } =
        Parse(f => f.StartsWith("services/") || f.StartsWith("packages/") || f.StartsWith("tools/"));

    public static IReadOnlyList<SyntaxTree> TestSources { get; } = Parse(f => f.StartsWith("tests/"));

    public static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    public static bool IsIgnored(string path) => Run("check-ignore", "-q", path).ExitCode == 0;

    public static string Where(SyntaxNodeOrToken at)
    {
        var span = at.GetLocation()!.GetLineSpan();
        return $"{span.Path}:{span.StartLinePosition.Line + 1}";
    }

    /// <summary>中日韓文字（含全形標點）。</summary>
    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}\p{IsCJKSymbolsandPunctuation}\p{IsHalfwidthandFullwidthForms}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]")]
    public static partial Regex Cjk();

    private static IReadOnlyList<SyntaxTree> Parse(Func<string, bool> include)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        return
        [
            .. Files
                .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) && include(f) && !f.Contains("/Migrations/"))
                .Select(f => CSharpSyntaxTree.ParseText(Read(f), options, path: f)),
        ];
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "TeamsGateway.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("TeamsGateway.slnx not found above the test output directory");
    }

    private static string Git(params string[] args)
    {
        var (code, output) = Run(args);
        return code == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', args)} exited with {code}");
    }

    private static (int ExitCode, string Output) Run(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var git = Process.Start(psi)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return (git.ExitCode, output);
    }
}
