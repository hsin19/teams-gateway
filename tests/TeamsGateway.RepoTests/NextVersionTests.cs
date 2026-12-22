using System.Diagnostics;

namespace TeamsGateway.RepoTests;

/// <summary><c>tools/next-version.sh</c>：fix 馬上發、其他等離上次發版滿 7 天。在暫存的 git repo 裡實際跑一遍，起點是今天發的 v1.3.0。</summary>
public sealed class NextVersionTests : IDisposable
{
    private const string Dependabot = "49699333+dependabot[bot]@users.noreply.github.com";

    private readonly string _repo = Directory.CreateTempSubdirectory("next-version-").FullName;

    public NextVersionTests()
    {
        Git("init", "-q");
        Commit("feat: first release");
        Release("v1.3.0", daysAgo: 0);
    }

    [Theory]
    [InlineData("fix: a", "1.3.1", "1.3.1")]
    [InlineData("fix(gateway): a", "1.3.1", "1.3.1")]
    [InlineData("chore: a", "", "1.3.1")]
    [InlineData("refactor(gateway): a", "", "1.3.1")]
    [InlineData("feat: a", "", "1.4.0")]
    [InlineData("docs: a", "", "")]
    [InlineData("test: a", "", "")]
    [InlineData("ci: a", "", "")]
    [InlineData("style: a", "", "")]
    public void Only_fixes_are_released_right_away(string subject, string now, string all)
    {
        Commit(subject);

        Assert.Equal((0, now), Next());
        Assert.Equal((0, all), Next("--all"));
    }

    // commit 都是剛剛的，所以也驗到算的是 tag 的時間、不是 commit 的
    [Theory]
    [InlineData(6, "")]
    [InlineData(7, "1.3.2")]
    [InlineData(30, "1.3.2")]
    public void Other_changes_wait_until_the_last_release_is_a_week_old(int daysAgo, string expected)
    {
        Commit("fix: a");
        Release("v1.3.1", daysAgo);
        Commit("chore: b");

        Assert.Equal((0, expected), Next());
    }

    [Fact]
    public void Nothing_is_released_without_new_commits() => Assert.Equal((0, ""), Next("--all"));

    // fix 那晚發的是整個 main，裡面的 feat 也一起出去，版本要反映它
    [Fact]
    public void A_fix_takes_waiting_features_along_as_a_minor()
    {
        Commit("feat: a");
        Commit("fix: b");
        Commit("docs: c");

        Assert.Equal((0, "1.4.0"), Next());
    }

    // 沒對到 dependabot.yml 設定的安全性更新沒有前綴
    [Fact]
    public void Unprefixed_dependabot_updates_count_as_fixes()
    {
        Commit("Bump YamlDotNet from 18.1.0 to 18.1.2 (#40)", email: Dependabot);

        Assert.Equal((0, "1.3.1"), Next());
    }

    [Fact]
    public void Regular_dependabot_updates_wait()
    {
        Commit("chore: Bump the non-major group with 10 updates (#39)", email: Dependabot);

        Assert.Equal((0, ""), Next());
        Assert.Equal((0, "1.3.1"), Next("--all"));
    }

    [Theory]
    [InlineData("feat!: a", "")]
    [InlineData("fix(gateway)!: a", "")]
    [InlineData("fix: a", "BREAKING CHANGE: b")]
    public void Breaking_changes_are_left_to_a_human(string subject, string body)
    {
        Commit(subject, body);

        Assert.Equal((1, ""), Next());
    }

    [Fact]
    public void Pre_release_tags_are_not_the_previous_version()
    {
        Commit("fix: a");
        Git("tag", "v1.4.0-rc.1");

        Assert.Equal((0, "1.3.1"), Next());
    }

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private void Commit(string subject, string body = "", string email = "t@example.invalid") =>
        Git("-c", "user.name=t", "-c", $"user.email={email}", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", subject, "-m", body);

    private void Release(string tag, int daysAgo) =>
        Assert.Equal(0, Run("env",
            $"GIT_COMMITTER_DATE={DateTimeOffset.UtcNow.AddDays(-daysAgo).ToUnixTimeSeconds()} +0000",
            "git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "tag.gpgsign=false",
            "tag", "-a", tag, "-m", tag).Exit);

    private (int Exit, string Version) Next(params string[] args) =>
        Run(Path.Combine(Repo.Root, "tools/next-version.sh"), args);

    private void Git(params string[] args) => Assert.Equal(0, Run("git", args).Exit);

    private (int Exit, string Output) Run(string tool, params string[] args)
    {
        var psi = new ProcessStartInfo(tool) { WorkingDirectory = _repo, RedirectStandardOutput = true };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Trim());
    }
}
