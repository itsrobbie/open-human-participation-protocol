using System.Globalization;
using System.Text;
using System.Text.Json;
using FsCheck.Fluent;
using FsCheck.Xunit;
using Xunit;

namespace Bank.Tests.OfflineStrict;

public sealed class StrictEvidenceProperties
{
    [Fact]
    public void CanonicalBytes_FrozenCommitment_MatchesExpectedDigest()
    {
        var fixture = FrozenFixture.Load();
        var evidence = fixture.BuildCanonicalEvidence();
        var commitment = FrozenFixture.Commitment("ohpp.pc1.evidence", evidence);
        Assert.Equal(fixture.ExpectedEvidenceDigest(), commitment);
    }

    /// <summary>Canonical-byte round-trip through the strict verifier serializer.
    /// Variable bounded inputs generate deliberately shuffled-key JSON text with
    /// nested scalar/array bodies. The test builds expected canonical bytes
    /// independently with fixed ordinal key order and invariant numeric text.
    /// FsCheck 3.x: [Property] returns FsCheck.Property via FsCheck.Fluent.Prop.ForAll.
    /// R5B1 GREEN: expected bytes compared with shared-serializer bytes
    /// plus a parse/reserialize round trip.</summary>
    [Property(MaxTest = 20, Replay = "14841471145799691986,10739054971857194435")]
    public FsCheck.Property CanonicalBytes_RoundTripMatchesIndependentReference()
    {
        return Prop.ForAll<ushort>((v) =>
        {
            var a = v;
            // Bounded variable JSON with reversed key order, nested boolean
            // and numeric array. Inputs derive from the invariant value only.
            var count = a;
            var enabled = (a % 2) == 0;
            var label = "k" + (a % 7).ToString(CultureInfo.InvariantCulture);
            var v1 = (ushort)(a % 100);
            var v2 = (ushort)((a + 7) % 100);
            // Deliberately reversed (non-ordinal) key order and whitespace.
            var inputText = "{ \"values\": [ " + v2.ToString(CultureInfo.InvariantCulture) + ", " + v1.ToString(CultureInfo.InvariantCulture) + " ], \"record\": { \"label\": \"" + label + "\", \"enabled\": " + (enabled ? "true" : "false") + ", \"count\": " + count.ToString(CultureInfo.InvariantCulture) + " }, \"flag\": " + (enabled ? "true" : "false") + ", \"a\": " + a.ToString(CultureInfo.InvariantCulture) + " }";
            // Independent expected canonical bytes: fixed ordinal key order,
            // invariant numeric text, constructed without any serializer call.
            var enabledText = PosixBool(enabled);
            var expectedText = "{\"a\":" + a.ToString(CultureInfo.InvariantCulture) + ",\"flag\":" + enabledText + ",\"record\":{\"count\":" + count.ToString(CultureInfo.InvariantCulture) + ",\"enabled\":" + enabledText + ",\"label\":\"" + label + "\"},\"values\":[" + v2.ToString(CultureInfo.InvariantCulture) + "," + v1.ToString(CultureInfo.InvariantCulture) + "]}";
            var expected = Encoding.UTF8.GetBytes(expectedText);
            // Shared serializer applied to the actual noncanonical generated
            // document; independent expected above never calls the serializer.
            using var doc = JsonDocument.Parse(inputText);
            var actual = StrictEvidenceVerifier.WriteOrdinalBytes(doc.RootElement);
            if (!expected.AsSpan().SequenceEqual(actual)) return false;
            using var reparsed = JsonDocument.Parse(actual);
            var again = StrictEvidenceVerifier.WriteOrdinalBytes(reparsed.RootElement);
            return again.AsSpan().SequenceEqual(actual);
        });
    }

    private static string PosixBool(bool v) => v ? "true" : "false";

    // ------------------------------------------------------------------
    // R5A ordered-store model.
    //
    // Independent state model (no gate verdict consulted):
    //   S0 = empty (no initiation recorded)
    //   S1 = recorded (initiation saved, no acceptance, no terminal)
    //   S2 = accepted (acceptance saved, no terminal)
    //   S3 = posted (terminal posted, accepted)
    //   S4a = cancelled with acceptance (terminal cancelled, accepted)
    //   S4b = cancelled without acceptance (terminal cancelled, not accepted)
    //
    // Every step asserts: result Status + id/token + balance +
    // debit count + PersistedCounter + ChallengeConsumed +
    // TerminalMarker + ledger (ReadLedger) balance/debit/marker/token/
    // counter. Model transitions derive only from this table.
    // ------------------------------------------------------------------

