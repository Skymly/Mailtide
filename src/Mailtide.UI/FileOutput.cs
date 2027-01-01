using System.ComponentModel;
using System.Runtime.InteropServices;
using Mailtide.Core;

namespace Mailtide.UI;

/// <summary>Only a fully written file can become visible under the chosen name.</summary>
public static class FileOutput
{
    public static Task<string> WriteNewAsync(
        string path, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(path);
        return PublishAsync(Path.GetDirectoryName(full)!, Path.GetFileName(full), false, write, cancellationToken);
    }

    public static Task<string> SaveUniqueAsync(
        string directory, string name, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken = default) =>
        PublishAsync(Path.GetFullPath(directory), DownloadName.Attachment(name), true, write, cancellationToken);

    private static async Task<string> PublishAsync(
        string directory, string name, bool rename, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(write);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, $".mailtide-{Guid.NewGuid():N}.partial");
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
            BufferSize = 65536, Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var file = new FileStream(staged, options);
        var published = false;
        try
        {
            await using (file.ConfigureAwait(false))
            {
                await write(file, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var leaf = rename ? MailShellFormatting.UniqueFileName(name,
                    s => taken.Contains(s) || Path.Exists(Path.Combine(directory, s))) : name;
                var destination = Path.Combine(directory, leaf);
                try
                {
                    MoveNew(staged, destination);
                    published = true;
                    return destination;
                }
                catch (IOException) when (rename && Path.Exists(destination))
                {
                    // The same name won another save between selection and move.
                    taken.Add(leaf);
                }
            }
        }
        finally
        {
            if (!published) File.Delete(staged);
        }
    }

    private static void MoveNew(string staged, string destination)
    {
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
        {
            File.Move(staged, destination, overwrite: false);
            return;
        }

        // On Linux, File.Move can check for an absent target and then call rename,
        // which replaces a file another writer published between those operations.
        // Ask the kernel to check and publish in one operation, even across processes.
        const int atFdcwd = -100;
        const uint renameNoReplace = 1;
        try
        {
            if (RenameAt2(atFdcwd, staged, atFdcwd, destination, renameNoReplace) != 0)
                throw new IOException("Could not publish the file without replacing an existing entry.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException("Atomic file publication requires renameat2 on Linux.", ex);
        }
    }

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDirectory, string oldPath, int newDirectory, string newPath, uint flags);

    public static async Task<string> CreateDragAsync(
        string name, Func<Stream, CancellationToken, Task> write, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var folder = Directory.CreateTempSubdirectory("MailtideDrag-");
        try
        {
            return await SaveUniqueAsync(folder.FullName, name, write, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryRemoveEmpty(folder.FullName);
            throw;
        }
    }

    internal static void ReleaseDrag(string? path, bool copied)
    {
        if (path == null) return;
        if (!copied) Clean(path);
        else _ = Task.Run(async () =>
        {
            // Some external consumers open the file just after reporting a copy.
            await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
            Clean(path);
        });

        static void Clean(string file)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            TryRemoveEmpty(Path.GetDirectoryName(file)!);
        }
    }

    private static void TryRemoveEmpty(string directory)
    {
        try { Directory.Delete(directory, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
