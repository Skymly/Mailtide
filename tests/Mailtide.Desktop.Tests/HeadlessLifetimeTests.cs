using System.Reflection;
using Avalonia.Headless;

namespace Mailtide.Desktop.Tests;

[TestClass, DoNotParallelize]
public sealed class HeadlessLifetimeTests
{
    [TestMethod]
    public async Task A_session_published_before_its_worker_was_assigned_still_joins_the_worker()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(ShellHost));
        var worker = typeof(HeadlessUnitTestSession).GetField("_dispatchTask",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (Task?)worker.GetValue(session);
        worker.SetValue(session, null); // Reproduce StartNew's early Task.Run execution.
        int? dispatch = null;
        try
        {
            await ShellHost.RunSessionAsync(session, () =>
            {
                dispatch = Task.CurrentId;
                return Task.CompletedTask;
            });
            var joined = (Task)worker.GetValue(session)!;
            Assert.AreEqual(dispatch, joined.Id);
            if (original is not null) Assert.AreSame(original, joined);
            Assert.IsTrue(joined.IsCompletedSuccessfully);
        }
        finally
        {
            if (original is not null) await original.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
