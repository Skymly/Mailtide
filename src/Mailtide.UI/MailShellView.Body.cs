using Avalonia.Interactivity;

namespace Mailtide.UI;

public partial class MailShellView
{
    private sealed record BodyRequest(Guid MessageId, CancellationTokenSource Cancellation);

    private BodyRequest? _bodyRequest;
    private Guid? _bodyFailure;

    private void CancelBodyRequest()
    {
        var request = _bodyRequest;
        _bodyRequest = null;
        _bodyFailure = null;
        request?.Cancellation.Cancel();
    }

    private void CheckBodyRequest(BrowseShell browse)
    {
        if (!browse.BodyUnavailable || browse.SelectedMessageId is not { } id
            || (_bodyRequest is { } request && request.MessageId != id)
            || (_bodyFailure is { } failed && failed != id))
        {
            CancelBodyRequest();
        }
    }

    private void BindBodyNotice(BrowseShell browse, bool selected)
    {
        CheckBodyRequest(browse);
        var empty = string.IsNullOrWhiteSpace(browse.BodyText) && string.IsNullOrEmpty(browse.BodyHtml);
        var visible = selected && browse.SelectedMessageId != null;
        var busy = _bodyRequest != null;
        var failed = _bodyFailure != null;
        BodyUnavailableText.IsVisible = visible && (empty || browse.BodyUnavailable);
        BodyUnavailableText.Text = !browse.BodyUnavailable ? "This message has no body."
            : busy ? "Downloading the message body…"
            : failed ? "Could not download the body. Check your connection or sync the mailbox, then retry."
            : "The message body is not available offline.";
        RetryBodyButton.IsVisible = visible && browse.BodyUnavailable;
        RetryBodyButton.Content = busy ? "Cancel download" : failed ? "Retry" : "Get body";
    }

    private async void OnRetryBodyClick(object? sender, RoutedEventArgs e)
    {
        var browse = RequireBrowse();
        if (_bodyRequest != null)
        {
            CancelBodyRequest();
            BindBodyNotice(browse, selected: true);
            return;
        }

        if (!browse.BodyUnavailable || browse.SelectedMessageId is not { } id) return;
        _bodyFailure = null;
        using var cancellation = new CancellationTokenSource();
        var request = _bodyRequest = new BodyRequest(id, cancellation);
        BindBodyNotice(browse, selected: true);
        try
        {
            await browse.RetrySelectedBodyAsync(cancellation.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            // An IMAP or credential provider error may contain private data.
            if (_bodyRequest == request && browse.SelectedMessageId == id)
                _bodyFailure = id;
        }
        finally
        {
            if (_bodyRequest == request)
            {
                _bodyRequest = null;
                BindLists(rebindCompose: false);
            }
        }
    }
}
