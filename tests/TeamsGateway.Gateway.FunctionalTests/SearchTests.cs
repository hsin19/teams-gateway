using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;

namespace TeamsGateway.Gateway.FunctionalTests;

/// <summary><c>/v1/messages/search</c> over HTTP: SQLite and Postgres have to find the same things (substring matching and paging by id are both left to the DB).</summary>
public sealed class SearchTests(GatewayAppFixture fx) : IClassFixture<GatewayAppFixture>
{
    private const string Mine = "19:search-mine@thread.v2";
    private const string Other = "19:search-other@thread.v2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Finds_substrings_across_chats_and_pages_with_the_cursor()
    {
        await SeedAsync();
        var client = await fx.CreateApiClientAsync(Ct);

        var first = await SearchAsync(client, "q=%E5%87%BA%E6%AC%BE&limit=2"); // `出款`
        var second = await SearchAsync(client, $"q=%E5%87%BA%E6%AC%BE&limit=2&cursor={first.NextCursor}");

        Assert.Equal(["1792640008003", "1792640008002"], first.Messages.Select(m => m.Id));
        Assert.Equal(["1792640008001"], second.Messages.Select(m => m.Id));
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task Matching_is_literal_and_ignores_case()
    {
        await SeedAsync();
        var client = await fx.CreateApiClientAsync(Ct);

        Assert.Equal(["1792640008003"], (await SearchAsync(client, "q=100%25%20ab_c")).Messages.Select(m => m.Id));
        Assert.Empty((await SearchAsync(client, "q=abxc")).Messages);
        Assert.Equal(["1792640008003"], (await SearchAsync(client, "q=c%3A%5Clogs")).Messages.Select(m => m.Id)); // c:\logs: the backslash is LIKE's escape character
    }

    [Fact]
    public async Task Narrows_by_chat_sender_and_time()
    {
        await SeedAsync();
        var client = await fx.CreateApiClientAsync(Ct);

        Assert.Equal(["1792640008001"], (await SearchAsync(client, $"q=%E5%87%BA%E6%AC%BE&chats={Uri.EscapeDataString(Mine)}&until=2026-12-01T12:00:00Z")).Messages.Select(m => m.Id));
        Assert.Equal(["1792640008003"], (await SearchAsync(client, "q=%E5%87%BA%E6%AC%BE&since=2026-12-02T12:00:00Z")).Messages.Select(m => m.Id));
        Assert.Equal(["1792640008002"], (await SearchAsync(client, "q=%E5%87%BA%E6%AC%BE&sender=Amy")).Messages.Select(m => m.Id));
        Assert.Equal(["1792640008002"], (await SearchAsync(client, "q=%E5%87%BA%E6%AC%BE&sender=aMY")).Messages.Select(m => m.Id));
    }

    [Fact]
    public async Task Limited_key_only_finds_messages_in_its_chats()
    {
        await SeedAsync();
        var created = await fx.CreateAdminClient().PostAsJsonAsync("/admin/api-keys", new { name = "mine", chats = new[] { Mine } }, Ct);
        var client = fx.ApiClient((await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("apiKey").GetString()!);

        Assert.Equal(["1792640008003", "1792640008001"], (await SearchAsync(client, "q=%E5%87%BA%E6%AC%BE")).Messages.Select(m => m.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/v1/messages/search?q=x&chats={Uri.EscapeDataString(Other)}", Ct)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?q=%20")]
    [InlineData("?q=x&cursor=nope")]
    public async Task Rejects_an_empty_query_or_a_bad_cursor(string query)
    {
        var client = await fx.CreateApiClientAsync(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/v1/messages/search" + query, Ct)).StatusCode);
    }

    // Without the guard this is a stack overflow: not a failed request, but the end of the whole gateway (and of this test run)
    [Theory]
    [InlineData(21)]
    [InlineData(1000)]
    public async Task Rejects_too_many_words(int count)
    {
        var client = await fx.CreateApiClientAsync(Ct);

        var response = await client.GetAsync("/v1/messages/search?q=" + string.Join('+', Enumerable.Range(0, count).Select(i => $"w{i}")), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("at most 20", (await response.Content.ReadFromJsonAsync<ApiError>(Ct))!.Error);
    }

    private static async Task<MessagePage> SearchAsync(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<MessagePage>("/v1/messages/search?" + query, Ct))!;

    private async Task SeedAsync()
    {
        await using var scope = fx.Services.CreateAsyncScope();
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatewayDbContext>>().CreateDbContextAsync(Ct))
        {
            if (await db.Conversations.AnyAsync(c => c.Id == Mine, Ct))
                return;
            db.Conversations.AddRange(new[] { Mine, Other }.Select(id => new Conversation { Id = id, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow }));
            await db.SaveChangesAsync(Ct);
        }
        var ingestor = scope.ServiceProvider.GetRequiredService<MessageIngestor>();
        var day = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        MessageDto[] messages =
        [
            new("1792640008001", Mine, "8:bob", "Bob", "RichText/Html", "<p>第一筆出款</p>", 1, day, 1792640008001),
            new("1792640008002", Other, "8:amy", "Amy", "Text", "出款延遲", 1, day.AddDays(1), 1792640008002),
            new("1792640008003", Mine, "8:bob", "Bob", "Text", "出款 100% AB_C C:\\Logs", 2, day.AddDays(2), 1792640008003),
        ];
        foreach (var message in messages)
            await ingestor.UpsertAsync(message, "{}", publish: false, Ct);
    }
}
