using Avalonia.Interactivity;
using Mailtide.Core;

namespace Mailtide.UI;

public partial class MailShellView
{
    private sealed record ImageSource(Guid AccountId, Guid MessageId, int Reading, string Html);

    private readonly RemoteImageLoader _images = new();
    private CancellationTokenSource? _imageRequest;
    private ImageSource? _source;
    private RemoteImagePreview? _preview;
    private bool _imageFailure;

    public MailShellView(BrowseShell browse, ComposeOutboxShell compose, RemoteImageLoader images)
        : this(browse, compose) => _images = images ?? throw new ArgumentNullException(nameof(images));

    private static ImageSource? ImageSelection(BrowseShell browse)
    {
        if (browse.BodyUnavailable || browse.BodyHtml is not { Length: > 0 } html
            || browse.SelectedMessageId is not { } id) return null;
        var card = browse.Conversation.FirstOrDefault(c => c.IsSelected && c.Message.Id == id);
        return card is { HasRemoteImages: true }
            ? new(card.Message.AccountId, id, browse.ReadingVersion, html)
            : null;
    }

    private void ForgetImages()
    {
        _source = null;
        _preview = null;
        _imageFailure = false;
        var request = _imageRequest;
        _imageRequest = null;
        request?.Cancel();
    }

    private string? BindRemoteImages(BrowseShell browse)
    {
        var source = ImageSelection(browse);
        if (_source != source) ForgetImages();
        _source = source;
        RemoteImagePanel.IsVisible = source != null;
        if (source is null) return browse.BodyHtml;

        var busy = _imageRequest != null;
        RemoteImageNotice.Text = busy ? "Loading images for this message…"
            : _imageFailure ? "Could not load images. Only public HTTPS images are supported."
            : _preview?.Incomplete == true ? "Some images could not be shown."
            : _preview != null ? "Images loaded for this message only."
            : "Images blocked. Loading them may tell the sender you opened this message.";
        LoadImagesButton.Content = busy ? "Cancel" : _preview != null ? "Hide images"
            : _imageFailure ? "Try again" : "Load images once";
        return _preview?.DisplayHtml ?? browse.BodyHtml;
    }

    private async void OnLoadImagesClick(object? sender, RoutedEventArgs e)
    {
        var browse = RequireBrowse();
        if (_source is not { } source || source != ImageSelection(browse)) return;
        if (_imageRequest != null || _preview != null)
        {
            ForgetImages();
            BindMessageBody(browse);
            return;
        }

        using var request = _imageRequest = new CancellationTokenSource();
        _imageFailure = false;
        BindRemoteImages(browse);
        RemoteImagePreview? result = null;
        try
        {
            result = await Task.Run(() => _images.LoadOnceAsync(source.Html, request.Token), request.Token)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Never put server-provided URLs or exception details in the UI.
        }
        if (request != _imageRequest) return;
        _imageRequest = null;
        if (source != ImageSelection(browse))
        {
            ForgetImages();
            return;
        }
        _preview = result is { HasImages: true } ? result : null;
        _imageFailure = _preview is null;
        BindMessageBody(browse);
    }
}
