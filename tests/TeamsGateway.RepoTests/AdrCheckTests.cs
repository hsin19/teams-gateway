using System.Diagnostics;

namespace TeamsGateway.RepoTests;

/// <summary>
/// <c>tools/check-adr-append-only.sh</c>: without its parentheses, an existing ADR may only gain text, and layout doesn't count.
/// Really runs it in a temporary git repo.
/// </summary>
public sealed class AdrCheckTests : IDisposable
{
    private const string Adr = "docs/adr/0001-example.md";

    private const string Table = """
        | 需求 | 選擇 |
        |---|---|
        | DB | SQLite（開發用，正式環境後來改成 Postgres） |
        """;

    // An old ADR that was never formatted: the table isn't aligned, and emphasis uses underscores
    private const string Original = $"""
        # ADR 0001：Example

        ## 決定

        - 用 SQLite（之後可換），工具叫 `list_chats`。
        - 寫法照 _慣例_。

        {Table}

        """;

    private readonly string _repo = Directory.CreateTempSubdirectory("adr-check-").FullName;
    private readonly string _base;

    public AdrCheckTests()
    {
        Git("init", "-q");
        Write(Adr, Original);
        _base = Commit("docs: add ADR 0001");
    }

    [Fact]
    public void Appending_text_passes()
    {
        Write(Adr, Original + "\n後來補的一段。\n");
        Commit("docs: amend ADR 0001");

        Assert.Equal(0, Check(_base).Exit);
    }

    [Fact]
    public void Edits_inside_parentheses_pass()
    {
        Write(Adr, Original.Replace("（之後可換）", "（後來換了，見 ADR 0002）").Replace("`list_chats`", "`list_chats`(read only)"));
        Commit("docs: amend ADR 0001");

        Assert.Equal(0, Check(_base).Exit);
    }

    // task fix reformats everything: tables are aligned and emphasis uses another mark
    [Fact]
    public void Reformatting_passes()
    {
        Write(Adr, Original.Replace("_慣例_", "*慣例*").Replace(Table, """
            | 需求 | 選擇                                        |
            | ---- | ------------------------------------------- |
            | DB   | SQLite（開發用，正式環境後來改成 Postgres） |
            """));
        Commit("style: format docs");

        Assert.Equal(0, Check(_base).Exit);
    }

    // Shorter text in parentheses makes the table's columns narrower: fewer spaces don't count as deleted text
    [Fact]
    public void Shortening_a_note_that_set_a_column_width_passes()
    {
        Write(Adr, Original.Replace(Table, """
            | 需求 | 選擇                                        |
            | ---- | ------------------------------------------- |
            | DB   | SQLite（開發用，正式環境後來改成 Postgres） |
            """));
        var formatted = Commit("style: format docs");
        Write(Adr, Original.Replace(Table, """
            | 需求 | 選擇             |
            | ---- | ---------------- |
            | DB   | SQLite（開發用） |
            """));
        Commit("docs: shorten note");

        Assert.Equal(0, Check(formatted).Exit);
    }

    [Theory]
    [InlineData("用 SQLite（之後可換）", "用 Postgres（之後可換）")]
    [InlineData("`list_chats`", "`list*chats`")]
    public void Rewording_fails(string before, string after)
    {
        Write(Adr, Original.Replace(before, after));
        Commit("docs: reword ADR 0001");

        var (exit, error) = Check(_base);

        Assert.Equal(1, exit);
        Assert.Contains(Adr, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deleting_or_renaming_an_adr_fails(bool rename)
    {
        if (rename)
            Git("mv", Adr, "docs/adr/0001-renamed.md");
        else
            Git("rm", "-q", Adr);
        Commit("docs: drop ADR 0001");

        Assert.Equal(1, Check(_base).Exit);
    }

    // An ADR added after the merge base is still being written and may change
    [Fact]
    public void Adrs_added_in_the_same_change_can_be_rewritten()
    {
        Write("docs/adr/0002-new.md", "# ADR 0002：New\n\n初稿。\n");
        Commit("docs: add ADR 0002");
        Write("docs/adr/0002-new.md", "# ADR 0002：New\n\n重寫過的版本。\n");
        Commit("docs: rewrite ADR 0002");

        Assert.Equal(0, Check(_base).Exit);
    }

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private string Commit(string message)
    {
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", message);
        return Git("rev-parse", "HEAD");
    }

    private (int Exit, string Error) Check(string since)
    {
        var psi = new ProcessStartInfo(Path.Combine(Repo.Root, "tools/check-adr-append-only.sh"))
        {
            WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add($"{since}..HEAD");
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode is 0 or 1, $"check-adr-append-only.sh exited with {p.ExitCode}: {error}");
        return (p.ExitCode, error);
    }

    private string Git(params string[] args) => Run("git", args);

    private string Run(string tool, params string[] args)
    {
        var psi = new ProcessStartInfo(tool) { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"{tool} {string.Join(' ', args)} exited with {p.ExitCode}: {error}");
        return output.Trim();
    }
}
