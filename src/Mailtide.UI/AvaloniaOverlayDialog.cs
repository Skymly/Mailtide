using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Mailtide.UI;

/// <summary>In-tree modal surface shared by desktop and single-view lifetimes.</summary>
internal static class AvaloniaOverlayDialog
{
    public static async Task<TResult> ShowAsync<TResult>(Control host, Control content, Task<TResult> result,
        Control? initialFocus = null, Action? cancel = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(result);

        var layer = OverlayLayer.GetOverlayLayer(host)
            ?? throw new InvalidOperationException("Unable to open dialog overlay.");
        var top = TopLevel.GetTopLevel(host)
            ?? throw new InvalidOperationException("The window is no longer available.");
        var previous = top.FocusManager?.GetFocusedElement() as Control;
        var card = new Border
        {
            Background = host.ActualThemeVariant == ThemeVariant.Dark
                ? new SolidColorBrush(Color.FromRgb(40, 40, 40)) : Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(4),
            Child = content,
        };
        var chrome = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x88, 0, 0, 0)),
            Child = card,
        };
        KeyboardNavigation.SetTabNavigation(chrome, KeyboardNavigationMode.Cycle);
        // OverlayLayer positions children like a Canvas. Without an explicit
        // size the backdrop only covers the dialog's own desired bounds.
        void Resize(object? sender, SizeChangedEventArgs? args)
        {
            chrome.Width = top.ClientSize.Width;
            chrome.Height = top.ClientSize.Height;
        }
        void Escape(object? sender, KeyEventArgs args)
        {
            if (cancel is null || args.Key != Key.Escape || args.Handled) return;
            args.Handled = true;
            cancel();
        }
        void Detached(object? sender, VisualTreeAttachmentEventArgs args) => cancel?.Invoke();
        void FocusDialog(object? sender, Avalonia.Interactivity.RoutedEventArgs args) => initialFocus?.Focus();

        bool enabled = host.IsEnabled;
        Resize(null, null);
        top.SizeChanged += Resize;
        host.DetachedFromVisualTree += Detached;
        chrome.KeyDown += Escape;
        chrome.Loaded += FocusDialog;
        try
        {
            host.SetCurrentValue(InputElement.IsEnabledProperty, false);
            layer.Children.Add(chrome);
            initialFocus?.Focus();
            return await result.ConfigureAwait(true);
        }
        finally
        {
            chrome.Loaded -= FocusDialog;
            chrome.KeyDown -= Escape;
            host.DetachedFromVisualTree -= Detached;
            top.SizeChanged -= Resize;
            layer.Children.Remove(chrome);
            host.SetCurrentValue(InputElement.IsEnabledProperty, enabled);
            if (previous is { IsEffectivelyEnabled: true, IsEffectivelyVisible: true })
                previous.Focus();
        }
    }
}
