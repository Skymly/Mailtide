using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailtide.Core.Security;

namespace Mailtide.Core.Tests;

// No machine secrets, application profiles or existing test data are inputs.
// Both sides derive their paths from the same temporary directory and nonce.
internal sealed class ProcessWorkspace : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Root => RootFor(Id);
    public string Store => Path.Combine(Root, "store");

    internal static string RootFor(Guid id) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"mailtide-probe-{id:N}"));

    public ProcessWorkspace()
    {
        Assert.IsFalse(Directory.Exists(Root));
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "owner"), Id.ToString("N"));
    }

    internal static void Verify(Guid id)
    {
        var root = RootFor(id);
        Assert.AreEqual((FileAttributes)0, File.GetAttributes(root) & FileAttributes.ReparsePoint);
        Assert.AreEqual(id.ToString("N"), File.ReadAllText(Path.Combine(root, "owner")));
    }

    public IsolatedProcess Start<T>(string method, string action) =>
        new(new(Id, Guid.NewGuid(), action, $"{typeof(T).FullName}.{method}"));

    internal Action? BusyCleanup { get; init; }

    public void Dispose()
    {
        // Windows can signal process exit before releasing its working
        // directory. Keep the nonce intact until all worker files are gone
        // so every retry re-verifies ownership of this exact workspace.
        var marker = Path.Combine(Root, "owner");
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            Verify(Id);
            try
            {
                foreach (var entry in new DirectoryInfo(Root).EnumerateFileSystemInfos())
                {
                    if (entry.FullName == marker) continue;
                    if (entry is DirectoryInfo directory)
                        directory.Delete(recursive: (directory.Attributes & FileAttributes.ReparsePoint) == 0);
                    else entry.Delete();
                }
                break;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33 or 145
                && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            {
                SyntheticEvidence.Write("worker-release", new { Id, error = ex.HResult & 0xffff });
                BusyCleanup?.Invoke();
                Thread.Sleep(20);
            }
        }
        Verify(Id);
        File.Delete(marker);
        Directory.Delete(Root, recursive: false);
    }
}

[TestClass]
public sealed class ProcessWorkspaceTests
{
    [TestMethod]
    public void A_transiently_busy_worker_is_reclaimed_only_inside_the_verified_workspace()
    {
        FileStream? busy = null;
        var retries = 0;
        var workspace = new ProcessWorkspace
        {
            BusyCleanup = () =>
            {
                retries++;
                busy!.Dispose();
            },
        };
        var control = Directory.CreateDirectory(Path.Combine(workspace.Root, "worker"));
        using (busy = File.Open(Path.Combine(control.FullName, "held"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None))
        {
            workspace.Dispose();
        }
        Assert.IsFalse(Directory.Exists(workspace.Root));
        if (OperatingSystem.IsWindows()) Assert.IsGreaterThanOrEqualTo(1, retries);
    }
}

internal sealed record ProcessJob(Guid Workspace, Guid Run, string Action, string Test)
{
    internal const string Variable = "MAILTIDE_TEST_WORKER_JOB";
    public string Root => ProcessWorkspace.RootFor(Workspace);
    public string Store => Path.Combine(Root, "store");
    public string Control => Path.Combine(Root, Run.ToString("N"));
    public string Reached => Path.Combine(Control, "reached.json");
    public string Release => Path.Combine(Control, "release");

    public static ProcessJob? Current<T>(string method)
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { } json) return null;
        var job = JsonSerializer.Deserialize<ProcessJob>(json)!;
        Assert.AreEqual($"{typeof(T).FullName}.{method}", job.Test);
        ProcessWorkspace.Verify(job.Workspace);
        // MSTest sets its working directory to the binary directory on entry.
        // Verify the dedicated marker first, then re-enter this worker's root.
        Assert.AreEqual((FileAttributes)0, File.GetAttributes(job.Control) & FileAttributes.ReparsePoint);
        Assert.AreEqual(job.Run.ToString("N"), File.ReadAllText(Path.Combine(job.Control, "owner")));
        Directory.SetCurrentDirectory(job.Control);
        Assert.AreEqual(job.Control, Directory.GetCurrentDirectory());
        return job;
    }

    public async Task PauseAsync(CancellationToken ct = default)
    {
        using var process = Process.GetCurrentProcess();
        Assert.AreEqual(Control, Directory.GetCurrentDirectory());
        var reached = new ProcessMarker(this, process.Id, process.StartTime.ToUniversalTime(),
            Environment.ProcessPath!, DateTime.UtcNow);
        await File.WriteAllTextAsync(Reached + ".tmp", JsonSerializer.Serialize(reached), ct);
        File.Move(Reached + ".tmp", Reached);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        while (!File.Exists(Release)) await Task.Delay(15, lifetime.Token);
    }
}

internal sealed record ProcessMarker(ProcessJob Job, int Pid, DateTime StartUtc, string Executable, DateTime ReachedUtc);

