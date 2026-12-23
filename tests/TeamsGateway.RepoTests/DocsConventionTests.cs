using System.Text.RegularExpressions;

namespace TeamsGateway.RepoTests;

/// <summary>文件、ADR、workflow 與腳本的規則。</summary>
public partial class DocsConventionTests
{
    // ADR 照號碼排、不跳號，根 README 的清單要列到每一份
    [Fact]
    public void Adrs_are_numbered_in_sequence_and_listed_in_the_readme()
    {
        var adrs = Repo.Files.Where(f => f.StartsWith("docs/adr/", StringComparison.Ordinal)).Select(Path.GetFileName).ToList();
        if (adrs.Count == 0)
            return;

        var misnamed = adrs.Where(f => !AdrName().IsMatch(f!)).ToList();
        Assert.True(misnamed.Count == 0, "ADR files are named docs/adr/NNNN-<slug>.md (lowercase, hyphens): " + string.Join(", ", misnamed));

        var numbers = adrs.Select(f => int.Parse(f![..4])).Order().ToList();
        Assert.Equal(Enumerable.Range(1, numbers.Count), numbers);

        var readme = Repo.Read("README.md");
        var unlisted = numbers.Select(n => $"{n:D4}").Where(n => !readme.Contains(n, StringComparison.Ordinal)).ToList();
        Assert.True(unlisted.Count == 0, "Add these ADRs to the list in the root README.md (\"0001 選型、…\"): " + string.Join(", ", unlisted));
    }

    [Fact]
    public void Paths_in_docs_exist()
    {
        var broken = new List<string>();
        foreach (var doc in Repo.Files.Where(f => f.EndsWith(".md", StringComparison.Ordinal)))
        {
            var dir = Path.GetDirectoryName(doc)!;
            // ADR 記的是當時的檔案，之後刪掉了原文也不能改（check-adr-append-only.sh）；連結還是要點得開
            var isAdr = doc.StartsWith("docs/adr/", StringComparison.Ordinal);
            var lines = Repo.Read(doc).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match m in CodeSpan().Matches(lines[i]))
                {
                    var path = m.Groups[1].Value.TrimEnd('/');
                    if (!isAdr && RepoPath().IsMatch(path) && !Resolves(path))
                        broken.Add($"{doc}:{i + 1}: `{m.Groups[1].Value}`");
                }
                foreach (Match m in LinkTarget().Matches(lines[i]))
                {
                    var target = m.Groups[1].Value;
                    if (target.Contains("://") || target.StartsWith("mailto:", StringComparison.Ordinal))
                        continue;
                    var path = Path.GetRelativePath(Repo.Root, Path.GetFullPath(Path.Combine(Repo.Root, dir, target))).Replace('\\', '/');
                    if (!Resolves(path))
                        broken.Add($"{doc}:{i + 1}: ({target})");
                }
            }
        }

        Assert.True(broken.Count == 0, "These paths in docs do not exist; update the doc with the file it now refers to:\n" + string.Join('\n', broken));
    }

    [Fact]
    public void Workflows_and_scripts_print_english()
    {
        var offenders = Repo.Files
            .Where(f => f.EndsWith(".sh", StringComparison.Ordinal) || f == "Taskfile.yml"
                || (f.StartsWith(".github/", StringComparison.Ordinal) && f.EndsWith(".yml", StringComparison.Ordinal)))
            .SelectMany(f => Repo.Read(f).Split('\n').Select((line, i) => (f, i, line)))
            .Where(x => Repo.Cjk().IsMatch(CommentStart().Split(x.line, 2)[0]))
            .Select(x => $"{x.f}:{x.i + 1}: {x.line.Trim()}");

        Assert.True(!offenders.Any(), "Workflow names, step output and script messages are English; keep Chinese in # comments:\n" + string.Join('\n', offenders));
    }

    // docs/adr/0005 這種簡寫指的是那份 ADR；gitignored 的路徑（本機 / 部署端的設定檔）不在 repo 裡是正常的
    private static bool Resolves(string path) =>
        File.Exists(Path.Combine(Repo.Root, path))
        || Directory.Exists(Path.Combine(Repo.Root, path))
        || (AdrShorthand().IsMatch(path) && Repo.Files.Any(f => f.StartsWith(path + "-", StringComparison.Ordinal)))
        || Repo.IsIgnored(path)
        || Repo.IsIgnored(path + "/"); // 只忽略資料夾的規則（spike/.local/）在乾淨的 checkout 裡要帶斜線才比對得到

    [GeneratedRegex(@"^\d{4}-[a-z0-9]+(-[a-z0-9]+)*\.md$")]
    private static partial Regex AdrName();

    [GeneratedRegex(@"^docs/adr/\d{4}$")]
    private static partial Regex AdrShorthand();

    [GeneratedRegex(@"`([^`\s]+)`")]
    private static partial Regex CodeSpan();

    // 以 repo 頂層資料夾開頭、沒有萬用字元或佔位符的才當成路徑
    [GeneratedRegex(@"^(services|packages|tests|tools|docs|clients|spike|\.github)/[^*<>…:]*$")]
    private static partial Regex RepoPath();

    [GeneratedRegex(@"\]\(([^)\s#]+)")]
    private static partial Regex LinkTarget();

    // 整行註解，或空白後面接 # 的行尾註解
    [GeneratedRegex(@"(?:^|\s)#")]
    private static partial Regex CommentStart();
}
