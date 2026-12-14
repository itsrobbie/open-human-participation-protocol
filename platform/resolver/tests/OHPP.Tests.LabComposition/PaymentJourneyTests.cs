using Bank.Domain.StrictLab;
using Bank.Services.StrictLab;
using System.Text.Json;
using Xunit;

namespace OHPP.Tests.LabComposition;

/// <summary>Only the handoff between actual participants and independently
/// observable durable balance is asserted here. Individual policy matrices
/// live in the per-component tests.</summary>
[Collection("LabCompositionSerial")]
public sealed class PaymentJourneyTests
{
    [Fact] public Task Approve() => ConnectedPayment("approve", 8766, 1);
    [Fact] public Task Deny() => ConnectedPayment("deny", 10000, 0);
    [Fact] public Task Missing() => ConnectedPayment("missing", 10000, 0);

    private static async Task ConnectedPayment(string choice, int finalBalance, int count)
    {
        await using var lab = new ConnectedLab();
        await lab.InitializeAsync();
        using var run = lab.Run;
        await lab.Observe(10000, 0, 0, null);
        await run.Record(choice);
        StrictLabResult outcome;
        if (choice == "approve")
        {
            var body = await run.Appraise();
            var acceptance = await lab.SendIntake(body);
            await lab.Observe(10000, 0, 1, null);
            outcome = await run.Service(38, true).PostAsync(run.Writer);
            Assert.Equal("posted", outcome.Status);
            var recovery = await lab.ReopenBank();
            Assert.Equal(acceptance, (await recovery.AcceptAsync(run.Relay, body)).AcceptanceId);
            var recovered = await recovery.PostAsync(run.Writer);
            Assert.Equal(StrictLabOutcome.RecoveredOriginal, recovered.Outcome);
            Assert.Equal(outcome.Token, recovered.Token);
        }
        else if (choice == "deny")
        {
            Assert.Equal("deny", (await run.Service(35).AppraiseReadAsync(run.Reader)).Decision);
            outcome = await run.Service(37).CancelAsync(run.Officer, run.Command);
            Assert.Equal("cancelled", outcome.Status);
        }
        else
        {
            // Begin, Confirm and a checked frame exist. The producer never
            // delivered its final proof. No local confirmation may release funds.
            Assert.NotNull(run.History.Frame);
            Assert.Null(run.History.Recorded);
            Assert.Equal("pending", JsonSerializer.Deserialize<JsonElement>(
                run.History.Read!.Response.Body).GetProperty("state").GetString());
            Assert.Equal(StrictLabOutcome.Hold, (await run.Service(35).AppraiseReadAsync(run.Reader)).Outcome);
            Assert.Equal(StrictLabOutcome.Hold, (await run.Service(38, true).PostAsync(run.Writer)).Outcome);
            outcome = await run.Service(79).CloseAsync(run.Owner, run.Command);
            Assert.Equal("closed-no-effect", outcome.Status);
        }
        Assert.NotNull(outcome.Token);
        Assert.Equal(StrictLabCodec.TokenCheck.Pass, StrictLabCodec.VerifyEs256(outcome.Token,
            run.Run.Outcome.Kid, "ohpp.pc1.bank-outcome", run.Run.Outcome.Point, 24576, 16384));
        await lab.Observe(finalBalance, count, count, outcome.Status);
    }
}