/// <summary>The handle is always the one returned by Start. Never look up a PID to terminate it.</summary>
internal sealed class IsolatedProcess : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly Process _process;
    private readonly Task<string> _stdout;
    private readonly Task<string> _stderr;
    private readonly DateTime _startUtc;
    private readonly string _exe;
    private readonly string _log;
    private bool _done;
    public ProcessJob Job { get; }
    public bool HasExited => _process.HasExited;

    public IsolatedProcess(ProcessJob job)
    {
        Job = job;
        ProcessWorkspace.Verify(job.Workspace);
        Directory.CreateDirectory(job.Control);
        File.WriteAllText(Path.Combine(job.Control, "owner"), job.Run.ToString("N"));
        var assembly = typeof(IsolatedProcess).Assembly.Location;
        _exe = OperatingSystem.IsWindows() ? Path.ChangeExtension(assembly, ".exe") : Path.ChangeExtension(assembly, null);
        Assert.IsTrue(File.Exists(_exe));
        var start = new ProcessStartInfo(_exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = job.Control,
            ArgumentList = { "--filter", "FullyQualifiedName=" + job.Test, "--results-directory", job.Control,
                "--output", "Detailed" },
        };
        start.Environment[ProcessJob.Variable] = JsonSerializer.Serialize(job);
        var evidence = Environment.GetEnvironmentVariable("MAILTIDE_DAILY_EVIDENCE") ?? job.Control;
        Directory.CreateDirectory(evidence);
        _log = Path.Combine(evidence, $"{job.Run:N}.jsonl");
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the test host.");
        _startUtc = _process.StartTime.ToUniversalTime();
        _stdout = _process.StandardOutput.ReadToEndAsync();
        _stderr = _process.StandardError.ReadToEndAsync();
        Log("started", new { job, pid = _process.Id, _startUtc, executable = _exe, args = start.ArgumentList });
    }

    private void Log(string stage, object data) =>
        File.AppendAllText(_log, JsonSerializer.Serialize(new { stage, utc = DateTime.UtcNow, data }) + "\n");

    private ProcessMarker VerifyMarker()
    {
        ProcessWorkspace.Verify(Job.Workspace);
        // A rename can expose the marker just before Windows releases its delete handle.
        using var stream = File.Open(Job.Reached, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var marker = JsonSerializer.Deserialize<ProcessMarker>(stream)!;
        Assert.AreEqual(Job, marker.Job);
        Assert.AreEqual(_process.Id, marker.Pid);
        Assert.AreEqual(_exe, marker.Executable);
        Assert.IsTrue((_startUtc - marker.StartUtc).Duration() < TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(_startUtc, _process.StartTime.ToUniversalTime());
        Assert.AreEqual(Job.Run.ToString("N"), File.ReadAllText(Path.Combine(Job.Control, "owner")));
        Assert.IsFalse(_process.HasExited);
        return marker;
    }

    public async Task WaitAtBarrierAsync()
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!File.Exists(Job.Reached))
        {
            if (_process.HasExited)
                Assert.Fail($"Test host exited before reaching {Job.Action}. {await _stdout} {await _stderr}");
            await Task.Delay(15, timeout.Token);
        }
        Log("verified", VerifyMarker());
    }

    public async Task FinishAsync(bool interrupt = false)
    {
        if (interrupt)
        {
            Assert.IsFalse(File.Exists(Job.Release));
            Log("interrupt", VerifyMarker());
            _process.Kill(entireProcessTree: false);
        }
        else File.WriteAllText(Job.Release, Job.Run.ToString("N"));
        await _process.WaitForExitAsync().WaitAsync(Timeout);
        await Task.WhenAll(_stdout, _stderr).WaitAsync(Timeout);
        _done = true;
        Log("exit", new { _process.Id, _process.ExitCode, interrupt });
        if (interrupt) Assert.AreNotEqual(0, _process.ExitCode);
        else Assert.AreEqual(0, _process.ExitCode, $"{await _stdout} {await _stderr}");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_done && !_process.HasExited) await FinishAsync();
        }
        finally { _process.Dispose(); }
    }
}

// A synthetic, presence-only keyring. No value is ever serialized. The only
// persistent state shared across test processes is an empty marker per handle.
internal sealed class PresenceKeyring(string root) : ISecureStorage
{
    public const string SyntheticValue = "probe-value-never-written-to-the-store";
    public Func<CancellationToken, Task>? BeforeStore { get; set; }
    public Func<CancellationToken, Task>? AfterStore { get; set; }
    public Func<CancellationToken, Task>? BeforeDelete { get; set; }
    public Func<CancellationToken, Task>? AfterDelete { get; set; }
    private string Marker(string key) =>
        Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".present");

    public async Task StoreSecretAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        Assert.IsTrue(secret == SyntheticValue);
        if (BeforeStore is { } before) await before(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        File.Create(Marker(key)).Dispose();
        if (AfterStore is { } after) await after(cancellationToken);
    }

    public Task<string?> RetrieveSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(File.Exists(Marker(key)) ? SyntheticValue : null);
    }

    public async Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default)
    {
        if (BeforeDelete is { } before) await before(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        File.Delete(Marker(key));
        if (AfterDelete is { } after) await after(cancellationToken);
    }
}
