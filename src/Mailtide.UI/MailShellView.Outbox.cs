using Avalonia.Interactivity;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private async void OnConfirmReceiptClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedOutboxAsync(OutboxResolution.ConfirmReceived).ConfigureAwait(true);

    private async void OnRequeueUnconfirmedClick(object? sender, RoutedEventArgs e) =>
        await ResolveSelectedOutboxAsync(OutboxResolution.RequeueAfterChecking).ConfigureAwait(true);

    private async Task ResolveSelectedOutboxAsync(OutboxResolution resolution)
    {
        if (SelectedOutboxItem() is not { State: OutboxItemState.Unconfirmed } item)
            return;

        var resend = resolution == OutboxResolution.RequeueAfterChecking;
        try
        {
            if (!await ConfirmAsync(
                resend ? "Send this Message again?" : "Remove this verified Message?",
                resend
                    ? "Only continue if you checked with your provider or recipient. A second send could deliver a duplicate."
                    : "Confirm that you verified receipt. The local copy and its attachments will be removed.",
                resend ? "Queue again" : "Confirm receipt").ConfigureAwait(true))
                return;

            await RequireCompose().ResolveOutboxItemAsync(item, resolution).ConfigureAwait(true);
            await RequireBrowse().LoadAccountsAsync().ConfigureAwait(true);
            BindLists();
            SetStatus(resend ? "Queued again. Sync to send." : "Receipt confirmed. This Message will not be sent again.");
        }
        catch (Exception)
        {
            SetStatus("Could not update this attempt. Check the current Outbox before trying again.");
        }
    }

    private async void OnEditFailedOutboxClick(object? sender, RoutedEventArgs e)
    {
        if (SelectedOutboxItem() is not { State: OutboxItemState.Failed } item)
            return;

        try
        {
            var draft = await RequireCompose().EditFailedOutboxItemAsync(item.Id).ConfigureAwait(true);
            var browse = RequireBrowse();
            await browse.LoadAccountsAsync().ConfigureAwait(true);
            if (browse.SelectedAccountId != item.AccountId || !browse.ShowingOutbox)
                return;
            await browse.SelectAccountAsync(item.AccountId).ConfigureAwait(true);
            FillComposeFromDraft(draft);
            BindLists();
            ComposeBodyBox.Focus();
            SetStatus("Moved to Drafts. Check recipients and replace any missing or damaged attachments.");
        }
        catch (Exception)
        {
            SetStatus("Could not open the draft. Check Drafts and Outbox before trying again.");
        }
    }
}