    private sealed class OrderedModel
    {
        public int State; // 0,1,2,3,4a=44,4b=45
        public long Balance = 10000;
        public long Debits;
        public uint? Counter;
        public bool Challenge;
        public string? Marker;
        public string? OutcomeToken; // terminal token (posted or cancelled)
        public string AcceptanceId = string.Empty;
        public string OperationId = string.Empty;

        // Observable agreement; S0 has no ledger snapshot (unavailable),
        // so only balance/debit/counter/challenge/marker are asserted.
        // After S1+ the ledger must be found.
        public bool Observe(StrictPaymentGate gate, bool requireLedger)
        {
            if (gate.AvailableMinor != Balance) return false;
            if (gate.LedgerDebitCount != Debits) return false;
            if (gate.PersistedCounter != Counter) return false;
            if (gate.ChallengeConsumed != Challenge) return false;
            if (!string.Equals(gate.TerminalMarker, Marker, StringComparison.Ordinal)) return false;
            if (requireLedger)
            {
                var ledger = gate.ReadLedger();
                if (ledger.Status != "found") return false;
                if (ledger.BalanceMinor != Balance) return false;
                if (ledger.DebitCount != Debits) return false;
                if (!string.Equals(ledger.Marker, Marker, StringComparison.Ordinal)) return false;
                if (!string.Equals(ledger.OutcomeToken, OutcomeToken, StringComparison.Ordinal)) return false;
                if (ledger.PersistedCounter != Counter) return false;
            }
            else
            {
                var ledger = gate.ReadLedger();
                if (ledger.Status != "unavailable") return false;
            }
            return true;
        }
    }

