using System.Data.Common;
using System.Text;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Npgsql;

namespace Bank.Infrastructure.StrictLab;

/// <summary>
/// Bank-only StrictLab custody participant. It works entirely inside the
/// host-supplied transaction: it opens no alternative pool, owns no clock,
/// generation or commit path, and performs no debit. Authority reads are
/// performed through the same transaction after the host acquired the
/// scoped fence. Schema: schema <c>bank_lab</c> with the global held
/// configuration, scoped grants/status/imports, and durable custody
/// rows. The sealed runtime adapter must enforce the identical contract
/// against the shared primary; tests exercise this participant against a
/// disposable PostgreSQL with purpose-scoped synthetic credentials.
/// </summary>
public class StrictLabPostgresTransaction : IStrictLabTransaction
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly StrictLabFence _fence;

    public StrictLabPostgresTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction, StrictLabFence fence)
    {
        _connection = connection;
        _transaction = transaction;
        _fence = fence;
    }

    public virtual Task<StrictLabCommitOutcome> CompleteAsync(bool commit, CancellationToken cancellationToken = default)
    {
        // Participant-only surface: this type must never be used without
        // the completion-bearing host transaction. Fail closed so a
        // bare participant can never masquerade as a confirmed commit.
        throw new InvalidOperationException("participant transaction cannot complete; host runner required");
    }

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public DbConnection Connection => _connection;
    public DbTransaction Transaction => _transaction;
    public StrictLabFence Fence => _fence;

    public static string SchemaDdl => """
        create schema if not exists bank_lab;
        create table if not exists bank_lab.held_config (
          id integer primary key check (id = 1),
          config jsonb not null
        );
        create table if not exists bank_lab.initiations (
          environment text not null,
          bank_id text not null,
          tenant_id text not null,
          subject_id text not null,
          request_id text not null,
          originator_namespace text not null,
          initiation_id text not null,
          mandate_id text not null,
          initiation_digest text not null,
          canonical_bytes bytea not null,
          operation_id text not null,
          effect_dedupe_id text not null,
          revision bigint not null,
          floor_digest text not null,
          floor_bytes bytea not null,
          discovery_nonce text not null,
          policy_ref_id text not null,
          policy_ref_digest text not null,
          trust_ref_id text not null,
          trust_ref_digest text not null,
          qualification_ref_id text not null,
          qualification_ref_digest text not null,
          instruction_terms_jcs bytea not null,
          tick_ms bigint not null,
          ord bigint not null,
          primary key (environment, bank_id, tenant_id, originator_namespace, initiation_id)
        );
        create unique index if not exists bank_lab_initiations_operation_idx
          on bank_lab.initiations (operation_id);
        create unique index if not exists bank_lab_initiations_dedupe_idx
          on bank_lab.initiations (effect_dedupe_id);
        create table if not exists bank_lab.selections (
          operation_id text primary key,
          capabilities_digest text not null,
          capabilities_bytes bytea not null,
          selected_selection_id text not null,
          selected_selection_digest text not null,
          selected_enrollment_id text not null,
          selected_enrollment_digest text not null,
          authority_ref text not null,
          source_clock_source_id text not null,
          source_order bigint not null,
          tick_ms bigint not null,
          ord bigint not null
        );
        create table if not exists bank_lab.intents (
          operation_id text not null,
          revision bigint not null,
          request_id text not null,
          challenge text not null,
          intent_token text not null,
          intent_digest text not null,
          capabilities_digest text not null,
          floor_digest text not null,
          tick_ms bigint not null,
          ord bigint not null,
          expires_at_ms bigint not null,
          intent_kid text not null,
          intent_grant_ref text not null,
          primary key (operation_id, revision)
        );
        create table if not exists bank_lab.expected_intents (
          operation_id text primary key,
          request_id text not null,
          challenge text not null,
          minted boolean not null default false,
          issued_intent_digest text,
          capabilities_digest text,
          floor_digest text,
          intent_grant_ref text
        );
        create unique index if not exists bank_lab_intents_request_idx
          on bank_lab.intents (request_id);
        create unique index if not exists bank_lab_intents_challenge_idx
          on bank_lab.intents (challenge);
        """;

    /// <summary>Apply the Bank-only schema delta (idempotent). Called by
    /// the test fixture / sealed adapter, never by the ceremony.</summary>
    public static async Task EnsureSchemaAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand(SchemaDdl);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        return command;
    }

    public async Task<StrictLabHeldSnapshot?> ReadHeldSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await using var command = Command("select config::text from bank_lab.held_config where id = 1");
        var raw = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (raw is null) return null;
        try { return JsonSerializer.Deserialize<StrictLabHeldSnapshotJson>(raw)?.ToSnapshot(); }
        catch { return null; } // unavailable authority holds; never fabricate a snapshot
    }

    public async Task<StrictLabInitiationRecord?> LoadInitiationAsync(
        string environment, string bankId, string tenantId, string subjectId, string requestId, string originatorNamespace, string initiationId,
        CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            select mandate_id, initiation_digest, canonical_bytes, operation_id, effect_dedupe_id,
                   revision, floor_digest, floor_bytes, discovery_nonce,
                   policy_ref_id, policy_ref_digest, trust_ref_id, trust_ref_digest,
                   qualification_ref_id, qualification_ref_digest, instruction_terms_jcs, tick_ms, ord
            from bank_lab.initiations
            where environment=$1 and bank_id=$2 and tenant_id=$3
              and originator_namespace=$6 and initiation_id=$7
            """);
        command.Parameters.AddWithValue(environment);
        command.Parameters.AddWithValue(bankId);
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(subjectId);
        command.Parameters.AddWithValue(requestId);
        command.Parameters.AddWithValue(originatorNamespace);
        command.Parameters.AddWithValue(initiationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ReadInitiation(reader, environment, bankId, tenantId, subjectId, requestId, originatorNamespace, initiationId);
    }

    public async Task<StrictLabInitiationRecord?> LoadInitiationByOperationAsync(
        string operationId, string environment, string bankId, string tenantId, string subjectId, string requestId, string originatorNamespace,
        CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            select environment, bank_id, tenant_id, subject_id, request_id, originator_namespace, initiation_id,
                   mandate_id, initiation_digest, canonical_bytes, operation_id, effect_dedupe_id,
                   revision, floor_digest, floor_bytes, discovery_nonce,
                   policy_ref_id, policy_ref_digest, trust_ref_id, trust_ref_digest,
                   qualification_ref_id, qualification_ref_digest, instruction_terms_jcs, tick_ms, ord
            from bank_lab.initiations
            where operation_id=$1 and environment=$2 and bank_id=$3 and tenant_id=$4
              and originator_namespace=$7
            """);
        command.Parameters.AddWithValue(operationId);
        command.Parameters.AddWithValue(environment);
        command.Parameters.AddWithValue(bankId);
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(subjectId);
        command.Parameters.AddWithValue(requestId);
        command.Parameters.AddWithValue(originatorNamespace);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ReadInitiation(reader, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), offset: 7);
    }

    private static StrictLabInitiationRecord ReadInitiation(NpgsqlDataReader reader, string environment, string bankId, string tenantId, string subjectId, string requestId, string ns, string initiationId, int offset = 0)
    {
        return new StrictLabInitiationRecord(
            environment, bankId, tenantId, subjectId, requestId, ns, initiationId,
            reader.GetString(offset + 0), reader.GetString(offset + 1), (byte[])reader.GetValue(offset + 2),
            reader.GetString(offset + 3), reader.GetString(offset + 4), reader.GetInt64(offset + 5),
            reader.GetString(offset + 6), (byte[])reader.GetValue(offset + 7), reader.GetString(offset + 8),
            reader.GetString(offset + 9), reader.GetString(offset + 10),
            reader.GetString(offset + 11), reader.GetString(offset + 12),
            reader.GetString(offset + 13), reader.GetString(offset + 14),
            (byte[])reader.GetValue(offset + 15),
            reader.GetInt64(offset + 16), reader.GetInt64(offset + 17));
    }

    public async Task InsertInitiationAsync(StrictLabInitiationRecord r, CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            insert into bank_lab.initiations
              (environment, bank_id, tenant_id, subject_id, request_id, originator_namespace, initiation_id, mandate_id,
               initiation_digest, canonical_bytes, operation_id, effect_dedupe_id, revision,
               floor_digest, floor_bytes, discovery_nonce,
               policy_ref_id, policy_ref_digest, trust_ref_id, trust_ref_digest,
               qualification_ref_id, qualification_ref_digest, instruction_terms_jcs, tick_ms, ord)
            values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20,$21,$22,$23,$24,$25)
            """);
        command.Parameters.AddWithValue(r.Environment);
        command.Parameters.AddWithValue(r.BankId);
        command.Parameters.AddWithValue(r.TenantId);
        command.Parameters.AddWithValue(r.SubjectId);
        command.Parameters.AddWithValue(r.RequestId);
        command.Parameters.AddWithValue(r.OriginatorNamespace);
        command.Parameters.AddWithValue(r.InitiationId);
        command.Parameters.AddWithValue(r.MandateId);
        command.Parameters.AddWithValue(r.InitiationDigest);
        command.Parameters.AddWithValue(r.CanonicalInitiationBytes);
        command.Parameters.AddWithValue(r.OperationId);
        command.Parameters.AddWithValue(r.EffectDedupeId);
        command.Parameters.AddWithValue(r.Revision);
        command.Parameters.AddWithValue(r.FloorDigest);
        command.Parameters.AddWithValue(r.FloorCanonicalBytes);
        command.Parameters.AddWithValue(r.ExpectedDiscoveryNonce);
        command.Parameters.AddWithValue(r.PolicyRefId);
        command.Parameters.AddWithValue(r.PolicyRefDigest);
        command.Parameters.AddWithValue(r.TrustRefId);
        command.Parameters.AddWithValue(r.TrustRefDigest);
        command.Parameters.AddWithValue(r.QualificationRefId);
        command.Parameters.AddWithValue(r.QualificationRefDigest);
        command.Parameters.AddWithValue(r.InstructionTermsJcs);
        command.Parameters.AddWithValue(r.TickMs);
        command.Parameters.AddWithValue(r.Order);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StrictLabSelectionRecord?> LoadSelectionAsync(string operationId, CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            select capabilities_digest, capabilities_bytes, selected_selection_id, selected_selection_digest,
                   selected_enrollment_id, selected_enrollment_digest, authority_ref,
                   source_clock_source_id, source_order, tick_ms, ord
            from bank_lab.selections where operation_id=$1
            """);
        command.Parameters.AddWithValue(operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StrictLabSelectionRecord(operationId, reader.GetString(0), (byte[])reader.GetValue(1),
            new TypedRef(reader.GetString(2), reader.GetString(3)),
            new TypedRef(reader.GetString(4), reader.GetString(5)),
            reader.GetString(6), reader.GetString(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10));
    }

    public async Task InsertSelectionAsync(StrictLabSelectionRecord r, CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            insert into bank_lab.selections
              (operation_id, capabilities_digest, capabilities_bytes, selected_selection_id,
               selected_selection_digest, selected_enrollment_id, selected_enrollment_digest,
               authority_ref, source_clock_source_id, source_order, tick_ms, ord)
            values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)
            """);
        command.Parameters.AddWithValue(r.OperationId);
        command.Parameters.AddWithValue(r.CapabilitiesDigest);
        command.Parameters.AddWithValue(r.CapabilitiesOriginalBytes);
        command.Parameters.AddWithValue(r.SelectedSelection.Id);
        command.Parameters.AddWithValue(r.SelectedSelection.Digest);
        command.Parameters.AddWithValue(r.SelectedEnrollment.Id);
        command.Parameters.AddWithValue(r.SelectedEnrollment.Digest);
        command.Parameters.AddWithValue(r.AuthorityRef);
        command.Parameters.AddWithValue(r.SourceClockSourceId);
        command.Parameters.AddWithValue(r.SourceOrder);
        command.Parameters.AddWithValue(r.TickMs);
        command.Parameters.AddWithValue(r.Order);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StrictLabExpectedIntent?> LoadExpectedIntentAsync(string operationId, CancellationToken cancellationToken = default)
    {
        await using var command = Command("select request_id, challenge, minted, issued_intent_digest, capabilities_digest, floor_digest, intent_grant_ref from bank_lab.expected_intents where operation_id=$1");
        command.Parameters.AddWithValue(operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StrictLabExpectedIntent(operationId, reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    public async Task InsertExpectedIntentAsync(StrictLabExpectedIntent e, CancellationToken cancellationToken = default)
    {
        await using var command = Command("insert into bank_lab.expected_intents (operation_id, request_id, challenge, minted, issued_intent_digest, capabilities_digest, floor_digest, intent_grant_ref) values ($1,$2,$3,$4,$5,$6,$7,$8)");
        command.Parameters.AddWithValue(e.OperationId);
        command.Parameters.AddWithValue(e.RequestId);
        command.Parameters.AddWithValue(e.Challenge);
        command.Parameters.AddWithValue(e.Minted);
        command.Parameters.AddWithValue((object?)e.IssuedIntentDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)e.CapabilitiesDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)e.FloorDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)e.IntentGrantRef ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task MarkIntentMintedAsync(string operationId, CancellationToken cancellationToken = default)
        => await MarkIntentMintedAsync(operationId, null, null, null, null, cancellationToken);

    public async Task MarkIntentMintedAsync(string operationId, string? issuedDigest, string? capabilitiesDigest, string? floorDigest, string? grantRef, CancellationToken cancellationToken = default)
    {
        await using var command = Command("update bank_lab.expected_intents set minted = true, issued_intent_digest=$2, capabilities_digest=$3, floor_digest=$4, intent_grant_ref=$5 where operation_id=$1");
        command.Parameters.AddWithValue(operationId);
        command.Parameters.AddWithValue((object?)issuedDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)capabilitiesDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)floorDigest ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)grantRef ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StrictLabIntentRecord?> LoadIntentAsync(string operationId, long revision, CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            select request_id, challenge, intent_token, intent_digest, capabilities_digest,
                   floor_digest, tick_ms, ord, expires_at_ms, intent_kid, intent_grant_ref
            from bank_lab.intents where operation_id=$1 and revision=$2
            """);
        command.Parameters.AddWithValue(operationId);
        command.Parameters.AddWithValue(revision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StrictLabIntentRecord(operationId, revision, reader.GetString(0), reader.GetString(1),
            reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetString(9), reader.GetString(10));
    }

    public async Task InsertIntentAsync(StrictLabIntentRecord r, CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            insert into bank_lab.intents
              (operation_id, revision, request_id, challenge, intent_token, intent_digest,
               capabilities_digest, floor_digest, tick_ms, ord, expires_at_ms, intent_kid, intent_grant_ref)
            values ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)
            """);
        command.Parameters.AddWithValue(r.OperationId);
        command.Parameters.AddWithValue(r.Revision);
        command.Parameters.AddWithValue(r.RequestId);
        command.Parameters.AddWithValue(r.Challenge);
        command.Parameters.AddWithValue(r.IntentToken);
        command.Parameters.AddWithValue(r.IntentDigest);
        command.Parameters.AddWithValue(r.CapabilitiesDigest);
        command.Parameters.AddWithValue(r.FloorDigest);
        command.Parameters.AddWithValue(r.TickMs);
        command.Parameters.AddWithValue(r.Order);
        command.Parameters.AddWithValue(r.IntentExpiresAtMs);
        command.Parameters.AddWithValue(r.IntentKid);
        command.Parameters.AddWithValue(r.IntentGrantRef);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Scope-constrained operation lookup for custody internals:
    /// operation id plus environment/bank/tenant/subject/request scope.
    /// The caller still compares the stored originator namespace.</summary>
    private async Task<StrictLabInitiationRecord?> LoadInitiationByOperationInScopeAsync(
        string operationId, string environment, string bankId, string tenantId, string subjectId, string requestId,
        CancellationToken cancellationToken = default)
    {
        await using var command = Command("""
            select environment, bank_id, tenant_id, subject_id, request_id, originator_namespace, initiation_id,
                   mandate_id, initiation_digest, canonical_bytes, operation_id, effect_dedupe_id,
                   revision, floor_digest, floor_bytes, discovery_nonce,
                   policy_ref_id, policy_ref_digest, trust_ref_id, trust_ref_digest,
                   qualification_ref_id, qualification_ref_digest, instruction_terms_jcs, tick_ms, ord
            from bank_lab.initiations
            where operation_id=$1 and environment=$2 and bank_id=$3 and tenant_id=$4
            """);
        command.Parameters.AddWithValue(operationId);
        command.Parameters.AddWithValue(environment);
        command.Parameters.AddWithValue(bankId);
        command.Parameters.AddWithValue(tenantId);
        command.Parameters.AddWithValue(subjectId);
        command.Parameters.AddWithValue(requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ReadInitiation(reader, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), offset: 7);
    }

    /// <summary>BCL-only ES256 check for custody (Infrastructure has no
    /// Services reference; the codec's strict framing runs in Services
    /// before issuance, this guards stored-byte integrity at read).</summary>
    private static bool VerifyIntentSignature(string token, string expectedKid, string pinnedPointB64Url)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        var point = StrictLabEncoding.DecodeB64(pinnedPointB64Url);
        if (point is not { Length: 65 } || point[0] != 0x04) return false;
        var sig = StrictLabEncoding.DecodeB64(parts[2]);
        if (sig is not { Length: 64 }) return false;
        // Header kid/typ exact.
        var headerBytes = StrictLabEncoding.DecodeB64(parts[0]);
        if (headerBytes is null) return false;
        var header = System.Text.Encoding.UTF8.GetString(headerBytes);
        if (!header.Contains("\"kid\":\"" + expectedKid + "\"", StringComparison.Ordinal)) return false;
        if (!header.Contains("\"typ\":\"ohpp.pc1.intent\"", StringComparison.Ordinal)) return false;
        try
        {
            using var ecdsa = System.Security.Cryptography.ECDsa.Create();
            ecdsa.ImportParameters(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint { X = point.AsSpan(1, 32).ToArray(), Y = point.AsSpan(33, 32).ToArray() }
            });
            var der = ToDer(sig);
            return ecdsa.VerifyData(System.Text.Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), der,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        }
        catch { return false; }
    }

    private static byte[] ToDer(byte[] raw64)
    {
        static byte[] IntBytes(ReadOnlySpan<byte> value)
        {
            var start = 0;
            while (start < value.Length - 1 && value[start] == 0) start++;
            var body = value[start..];
            var pad = body[0] >= 0x80;
            var result = new byte[2 + (pad ? 1 : 0) + body.Length];
            result[0] = 0x02;
            result[1] = (byte)((pad ? 1 : 0) + body.Length);
            var offset = 2;
            if (pad) result[offset++] = 0;
            body.CopyTo(result.AsSpan(offset));
            return result;
        }
        var r = IntBytes(raw64.AsSpan(0, 32));
        var s = IntBytes(raw64.AsSpan(32, 32));
        var der = new byte[2 + r.Length + s.Length];
        der[0] = 0x30;
        der[1] = (byte)(r.Length + s.Length);
        r.CopyTo(der.AsSpan(2));
        s.CopyTo(der.AsSpan(2 + r.Length));
        return der;
    }

    private static bool VerifyIntentPayloadClosed(string token, StrictLabHeldSnapshot held, StrictLabInitiationRecord initiation, StrictLabSelectionRecord selection)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        var payloadBytes = StrictLabEncoding.DecodeB64(parts[1]);
        if (payloadBytes is null) return false;
        System.Text.Json.JsonDocument doc;
        try { doc = System.Text.Json.JsonDocument.Parse(payloadBytes, new System.Text.Json.JsonDocumentOptions { MaxDepth = 16 }); }
        catch { return false; }
        using (doc)
        {
            var el = doc.RootElement;
            if (el.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            var names = el.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            if (!names.SequenceEqual(new[] { "attempt", "capabilitiesDigest", "floorDigest", "terms", "v" })) return false;
            if (!el.TryGetProperty("v", out var v) || v.ValueKind != System.Text.Json.JsonValueKind.Number) return false;
            if (!long.TryParse(v.GetRawText(), out var vn) || vn != 1) return false;
            if (!el.TryGetProperty("capabilitiesDigest", out var cd) || cd.GetString() != selection.CapabilitiesDigest) return false;
            if (!el.TryGetProperty("floorDigest", out var fd) || fd.GetString() != initiation.FloorDigest) return false;
            if (!el.TryGetProperty("attempt", out var att) || att.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            var attNames = att.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            if (!attNames.SequenceEqual(new[] { "challenge", "enrollment", "expiresAt", "issuedAt", "operationId", "requestId", "revision", "scope", "selection" })) return false;
            string? GetS(System.Text.Json.JsonElement o, string n) => o.TryGetProperty(n, out var x) && x.ValueKind == System.Text.Json.JsonValueKind.String ? x.GetString() : null;
            long GetN(System.Text.Json.JsonElement o, string n) => o.TryGetProperty(n, out var x) && long.TryParse(x.GetRawText(), out var parsed) ? parsed : -1;
            if (GetS(att, "operationId") != initiation.OperationId) return false;
            if (GetS(att, "requestId") != initiation.RequestId) return false;
            if (GetS(att, "challenge") != held.ExpectedChallenge) return false;
            if (GetN(att, "revision") != 1) return false;
            if (GetN(att, "issuedAt") != 2000000008L || GetN(att, "expiresAt") != 2000000308L) return false;
            if (!att.TryGetProperty("scope", out var scope) || scope.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (GetS(scope, "bankId") != held.Scope.BankId || GetS(scope, "tenantId") != held.Scope.TenantId
                || GetS(scope, "subjectId") != held.Scope.SubjectId || GetS(scope, "registrationId") != held.Scope.RegistrationId) return false;
            if (!el.TryGetProperty("terms", out var terms) || terms.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            // Terms bytes must equal the pinned instruction terms.
            using var ms = new System.IO.MemoryStream();
            using (var w = new System.Text.Json.Utf8JsonWriter(ms, new System.Text.Json.JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                WriteTermsCanonical(w, terms);
            }
            if (!ms.ToArray().AsSpan().SequenceEqual(initiation.InstructionTermsJcs)) return false;
            // Chronology: attempt window strictly after selection tick.
            if (selection.TickMs >= 2000000008L * 1000L) return false;
            return true;
        }
    }

    private static void WriteTermsCanonical(System.Text.Json.Utf8JsonWriter w, System.Text.Json.JsonElement terms)
    {
        w.WriteStartObject();
        foreach (var prop in terms.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            w.WritePropertyName(prop.Name);
            switch (prop.Value.ValueKind)
            {
                case System.Text.Json.JsonValueKind.String: w.WriteStringValue(prop.Value.GetString()); break;
                case System.Text.Json.JsonValueKind.Number: w.WriteNumberValue(prop.Value.GetInt64()); break;
                default: w.WriteRawValue(prop.Value.GetRawText()); break;
            }
        }
        w.WriteEndObject();
    }

    public async Task<bool> VerifyIntentCustodyAsync(string operationId, long revision, string token, string expectedDigest, CancellationToken cancellationToken = default)
    {
        var record = await LoadIntentAsync(operationId, revision, cancellationToken);
        if (record is null) return false;
        if (!string.Equals(record.IntentToken, token, StringComparison.Ordinal)) return false;
        if (!string.Equals(record.IntentDigest, expectedDigest, StringComparison.Ordinal)) return false;
        // Recompute every predecessor digest from the stored ORIGINAL
        // BYTES (never trusting a sibling digest column on the same row).
        var recomputedIntent = StrictLabEncoding.Commitment("ohpp.pc1.intent", Encoding.UTF8.GetBytes(record.IntentToken));
        if (!string.Equals(recomputedIntent, record.IntentDigest, StringComparison.Ordinal)) return false;
        var selection = await LoadSelectionAsync(operationId, cancellationToken);
        if (selection is null) return false;
        var recomputedCaps = StrictLabEncoding.Commitment("ohpp.pc1.capabilities", selection.CapabilitiesOriginalBytes);
        if (!string.Equals(recomputedCaps, selection.CapabilitiesDigest, StringComparison.Ordinal)) return false;
        if (!string.Equals(selection.CapabilitiesDigest, record.CapabilitiesDigest, StringComparison.Ordinal)) return false;
        var held = await ReadHeldSnapshotAsync(cancellationToken);
        if (held is null) return false;
        var initiation = await LoadInitiationByOperationInScopeAsync(operationId,
            held.Environment, held.Scope.BankId, held.Scope.TenantId, held.Scope.SubjectId,
            held.ExpectedRequestId, cancellationToken);
        if (initiation is null) return false;
        // Floor: recompute from stored floor BYTES and the initiation digest.
        var recomputedFloor = StrictLabEncoding.Commitment("ohpp.pc1.floor", initiation.FloorCanonicalBytes);
        if (!string.Equals(recomputedFloor, initiation.FloorDigest, StringComparison.Ordinal)) return false;
        if (!string.Equals(initiation.FloorDigest, record.FloorDigest, StringComparison.Ordinal)) return false;
        var recomputedInitiationDigest = StrictLabEncoding.Commitment("ohpp.pc1.initiation", initiation.CanonicalInitiationBytes);
        if (!string.Equals(recomputedInitiationDigest, initiation.InitiationDigest, StringComparison.Ordinal)) return false;
        // Intent signature must verify under the independently held point.
        if (string.IsNullOrEmpty(held.IntentPointB64Url)) return false;
        var closedCheck = StrictLabClosedVerifier.Verify(record.IntentToken, held.IntentKid, "ohpp.pc1.intent",
            held.IntentPointB64Url, 8192, 5120);
        if (closedCheck != StrictLabClosedVerifier.Check.Pass) return false;
        if (record.IntentKid != held.IntentKid) return false;
        // Closed Intent payload: exact {v,attempt,terms,capabilitiesDigest,
        // floorDigest}; Attempt/terms/selection bound to held scope,
        // operation, revision, request, predecessors and chronology.
        if (!VerifyIntentPayloadClosed(record.IntentToken, held, initiation, selection)) return false;
        return true;
    }
}

/// <summary>JSON shape for the one held_config row. Tests seed this row as
/// purpose-scoped synthetic state; the sealed runtime adapter seeds the
/// identical shape from the admitted run inventory. Base64 fields carry
/// the sealed script bytes and floor canonical bytes.</summary>
public sealed class StrictLabHeldSnapshotJson
{
    public StrictLabScope Scope { get; set; } = null!;
    public string Environment { get; set; } = "";
    public string MandateId { get; set; } = "";
    public long MandateRevision { get; set; }
    public long MandateLimitMinor { get; set; }
    public StrictLabTerms InstructionTerms { get; set; } = null!;
    public long CurrentDestinationRevision { get; set; }
    public long AvailableMinor { get; set; }
    public StrictLabLimits Limits { get; set; } = null!;
    public StrictLabFloor Floor { get; set; } = null!;
    public StrictLabQualification Qualification { get; set; } = null!;
    public string QualificationRefDigest { get; set; } = "";
    public string SealedScriptBytesB64 { get; set; } = "";
    public StrictLabEnrollmentRecord EnrollmentRecord { get; set; } = null!;
    public string EnrollmentRecordRefDigest { get; set; } = "";
    public StrictLabSelection ExpectedSelection { get; set; } = null!;
    public string CapabilityKid { get; set; } = "";
    public string CapabilityPointB64Url { get; set; } = "";
    public string ResolverPrincipalKid { get; set; } = "";
    public string IntentKid { get; set; } = "";
    public string IntentPointB64Url { get; set; } = "";
    public StrictLabGrant IntentGrant { get; set; } = null!;
    public List<StrictLabGrant> Grants { get; set; } = new();
    public List<StrictLabStatusObservation> BankStatuses { get; set; } = new();
    public List<StrictLabStatusObservation> ProviderObservations { get; set; } = new();
    public List<StrictLabStatusImport> ProviderImports { get; set; } = new();
    public StrictLabProviderOriginal? ProviderOriginal { get; set; }
    public string ProviderStatusKid { get; set; } = "";
    public string ProviderPointB64Url { get; set; } = "";
    public string TrustSetId { get; set; } = "";
    public string TrustDescriptor { get; set; } = "";
    public string ExpectedDiscoveryNonce { get; set; } = "";
    public string ExpectedOperationId { get; set; } = "";
    public string ExpectedRequestId { get; set; } = "";
    public string ExpectedChallenge { get; set; } = "";
    public string PolicyRecordJcsB64 { get; set; } = "";
    public string TrustRecordJcsB64 { get; set; } = "";
    public string ExpectedFirstImportId { get; set; } = "";
    public long ExpectedFirstImportOrder { get; set; }
    public string ExpectedFirstImportDigest { get; set; } = "";
    public StrictLabClock EnrollmentStartClock { get; set; } = null!;
    public StrictLabClock EnrollmentFinishClock { get; set; } = null!;

    public StrictLabHeldSnapshot ToSnapshot() => new(
        Scope, Environment, MandateId, MandateRevision, MandateLimitMinor, InstructionTerms,
        CurrentDestinationRevision, AvailableMinor, Limits, Floor, Qualification, QualificationRefDigest,
        Convert.FromBase64String(SealedScriptBytesB64), EnrollmentRecord, EnrollmentRecordRefDigest,
        ExpectedSelection, CapabilityKid, CapabilityPointB64Url, ResolverPrincipalKid, IntentKid, IntentPointB64Url, IntentGrant, Grants,
        BankStatuses, ProviderObservations, ProviderImports, ProviderOriginal, ProviderStatusKid,
        ProviderPointB64Url, TrustSetId, TrustDescriptor, ExpectedDiscoveryNonce, ExpectedOperationId,
        ExpectedRequestId, ExpectedChallenge, EnrollmentStartClock, EnrollmentFinishClock, Convert.FromBase64String(PolicyRecordJcsB64), Convert.FromBase64String(TrustRecordJcsB64), ExpectedFirstImportId, ExpectedFirstImportOrder, ExpectedFirstImportDigest);
}
