using Mailtide.Core.Imap;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.ImapScheduleTests;
using Op = Mailtide.Core.Tests.Protocol.ImapOperation;
using Reply = Mailtide.Core.Tests.Protocol.ImapReply;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class ImapBodyBatchTests
{
    [TestMethod]
    [DataRow("normal")]
    [DataRow("reverse")]
    [DataRow("omit")]
    [DataRow("repeat")]
    [DataRow("foreign")]
    public async Task A_single_command_preserves_the_requested_order_and_excludes_invalid_body_sets(string mode)
    {
        var source = Seed(11, start: 3);
        await using var server = Start(source);
        var action = mode switch
        {
            "reverse" => Reply.Reverse,
            "omit" => Reply.OmitLast,
            "repeat" => Reply.Duplicate,
            "foreign" => Reply.Extra,
            _ => Reply.Normal,
        };
        server.Schedule.At(Op.Body, 1, action);
        await using var client = new MailKitImapClientFactory().Create();
        await client.ConnectAndAuthenticateAsync("127.0.0.1", server.Port, A.Address, A.Login.Password);
        var box = (await client.ListMailboxesAsync()).Single();
        await using var pages = client.ReadSummaryBatchesAsync(box, 192, default).GetAsyncEnumerator();
        Assert.IsTrue(await pages.MoveNextAsync());
        var byUid = pages.Current.ToDictionary(x => x.RemoteId);
        var selected = new[] { "10", "13", "11", "3", "7" }.Select(id => byUid[id]).ToArray();
        if (mode is "normal" or "reverse")
        {
            var results = await client.FetchBodiesAsync(box, selected, default);
            CollectionAssert.AreEqual(selected.Select(r => r.RemoteId).ToArray(), results.Select(m => m.RemoteId).ToArray());
            foreach (var m in results)
            {
                var expected = source.Messages.Single(item => item.Uid.ToString() == m.RemoteId);
                Assert.AreEqual(expected.BodyText, m.BodyText);
                Assert.AreEqual(expected.Subject, m.Subject);
                Assert.AreEqual(expected.IsRead, m.IsRead);
                if (expected.Attachments is not null)
                {
                    var part = m.Attachments.Single();
                    Assert.IsNotNull(part.WriteContentAsync);
                    using var output = new MemoryStream();
                    await part.WriteContentAsync(output, default);
                    CollectionAssert.AreEqual(A.Payload(51 + (int)expected.Uid), output.ToArray());
                }
                else
                    Assert.IsEmpty(m.Attachments);
            }
            Assert.AreEqual(5, server.Bodies);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<ImapProtocolException>(() => client.FetchBodiesAsync(box, selected, default));
            Assert.AreEqual(mode == "omit" ? 4 : 6, server.Bodies);
        }
        Assert.AreEqual(5, server.BodyRequests);
        Assert.AreEqual(1, server.BodyCommands);
    }

    [TestMethod]
    public async Task An_interrupted_literal_retries_one_uncommitted_batch_after_restart()
    {
        using var f = new CoreAppFixture();
        await using var server = Start(Seed(207));
        server.DropDuringBodyNumber = 195;
        Guid a;
        await using (var app = await OpenAsync(f))
        {
            a = (await app.AddManualAccountAsync(A.Login with { ImapPort = server.Port })).Id;
            await app.SyncNowAsync(a);
            Assert.AreEqual(AccountSyncState.Error, app.GetAccountStatus(a).State);
            Assert.HasCount(192, await app.ListUnifiedInboxAsync());
            Assert.AreEqual(195, server.Bodies);
            Assert.AreEqual(207, server.BodyRequests);
            Assert.AreEqual(2, server.BodyCommands);
            StoreAudit.Read(f.AppDataDirectory).RequireClean();
        }

        await using var recovered = await OpenAsync(f);
        await recovered.SyncNowAsync(a);
        await recovered.SyncNowAsync(a);
        Assert.AreEqual(AccountSyncState.Idle, recovered.GetAccountStatus(a).State);
        Assert.HasCount(207, await recovered.SearchUnifiedInboxAsync("epoch51"));
        Assert.AreEqual(210, server.Bodies);
        Assert.AreEqual(222, server.BodyRequests);
        Assert.AreEqual(3, server.BodyCommands);
        StoreAudit.Read(f.AppDataDirectory).RequireClean();
    }
}