    /// <summary>Ordered-store model agreement (R5A): generated bounded
    /// operation sequences must agree with the independent OrderedModel
    /// on state, counter, challenge, ledger and returned identity after
    /// EVERY step, including terminal paths. Replay pins the actual
    /// failing FsCheck seed pair from the pre-repair run so the run is
    /// reproducible.</summary>
    [Property(MaxTest = 8, Replay = "14841471145799691986,10739054971857194435")]
    public FsCheck.Property RepeatedDelivery_ModelAgreesWithOrderedStore()
    {
        return Prop.ForAll<ushort>((seed) =>
        {
            var fixture = FrozenFixture.Load();
            var context = fixture.IndependentContext();
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-prop-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var model = new OrderedModel();
                var originator = new AuthenticatedIdentity("originator", context.Scope);
                var relay = new AuthenticatedIdentity("relay-resolver", context.Scope);
                var canceller = new AuthenticatedIdentity("cancel-officer", context.Scope);
                using var gate = new StrictPaymentGate(dir, context);
                var initiation = InitiationBytesForProp(fixture);
                var frame = fixture.BuildPositiveCompleteFrame();
                var bad = fixture.BuildCompleteFrameForCase("wrongIntent");
                var rng = new System.Random(seed);
                var opNames = new[] { "record", "valid", "retry", "invalid", "post", "cancel" };
                var count = 1 + (seed % 9);
                var ledgerRequired = false;
                for (var i = 0; i < count; i++)
                {
                    var op = opNames[rng.Next(opNames.Length)];
                    if (op == "record")
                    {
                        var r = gate.RecordInitiation(initiation, originator);
                        if (model.State == 0)
                        {
                            if (r.Status != "recorded") return false;
                            if (r.OperationId != context.OperationId) return false;
                            model.State = 1;
                            model.OperationId = r.OperationId;
                            ledgerRequired = true;
                        }
                        else
                        {
                            // Exact initiation replay is recorded in every later state
                            // (Record has no terminal branch).
                            if (r.Status != "recorded") return false;
                            if (r.OperationId != model.OperationId) return false;
                        }
                    }
                    else if (op == "valid" || op == "retry")
                    {
                        // Both deliver the same positive frame. Observable
                        // outcome depends only on model state, not on the
                        // op label. After S3/S4a the saved acceptance has
                        // precedence over the terminal check, so the exact
                        // retry still returns accepted (never not-current).
                        var a = gate.AcceptEvidence(frame, relay);
                        if (model.State == 0)
                        {
                            if (a.Status != "invalid" || a.AcceptanceId != string.Empty) return false;
                        }
                        else if (model.State == 1)
                        {
                            if (a.Status != "accepted") return false;
                            if (string.IsNullOrWhiteSpace(a.AcceptanceId)) return false;
                            model.State = 2;
                            model.AcceptanceId = a.AcceptanceId;
                            model.Counter = 7u;
                        }
                        else if (model.State == 45)
                        {
                            if (a.Status != "not-current" || a.AcceptanceId != string.Empty) return false;
                        }
                        else
                        {
                            // S2, S3, S4a: exact saved retry, even after terminal.
                            if (a.Status != "accepted" || a.AcceptanceId != model.AcceptanceId) return false;
                        }
                    }
                    else if (op == "invalid")
                    {
                        var b = gate.AcceptEvidence(bad, relay);
                        if (model.State == 45)
                        {
                            // Dispatchable framing with no saved acceptance
                            // and terminal is not-current, never invalid.
                            if (b.Status != "not-current" || b.AcceptanceId != string.Empty) return false;
                        }
                        else if (model.State == 0)
                        {
                            if (b.Status != "invalid" || b.AcceptanceId != string.Empty) return false;
                        }
                        else
                        {
                            // S1: Verify Invalid. S2/S3/S4a: non-exact bytes,
                            // Verify Invalid, saved id never exposed.
                            if (b.Status != "invalid" || b.AcceptanceId != string.Empty) return false;
                        }
                    }
                    else if (op == "post")
                    {
                        var posted = gate.PostAccepted(context.OperationId, context);
                        if (model.State == 2)
                        {
                            if (posted.Status != "posted") return false;
                            if (string.IsNullOrWhiteSpace(posted.OutcomeToken)) return false;
                            model.State = 3;
                            model.Balance = 8766;
                            model.Debits = 1;
                            model.Challenge = true;
                            model.Marker = "posted:" + context.OperationId + ":" + context.Revision + ":fixture-post-terminal:fixture-posting";
                            model.OutcomeToken = posted.OutcomeToken;
                        }
                        else if (model.State == 3)
                        {
                            if (posted.Status != "posted" || posted.OutcomeToken != model.OutcomeToken) return false;
                        }
                        else if (model.State == 44)
                        {
                            if (posted.Status != "cancelled" || posted.OutcomeToken != model.OutcomeToken) return false;
                        }
                        else
                        {
                            // S0/S1/S4b: no acceptance, so invalid even when
                            // terminal cancelled (acceptance check precedes
                            // the terminal check in the gate).
                            if (posted.Status != "invalid" || posted.OutcomeToken != string.Empty) return false;
                        }
                    }
                    else if (op == "cancel")
                    {
                        var c = gate.Cancel(context.OperationId, canceller);
                        if (model.State == 0)
                        {
                            if (c.Status != "invalid" || c.OutcomeToken != string.Empty) return false;
                        }
                        else if (model.State == 1)
                        {
                            if (c.Status != "cancelled") return false;
                            if (string.IsNullOrWhiteSpace(c.OutcomeToken)) return false;
                            model.State = 45;
                            model.Marker = "cancelled:" + context.OperationId + ":" + context.Revision + ":fixture-cancel-terminal";
                            model.OutcomeToken = c.OutcomeToken;
                            // Counter stays null, challenge false, balance 10000.
                        }
                        else if (model.State == 2)
                        {
                            if (c.Status != "cancelled") return false;
                            if (string.IsNullOrWhiteSpace(c.OutcomeToken)) return false;
                            model.State = 44;
                            model.Marker = "cancelled:" + context.OperationId + ":" + context.Revision + ":fixture-cancel-terminal";
                            model.OutcomeToken = c.OutcomeToken;
                        }
                        else if (model.State == 3)
                        {
                            if (c.Status != "posted" || c.OutcomeToken != model.OutcomeToken) return false;
                        }
                        else if (model.State == 44 || model.State == 45)
                        {
                            if (c.Status != "cancelled" || c.OutcomeToken != model.OutcomeToken) return false;
                        }
                    }
                    if (!model.Observe(gate, ledgerRequired)) return false;
                }
                if (!model.Observe(gate, ledgerRequired)) return false;
                return true;
            }
            finally
            {
                try { StrictPaymentGate.ClearSharedStoreForTest(dir); } catch { }
                try { OfflineLedgerStore.ClearSharedGateForTest(dir); } catch { }
                try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public void OrderedModel_CancelFromRecordedBeforeAcceptance_IsNotCurrent()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-prop-det-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            using var gate = new StrictPaymentGate(dir, context);
            Assert.Equal("recorded", gate.RecordInitiation(InitiationBytesForProp(fixture), new AuthenticatedIdentity("originator", context.Scope)).Status);
            var cancelled = gate.Cancel(context.OperationId, new AuthenticatedIdentity("cancel-officer", context.Scope));
            Assert.Equal("cancelled", cancelled.Status);
            Assert.False(string.IsNullOrWhiteSpace(cancelled.OutcomeToken));
            var first = gate.AcceptEvidence(fixture.BuildPositiveCompleteFrame(), new AuthenticatedIdentity("relay-resolver", context.Scope));
            Assert.Equal("not-current", first.Status);
            Assert.Equal(string.Empty, first.AcceptanceId);
            Assert.Equal(10000, gate.AvailableMinor);
            Assert.Equal(0, gate.LedgerDebitCount);
            Assert.Null(gate.PersistedCounter);
            Assert.False(gate.ChallengeConsumed);
            Assert.Equal(cancelled.OutcomeToken, gate.ReadLedger().OutcomeToken);
            Assert.Equal("found", gate.ReadLedger().Status);
        }
        finally { try { System.IO.Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void OrderedModel_SavedExactRetryAfterTerminal_ReturnsOriginal()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-prop-det-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            using var gate = new StrictPaymentGate(dir, context);
            Assert.Equal("recorded", gate.RecordInitiation(InitiationBytesForProp(fixture), new AuthenticatedIdentity("originator", context.Scope)).Status);
            var frame = fixture.BuildPositiveCompleteFrame();
            var accepted = gate.AcceptEvidence(frame, new AuthenticatedIdentity("relay-resolver", context.Scope));
            Assert.Equal("accepted", accepted.Status);
            var cancelled = gate.Cancel(context.OperationId, new AuthenticatedIdentity("cancel-officer", context.Scope));
            Assert.Equal("cancelled", cancelled.Status);
            var retry = gate.AcceptEvidence(frame, new AuthenticatedIdentity("relay-resolver", context.Scope));
            Assert.Equal("accepted", retry.Status);
            Assert.Equal(accepted.AcceptanceId, retry.AcceptanceId);
            Assert.Equal(10000, gate.AvailableMinor);
            Assert.Equal(0, gate.LedgerDebitCount);
            Assert.Equal(7u, gate.PersistedCounter);
            Assert.Equal(cancelled.OutcomeToken, gate.ReadLedger().OutcomeToken);
        }
        finally { try { System.IO.Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void OrderedModel_PostedAndCancelledReplays_ExactToken()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-prop-det-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            using var gate = new StrictPaymentGate(dir, context);
            Assert.Equal("recorded", gate.RecordInitiation(InitiationBytesForProp(fixture), new AuthenticatedIdentity("originator", context.Scope)).Status);
            var accepted = gate.AcceptEvidence(fixture.BuildPositiveCompleteFrame(), new AuthenticatedIdentity("relay-resolver", context.Scope));
            Assert.Equal("accepted", accepted.Status);
            var posted = gate.PostAccepted(context.OperationId, context);
            Assert.Equal("posted", posted.Status);
            var repeat = gate.PostAccepted(context.OperationId, context);
            Assert.Equal("posted", repeat.Status);
            Assert.Equal(posted.OutcomeToken, repeat.OutcomeToken);
            var cancelAfterPost = gate.Cancel(context.OperationId, new AuthenticatedIdentity("cancel-officer", context.Scope));
            Assert.Equal("posted", cancelAfterPost.Status);
            Assert.Equal(posted.OutcomeToken, cancelAfterPost.OutcomeToken);
            Assert.Equal(8766, gate.AvailableMinor);
            Assert.Equal(1, gate.LedgerDebitCount);
            Assert.True(gate.ChallengeConsumed);
            Assert.Equal(7u, gate.PersistedCounter);
        }
        finally { try { System.IO.Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void OrderedModel_InvalidNoMutationAtEachPhase()
    {
        var fixture = FrozenFixture.Load();
        var context = fixture.IndependentContext();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ohpp-prop-det-" + System.Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            using var gate = new StrictPaymentGate(dir, context);
            var bad = fixture.BuildCompleteFrameForCase("wrongIntent");
            var relay = new AuthenticatedIdentity("relay-resolver", context.Scope);
            // S0
            Assert.Equal("invalid", gate.AcceptEvidence(bad, relay).Status);
            Assert.Equal(10000, gate.AvailableMinor);
            Assert.Equal(0, gate.LedgerDebitCount);
            Assert.Equal("recorded", gate.RecordInitiation(InitiationBytesForProp(fixture), new AuthenticatedIdentity("originator", context.Scope)).Status);
            // S1
            Assert.Equal("invalid", gate.AcceptEvidence(bad, relay).Status);
            Assert.Equal(10000, gate.AvailableMinor);
            Assert.Equal(0, gate.LedgerDebitCount);
            Assert.Null(gate.PersistedCounter);
            var accepted = gate.AcceptEvidence(fixture.BuildPositiveCompleteFrame(), relay);
            Assert.Equal("accepted", accepted.Status);
            // S2
            Assert.Equal("invalid", gate.AcceptEvidence(bad, relay).Status);
            Assert.Equal(10000, gate.AvailableMinor);
            Assert.Equal(0, gate.LedgerDebitCount);
            Assert.Equal(7u, gate.PersistedCounter);
        }
        finally { try { System.IO.Directory.Delete(dir, recursive: true); } catch { } }
    }

    private static byte[] InitiationBytesForProp(FrozenFixture fixture)
    {
        var initiation = fixture.Appendix.RootElement.GetProperty("input").GetProperty("initiation");
        using var ms = new MemoryStream();
        using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            WriteOrdinalProp(w, initiation);
        }

        return ms.ToArray();
    }

    private static void WriteOrdinalProp(System.Text.Json.Utf8JsonWriter w, System.Text.Json.JsonElement el)
    {
        switch (el.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                w.WriteStartObject();
                var props = new List<System.Text.Json.JsonProperty>();
                foreach (var p in el.EnumerateObject()) props.Add(p);
                props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                foreach (var p in props)
                {
                    w.WritePropertyName(p.Name);
                    WriteOrdinalProp(w, p.Value);
                }

                w.WriteEndObject();
                break;
            case System.Text.Json.JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in el.EnumerateArray()) WriteOrdinalProp(w, item);
                w.WriteEndArray();
                break;
            case System.Text.Json.JsonValueKind.String: w.WriteStringValue(el.GetString()); break;
            case System.Text.Json.JsonValueKind.Number: if (el.TryGetInt64(out var n)) w.WriteNumberValue(n); else w.WriteRawValue(el.GetRawText()); break;
            case System.Text.Json.JsonValueKind.True: w.WriteBooleanValue(true); break;
            case System.Text.Json.JsonValueKind.False: w.WriteBooleanValue(false); break;
            case System.Text.Json.JsonValueKind.Null: w.WriteNullValue(); break;
        }
    }

    /// <summary>Any material change to independent terms must stop the
    /// positive frame from appraising Affirmative. For each generated
    /// nonzero shift the generated cases assign that shift separately
    /// to changed amount, fee, total, destination revision and currency
    /// (plus a still-well-shaped coherent amount+total pair) against the
    /// exact frozen original frame. Each generated draw runs the named
    /// mappings in a small loop so coverage comes from the named
    /// mappings, never from gate state. Unchanged reference stays
    /// Affirmative under the same generator.</summary>
    [Property(MaxTest = 20, Replay = "14841471145799691986,10739054971857194435")]
    public FsCheck.Property ExactTerms_AnyMaterialChangeCannotAuthorize()
    {
        return Prop.ForAll<short>((delta) =>
        {
            var fixture = FrozenFixture.Load();
            var frame = fixture.BuildPositiveCompleteFrame();
            var context = fixture.IndependentContext();
            var shift = (long)delta + 1;
            if (shift < 0) shift = -shift;
            if (shift == 0) shift = 1;
            // Positive-control gate: the unchanged reference still
            // appraises Affirmative.
            if (StrictEvidenceVerifier.Verify(frame, context) != StrictAppraisal.Affirmative)
            {
                return false;
            }
            var terms = context.Terms;
            // Separate field mappings for each generated shift, plus a
            // coherent amount+total pair in the same draw. Each case is
            // assessed against the exact frozen original frame. Never
            // yields the expected outcome by consulting gate state.
            var cases = new FixtureTerms[]
            {
                terms with { Amount = terms.Amount + shift },
                terms with { Fee = terms.Fee + shift },
                terms with { Total = terms.Total + shift },
                terms with { DestinationRevision = terms.DestinationRevision + (int)shift },
                terms with { Currency = terms.Currency + shift.ToString(CultureInfo.InvariantCulture) },
                terms with { Amount = terms.Amount + shift, Total = terms.Total + shift },
            };
            foreach (var mutatedTerms in cases)
            {
                var mutated = context with { Terms = mutatedTerms };
                if (StrictEvidenceVerifier.Verify(frame, mutated) != StrictAppraisal.Invalid)
                {
                    return false;
                }
            }
            return true;
        });
    }
}
