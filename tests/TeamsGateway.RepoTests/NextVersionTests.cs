using System.Diagnostics;

namespace TeamsGateway.RepoTests;

/// <summary><c>tools/next-version.sh</c>: a fix is released at once, anything else 7 days after the last release. Really runs it in a temporary git repo that starts from v1.3.0, released today.</summary>
public sealed class NextVersionTests : IDisposable
{
    private const string Dependabot = "49699333+dependabot[bot]@users.noreply.github.com";

    // A fixed current time, so a run can't happen to cross UTC midnight and be a day off
    private static readonly DateTimeOffset Now = new(2026, 1, 31, 16, 17, 0, TimeSpan.Zero);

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

    // The commits are all from just now, so this also checks that the tag's time counts, not the commits'
    [Theory]
    [InlineData("chore: b", 6, "")]
    [InlineData("chore: b", 7, "1.3.2")]
    [InlineData("chore: b", 30, "1.3.2")]
    [InlineData("feat: b", 6, "")]
    [InlineData("feat: b", 7, "1.4.0")]
    public void Other_changes_wait_until_the_last_release_is_a_week_old(string subject, int daysAgo, string expected)
    {
        Commit("fix: a");
        Release("v1.3.1", daysAgo);
        Commit(subject);

        Assert.Equal((0, expected), Next());
    }

    // Dates are compared: a schedule that runs a few minutes early doesn't wait another day
    [Fact]
    public void Waiting_counts_calendar_days_in_utc()
    {
        Commit("fix: a");
        Release("v1.3.1", Now.AddDays(-7).AddHours(5));
        Commit("chore: b");

        Assert.Equal((0, "1.3.2"), Next());
    }

    // A lightweight tag has no time of its own, so its commit's is used
    [Fact]
    public void Lightweight_tags_count_from_their_commit()
    {
        CommitAt(Now.AddDays(-7), "fix: a");
        Git("tag", "v1.3.1");
        Commit("chore: b");

        Assert.Equal((0, "1.3.2"), Next());
    }

    [Fact]
    public void Nothing_is_released_without_new_commits() => Assert.Equal((0, ""), Next("--all"));

    // The night a fix is released, all of main goes out, with any feat in it, and the version has to show that
    [Fact]
    public void A_fix_takes_waiting_features_along_as_a_minor()
    {
        Commit("feat: a");
        Commit("fix: b");
        Commit("docs: c");

        Assert.Equal((0, "1.4.0"), Next());
    }

    // Security updates that matched nothing configured in dependabot.yml have no prefix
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

    // The merge commit itself doesn't count, only the commits in it
    [Theory]
    [InlineData("docs: a", "")]
    [InlineData("fix: a", "1.3.1")]
    public void Merges_count_as_the_commits_they_bring_in(string subject, string expected)
    {
        Git("checkout", "-q", "-b", "topic");
        Commit(subject);
        Git("checkout", "-q", "-");
        Git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false",
            "merge", "-q", "--no-ff", "-m", "Merge branch 'topic'", "topic");

        Assert.Equal((0, expected), Next());
    }

    // A squash commit's subject is the PR's title, and the original commits are in the body
    [Theory]
    [InlineData("feat: a (#1)", "* fix(gateway): b\n\nwhy\n\n* feat: c", "1.4.0", "1.4.0")]
    [InlineData("test: a (#1)", "* test: b\n\n* chore: c", "", "1.3.1")]
    [InlineData("test: a (#1)", "* test: b\n\n* docs: c", "", "")]
    [InlineData("docs: a", "* plain list item\n- fix: b", "", "")]
    public void Squash_merges_count_as_the_commits_they_bring_in(string title, string body, string now, string all)
    {
        Commit(title, body);

        Assert.Equal((0, now), Next());
        Assert.Equal((0, all), Next("--all"));
    }

    [Theory]
    [InlineData("feat!: a", "")]
    [InlineData("feat: a (#1)", "* test: b\n\n* feat(gateway)!: c")]
    [InlineData("fix(gateway)!: a", "")]
    [InlineData("fix: a", "BREAKING CHANGE: b")]
    [InlineData("fix: a", "why\n\nBREAKING-CHANGE: b")]
    public void Breaking_changes_are_left_to_a_human(string subject, string body)
    {
        Commit(subject, body);

        Assert.Equal((1, ""), Next());
        Assert.Equal((1, ""), Next("--all"));
    }

    // An empty author email must not shift the fields
    [Fact]
    public void Commits_without_an_author_email_are_still_read()
    {
        Git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "--author=t <>", "-m", "feat!: a");

        Assert.Equal((1, ""), Next());
    }

    [Fact]
    public void A_version_taken_on_another_branch_fails()
    {
        Git("checkout", "-q", "-b", "other");
        Commit("fix: a");
        Release("v1.3.1", Now);
        Git("checkout", "-q", "-");
        Commit("fix: b");

        Assert.Equal((1, ""), Next());
    }

    [Theory]
    [InlineData("v2")]
    [InlineData("v1.08.0")]
    public void Malformed_version_tags_fail(string tag)
    {
        Commit("fix: a");
        Release(tag, Now);
        Commit("fix: b");

        Assert.Equal((1, ""), Next());
    }

    [Fact]
    public void A_repository_without_version_tags_fails()
    {
        Git("tag", "-d", "v1.3.0");

        Assert.Equal((1, ""), Next());
    }

    [Theory]
    [InlineData("--foo")]
    [InlineData("--all", "foo")]
    public void Unknown_arguments_fail(params string[] args) => Assert.Equal((2, ""), Next(args));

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

    private void CommitAt(DateTimeOffset at, string subject) =>
        Assert.Equal(0, Run("env", $"GIT_COMMITTER_DATE={at.ToUnixTimeSeconds()} +0000",
            "git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", subject).Exit);

    private void Release(string tag, int daysAgo) => Release(tag, Now.AddDays(-daysAgo));

    private void Release(string tag, DateTimeOffset at) =>
        Assert.Equal(0, Run("env",
            $"GIT_COMMITTER_DATE={at.ToUnixTimeSeconds()} +0000",
            "git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "tag.gpgsign=false",
            "tag", "-a", tag, "-m", tag).Exit);

    private (int Exit, string Version) Next(params string[] args) =>
        Run(Path.Combine(Repo.Root, "tools/next-version.sh"), args);

    private void Git(params string[] args) => Assert.Equal(0, Run("git", args).Exit);

    private (int Exit, string Output) Run(string tool, params string[] args)
    {
        var psi = new ProcessStartInfo(tool) { WorkingDirectory = _repo, RedirectStandardOutput = true };
        psi.Environment["NEXT_VERSION_NOW"] = Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output.Trim());
    }
}
