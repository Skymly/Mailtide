using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Mailtide.Desktop.Host;

/// <summary>
/// WebKitGTK creates its default context on the thread that first attaches a
/// native view and finalizes it on process exit. The X11 dispatcher only owns
/// GLib while pumping events, but the window is attached before the first pump.
/// Keep the context on this thread for the entire desktop lifetime.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxWebViewContext : IDisposable
{
    private readonly nint _context;

    public LinuxWebViewContext()
    {
        _context = g_main_context_default();
        if (!g_main_context_acquire(_context))
            throw new InvalidOperationException("The GLib UI context is busy.");
        try
        {
            gdk_set_allowed_backends("x11");
            if (!gtk_init_check(0, 0))
                throw new InvalidOperationException("Unable to initialize GTK for X11.");
        }
        catch
        {
            g_main_context_release(_context);
            throw;
        }
    }

    public void Dispose() => g_main_context_release(_context);

    [DllImport("libglib-2.0.so.0")]
    private static extern nint g_main_context_default();

    [DllImport("libglib-2.0.so.0")]
    private static extern bool g_main_context_acquire(nint context);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_main_context_release(nint context);

    [DllImport("libgdk-3.so.0")]
    private static extern void gdk_set_allowed_backends(string backends);

    [DllImport("libgtk-3.so.0")]
    private static extern bool gtk_init_check(nint argc, nint argv);
}
