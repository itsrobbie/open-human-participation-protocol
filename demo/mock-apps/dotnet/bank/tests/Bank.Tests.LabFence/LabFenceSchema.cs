namespace Bank.Tests.LabFence;

/// <summary>
/// Tightly limited supporting SQL for the inert fence slice, v2
/// (corrected runtime contract section 5; independent QA blockers 1-4).
/// One dedicated disposable database; tables owned by the provisioning
/// administrator (<c>postgres</c>). Runtime login roles have NO direct
/// table/journal writes: every advancing transition goes through scoped,
/// admin-owned SECURITY DEFINER routines with a fixed safe search_path
/// that (a) acquire the transaction fence exclusively, (b) refresh the
/// authoritative state after acquisition, (c) bind the observed actor
/// (current_user of the caller session) and revision, (d) enforce
/// monotonic tick/authority, and (e) write the complete atomic record
/// set (sentinel + outcome + custody + journal). The observer role is
/// read-only. Posting is disabled; the sole payload is a non-financial
/// sentinel. See LabFenceProbe for the caller-facing wrappers.
/// </summary>
internal static class LabFenceSchema
{
    public const string ClockRole = "lab_clock";
    public const string ResolverRole = "lab_resolver";
    public const string BankRole = "lab_bank";
    public const string ObserverRole = "lab_observer";
    public const string AdminRole = "postgres";

    public const string DatabaseName = "ohpp_lab_fence";
    public const string Image = "postgres:17";
    public const int FenceClassId = 7;
    public const int FenceKey = 42424242;

    // Provisioning runs as the container superuser (admin). Per-fixture
    // random credentials are substituted here (QA residual 1): no fixed
    // credential literals in source, logs or evidence.
    public static string ProvisionSqlFor(IReadOnlyDictionary<string, string> passwords) => ProvisionTemplate
        .Replace("__LAB_CLOCK_PW__", passwords[ClockRole])
        .Replace("__LAB_RESOLVER_PW__", passwords[ResolverRole])
        .Replace("__LAB_BANK_PW__", passwords[BankRole])
        .Replace("__LAB_OBSERVER_PW__", passwords[ObserverRole]);

