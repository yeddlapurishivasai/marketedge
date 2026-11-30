using System.Text.Json;
using MarketEdge.Api.Services;

namespace MarketEdge.Api.UnitTests.Services;

public class TelegramInboxParseTests
{
    private const long Owner = 1234, Group = -1001234567890;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static InboxMessage? Parse(object message) =>
        TelegramSettingsService.ParseIncoming(JsonSerializer.SerializeToElement(new { update_id = 1, message }), Now, "FixtureBot");

    private static object Topic(string text, int thread = 8) => new {
        from = new { id = Owner, is_bot = false }, date = Now.ToUnixTimeSeconds(), text,
        chat = new { id = Group, type = "supergroup", is_forum = true }, is_topic_message = true, message_thread_id = thread };

    private static object Direct(string text) => new {
        from = new { id = Owner, is_bot = false }, date = Now.ToUnixTimeSeconds(), text, chat = new { id = Owner, type = "private" } };

    [Fact]
    public void PlainTextInTopicIsAQuestionForThatTopic()
    {
        Assert.Equal(new InboxMessage(Owner, Group, 8, "ask", "what is waiting?"), Parse(Topic("  what is waiting?  ")));
    }

    [Fact]
    public void PlainTextOrAskInPrivateChatIsADirectQuestion()
    {
        Assert.Equal(new InboxMessage(Owner, Owner, 0, "ask", "how are my portfolios?"), Parse(Direct("how are my portfolios?")));
        Assert.Equal(new InboxMessage(Owner, Owner, 0, "ask", "status?"), Parse(Direct("/ask@FixtureBot status?")));
    }

    [Theory]
    [InlineData("/paper")]
    [InlineData("/watchlist")]
    [InlineData("/schedule")]
    [InlineData("/ask")]
    [InlineData("/start")]
    [InlineData("   ")]
    public void PrivateChatCannotRunTopicCommands(string text) => Assert.Null(Parse(Direct(text)));

    [Fact]
    public void ExistingCommandsAreUnchanged()
    {
        Assert.Equal(new InboxMessage(Owner, Group, 8, "paper", ""), Parse(Topic("/paper@FixtureBot")));
        Assert.Equal(new InboxMessage(Owner, Group, 8, "ask", "why?"), Parse(Topic("/ask why?")));
        var code = new string('a', 40);
        Assert.Equal(new InboxMessage(Owner, Owner, 0, "link", code), Parse(Direct("/link " + code)));
        Assert.Null(Parse(Topic("/link " + code)));
        Assert.Null(Parse(Topic("/paper@WrongBot")));
        Assert.Null(Parse(Topic("/ask")));
    }

    [Fact]
    public void PlainTextOutsideASavedTopicIsIgnored()
    {
        Assert.Null(Parse(Topic("hello", thread: 1)));
        Assert.Null(Parse(new {
            from = new { id = Owner, is_bot = false }, date = Now.ToUnixTimeSeconds(), text = "hello",
            chat = new { id = Group, type = "supergroup", is_forum = true } }));
        Assert.Null(Parse(new {
            from = new { id = Owner, is_bot = false }, date = Now.ToUnixTimeSeconds(), text = "hello",
            chat = new { id = Group, type = "group" } }));
    }
}
