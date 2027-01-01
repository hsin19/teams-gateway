using System.Globalization;
using System.Text.RegularExpressions;
using TeamsGateway.Gateway;
using TeamsGateway.SlackRelay;

namespace TeamsGateway.RepoTests;

/// <summary>
/// The defaults of settings in the READMEs, such as "`Gateway:PollSeconds` (default 20)", have to match the code.
/// People who deploy this read them, so they cannot go; instead, changing a default without the document fails here.
/// </summary>
public partial class DocumentedDefaultsTests
{
    // Every documented default has to equal the initial value in the options classes
    [Fact]
    public void Documented_defaults_match_the_options_classes()
    {
        var claims = Claims().ToList();
        var wrong = claims
            .Select(c => (c, actual: Default(c.Key)))
            .Where(x => !Same(x.c.Value, x.actual))
            .Select(x => $"{x.c.Doc}:{x.c.Line}: `{x.c.Key}` is documented as {x.c.Value} but defaults to {x.actual ?? "null"}");

        Assert.True(!wrong.Any(), "Update the README (or the default) so they agree:\n" + string.Join('\n', wrong));
    }

    // If the patterns break, the test above finds nothing and always passes: these at least have to be found
    [Fact]
    public void Documented_defaults_are_found()
    {
        var keys = Claims().Select(c => c.Key).ToHashSet();

        Assert.Superset(new HashSet<string> { "Gateway:PollSeconds", "Gateway:EventRetentionDays", "Gateway:DisplayName", "Relay:Links:RetentionHours", "Relay:Slack:SentEmoji" }, keys);
    }

    private static IEnumerable<(string Doc, int Line, string Key, string Value)> Claims()
    {
        foreach (var doc in Repo.Files.Where(f => f.EndsWith("README.md", StringComparison.Ordinal)))
        {
            var lines = Repo.Read(doc).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                // In a table row with only one setting key, "default X" in the description is its own; elsewhere look for
                // "`key` (default X", "`key`, default X" and "default X …, `key`"
                var row = TableRow().Match(lines[i]);
                if (row.Success && Key().Matches(lines[i]).Select(m => m.Groups[1].Value).Distinct().Count() == 1 && DefaultValue().Match(lines[i]) is { Success: true } inRow)
                {
                    yield return (doc, i + 1, row.Groups[1].Value, Value(inRow));
                    continue;
                }
                foreach (Match m in KeyThenDefault().Matches(lines[i]))
                    yield return (doc, i + 1, m.Groups[1].Value, Value(m));
                foreach (Match m in DefaultThenKey().Matches(lines[i]))
                    yield return (doc, i + 1, m.Groups[1].Value, Value(m));
            }
        }
    }

    private static string Value(Match m) => m.Groups["v"].Value;

    private static object? Default(string key)
    {
        var path = key.Split(':');
        object? node = path[0] switch
        {
            "Gateway" => new GatewayOptions(),
            "Relay" => new RelayOptions(),
            _ => throw new InvalidOperationException(key),
        };
        foreach (var name in path.Skip(1))
            node = (node?.GetType().GetProperty(name) ?? throw new Xunit.Sdk.XunitException($"README documents `{key}`, but there is no such setting")).GetValue(node);
        return node;
    }

    private static bool Same(string documented, object? actual) =>
        string.Equals(documented, Convert.ToString(actual, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"`((?:Gateway|Relay)(?::[A-Za-z]+)+)`")]
    private static partial Regex Key();

    [GeneratedRegex(@"^\|\s*`((?:Gateway|Relay)(?::[A-Za-z]+)+)`\s*\|")]
    private static partial Regex TableRow();

    [GeneratedRegex(@"\bdefault\s+`?(?<v>[^`),;\s]+)")]
    private static partial Regex DefaultValue();

    [GeneratedRegex(@"`((?:Gateway|Relay)(?::[A-Za-z]+)+)`\s*[(,]\s*default\s+`?(?<v>[^`),;\s]+)")]
    private static partial Regex KeyThenDefault();

    [GeneratedRegex(@"\bdefault\s+`?(?<v>[^`),;\s]+)`?[^,;`]*,\s*`((?:Gateway|Relay)(?::[A-Za-z]+)+)`")]
    private static partial Regex DefaultThenKey();
}
