namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ForwardThreadTests
{
    [TestMethod]
    public async Task A_new_forward_does_not_disclose_the_reply_thread_to_the_new_recipient()
    {
        var box = new SyntheticMailbox(1229, "A");
        using var f = new CoreAppFixture();
        f.Imap.SeedMailboxes(box.Mailbox);
        f.Imap.SeedMessages(SyntheticMailbox.Inbox, box.Messages(2));
        await using var app = await f.OpenAppAsync();
        var a = (await app.AddManualAccountAsync(box.Login)).Id;
        await app.SyncNowAsync(a);
        var id = (await app.ListUnifiedInboxAsync()).OrderByDescending(x => x.ReceivedAt).First().Id;
        var reply = await app.StartReplyAsync(a, id);
        Assert.AreEqual("<common-2@example.invalid>", reply.InReplyTo);
        Assert.HasCount(2, reply.References);
        var forwarded = await app.StartForwardAsync(a, id);
        var attached = await app.StartForwardAsAttachmentAsync(a, id);
        var fresh = await app.StartEditAsNewAsync(a, id);
        await using var check = await f.OpenAppAsync();
        foreach (var draft in new[] { forwarded, attached, fresh })
        {
            var saved = (await check.ReviewDraftAsync(a, draft.Id))!;
            Assert.IsNull(saved.Draft.InReplyTo);
            Assert.IsEmpty(saved.Draft.References);
        }
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
