using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsGateway.Contracts;
using TeamsGateway.Gateway.Data;
using TeamsGateway.Gateway.Events;
using TeamsGateway.Gateway.Flows;
using TeamsGateway.Gateway.Mcp;
using TeamsGateway.Gateway.Teams;

namespace TeamsGateway.Gateway.UnitTests;

public sealed class MessageSearchTests : IDisposable
{
    private const string Conv = "19:a@thread.v2";

    private readonly TestDb _db = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("ＡＢＣ１２３！", "abc123!")] // full width
    [InlineData("  Hello\r\n\u3000World ", "hello world")]
    [InlineData("出款", "出款")]
    public void Text_is_folded_the_same_way_for_storing_and_searching(string text, string expected) =>
        Assert.Equal(expected, SearchText.Normalize(text));

    [Fact]
    public async Task Html_is_searched_as_the_reader_sees_it()
    {
        await StoreAsync(Message("1792640000001", "<p>訂單 <b>AB</b>-12 &amp; 出款</p>"));

        Assert.Single(await SearchAsync("ab-12 & 出款"));
        Assert.Empty(await SearchAsync("amp"));
        Assert.Empty(await SearchAsync("<b>"));
    }

    // Every reply carries the sentence it quotes: if that counted, a search for a sentence would find all the replies to it
    [Fact]
    public async Task Quoted_text_does_not_match()
    {
        await StoreAsync(Message("1792640000001", """<blockquote itemtype="http://schema.skype.com/Reply"><p itemprop="preview">明天爬山</p></blockquote><p>收到</p>"""));

        Assert.Empty(await SearchAsync("爬山"));
        Assert.Single(await SearchAsync("收到"));
    }

    [Fact]
    public async Task Attachment_names_match()
    {
        const string raw = """{"properties":{"files":"[{\"fileName\":\"滷肉飯食譜.pdf\",\"fileType\":\"pdf\"}]"}}""";
        await StoreAsync(Message("1792640000001", "") with { Attachments = ChatsvcClient.ParseAttachments(raw) }, raw);

        Assert.Single(await SearchAsync("食譜.PDF"));
    }

    [Fact]
    public async Task Every_word_must_appear()
    {
        await StoreAsync(Message("1792640000001", "出款 卡住了"));
        await StoreAsync(Message("1792640000002", "出款 正常"));

        Assert.Equal(["1792640000001"], await SearchAsync("卡住 出款"));
    }

    // % and _ are LIKE's wildcards: search for them literally
    [Fact]
    public async Task Like_wildcards_are_literal()
    {
        await StoreAsync(Message("1792640000001", "折扣 50%"));
        await StoreAsync(Message("1792640000002", "折扣 500"));

        Assert.Equal(["1792640000001"], await SearchAsync("50%"));
        Assert.Empty(await SearchAsync("折_"));
    }

    [Fact]
    public async Task Edits_are_searchable_and_deleted_messages_are_not()
    {
        await StoreAsync(Message("1792640000001", "舊內容"));
        await StoreAsync(Message("1792640000001", "新內容") with { Version = 1792640000009, Edited = true });
        Assert.Empty(await SearchAsync("舊內容"));
        Assert.Single(await SearchAsync("新內容"));

        await StoreAsync(Message("1792640000001", "新內容") with { Version = 1792640000010, Deleted = true });
        Assert.Empty(await SearchAsync("新內容"));
    }

    [Fact]
    public async Task Pages_from_newest_to_oldest()
    {
        for (var i = 1; i <= 5; i++)
            await StoreAsync(Message($"179264000000{i}", $"hi {i}"));

        var (first, more) = await MessageSearch.FindAsync(_db, new MessageQuery(["hi"], 2), Ct);
        var (rest, end) = await MessageSearch.FindAsync(_db, new MessageQuery(["hi"], 3, Before: first[^1].Id), Ct);

        Assert.Equal(["1792640000005", "1792640000004"], first.Select(m => m.Id));
        Assert.True(more);
        Assert.Equal(["1792640000003", "1792640000002", "1792640000001"], rest.Select(m => m.Id));
        Assert.False(end);
    }

    // Too many terms make EF overflow the stack, and the whole process ends: stop it before the query is built
    [Fact]
    public async Task Too_many_words_are_refused_before_building_the_query()
    {
        var most = Enumerable.Range(0, MessageSearch.MaxTerms).Select(i => $"w{i}").ToList();

        Assert.Empty((await MessageSearch.FindAsync(_db, new MessageQuery(most, 1), Ct)).Messages);
        await Assert.ThrowsAsync<ArgumentException>(() => MessageSearch.FindAsync(_db, new MessageQuery([.. most, "more"], 1), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => MessageSearch.FindAsync(_db, new MessageQuery([], 1), Ct));
    }

    // An empty list means "none in reach", not "unlimited"
    [Fact]
    public async Task No_allowed_chats_finds_nothing()
    {
        await StoreAsync(Message("1792640000001", "hi"));

        Assert.Empty((await MessageSearch.FindAsync(_db, new MessageQuery(["hi"], 9, Chats: []), Ct)).Messages);
    }

    [Theory]
    [InlineData("bob lee")]
    [InlineData("LEE")]
    [InlineData("Émile")] // SQLite's lower() ignores letters outside English: at least what is typed exactly has to be found
    public async Task Sender_ignores_case(string sender)
    {
        await StoreAsync(Message("1792640000001", "hi") with { FromName = "Bob Lee Émile" });

        Assert.Single((await MessageSearch.FindAsync(_db, new MessageQuery(["hi"], 9, Sender: sender), Ct)).Messages);
    }

    [Fact]
    public async Task Filters_by_chat_sender_and_time()
    {
        var at = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await StoreAsync(Message("1792640000001", "hi") with { Time = at, FromName = "王小明" });
        await StoreAsync(Message("1792640000002", "hi", "19:b@thread.v2") with { Time = at.AddDays(1), From = "8:amy" });

        async Task<IEnumerable<string>> Find(MessageQuery query) => (await MessageSearch.FindAsync(_db, query, Ct)).Messages.Select(m => m.Id);

        Assert.Equal(["1792640000001"], await Find(new MessageQuery(["hi"], 9, Chats: [Conv])));
        Assert.Equal(["1792640000001"], await Find(new MessageQuery(["hi"], 9, Sender: "小明")));
        Assert.Equal(["1792640000002"], await Find(new MessageQuery(["hi"], 9, Sender: "8:amy")));
        Assert.Equal(["1792640000002"], await Find(new MessageQuery(["hi"], 9, Since: at.AddHours(1))));
        Assert.Equal(["1792640000001"], await Find(new MessageQuery(["hi"], 9, Until: at.AddDays(1))));
    }

    // Messages stored before this column was added can only be found once it is filled in after startup
    [Fact]
    public async Task Messages_stored_before_search_existed_are_filled_in()
    {
        await StoreAsync(Message("1792640000001", "<p>old 訊息</p>"));
        await StoreAsync(Message("1792640000002", ""));
        await using (var db = _db.CreateDbContext())
            await db.MessageEvents.ExecuteUpdateAsync(s => s.SetProperty(m => m.SearchText, (string?)null), Ct);
        Assert.Empty(await SearchAsync("訊息"));
        var service = new SearchTextBackfillService(_db, NullLogger<SearchTextBackfillService>.Instance);

        Assert.Equal(2, await service.FillAsync(Ct));

        Assert.Single(await SearchAsync("訊息"));
        Assert.Equal(0, await service.FillAsync(Ct)); // one without text counts as filled too, so it isn't redone at every startup
    }

    [Fact]
    public async Task Filling_in_covers_every_batch()
    {
        for (var i = 1; i <= 5; i++)
            await StoreAsync(Message($"179264000000{i}", "hi"));
        await using (var db = _db.CreateDbContext())
            await db.MessageEvents.Where(m => m.Id != "1792640000003").ExecuteUpdateAsync(s => s.SetProperty(m => m.SearchText, (string?)null), Ct);

        Assert.Equal(4, await new SearchTextBackfillService(_db, NullLogger<SearchTextBackfillService>.Instance).FillAsync(Ct, batch: 2));

        Assert.Equal(5, (await SearchAsync("hi")).Count);
    }

    [Fact]
    public void Results_show_chat_sender_id_and_an_excerpt_around_the_match()
    {
        var message = Message("1792640000001", new string('前', 500) + "關鍵\n字" + new string('後', 500)) with { Time = new DateTimeOffset(2026, 12, 1, 1, 2, 3, TimeSpan.Zero) };

        var lines = McpText.SearchResults([("家族", message), (null, message with { Content = "short" })], more: true, ["關鍵"], TimeZoneInfo.Utc).Split('\n');

        Assert.StartsWith("2026-12-01 01:02:03 [家族] Bob #1792640000001: …前", lines[1]);
        Assert.Contains("關鍵 字", lines[1]);
        Assert.True(lines[1].Length < 400);
        Assert.Equal($"2026-12-01 01:02:03 [{Conv}] Bob #1792640000001: short", lines[2]);
        Assert.Equal("# more: before=1792640000001", lines[3]);
    }

    private static MessageDto Message(string id, string content, string chat = Conv) =>
        new(id, chat, "8:bob", "Bob", "RichText/Html", content, 1, DateTimeOffset.UtcNow, long.Parse(id, System.Globalization.CultureInfo.InvariantCulture));

    private async Task StoreAsync(MessageDto message, string raw = "{}")
    {
        await using (var db = _db.CreateDbContext())
            if (!await db.Conversations.AnyAsync(c => c.Id == message.ConversationId, Ct))
            {
                db.Conversations.Add(new Conversation { Id = message.ConversationId, Subscribed = true, UpdatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }
        await new MessageIngestor(_db, new GatewayEventBus()).UpsertAsync(message, raw, publish: false, Ct);
    }

    private async Task<IReadOnlyList<string>> SearchAsync(string query) =>
        (await MessageSearch.FindAsync(_db, new MessageQuery(SearchText.Terms(query), 50), Ct)).Messages.Select(m => m.Id).ToList();

    public void Dispose() => _db.Dispose();
}
