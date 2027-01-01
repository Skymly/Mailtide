using Avalonia.Interactivity;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private Guid? _outboxPresentationId;

    private string OutboxSender(OutboxItemInfo item) =>
        "From: " + (RequireBrowse().Accounts.FirstOrDefault(a => a.Id == item.AccountId)?.EmailAddress ?? "Account unavailable");

    private string DeliverySummary(OutboxItemInfo item)
    {
        string subject = MailShellFormatting.Subject(item.Subject).ReplaceLineEndings(" ");
        if (subject.Length > 100) subject = subject[..100] + "…";
        return $"{OutboxSender(item)}\n{subject}\n\n";
    }

    private async void OnConfirmReceiptClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedOutboxAsync(OutboxResolution.ConfirmReceived).ConfigureAwait(true);

    private async void OnRequeueUnconfirmedClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedOutboxAsync(OutboxResolution.RequeueAfterChecking).ConfigureAwait(true);

    private async Task ResolveSelectedOutboxAsync(OutboxResolution resolution)
    {
        if (SelectedOutboxItem() is not { HistoryDamaged: false, State: OutboxItemState.Unconfirmed } item)
            return;

        var resend = resolution == OutboxResolution.RequeueAfterChecking;
        try
        {
            if (!await ConfirmAsync(
                resend ? "Send this Message again?" : "Remove this verified Message?",
                DeliverySummary(item) + (resend
                    ? "Only continue if you checked with your provider or recipient. A second send could deliver a duplicate."
                    : "Confirm that you verified receipt. The local copy and its attachments will be removed."),
                resend ? "Queue again" : "Confirm receipt").ConfigureAwait(true))
                return;

            var compose = RequireCompose();
            await compose.ResolveOutboxItemAsync(item, resolution).ConfigureAwait(true);
            bool pending = compose.OutboxItems.Any(x => x.Id == item.Id && x.State == OutboxItemState.Accepted);
            await ShowDeliveryResultAsync(item, resend ? "Queued again. Sync to send."
                : pending ? "Receipt confirmed. Local cleanup is still pending."
                : "Receipt confirmed. This message will not be sent again.").ConfigureAwait(true);
        }
        catch (Exception)
        {
            await RefreshDeliveryAfterErrorAsync(item).ConfigureAwait(true);
        }
    }

    private async void OnFinishOutboxCleanupClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedOutboxItem() is not { HistoryDamaged: false, State: OutboxItemState.Accepted } item)
            return;
        FinishOutboxCleanupButton.IsEnabled = false;
        try
        {
            var compose = RequireCompose();
            // Accepted removal only retires this local copy. A full Sync
            // could submit other messages that the user did not review.
            await compose.DiscardOutboxItemAsync(item).ConfigureAwait(true);
            var remaining = compose.OutboxItems.Any(x => x.Id == item.Id);
            await ShowDeliveryResultAsync(item, remaining ? "Local cleanup is still pending. Try again later."
                : "Local cleanup finished. No message was sent.").ConfigureAwait(true);
        }
        catch (Exception)
        {
            await RefreshDeliveryAfterErrorAsync(item).ConfigureAwait(true);
        }
        finally
        {
            FinishOutboxCleanupButton.IsEnabled = true;
        }
    }

    private bool IsReviewingAccount(Guid id) =>
        RequireCompose().SelectedAccountId == id && RequireBrowse().SelectedAccountId == id && RequireBrowse().ShowingOutbox;

    private async Task ShowDeliveryResultAsync(OutboxItemInfo item, string result)
    {
        await RequireBrowse().LoadAccountsAsync().ConfigureAwait(true);
        if (!IsReviewingAccount(item.AccountId)) return;
        BindLists();
        SetStatus(result);
    }

    private async Task RefreshDeliveryAfterErrorAsync(OutboxItemInfo inspected)
    {
        if (!IsReviewingAccount(inspected.AccountId)) return;
        const string failed = "Could not update this attempt. Check the current Outbox before trying again.";
        try
        {
            var compose = RequireCompose();
            await compose.SelectAccountAsync(inspected.AccountId).ConfigureAwait(true);
            var current = compose.OutboxItems.FirstOrDefault(i => i.Id == inspected.Id);
            var changed = current is null || current.State != inspected.State
                || !current.Attempts.SequenceEqual(inspected.Attempts);
            await ShowDeliveryResultAsync(inspected, changed
                ? "This attempt changed. Review the refreshed delivery history before taking action." : failed)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            if (IsReviewingAccount(inspected.AccountId)) SetStatus(failed);
        }
    }

    private async void OnEditFailedOutboxClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedOutboxItem() is not { HistoryDamaged: false, State: OutboxItemState.Failed } item)
            return;

        try
        {
            using var change = await LeaveComposerAsync().ConfigureAwait(true);
            var draft = await RequireCompose().EditFailedOutboxItemAsync(item).ConfigureAwait(true);
            var browse = RequireBrowse();
            await browse.LoadAccountsAsync().ConfigureAwait(true);
            if (browse.SelectedAccountId != item.AccountId || !browse.ShowingOutbox)
                return;
            await browse.SelectAccountAsync(item.AccountId).ConfigureAwait(true);
            FillComposeFromDraft(draft);
            BindLists();
            change.Dispose();
            ComposeBodyBox.Focus();
            SetStatus("Moved to Drafts. Check recipients and replace any missing or damaged attachments.");
        }
        catch (Exception)
        {
            SetStatus("Could not open the draft. Check Drafts and Outbox before trying again.");
        }
    }
}
