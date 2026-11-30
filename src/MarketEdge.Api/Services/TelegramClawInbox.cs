using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketEdge.Api.Models;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry;

namespace MarketEdge.Api.Services;

public sealed record ClawInboxRequest(Guid ListenerId);
public sealed record ClawInboxReply(Guid Receipt, string Text);
public sealed record ClawTelegramCommand(Guid Receipt, Guid PortfolioId, string Market, string Action, string Question);
internal sealed record InboxMessage(long Sender, long Chat, int Topic, string Verb, string Argument);

public sealed partial class TelegramSettingsService
{
    private const string DirectRoute="dm";
    internal const string DirectAsk="ask_private";
    private static readonly HttpClient InboxHttp = new(new SocketsHttpHandler {
        AllowAutoRedirect=false, UseProxy=false, UseCookies=false, ActivityHeadersPropagator=null
    }) { Timeout=TimeSpan.FromSeconds(9), MaxResponseContentBufferSize=256_000 };

    private static async Task<JsonElement> BotRead(string token, string method, object parameters, CancellationToken ct)
    {
        using var suppressed = SuppressInstrumentationScope.Begin();
        try {
            using var response = await InboxHttp.PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}",parameters,ct);
            if (!response.IsSuccessStatusCode) throw new PortfolioError(502, "Telegram inbox unavailable; check for a webhook or another listener.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (doc.RootElement.GetProperty("ok").ValueKind != JsonValueKind.True) throw new PortfolioError(502,"Telegram did not confirm the read.");
            return doc.RootElement.GetProperty("result").Clone();
        } catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException or TaskCanceledException) {
            throw new PortfolioError(502,"Telegram inbox response unavailable.");
        }
    }

    internal static InboxMessage? ParseIncoming(JsonElement update, DateTimeOffset now, string username)
    {
        static JsonElement Field(JsonElement v, string name) =>
            v.ValueKind == JsonValueKind.Object && v.TryGetProperty(name,out var field) ? field : default;
        static long Num(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) ? n : 0;
        static string? Str(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var m=Field(update,"message"); var chat=Field(m,"chat"); var from=Field(m,"from");
        long sender=Num(Field(from,"id")), group=Num(Field(chat,"id")), topic=Num(Field(m,"message_thread_id"));
        var text=Str(Field(m,"text")); var age=now.ToUnixTimeSeconds()-Num(Field(m,"date"));
        if (sender<=0 || Field(from,"is_bot").ValueKind!=JsonValueKind.False || age is < -15 or > 300 ||
            text is not {Length: > 0 and <= 2000} || new[]{"forward_origin","forward_date","forward_from","sender_chat","via_bot","external_reply","is_automatic_forward"}
                .Any(k=>Field(m,k).ValueKind!=JsonValueKind.Undefined)) return null;
        var trimmed=text.Trim(); var type=Str(Field(chat,"type"));
        var direct=type=="private" && group==sender && topic==0;
        var forumTopic=type=="supergroup" && Field(chat,"is_forum").ValueKind==JsonValueKind.True &&
            Field(m,"is_topic_message").ValueKind==JsonValueKind.True && group<0 && topic is >1 and <=int.MaxValue;
        if(trimmed.Length==0) return null;
        // Plain text is a read-only question, either directly to the bot or in a saved forum topic.
        if(!trimmed.StartsWith('/'))
            return direct ? new(sender,group,0,"ask",trimmed) : forumTopic ? new(sender,group,(int)topic,"ask",trimmed) : null;
        var match=Regex.Match(trimmed,@"^/(link|ask|watchlist|paper|schedule)(?:@([A-Za-z0-9_]+))?(?:\s+([\s\S]+))?$", RegexOptions.CultureInvariant);
        if(!match.Success || match.Groups[2].Success && !string.Equals(match.Groups[2].Value,username,StringComparison.OrdinalIgnoreCase)) return null;
        var verb=match.Groups[1].Value; var arg=match.Groups[3].Value.Trim();
        if(verb=="link") return direct && arg.Length==40 && arg.All(char.IsAsciiHexDigit) ? new(sender,group,0,verb,arg) : null;
        // A direct chat has no topic, so it cannot select a portfolio for a run.
        if(direct) return verb=="ask" && arg.Length>0 ? new(sender,group,0,verb,arg) : null;
        if(!forumTopic || (verb=="ask" ? arg.Length==0 : arg.Length!=0)) return null;
        return new(sender,group,(int)topic,verb,arg);
    }

    private async Task<(PaperPortfolio Book, PortfolioActor Owner)> InboxBook(PortfolioActor caller, Guid id, IConfiguration cfg, CancellationToken ct)
    {
        var book=await db.Set<PaperPortfolio>().AsNoTracking().SingleOrDefaultAsync(p=>p.Id==id && p.TenantId==caller.TenantId,ct);
        if(book==null || AzureSwingBinding.For(cfg,book)?.ChatPlanner!=caller.PrincipalId) throw Missing();
        return (book,new(book.TenantId,book.OwnerId));
    }

    public Task<object> ReadClawInboxAsync(PortfolioActor caller, Guid indiaId, ClawInboxRequest request, IConfiguration cfg, CancellationToken ct) =>
        ReadClawInboxAsync(caller,indiaId,request,cfg,BotRead,ct);

    internal async Task<object> ReadClawInboxAsync(PortfolioActor caller, Guid indiaId, ClawInboxRequest request, IConfiguration cfg,
        Func<string,string,object,CancellationToken,Task<JsonElement>> read, CancellationToken ct)
    {
        var (anchor,owner)=await InboxBook(caller,indiaId,cfg,ct);
        if(anchor.Market!="india" || request.ListenerId==Guid.Empty) throw Missing();
        long offset; int version; string credential; long botId;
        await using(var tx=await db.Database.BeginTransactionAsync(ct)) {
            var bot=await LockBotAsync(owner,ct) ?? throw Missing();
            var now=clock.GetUtcNow();
            if(bot.LinkedSenderId==null && !await Codes(owner).AnyAsync(c=>c.Kind=="owner" && c.ExpiresAt>now,ct))
                return new {status="awaiting_owner_link"};
            if(bot.ListenerId is {} other && other!=request.ListenerId && bot.HeartbeatAt>now-LeaseLifetime) throw NoLease();
            ResetOldOffset(bot,now);
            bot.ListenerId=request.ListenerId; bot.HeartbeatAt=now;
            (offset,version,credential,botId)=(bot.NextOffset,bot.BotVersion,cipher.Unprotect(bot),bot.BotUserId);
            await SaveAsync(ct); await tx.CommitAsync(ct);
        }
        var updates=await read(credential,"getUpdates",new {offset,limit=1,timeout=4,allowed_updates=new[]{"message"}},ct);
        if(updates.ValueKind!=JsonValueKind.Array || updates.GetArrayLength()>1) throw new PortfolioError(502,"Invalid Telegram inbox batch.");
        if(updates.GetArrayLength()==0) return new {status="listening"};
        var update=updates[0];
        if(!update.TryGetProperty("update_id",out var u) || !u.TryGetInt32(out var updateId) || updateId<offset)
            throw new PortfolioError(502,"Invalid Telegram update offset.");
        var me=await read(credential,"getMe",new {},ct);
        if(!me.TryGetProperty("id",out var uid) || !uid.TryGetInt64(out var actual) || actual!=botId ||
            !me.TryGetProperty("username",out var name) || name.ValueKind!=JsonValueKind.String) throw Changed();
        var message=ParseIncoming(update,clock.GetUtcNow(),name.GetString()!);
        db.ChangeTracker.Clear();
        await using var guard=await db.Database.BeginTransactionAsync(ct);
        var current=await RequireLeaseAsync(owner,request.ListenerId,version,ct);
        if(current.NextOffset!=offset) throw NoLease();
        current.NextOffset=(long)updateId+1; current.OffsetAdvancedAt=clock.GetUtcNow();
        ClawTelegramCommand? command=null;
        if(message is {Verb:"link"}) {
            var hash=HashCode(message.Argument);
            var challenge=await Codes(owner).SingleOrDefaultAsync(c=>c.Kind=="owner" && c.Digest==hash && c.ExpiresAt>clock.GetUtcNow()
                && c.BotVersion==version,ct);
            if(challenge!=null) {
                var topics=await Topics(owner).Where(t=>t.ChatId!=null && t.MessageThreadId>1).ToListAsync(ct);
                var books=await Owned(owner).ToListAsync(ct);
                var saved=topics.Where(t=>books.Any(b=>b.Id==t.PortfolioId && AzureSwingBinding.For(cfg,b)?.ChatPlanner==caller.PrincipalId)).ToArray();
                var source=saved.SingleOrDefault(t=>t.PortfolioId==challenge.PortfolioId && t.RouteVersion==challenge.RouteVersion);
                if(source!=null && current.LinkedSenderId==null) {
                    current.LinkedSenderId=message.Sender; current.GroupId=source.ChatId;
                    foreach(var t in saved.Where(t=>t.ChatId==source.ChatId)) {t.Enabled=true;t.RouteVersion++;}
                    await Codes(owner).ExecuteDeleteAsync(ct);
                }
            }
        } else if(message is {Topic:0, Verb:"ask"} && message.Chat==message.Sender && current.LinkedSenderId==message.Sender) {
            var receipt=Guid.NewGuid();
            db.Add(new PortfolioActivity(receipt,anchor.Id,caller.PrincipalId,"telegram_command",$"{version}:{DirectRoute}:ask",clock.GetUtcNow()));
            command=new(receipt,anchor.Id,anchor.Market,DirectAsk,message.Argument);
        } else if(message!=null && current.LinkedSenderId==message.Sender && current.GroupId==message.Chat) {
            var route=await Topics(owner).AsNoTracking().SingleOrDefaultAsync(t=>t.Enabled && t.ChatId==message.Chat && t.MessageThreadId==message.Topic,ct);
            var book=route==null ? null : await Owned(owner).SingleOrDefaultAsync(p=>p.Id==route.PortfolioId,ct);
            if(book!=null && AzureSwingBinding.For(cfg,book)?.ChatPlanner==caller.PrincipalId) {
                var receipt=Guid.NewGuid();
                db.Add(new PortfolioActivity(receipt,book.Id,caller.PrincipalId,"telegram_command",$"{version}:{route!.RouteVersion}:{message.Verb}",clock.GetUtcNow()));
                command=new(receipt,book.Id,book.Market,message.Verb,message.Argument);
            }
        }
        await SaveAsync(ct); await guard.CommitAsync(ct);
        return new {status=command==null?"listening":"command",command};
    }

    public async Task ReplyToClawInboxAsync(PortfolioActor caller, Guid id, ClawInboxReply request, IConfiguration cfg,
        ITelegramTopicTestSender sender,CancellationToken ct)
    {
        var (_,owner)=await InboxBook(caller,id,cfg,ct);
        if(request.Text is not {Length:>0 and <=3000}) throw Invalid("Invalid Telegram reply length.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var bot=await LockBotAsync(owner,ct) ?? throw Missing();
        var activity=db.Set<PortfolioActivity>();
        var receipt=await activity.SingleOrDefaultAsync(a=>a.Id==request.Receipt && a.PortfolioId==id && a.ActorId==caller.PrincipalId && a.Kind=="telegram_command",ct);
        if(receipt==null || receipt.At<clock.GetUtcNow().AddMinutes(-10) ||
            await activity.AnyAsync(a=>a.PortfolioId==id && a.Kind=="telegram_reply_attempt" && a.Detail==request.Receipt.ToString(),ct)) throw Changed();
        if(receipt.Detail.StartsWith($"{bot.BotVersion}:{DirectRoute}:",StringComparison.Ordinal)) {
            // A direct question is answered only in the linked owner's private chat with the bot.
            if(bot.LinkedSenderId is not >0) throw Changed();
            db.Add(new PortfolioActivity(Guid.NewGuid(),id,caller.PrincipalId,"telegram_reply_attempt",request.Receipt.ToString(),clock.GetUtcNow()));
            await SaveAsync(ct); await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
            await using var direct=await db.Database.BeginTransactionAsync(ct);
            var current=await LockBotAsync(owner,ct) ?? throw Missing();
            if(current.BotVersion!=bot.BotVersion || current.LinkedSenderId!=bot.LinkedSenderId) throw Changed();
            await sender.SendPrivateAsync(cipher.Unprotect(current),current.LinkedSenderId.Value,request.Text,ct);
            await direct.CommitAsync(ct);
            return;
        }
        var route=await Topics(owner).SingleOrDefaultAsync(t=>t.PortfolioId==id && t.Enabled && t.ChatId==bot.GroupId,ct);
        if(bot.LinkedSenderId==null || route?.ChatId is not <0 || route.MessageThreadId is not >1 ||
            !receipt.Detail.StartsWith($"{bot.BotVersion}:{route.RouteVersion}:",StringComparison.Ordinal)) throw Changed();
        db.Add(new PortfolioActivity(Guid.NewGuid(),id,caller.PrincipalId,"telegram_reply_attempt",request.Receipt.ToString(),clock.GetUtcNow()));
        await SaveAsync(ct); await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        await using var deliver=await db.Database.BeginTransactionAsync(ct);
        var final=await LockBotAsync(owner,ct) ?? throw Missing();
        var dest=await Topics(owner).AsNoTracking().SingleOrDefaultAsync(t=>t.PortfolioId==id && t.Enabled && t.RouteVersion==route.RouteVersion,ct);
        if(final.BotVersion!=bot.BotVersion || final.LinkedSenderId!=bot.LinkedSenderId || dest?.ChatId!=route.ChatId ||
            dest?.MessageThreadId!=route.MessageThreadId) throw Changed();
        await sender.SendWatchlistAsync(cipher.Unprotect(final),route.ChatId.Value,route.MessageThreadId.Value,request.Text,ct);
        await deliver.CommitAsync(ct);
    }
}
