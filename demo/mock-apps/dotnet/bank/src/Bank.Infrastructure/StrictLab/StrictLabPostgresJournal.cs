using System.Security.Cryptography;
using System.Text.Json;
using Bank.Domain.StrictLab;
using Npgsql;

namespace Bank.Infrastructure.StrictLab;

/// <summary>One explicitly provisioned run, operation, account and counter stream.
/// No automatic schema setup, seeding, independent connection or commit.</summary>
public sealed class StrictLabPostgresJournal : IStrictLabJournal
{
    public const string SchemaDdl = """
        create table if not exists bank_lab.payment_account (
            operation_id text primary key,
            source_id text unique not null check (source_id = 'lab-source'),
            currency text not null check (currency = 'GBP'),
            balance bigint not null check (balance in (10000,8766)),
            counter bigint not null default 0 check (counter in (0,1)),
            challenge_live boolean not null default true,
            terminal text check (terminal in ('posted','cancelled','closed-no-effect')),
            dedupe_id text unique,
            posting_id text unique,
            head bytea not null default ''::bytea,
            check (challenge_live = (terminal is null)),
            check ((dedupe_id is null) = (terminal is null)),
            check ((posting_id is not null) = (terminal is not distinct from 'posted')),
            check ((balance = 8766) = (posting_id is not null)),
            check (posting_id is null or counter = 1)
        );
        create table if not exists bank_lab.payment_events (
            operation_id text not null references bank_lab.payment_account,
            kind text not null check (kind in ('begin','confirm','read','arrival','acceptance','terminal')),
            tick bigint not null, ord bigint unique not null check (ord > 0),
            original bytea not null, archive bytea not null,
            primary key (operation_id, kind)
        );
        create table if not exists bank_lab.debits (
            operation_id text primary key references bank_lab.payment_account,
            posting_id text unique not null references bank_lab.payment_account(posting_id),
            dedupe_id text unique not null references bank_lab.payment_account(dedupe_id),
            amount bigint not null check(amount = 1234),
            tick bigint not null, ord bigint unique not null references bank_lab.payment_events(ord)
        );
        """;

    private static NpgsqlCommand Command(IStrictLabTransaction tx, string sql, params object?[] values)
    {
        var command = new NpgsqlCommand(sql, (NpgsqlConnection)tx.Connection, (NpgsqlTransaction)tx.Transaction);
        foreach (var value in values) command.Parameters.AddWithValue(value ?? DBNull.Value);
        return command;
    }

    private static byte[] Head(IEnumerable<StrictLabEntry> entries)
    {
        byte[] head = [];
        foreach (var entry in entries)
            head = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { head, entry }));
        return head;
    }

    public async Task<StrictLabLedger?> LoadAsync(IStrictLabTransaction tx, string operationId, CancellationToken ct)
    {
        await using var command = Command(tx, """
            select a.source_id,a.currency,a.balance,a.challenge_live,a.counter,a.terminal,a.posting_id,a.dedupe_id,a.head,
                   d.posting_id,d.dedupe_id,d.tick,d.ord
            from bank_lab.payment_account a left join bank_lab.debits d using(operation_id)
            where a.operation_id=$1 and not pg_is_in_recovery() and current_setting('fsync')='on'
              and current_setting('synchronous_commit')='on' and current_setting('full_page_writes')='on'
            for update of a
            """, operationId);
        var entries = new List<StrictLabEntry>();
        StrictLabLedger ledger;
        byte[] head;
        long? tick, order;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            string? Optional(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            ledger = new(operationId, reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetBoolean(3),
                reader.GetInt64(4), Optional(5), Optional(6), Optional(7), entries);
            head = reader.GetFieldValue<byte[]>(8);
            if (ledger.PostingId != Optional(9) || (ledger.PostingId != null && ledger.DedupeId != Optional(10))) return null;
            tick = reader.IsDBNull(11) ? null : reader.GetInt64(11);
            order = reader.IsDBNull(12) ? null : reader.GetInt64(12);
        }
        await using var events = Command(tx, """
            select kind,tick,ord,original,archive from bank_lab.payment_events where operation_id=$1 order by ord
            """, operationId);
        await using var rows = await events.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            entries.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetInt64(2),
                rows.GetFieldValue<byte[]>(3), rows.GetFieldValue<byte[]>(4)));
        if (!head.AsSpan().SequenceEqual(Head(entries))) return null;
        if (ledger.PostingId != null && (entries.LastOrDefault() is not { Kind: "terminal" } last
            || last.Order != order || last.Tick != tick)) return null;
        return ledger;
    }

    private static async Task WriteOne(IStrictLabTransaction tx, CancellationToken ct, string sql, params object?[] values)
    {
        await using var command = Command(tx, sql, values);
        if (await command.ExecuteNonQueryAsync(ct) != 1) throw new InvalidDataException("Bank journal continuity unavailable");
    }

    public async Task AppendAsync(IStrictLabTransaction tx, StrictLabLedger prior, StrictLabEntry next, CancellationToken ct)
    {
        if (next.Tick != tx.Fence.TickMs || next.Order != tx.Fence.Order || prior.Terminal != null
            || prior.Entries.Any(e => e.Order >= next.Order || e.Tick > next.Tick))
            throw new InvalidDataException("Out of order Bank event");
        var record = JsonSerializer.Deserialize<JsonElement>(next.Record);
        string? status = null, posting = null, dedupe = null;
        if (next.Kind == "terminal")
        {
            status = record.GetProperty("status").GetString();
            dedupe = record.GetProperty("dedupeId").GetString();
            if (status == "posted") posting = record.GetProperty("postingId").GetString();
        }
        var advance = next.Kind == "acceptance" ? 1L : 0L;
        await WriteOne(tx, ct, """
            insert into bank_lab.payment_events(operation_id, kind, tick, ord, original, archive)
            values ($1,$2,$3,$4,$5,$6)
            """, prior.OperationId, next.Kind, next.Tick, next.Order, next.Record, next.Archive);
        await WriteOne(tx, ct, """
            update bank_lab.payment_account
               set head=$2, counter=counter+$3, terminal=$4::text, posting_id=$5::text, dedupe_id=$6::text,
                   balance=balance-case when $5::text is null then 0 else 1234 end, challenge_live=($4::text is null)
             where operation_id=$1 and head=$7 and counter=$8 and challenge_live and terminal is null and balance=10000
               and ($6::text is null or exists (select 1 from bank_lab.initiations i
                    where i.operation_id=$1 and i.effect_dedupe_id=$6::text))
            """, prior.OperationId, Head(prior.Entries.Append(next)), advance, status, posting, dedupe, Head(prior.Entries), prior.Counter);
        if (posting != null)
            await WriteOne(tx, ct, """
                insert into bank_lab.debits(operation_id,posting_id,dedupe_id,amount,tick,ord)
                values ($1,$2,$3,1234,$4,$5)
                """, prior.OperationId, posting, dedupe, next.Tick, next.Order);
    }
}
