using Mailtide.Core;
using Mailtide.Core.Smtp;
using Mailtide.UI;
using static Mailtide.Desktop.Tests.ComposeTransitionTests;

namespace Mailtide.Desktop.Tests;

[TestClass]
public sealed class OutboxRevisionTests
{
    [TestMethod]
    [DataRow("retry")]
    [DataRow("edit")]
    [DataRow("batch")]
    [DataRow("discard")]
    public async Task An_old_failed_row_cannot_act_on_a_later_failure_of_the_same_item(string action)
    {
        using var f = new DesktopAppFixture();
        await using var first = await f.OpenAppAsync();
        var a = (await first.AddManualAccountAsync(Login("alpha"))).Id;
        var draft = await first.SaveDraftAsync(a, new(["to@example.invalid"], "same", "one"));
        await first.SendAsync(a, draft.Id);
        f.Smtp.FailWith = new SmtpProtocolException("refused");
        await first.SendNowAsync(a);
        var compose = new ComposeOutboxShell(first);
        await compose.SelectAccountAsync(a);
        var stale = compose.OutboxItems.Single();
        Assert.AreEqual(OutboxItemState.Failed, stale.State);
        await using var writer = await f.OpenAppAsync();
        await writer.RetryOutboxItemAsync(a, stale.Id);
        var newDraft = await writer.SaveDraftAsync(a, new(["to@example.invalid"], "same", "two"));
        await writer.SendAsync(a, newDraft.Id);
        await writer.SendNowAsync(a);
        var latest = await writer.ListOutboxAsync(a);
        Assert.HasCount(2, latest);
        Assert.IsTrue(latest.All(row => row.State == OutboxItemState.Failed));
        Assert.IsGreaterThan(stale.Attempts.Count, latest.Single(row => row.Id == stale.Id).Attempts.Count);

        if (action == "batch") Assert.AreEqual(0, await compose.RetryFailedOutboxAsync());
        else await Assert.ThrowsAsync<InvalidOperationException>(() => action switch
        {
            "retry" => compose.RetryOutboxItemAsync(stale.Id),
            "edit" => compose.EditFailedOutboxItemAsync(stale.Id),
            _ => compose.DiscardOutboxItemAsync(stale),
        });
        f.Smtp.FailWith = null;
        await using var reopened = await f.OpenAppAsync();
        await reopened.SendNowAsync(a);
        Assert.IsEmpty(f.Smtp.Submitted);
        Assert.IsEmpty(await reopened.ListDraftsAsync(a));
        var retained = await reopened.ListOutboxAsync(a);
        Assert.HasCount(2, retained);
        foreach (var row in latest)
            CollectionAssert.AreEqual(row.Attempts.ToArray(), retained.Single(x => x.Id == row.Id).Attempts.ToArray());
        await compose.SelectAccountAsync(a);
        await compose.RetryOutboxItemAsync(stale.Id);
        await reopened.SendNowAsync(a);
        Assert.AreEqual("one", f.Smtp.Submitted.Single().BodyText);
        Assert.AreEqual("two", (await reopened.ListOutboxAsync(a)).Single().BodyText);
    }
}
