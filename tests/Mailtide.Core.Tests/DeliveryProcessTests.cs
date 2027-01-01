using System.Globalization;
using State = Mailtide.Core.OutboxItemState;
using System.Security.Cryptography;
using System.Text;
using Mailtide.Core.Smtp;
using Mailtide.Core.Tests.Protocol;
using static Mailtide.Core.Tests.DeliveryFaultTests;
using static Mailtide.Core.Tests.DeliveryMimeTests;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed partial class DeliveryProcessTests
{
    private const string Method = nameof(Only_the_lease_owner_submits_and_a_fresh_process_recovers_each_boundary);
    private static readonly string[] Points = ["queued", "sending", "wire", "accepted"];
    private static string RunKey(Guid id) => id.ToString("N");

    private static Task<MailtideApp> OpenAsync(ProcessWorkspace space) => ReopenAsync(space.Root, space.Store);

    private static Task<MailtideApp> ReopenAsync(string root, string store) =>
        MailtideApp.OpenAsync(store, new PresenceKeyring(root), new FakeOAuthClient(),
            new FakeImapClientFactory(), new MailKitSmtpClientFactory());

    private static async Task<Guid> SeedAsync(ProcessWorkspace space, int port, bool queue)
    {
        await using var app = await OpenAsync(space);
        var account = await app.AddManualAccountAsync(A.Login with
        {
            SmtpPort = port, Password = PresenceKeyring.SyntheticValue,
        });
        var draft = await app.SaveDraftAsync(account.Id, new(["one@example.invalid"], "one", "queue exactly this"));
        await app.AddDraftAttachmentAsync(account.Id, draft.Id, "same.bin", "application/octet-stream", A.Payload(1));
        if (queue)
            await app.SendAsync(account.Id, draft.Id);
        return account.Id;
    }

    [TestMethod]
    public async Task Foreground_and_manual_processes_cross_the_same_start_barrier()
    {
        const string method = nameof(Foreground_and_manual_processes_cross_the_same_start_barrier);
        if (ProcessJob.Current<DeliveryProcessTests>(method) is { } job)
        {
            await using var app = await ReopenAsync(job.Root, job.Store);
            var current = (await app.ListAccountsAsync()).Single().Id;
            Assert.AreEqual("Queued", Durable(job.Store));
            await job.PauseAsync();
            if (job.Action == "background")
                await BackgroundPassAsync(app, current);
            else
                await app.SendNowAsync(current);
            return;
        }
        using var space = new ProcessWorkspace();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, PresenceKeyring.SyntheticValue);
        var a = await SeedAsync(space, smtp.Port, true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        smtp.ReleaseAcknowledgement = release;
        await using var background = space.Start<DeliveryProcessTests>(method, "background");
        await using var manual = space.Start<DeliveryProcessTests>(method, "manual");
        await Task.WhenAll(background.WaitAtBarrierAsync(), manual.WaitAtBarrierAsync());
        await using var third = await OpenAsync(space);
        var prior = (await third.ListOutboxAsync(a)).Single();
        Assert.AreEqual(State.Queued, prior.State);
        var finishes = Task.WhenAll(background.FinishAsync(), manual.FinishAsync());
        try
        {
            await smtp.Accepted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.AreEqual("Sending", Durable(space.Store));
            await third.SendNowAsync(a);
            await Assert.ThrowsAsync<InvalidOperationException>(() => third.DiscardOutboxItemAsync(prior));
            Assert.HasCount(1, smtp.EnvelopeSenders);
            Assert.HasCount(1, smtp.AcceptedMessages);
        }
        finally
        {
            release.TrySetResult();
            await finishes;
        }
        await third.SendNowAsync(a);
        Assert.IsEmpty(await third.ListOutboxAsync(a));
        Assert.HasCount(1, smtp.EnvelopeSenders);
        Assert.AreEqual(1, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        StoreAudit.Read(space.Store).RequireClean();
        SyntheticEvidence.Write("smtp-race", new
        {
            Background = RunKey(background.Job.Run), Manual = RunKey(manual.Job.Run),
            smtp.Phases, smtp.CompleteData, Accepted = smtp.AcceptedMessages.Count,
        });
    }

    [TestMethod]
    public async Task Only_the_lease_owner_submits_and_a_fresh_process_recovers_each_boundary()
    {
        if (ProcessJob.Current<DeliveryProcessTests>(Method) is { } job)
        {
            await WorkerAsync(job);
            return;
        }
        var option = Environment.GetEnvironmentVariable("MAILTIDE_DAILY_SMTP_PROCESSES");
        if (option is null)
        {
            await BoundaryAsync("wire", false, 1);
            await BoundaryAsync("wire", true, 1);
        }
        else if (int.TryParse(option, CultureInfo.InvariantCulture, out var rounds) && rounds > 0)
        {
            for (int round = 1; round <= rounds; round++)
            foreach (string point in Points)
            foreach (bool interrupt in new[] { false, true })
                await BoundaryAsync(point, interrupt, round);
        }
        else
        {
            var parts = option.Split(':');
            Assert.HasCount(3, parts);
            CollectionAssert.Contains(Points, parts[0]);
            Assert.IsTrue(parts[1] is "exit" or "kill");
            await BoundaryAsync(parts[0], parts[1] == "kill", int.Parse(parts[2], CultureInfo.InvariantCulture));
        }
    }

    private static async Task BoundaryAsync(string point, bool interrupt, int round)
    {
        using var space = new ProcessWorkspace();
        await using var smtp = LoopbackSmtpServer.Start(A.Address, PresenceKeyring.SyntheticValue);
        var a = await SeedAsync(space, smtp.Port, queue: false);
        await using var owner = space.Start<DeliveryProcessTests>(Method, "owner-" + point);
        await owner.WaitAtBarrierAsync();
        var durable = Durable(space.Store);
        string expected = point switch { "queued" => "Queued", "accepted" => "Accepted", _ => "Sending" };
        Assert.AreEqual(expected, durable);
        int count = point is "queued" or "sending" ? 0 : 1;
        Assert.AreEqual(count, smtp.CompleteData);
        Assert.HasCount(count, smtp.AcceptedMessages);
        Assert.HasCount(count, smtp.EnvelopeSenders);
        var audit = StoreAudit.Read(space.Store);
        audit.RequireClean();
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(A.Payload(1))), audit.Files.Values.Single());

        // A competing process and a separate in-process window see the same row.
        // Do not flush a Queued control until its writer has actually exited.
        await using var other = space.Start<DeliveryProcessTests>(Method, "compete-" + point);
        await using (var window = await OpenAsync(space))
        {
            var reviewed = (await window.ListOutboxAsync(a)).Single();
            Assert.AreEqual(expected, reviewed.State.ToString());
            Assert.AreEqual(0, await window.RetryInspectedFailuresAsync(a, [reviewed]));
            if (point != "queued")
            {
                await window.SendNowAsync(a);
                await Assert.ThrowsAsync<InvalidOperationException>(() => window.RemoveAccountAsync(a));
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => window.SendNowAsync(a, canceled.Token));
            }
            await other.WaitAtBarrierAsync();
            await other.FinishAsync();
        }
        Assert.AreEqual(expected, Durable(space.Store));
        Assert.HasCount(count, smtp.EnvelopeSenders);
        await owner.FinishAsync(interrupt);
        var filesAtExit = Directory.GetFiles(space.Store, "mailtide.db*")
            .ToDictionary(file => Path.GetFileName(file), file => new FileInfo(file).Length);
        if (interrupt && Environment.GetEnvironmentVariable("MAILTIDE_DAILY_KILL_READ_PROBE") == "1")
        {
            try
            {
                Assert.AreEqual(expected, Durable(space.Store));
                SyntheticEvidence.Write("post-kill", new { point, round, filesAtExit, Code = 0 });
            }
            catch (Microsoft.Data.Sqlite.SqliteException failure)
            {
                SyntheticEvidence.Write("post-kill", new
                {
                    point, round, filesAtExit, Code = failure.SqliteExtendedErrorCode,
                });
                throw;
            }
        }
        var phasesAtExit = smtp.Phases.ToArray();

        var action = (interrupt ? "kill-" : "exit-") + point;
        await using var reader = space.Start<DeliveryProcessTests>(Method, "reopen-" + action);
        await reader.WaitAtBarrierAsync();
        string? atExit = File.ReadAllText(Path.Combine(reader.Job.Control, "before-recovery"));
        if (atExit.Length == 0) atExit = null;
        Assert.AreEqual(interrupt || point == "queued" ? expected : null, atExit);
        await reader.FinishAsync();
        Assert.IsNull(Durable(space.Store));
        Assert.AreEqual(1, smtp.CompleteData);
        Assert.HasCount(1, smtp.AcceptedMessages);
        Assert.AreEqual(A.Address, smtp.EnvelopeSenders.Single());
        Assert.AreEqual("one@example.invalid", smtp.AcceptedRecipients.Single().Single());
        using var message = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(smtp.AcceptedMessages.Single())));
        using var file = new MemoryStream();
        await ((MimeKit.MimePart)message.Attachments.Single()).Content!.DecodeToAsync(file);
        CollectionAssert.AreEqual(A.Payload(1), file.ToArray());
        var final = StoreAudit.Read(space.Store);
        final.RequireClean();
        Assert.IsEmpty(final.References);
        Assert.IsEmpty(final.Files);
        SyntheticEvidence.Write("smtp-process", new
        {
            point, round, interrupt, durable, atExit, filesAtExit, phasesAtExit, smtp.Phases, smtp.CompleteData,
            Accepted = smtp.AcceptedMessages.Count, FilesAtBarrier = audit.Files, FilesAfter = final.Files.Count,
            Owner = RunKey(owner.Job.Run), Peer = RunKey(other.Job.Run), Reader = RunKey(reader.Job.Run),
            Workspace = space.Id,
        });
    }
}
