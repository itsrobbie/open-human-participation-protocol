using System.Text;
using System.Text.Json;
using Bank.Services.PhoneReview;
using Xunit;

namespace Bank.Tests.Unit.PhoneReview;

public sealed class PhoneReviewTests : IDisposable
{
    private readonly PhoneHost host = new();
    public void Dispose() => host.Dispose();

    [Theory]
    [InlineData("scope")]
    [InlineData("principal")]
    [InlineData("method")]
    [InlineData("target")]
    [InlineData("body")]
    [InlineData("exchange")]
    [InlineData("grant")]
    public async Task Authenticated_request_must_match_the_held_exchange_before_disclosure(string change)
    {
        await host.Open();
        var request = host.GetStart;
        var channel = host.Bind(request);
        host.Channel = change switch
        {
            "scope" => channel with { Scope = channel.Scope with { SubjectId = "other" } },
            "principal" => channel with { Principal = "officer" },
            "grant" => channel with { Purpose = "finish" },
            _ => channel
        };
        var presented = change switch
        {
            "method" => request with { Method = "POST" },
            "target" => request with { Target = request.Target + "?other" },
            "body" => request with { Body = "{}"u8.ToArray() },
            "exchange" => request with { Id = "other" },
            _ => request
        };
        var reply = await host.Service.HandleAsync(presented);
        Assert.Null(reply.Original);
        Assert.Null(reply.Correlation);
        Assert.Equal("not-found", reply.Error);
    }

    [Fact]
    public async Task Mandate_start_and_finish_recover_originals_even_after_lost_acknowledgement()
    {
        await host.Open();
        var first = await host.Send(host.GetStart);
        Assert.Equal(first.Original, (await host.Send(host.GetStart)).Original);
        Assert.Equal(PhoneHost.Digest("enroll-start", first.Original!), first.Commitment);
        var finish = host.Finish(first.Original!);
        host.LoseAck = true;
        var lost = await host.Send(finish);
        Assert.Equal("unavailable", lost.Error);
        Assert.Null(lost.Original);
        var saved = host.State.Admission!;
        Assert.Equal(3u, saved.Counter);
        Assert.Equal(finish.Body, saved.Exchange.Body);
        host.At(400);
        host.KeysAvailable = false;
        var retry = await host.Send(finish with { Id = "resend" });
        Assert.Equal(saved.Grant, retry.Original);
        Assert.Equal("resend", retry.Correlation!.Id);
        Assert.Equal(1, host.Appraisals);
        Assert.Equal(2, host.Writes);
    }

    [Theory]
    [InlineData("wrong-start")]
    [InlineData("wrong-attestation")]
    [InlineData("wrong-signer")]
    [InlineData("bad-point")]
    [InlineData("unknown-version")]
    [InlineData("version-type")]
    [InlineData("proof-type")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("oversize")]
    public async Task Finish_checks_framing_and_possession_before_native_work(string change)
    {
        var start = await host.Start();
        var result = await host.Send(host.Finish(start, change));
        Assert.Null(result.Original);
        Assert.Equal(change == "unknown-version" ? "unsupported" : "invalid", result.Error);
        Assert.Equal(0, host.Appraisals);
        Assert.Null(host.State.Admission);
    }

    [Theory]
    [InlineData("no-verifier")]
    [InlineData("wrong-scope")]
    [InlineData("wrong-hash")]
    [InlineData("reused-key")]
    [InlineData("receipt")]
    [InlineData("exhausted")]
    [InlineData("zero")]
    [InlineData("wrong-app")]
    [InlineData("bad-assertion")]
    [InlineData("bad-signature")]
    public async Task Missing_or_unbound_native_evidence_never_consumes_the_challenge(string fault)
    {
        var finish = host.Finish(await host.Start());
        host.Fault = fault;
        Assert.Null((await host.Send(finish)).Original);
        Assert.Null(host.State.Admission);
        Assert.Equal(1, host.Writes);
    }

    [Fact]
    public async Task Only_an_authenticated_alternate_can_conflict_with_admitted_finish()
    {
        var start = await host.Start();
        await host.Admit(start);
        Assert.Equal("invalid", (await host.Send(host.Finish(start, "wrong-signer"))).Error);
        Assert.Equal("conflict", (await host.Send(host.Finish(start, "alternate"))).Error);
        Assert.Equal(2, host.Writes);
    }

    [Theory]
    [InlineData("officer")]
    [InlineData("storage-response")]
    [InlineData("storage-request")]
    [InlineData("finish-arrival")]
    [InlineData("missing-command")]
    [InlineData("missing-qualification")]
    [InlineData("stale-vendor")]
    [InlineData("lab-clock")]
    [InlineData("unknown-order")]
    [InlineData("lost-custody")]
    [InlineData("not-current")]
    [InlineData("intent")]
    [InlineData("capabilities")]
    [InlineData("registration")]
    [InlineData("terms")]
    [InlineData("floor")]
    [InlineData("wrong-epoch")]
    [InlineData("alias")]
    [InlineData("retired")]
    public async Task Review_requires_held_authority_originals_and_the_active_enrollment(string fault)
    {
        await host.Pending();
        var request = host.Begin;
        host.Disturb(fault);
        Assert.Null((await host.Send(request)).Original);
        Assert.Null(host.State.Begin);
    }

    [Fact]
    public async Task A_signed_instruction_with_a_non_identifier_reference_cannot_be_reviewed()
    {
        await host.Admit(await host.Start());
        host.HoldAttempt("invalid id");
        Assert.Null((await host.Send(host.Begin)).Original);
    }