    private const string ProvisionTemplate = """
        create role lab_clock login password '__LAB_CLOCK_PW__';
        create role lab_resolver login password '__LAB_RESOLVER_PW__';
        create role lab_bank login password '__LAB_BANK_PW__';
        create role lab_observer login password '__LAB_OBSERVER_PW__';

        create schema clock;
        create schema resolver;
        create schema bank;
        create schema custody;

        -- Tables stay owned by postgres (admin). Runtime roles receive no
        -- INSERT/UPDATE/DELETE on any table below; only routine EXECUTE
        -- (see grants) and observer SELECT.
        create table clock.state (
            singleton boolean primary key default true check (singleton),
            generation bigint not null,
            tick bigint not null,
            authority_revision bigint not null,
            resolver_revision bigint not null,
            updated_by text not null
        );
        insert into clock.state values (true, 1, 0, 1, 1, 'provision');

        -- v6 boot identity (admin-owned; runtime roles get no grants on
        -- this table): the postmaster start time of the incarnation that
        -- provisioned this schema. The scoped Bank write derives its
        -- mode from stored-vs-current incarnation under the fence; no
        -- caller field or session variable can select the mode.
        create table clock.boot_identity (
            singleton boolean primary key default true check (singleton),
            provisioned_at timestamptz not null
        );
        insert into clock.boot_identity values (true, pg_catalog.pg_postmaster_start_time());

        create table clock.journal (
            seq bigint generated always as identity primary key,
            generation bigint not null,
            tick bigint not null,
            authority_revision bigint not null,
            resolver_revision bigint not null,
            actor text not null,
            event text not null,
            detail text not null
        );

        create table bank.sentinel (
            operation_id text primary key,
            generation bigint not null,
            tick bigint not null,
            authority_revision bigint not null,
            resolver_revision bigint not null,
            payload text not null
        );

        create table bank.outcome (
            operation_id text primary key references bank.sentinel (operation_id),
            outcome_bytes bytea not null,
            generation bigint not null,
            tick bigint not null
        );

        create table resolver.history (
            seq bigint generated always as identity primary key,
            generation bigint not null,
            resolver_revision bigint not null,
            detail text not null,
            unique (generation, resolver_revision)
        );

        create table custody.reference (
            operation_id text primary key,
            generation bigint not null,
            tick bigint not null,
            authority_revision bigint not null,
            resolver_revision bigint not null,
            reference text not null
        );

        -- Defence in depth behind the routines: any direct table write
        -- (which runtime grants already refuse) must also hold the fence.
        -- SECURITY DEFINER routines acquire the fence first, in the same
        -- transaction, so this check passes for legitimate calls and
        -- fails closed for every other path. Mode must be ExclusiveLock
        -- (pg_advisory_xact_lock is exclusive) held by this backend.
        create function clock.require_fence() returns trigger
        language plpgsql security definer set search_path = pg_catalog, clock as $$
        begin
            if not exists (
                select 1 from pg_catalog.pg_locks
                where locktype = 'advisory' and classid = 7 and objid = 42424242
                  and mode = 'ExclusiveLock' and granted and pid = pg_catalog.pg_backend_pid()
            ) then
                raise exception 'lab fence not held exclusively in this transaction' using errcode = '55000';
            end if;
            return new;
        end;
        $$;
        alter function clock.require_fence() owner to postgres;
        revoke execute on function clock.require_fence() from public;

        create trigger clock_state_fence before insert or update on clock.state
            for each row execute function clock.require_fence();
        create trigger bank_sentinel_fence before insert on bank.sentinel
            for each row execute function clock.require_fence();
        create trigger bank_outcome_fence before insert on bank.outcome
            for each row execute function clock.require_fence();
        create trigger resolver_history_fence before insert on resolver.history
            for each row execute function clock.require_fence();
        create trigger custody_reference_fence before insert on custody.reference
            for each row execute function clock.require_fence();
        create trigger clock_journal_fence before insert on clock.journal
            for each row execute function clock.require_fence();


        -- v4 (QA residuals 1,2): no writable GUC marker anywhere. Every
        -- scoped routine that relies on fresh state under the fence first
        -- requires READ COMMITTED explicitly, then acquires the fence,
        -- then validates the independently held checkpoint INSIDE the
        -- same routine invocation. The validator is private (no runtime
        -- EXECUTE grant): ordinary roles can only reach it through the
        -- scoped read/write routines.
        create function clock.require_read_committed() returns void
        language plpgsql security definer set search_path = pg_catalog, clock as $$
        begin
            if current_setting('transaction_isolation') <> 'read committed' then
                raise exception 'READ COMMITTED required for fresh state under the fence, got %',
                    current_setting('transaction_isolation') using errcode = '55000';
            end if;
        end;
        $$;
        alter function clock.require_read_committed() owner to postgres;
        revoke execute on function clock.require_read_committed() from public;

        -- Private checkpoint validator: caller must ALREADY hold the
        -- fence (ExclusiveLock) in this transaction. Validates state
        -- tuple + full ordered journal hash + (optionally) the exact
        -- retained sentinel/outcome/custody links for one operation.
        -- Any mismatch/absent raises 55000; writes nothing.

        -- v6: derive continuance mode from storage boot identity. If the
        -- current postmaster start differs from the provisioned value, a
        -- restart has occurred and ordinary Bank writes MUST name the
        -- retained operation with both anchors (validated by
        -- validate_checkpoint). Omitting them all no longer selects the
        -- initial-write path. Same-incarnation bootstrap writes (null
        -- retained op) remain available. Caller cannot influence this:
        -- both timestamps come from PostgreSQL itself.
        create function clock.require_retained_after_restart(
            p_retained_operation_id text, p_expected_outcome_hash text, p_expected_custody_ref text)
        returns void
        language plpgsql security definer set search_path = pg_catalog, clock as $$
        declare v_provisioned timestamptz;
        begin
            select provisioned_at into v_provisioned from clock.boot_identity where singleton;
            if v_provisioned is null then
                raise exception 'unproved continuity: boot identity missing' using errcode = '55000';
            end if;
            if pg_catalog.pg_postmaster_start_time() is distinct from v_provisioned then
                if p_retained_operation_id is null or p_retained_operation_id = ''
                   or p_expected_outcome_hash is null or p_expected_outcome_hash = ''
                   or p_expected_custody_ref is null or p_expected_custody_ref = '' then
                    raise exception 'unproved continuity: restart detected (boot identity changed); retained operation with both anchors required, omission refused' using errcode = '55000';
                end if;
            end if;
        end;
        $$;
        alter function clock.require_retained_after_restart(text, text, text) owner to postgres;
        revoke execute on function clock.require_retained_after_restart(text, text, text) from public;

        create function clock.validate_checkpoint(
            p_expected_generation bigint, p_expected_tick bigint,
            p_expected_authority bigint, p_expected_resolver bigint,
            p_expected_journal_hash text,
            p_operation_id text, p_expected_outcome_hash text, p_expected_custody_ref text)
        returns void
        language plpgsql security definer set search_path = pg_catalog, clock, resolver, bank, custody as $$
        declare v_generation bigint; v_tick bigint; v_authority bigint; v_resolver bigint; v_hash text;
                v_rows bigint; v_outcome_hash text; v_custody text;
        begin
            if p_expected_generation is null or p_expected_tick is null
               or p_expected_authority is null or p_expected_resolver is null
               or p_expected_journal_hash is null or p_expected_journal_hash = '' then
                raise exception 'unproved continuity: absent checkpoint' using errcode = '55000';
            end if;
            if not exists (select 1 from pg_catalog.pg_locks
                where locktype = 'advisory' and classid = 7 and objid = 42424242
                  and mode = 'ExclusiveLock' and granted and pid = pg_catalog.pg_backend_pid()) then
                raise exception 'unproved continuity: fence not held by validating transaction' using errcode = '55000';
            end if;
            select st.generation, st.tick, st.authority_revision, st.resolver_revision
              into v_generation, v_tick, v_authority, v_resolver
              from clock.state st where st.singleton;
            if v_generation is null
               or v_generation is distinct from p_expected_generation
               or v_tick is distinct from p_expected_tick
               or v_authority is distinct from p_expected_authority
               or v_resolver is distinct from p_expected_resolver then
                raise exception 'unproved continuity: state (gen %, tick %, auth %, resolver %) <> expected (gen %, tick %, auth %, resolver %)',
                  v_generation, v_tick, v_authority, v_resolver,
                  p_expected_generation, p_expected_tick, p_expected_authority, p_expected_resolver
                  using errcode = '55000';
            end if;
            select count(*), md5(coalesce(string_agg(j.seq || ':' || j.generation || ':' || j.tick || ':' ||
                        j.authority_revision || ':' || j.resolver_revision || ':' || j.actor || ':' ||
                        j.event || ':' || j.detail, ',' order by j.seq), ''))
              into v_rows, v_hash from clock.journal j;
            if v_hash is distinct from p_expected_journal_hash then
                raise exception 'unproved continuity: journal hash % <> expected %',
                  v_hash, p_expected_journal_hash using errcode = '55000';
            end if;
            -- v5 (sole v4 residual): when a retained operation is named,
            -- BOTH saved expectations are mandatory. Neither missing field
            -- may skip its comparison. Callers that pass a null operation
            -- are the distinct first-bootstrap path (no retained record
            -- exists yet); they must not pass partial retained fields.
            if p_operation_id is not null then
                if p_expected_outcome_hash is null or p_expected_outcome_hash = ''
                   or p_expected_custody_ref is null or p_expected_custody_ref = '' then
                    raise exception 'unproved continuity: retained proof incomplete for % (outcome digest and custody ref both required)', p_operation_id using errcode = '55000';
                end if;
                select md5(encode(o.outcome_bytes, 'hex')), c.reference
                  into v_outcome_hash, v_custody
                  from bank.outcome o join custody.reference c on c.operation_id = o.operation_id
                 where o.operation_id = p_operation_id;
                if not found then
                    raise exception 'unproved continuity: retained outcome/custody for % missing', p_operation_id using errcode = '55000';
                end if;
                if v_outcome_hash is distinct from p_expected_outcome_hash then
                    raise exception 'unproved continuity: outcome hash mismatch for %', p_operation_id using errcode = '55000';
                end if;
                if v_custody is distinct from p_expected_custody_ref then
                    raise exception 'unproved continuity: custody link mismatch for %', p_operation_id using errcode = '55000';
                end if;
            elsif p_expected_outcome_hash is not null or p_expected_custody_ref is not null then
                raise exception 'unproved continuity: retained expectations without a retained operation' using errcode = '55000';
            end if;
        end;
        $$;
        alter function clock.validate_checkpoint(bigint, bigint, bigint, bigint, text, text, text, text) owner to postgres;
        revoke execute on function clock.validate_checkpoint(bigint, bigint, bigint, bigint, text, text, text, text) from public;

        -- Complete inert transitions. Each routine: acquires the fence,
        -- refreshes authoritative state after acquisition, binds the
        -- session actor via current_user, enforces monotonicity, and
        -- writes its full record set. SECURITY DEFINER + fixed
        -- search_path; owner is postgres (admin).
        create function clock.advance_tick(p_new_tick bigint, p_label text,
            p_expected_generation bigint, p_expected_tick bigint, p_expected_authority bigint,
            p_expected_resolver bigint, p_expected_journal_hash text)
        returns table (generation bigint, tick bigint, authority_revision bigint, resolver_revision bigint)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare v_generation bigint; v_authority bigint; v_resolver bigint; v_tick bigint;
        begin
            if session_user <> 'lab_clock' then
                raise exception 'advance_tick requires lab_clock, got %', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            perform clock.validate_checkpoint(p_expected_generation, p_expected_tick,
                p_expected_authority, p_expected_resolver, p_expected_journal_hash, null, null, null);
            select st.generation, st.tick, st.authority_revision, st.resolver_revision
              into v_generation, v_tick, v_authority, v_resolver
              from clock.state st where st.singleton;
            if v_generation is null then
                raise exception 'authoritative state row missing' using errcode = '55000';
            end if;
            if p_new_tick is null or p_new_tick <= v_tick then
                raise exception 'tick must advance monotonically: % <= %', p_new_tick, v_tick using errcode = '55000';
            end if;
            update clock.state set tick = p_new_tick, updated_by = session_user where singleton;
            insert into clock.journal (generation, tick, authority_revision, resolver_revision, actor, event, detail)
                values (v_generation, p_new_tick, v_authority, v_resolver, session_user, 'tick-advance', 'tick=' || p_new_tick || ';label=' || coalesce(p_label, ''));
            return query select v_generation, p_new_tick, v_authority, v_resolver;
        end;
        $$;
        alter function clock.advance_tick(bigint, text, bigint, bigint, bigint, bigint, text) owner to postgres;
        revoke execute on function clock.advance_tick(bigint, text, bigint, bigint, bigint, bigint, text) from public;
        grant execute on function clock.advance_tick(bigint, text, bigint, bigint, bigint, bigint, text) to lab_clock;

        create function resolver.publish_revision(p_generation bigint, p_resolver_revision bigint, p_detail text)
        returns table (resolver_revision bigint)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare v_generation bigint; v_resolver bigint;
        begin
            if session_user <> 'lab_resolver' then
                raise exception 'publish_revision requires lab_resolver, got %', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            select st.generation, st.resolver_revision into v_generation, v_resolver
              from clock.state st where st.singleton;
            if v_generation is null then
                raise exception 'authoritative state row missing' using errcode = '55000';
            end if;
            if p_generation is null or p_generation <> v_generation then
                raise exception 'generation mismatch: % <> %', p_generation, v_generation using errcode = '55000';
            end if;
            if p_resolver_revision is null or p_resolver_revision <= v_resolver then
                raise exception 'resolver revision must advance monotonically: % <= %', p_resolver_revision, v_resolver using errcode = '55000';
            end if;
            insert into resolver.history (generation, resolver_revision, detail)
                values (p_generation, p_resolver_revision, p_detail);
            update clock.state set resolver_revision = p_resolver_revision, updated_by = 'lab_resolver' where singleton;
            insert into clock.journal (generation, tick, authority_revision, resolver_revision, actor, event, detail)
                values (v_generation, (select st.tick from clock.state st where st.singleton),
                        (select st.authority_revision from clock.state st where st.singleton),
                        p_resolver_revision, 'lab_resolver', 'resolver-revision', p_detail);
            return query select p_resolver_revision;
        end;
        $$;
        alter function resolver.publish_revision(bigint, bigint, text) owner to postgres;
        revoke execute on function resolver.publish_revision(bigint, bigint, text) from public;
        grant execute on function resolver.publish_revision(bigint, bigint, text) to lab_resolver;

        create function bank.commit_sentinel(p_operation_id text, p_expected_resolver_revision bigint,
                                             p_outcome_bytes bytea, p_custody_ref text,
                                             p_expected_generation bigint, p_expected_tick bigint,
                                             p_expected_authority bigint, p_expected_journal_hash text,
                                             p_retained_operation_id text, p_expected_outcome_hash text,
                                             p_expected_custody_ref text)
        returns table (generation bigint, tick bigint, authority_revision bigint, resolver_revision bigint)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver, bank, custody as $$
        declare v_generation bigint; v_tick bigint; v_authority bigint; v_resolver bigint;
        begin
            if session_user <> 'lab_bank' then
                raise exception 'commit_sentinel requires lab_bank, got %', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            perform clock.require_retained_after_restart(
                p_retained_operation_id, p_expected_outcome_hash, p_expected_custody_ref);
            perform clock.validate_checkpoint(p_expected_generation, p_expected_tick,
                p_expected_authority, p_expected_resolver_revision, p_expected_journal_hash,
                p_retained_operation_id, p_expected_outcome_hash, p_expected_custody_ref);
            select st.generation, st.tick, st.authority_revision, st.resolver_revision
              into v_generation, v_tick, v_authority, v_resolver
              from clock.state st where st.singleton;
            -- Bank binds the DISTINCT Resolver-published revision it
            -- observed after acquiring the fence; a stale or ABSENT
            -- expectation declines the whole transition (nothing is
            -- written). Null-safe: IS DISTINCT FROM never yields unknown.
            if v_generation is null then
                raise exception 'authoritative state row missing' using errcode = '55000';
            end if;
            if p_custody_ref is null or p_custody_ref = '' or p_outcome_bytes is null then
                raise exception 'custody reference and outcome bytes are required' using errcode = '55000';
            end if;
            if p_expected_resolver_revision is distinct from v_resolver then
                raise exception 'stale resolver revision: expected %, current %',
                    p_expected_resolver_revision, v_resolver using errcode = '55000';
            end if;
            insert into bank.sentinel (operation_id, generation, tick, authority_revision, resolver_revision, payload)
                values (p_operation_id, v_generation, v_tick, v_authority, v_resolver,
                        'non-financial-sentinel:' || p_operation_id);
            insert into bank.outcome (operation_id, outcome_bytes, generation, tick)
                values (p_operation_id, p_outcome_bytes, v_generation, v_tick);
            insert into custody.reference (operation_id, generation, tick, authority_revision, resolver_revision, reference)
                values (p_operation_id, v_generation, v_tick, v_authority, v_resolver, p_custody_ref);
            insert into clock.journal (generation, tick, authority_revision, resolver_revision, actor, event, detail)
                values (v_generation, v_tick, v_authority, v_resolver, 'lab_bank', 'sentinel-commit', p_operation_id);
            return query select v_generation, v_tick, v_authority, v_resolver;
        end;
        $$;
        alter function bank.commit_sentinel(text, bigint, bytea, text, bigint, bigint, bigint, text, text, text, text) owner to postgres;
        revoke execute on function bank.commit_sentinel(text, bigint, bytea, text, bigint, bigint, bigint, text, text, text, text) from public;
        grant execute on function bank.commit_sentinel(text, bigint, bytea, text, bigint, bigint, bigint, text, text, text, text) to lab_bank;

        -- Checked reopen: withholds continuity-dependent observations and
        -- refuses writes unless the expected generation + resolver
        -- revision + tick + full ordered journal hash match exactly.
        create function clock.checked_reopen(p_expected_generation bigint,
                                             p_expected_tick bigint,
                                             p_expected_authority bigint,
                                             p_expected_resolver bigint,
                                             p_expected_journal_hash text)
        returns table (generation bigint, tick bigint, authority_revision bigint, resolver_revision bigint,
                       journal_rows bigint, journal_hash text, sentinel_rows bigint)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver, bank, custody as $$
        declare v_generation bigint; v_tick bigint; v_authority bigint; v_resolver bigint;
                v_rows bigint; v_hash text; v_sentinels bigint;
        begin
            if session_user not in ('lab_bank', 'lab_resolver', 'lab_clock', 'lab_observer', 'postgres') then
                raise exception 'checked_reopen caller % not admitted', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            perform clock.validate_checkpoint(p_expected_generation, p_expected_tick,
                p_expected_authority, p_expected_resolver, p_expected_journal_hash, null, null, null);
            select st.generation, st.tick, st.authority_revision, st.resolver_revision
              into v_generation, v_tick, v_authority, v_resolver from clock.state st where st.singleton;
            if v_generation is null then
                raise exception 'unproved continuity: authoritative state row missing' using errcode = '55000';
            end if;
            if v_generation is distinct from p_expected_generation
               or v_tick is distinct from p_expected_tick
               or v_authority is distinct from p_expected_authority
               or v_resolver is distinct from p_expected_resolver then
                raise exception 'unproved continuity: state (gen %, tick %, auth %, resolver %) <> expected (gen %, tick %, auth %, resolver %)',
                  v_generation, v_tick, v_authority, v_resolver,
                  p_expected_generation, p_expected_tick, p_expected_authority, p_expected_resolver
                  using errcode = '55000';
            end if;
            select count(*), md5(coalesce(string_agg(j.seq || ':' || j.generation || ':' || j.tick || ':' ||
                        j.authority_revision || ':' || j.resolver_revision || ':' || j.actor || ':' ||
                        j.event || ':' || j.detail, ',' order by j.seq), ''))
              into v_rows, v_hash from clock.journal j;
            if v_hash is distinct from p_expected_journal_hash then
                raise exception 'unproved continuity: journal hash % <> expected %',
                  v_hash, p_expected_journal_hash using errcode = '55000';
            end if;
            select count(*) into v_sentinels from bank.sentinel;
            return query select v_generation, v_tick, v_authority, v_resolver, v_rows, v_hash, v_sentinels;
        end;
        $$;
        alter function clock.checked_reopen(bigint, bigint, bigint, bigint, text) owner to postgres;
        revoke execute on function clock.checked_reopen(bigint, bigint, bigint, bigint, text) from public;
        grant execute on function clock.checked_reopen(bigint, bigint, bigint, bigint, text)
            to lab_clock, lab_resolver, lab_bank, lab_observer;




        -- Ordinary-role checked read (QA residual 2/3): validates the
        -- independently held checkpoint (state + journal + exact
        -- outcome/custody for the operation) under the fence at READ
        -- COMMITTED, and only then returns the original rows. Wrong or
        -- absent checkpoint raises 55000 and returns nothing.
        create function bank.read_sentinel_checked(p_operation_id text,
            p_expected_generation bigint, p_expected_tick bigint, p_expected_authority bigint,
            p_expected_resolver bigint, p_expected_journal_hash text,
            p_expected_outcome_hash text, p_expected_custody_ref text)
        returns table (generation bigint, tick bigint, authority_revision bigint, resolver_revision bigint,
                       payload text, outcome_bytes bytea, outcome_tick bigint, custody_ref text, custody_tick bigint,
                       journal_seq bigint)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver, bank, custody as $$
        declare v_seq bigint;
        begin
            if session_user <> 'lab_bank' then
                raise exception 'read_sentinel_checked requires lab_bank, got %', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            perform clock.validate_checkpoint(p_expected_generation, p_expected_tick,
                p_expected_authority, p_expected_resolver, p_expected_journal_hash,
                p_operation_id, p_expected_outcome_hash, p_expected_custody_ref);
            select j.seq into v_seq from clock.journal j
             where j.event = 'sentinel-commit' and j.detail = p_operation_id;
            return query select s.generation, s.tick, s.authority_revision, s.resolver_revision, s.payload,
                                o.outcome_bytes, o.tick, c.reference, c.tick, v_seq
                           from bank.sentinel s, bank.outcome o, custody.reference c
                          where s.operation_id = p_operation_id
                            and o.operation_id = p_operation_id
                            and c.operation_id = p_operation_id;
        end;
        $$;
        alter function bank.read_sentinel_checked(text, bigint, bigint, bigint, bigint, text, text, text) owner to postgres;
        revoke execute on function bank.read_sentinel_checked(text, bigint, bigint, bigint, bigint, text, text, text) from public;
        grant execute on function bank.read_sentinel_checked(text, bigint, bigint, bigint, bigint, text, text, text) to lab_bank;

        -- Grants: schema usage for scoped roles; SELECT for readers;
        -- NO direct table writes for runtime roles (routines only).
        grant usage on schema clock, resolver, bank, custody to lab_clock, lab_resolver, lab_bank, lab_observer;
        grant select on clock.state, clock.journal, resolver.history,
                        bank.sentinel, bank.outcome, custody.reference
              to lab_observer;
        revoke select, insert, update, delete on clock.state, clock.journal, resolver.history,
               bank.sentinel, bank.outcome, custody.reference
               from lab_clock, lab_resolver, lab_bank;
        revoke insert, update, delete on clock.state, clock.journal, resolver.history,
               bank.sentinel, bank.outcome, custody.reference
               from lab_observer;
        revoke all on all tables in schema clock, resolver, bank, custody from public;
        revoke select, insert, update, delete on clock.boot_identity from lab_clock, lab_resolver, lab_bank, lab_observer;
        """;
}
