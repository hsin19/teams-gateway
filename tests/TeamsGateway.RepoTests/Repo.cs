using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TeamsGateway.RepoTests;

/// <summary>The repo's file list and its parsed source code. The list comes from git (new files not added yet included, gitignored ones not), so bin / obj and local secrets are never scanned.</summary>
internal static partial class Repo
{
    public static string Root { get; } = FindRoot();

    /// <summary>Paths from the repo root, separated by <c>/</c>.</summary>
    public static IReadOnlyList<string> Files { get; } =
        [.. Git("ls-files", "--cached", "--others", "--exclude-standard", "-z")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(f => File.Exists(Path.Combine(Root, f)))
            .Order(StringComparer.Ordinal)];

    /// <summary>Code that is deployed or orchestrates (services, shared packages, AppHost), without the migrations EF generates.</summary>
    public static IReadOnlyList<SyntaxTree> ProductionSources { get; } =
        Parse(f => f.StartsWith("services/") || f.StartsWith("packages/") || f.StartsWith("tools/"));

    public static IReadOnlyList<SyntaxTree> TestSources { get; } = Parse(f => f.StartsWith("tests/"));

    public static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    public static string Where(SyntaxNodeOrToken at)
    {
        var span = at.GetLocation()!.GetLineSpan();
        return $"{span.Path}:{span.StartLinePosition.Line + 1}";
    }

    /// <summary>Chinese, Japanese and Korean text (full-width punctuation included).</summary>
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
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var git = Process.Start(psi)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', args)} exited with {git.ExitCode}");
    }
}