    [Fact]
    public async Task Reviews_are_once_only_with_exact_request_correlation_and_chained_originals()
    {
        await host.Pending();
        var begin = host.Begin;
        var a = await host.Send(begin);
        Assert.NotNull(a.Original);
        Assert.Equal(begin.Body, a.Correlation!.Body);
        Assert.Equal(PhoneHost.Digest("review-admission", a.Original), a.Commitment);
        Assert.Equal(host.IntentExpiry, PhoneHost.Claims(a.Original).GetProperty("expiresAt").GetInt64());
        var wrong = host.OtherSession();
        Assert.Equal("conflict", (await host.Send(wrong)).Error);
        host.At(68);
        var confirm = host.Confirm(a.Commitment!);
        var b = await host.Send(confirm);
        Assert.NotNull(b.Original);
        var claims = PhoneHost.Claims(b.Original);
        Assert.Equal(a.Commitment, claims.GetProperty("beginDigest").GetString());
        Assert.Equal(host.Now.Hi + 30000, claims.GetProperty("expiresAt").GetInt64());
        Assert.Equal(b.Original, JsonSerializer.Deserialize<JsonElement>(b.Body!).GetProperty("review").GetString());
        host.At(70);
        host.KeysAvailable = false;
        var retry = await host.Send(confirm with { Id = "retry" });
        Assert.Equal(b.Original, retry.Original);
        Assert.Equal("retry", retry.Correlation!.Id);
        Assert.Equal(4, host.Writes);
        host.At(99);
        Assert.Null((await host.Send(confirm)).Original);
    }

    [Theory]
    [InlineData("same-nonce")]
    [InlineData("begin-digest")]
    [InlineData("different-session")]
    [InlineData("lost-begin")]
    [InlineData("changed-intent")]
    [InlineData("changed-caller")]
    [InlineData("reversed")]
    [InlineData("extra")]
    public async Task Confirm_cannot_rebind_a_different_session_or_attempt(string fault)
    {
        await host.Pending();
        var begin = await host.Send(host.Begin);
        host.At(18);
        var request = host.Confirm(begin.Commitment!, fault);
        host.Disturb(fault);
        Assert.Null((await host.Send(request)).Original);
        Assert.Null(host.State.Confirm);
    }

    [Theory]
    [InlineData(0, 1999, false)]
    [InlineData(16, 2001, false)]
    [InlineData(16, 2000, true)]
    [InlineData(64, 999, true)]
    [InlineData(64, 1000, false)]
    [InlineData(65, 0, false)]
    public async Task Begin_bounds_the_whole_trusted_interval(long second, long width, bool succeeds)
    {
        await host.Pending();
        host.At(second, width);
        Assert.Equal(succeeds, (await host.Send(host.Begin)).Original != null);
    }

    [Fact]
    public async Task A_short_remaining_attempt_caps_confirm_even_after_capabilities_expire()
    {
        await host.Pending();
        var begin = await host.Send(host.Begin);
        host.At(300);
        var result = await host.Send(host.Confirm(begin.Commitment!));
        Assert.Equal(host.IntentExpiry, PhoneHost.Claims(result.Original!).GetProperty("expiresAt").GetInt64());
    }

    [Fact]
    public async Task Abandon_is_a_scoped_notice_only_and_fences_further_grants()
    {
        await host.Pending();
        var grant = await host.Send(host.Begin);
        host.At(18);
        var notice = host.Abandon;
        var wrong = notice with { Body = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(notice.Body).Replace("back","cancel")) };
        Assert.Equal("invalid", (await host.Send(wrong)).Error);
        var first = await host.Send(notice);
        Assert.Null(first.Error);
        Assert.Null(first.Original);
        var writes = host.Writes;
        Assert.Null((await host.Send(notice)).Error);
        Assert.Equal(writes, host.Writes);
        Assert.Null((await host.Send(host.Confirm(grant.Commitment!))).Original);
        Assert.Equal("pending", host.Attempt!.State);
        host.Disturb("lost-notice");
        Assert.Equal("unavailable", (await host.Send(host.Begin)).Error);
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("closed-no-effect")]
    [InlineData("posted")]
    public async Task Historical_outcome_verifies_without_a_live_signer_or_enrollment(string arm)
    {
        host.Retain(arm);
        host.KeysAvailable = false;
        var reply = await new PhoneOutcomeReader(host).ReadAsync(host.Reader, host.Operation);
        Assert.Equal(host.Stored!.Tombstone.Digest, reply.Commitment);
    }

    [Theory]
    [InlineData("reader", "not-found")]
    [InlineData("revoked", "not-found")]
    [InlineData("purged", "outcome-purged")]
    [InlineData("role", "unavailable")]
    [InlineData("signer", "unavailable")]
    [InlineData("substitution", "unavailable")]
    [InlineData("revision", "unavailable")]
    [InlineData("links", "unavailable")]
    [InlineData("expired", "unavailable")]
    [InlineData("digest", "unavailable")]
    [InlineData("loss", "unavailable")]
    [InlineData("rollback", "unavailable")]
    public async Task Read_access_and_custody_fail_closed(string change, string error)
    {
        host.Retain("posted", change);
        var reply = await new PhoneOutcomeReader(host).ReadAsync(host.Reader, host.Operation);
        Assert.Equal(error, reply.Error);
        Assert.Null(reply.Original);
    }
}
