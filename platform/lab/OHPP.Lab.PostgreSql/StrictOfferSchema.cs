namespace OHPP.Lab.PostgreSql;

/// <summary>
/// DEV2G durable Offer DDL + routine (admin provisioning only).
/// Order under fence (ST-15): READ COMMITTED + fence + checkpoint ->
/// AUTHORITY (credential + grant + revision == actual clock authority +
/// half-open window) BEFORE any disclosure -> ownership (different owner
/// = e05 before content conflict) -> custody expectation validation ->
/// retained exact retry -> capability (unknown = unavailable) ->
/// one-live -> cap -> interval. Tick-derived issued/until. Routine
/// builds the closed canonical Offer reply and its ST-07 commitment.
/// </summary>
public static class StrictOfferSchema
{
    public const string ProvisionSql = """
        create extension if not exists pgcrypto;
        create table resolver.strict_operations (
            requester text not null,
            operation_id text not null,
            resolver text not null,
            origin text not null,
            scope text not null,
            target text not null,
            generation bigint not null,
            created bigint not null,
            deadline bigint not null,
            operation_body bytea not null,
            operation_commit text not null,
            authority_revision bigint not null,
            primary key (requester, operation_id)
        );
        create table resolver.strict_offers (
            requester text not null,
            operation_id text not null,
            attempt_id text not null,
            request_body bytea not null,
            response_body bytea not null,
            offer_commit text not null,
            issued bigint not null,
            until bigint not null,
            generation bigint not null,
            custody_ref text not null,
            primary key (requester, operation_id, attempt_id),
            foreign key (requester, operation_id) references resolver.strict_operations (requester, operation_id)
        );
        create table resolver.strict_admissions (
            requester text not null,
            resolver text not null,
            origin text not null,
            scope text not null,
            target text not null,
            generation bigint not null,
            credential_id text not null,
            grant_offer_open boolean not null,
            authority_revision bigint not null,
            valid_from bigint not null,
            valid_until bigint not null,
            primary key (requester, resolver, origin, scope, target, generation, credential_id)
        );
        create table resolver.strict_capability_scopes (
            requester text not null, resolver text not null, origin text not null,
            scope text not null, target text not null, generation bigint not null,
            profile_id text not null, profile_version text not null,
            action_type_id text not null, action_type_version bigint not null,
            policy_id text not null, policy_version text not null,
            authority_revision bigint not null,
            complete boolean not null,
            minimum_claims_json text not null,
            primary key (requester, resolver, origin, scope, target, generation,
                profile_id, profile_version, action_type_id, action_type_version, policy_id, policy_version)
        );
        create table resolver.strict_capability_methods (
            requester text not null, resolver text not null, origin text not null,
            scope text not null, target text not null, generation bigint not null,
            profile_id text not null, profile_version text not null,
            action_type_id text not null, action_type_version bigint not null,
            policy_id text not null, policy_version text not null,
            method_id text not null, method_version bigint not null,
            admitted boolean not null, claims_json text not null,
            primary key (requester, resolver, origin, scope, target, generation,
                profile_id, profile_version, action_type_id, action_type_version, policy_id, policy_version,
                method_id, method_version)
        );
        create trigger strict_operations_fence before insert on resolver.strict_operations
            for each row execute function clock.require_fence();
        create trigger strict_offers_fence before insert on resolver.strict_offers
            for each row execute function clock.require_fence();

        create function resolver.reserve_offer(
            p_requester text, p_operation_id text, p_attempt_id text,
            p_resolver text, p_origin text, p_scope text, p_target text,
            p_credential_id text, p_expected_authority_revision bigint,
            p_created bigint, p_deadline bigint,
            p_operation_body bytea, p_operation_commit text,
            p_request_body bytea,
            p_expected_generation bigint, p_expected_tick bigint,
            p_expected_authority bigint, p_expected_resolver bigint, p_expected_journal_hash text,
            p_profile_id text, p_action_type_id text, p_profile_version text, p_request_methods text,
            p_exp_op_md5 text, p_exp_req_md5 text, p_exp_resp_md5 text,
            p_exp_issued bigint, p_exp_until bigint, p_exp_custody text,
            p_op_generation bigint, p_window_from bigint, p_window_until bigint,
            p_action_version bigint, p_policy_id text, p_policy_version text, p_claims_json text, p_exp_journal_seq bigint,
            p_signed_created bigint, p_signed_expires bigint, p_receipt bigint)
        returns table (outcome text, generation bigint, tick bigint, stored_response_body bytea, issued bigint, until bigint, custody_ref text)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare v_generation bigint; v_tick bigint; v_auth bigint; v_res bigint;
                v_op_exists boolean; v_op_resolver text; v_op_origin text; v_op_scope text; v_op_target text;
                v_op_gen bigint; v_op_created bigint; v_op_deadline bigint; v_op_body bytea;
                v_req_body bytea; v_resp_body bytea; v_issued bigint; v_until bigint; v_custody text;
                v_cap int; v_live int; v_live2 int; v_issued_new bigint; v_until_new bigint;
                v_known_empty boolean; v_offered_json text; v_response bytea; v_offer_commit text;
                v_ref_json text; v_methods_json text; v_custody_new text; v_journal_detail text; v_expected_detail text; v_op_content_conflict boolean := false;
                v_journal_seq bigint; v_journal_for_op boolean := false; v_restarted boolean := false; v_scope_complete boolean; v_min_claims text; v_scope_found boolean := false; v_offer_found boolean := false;
        begin
            if session_user <> 'lab_resolver' then
                raise exception 'reserve_offer requires lab_resolver, got %', session_user using errcode = '42501';
            end if;
            perform clock.require_read_committed();
            perform pg_catalog.pg_advisory_xact_lock(7::int, 42424242::int);
            perform clock.validate_checkpoint(p_expected_generation, p_expected_tick,
                p_expected_authority, p_expected_resolver, p_expected_journal_hash, null, null, null);
            select st.generation, st.tick, st.authority_revision, st.resolver_revision
              into v_generation, v_tick, v_auth, v_res from clock.state st where st.singleton;
            if v_generation is null then
                raise exception 'authoritative state row missing' using errcode = '55000';
            end if;

            -- (1) AUTHORITY FIRST (finding 1: Operation.generation pinned to the
            -- fenced generation; the independently held credential window must
            -- cover the fenced tick; admission generation/window/revision).
            if p_op_generation is distinct from v_generation
               or p_window_from is null or p_window_until is null
               or p_signed_created is null or p_signed_expires is null or p_receipt is null
               or not (p_signed_created <= p_receipt and p_receipt <= v_tick and v_tick < p_signed_expires)
               or not (p_window_from <= p_signed_created and p_signed_created < p_window_until)
               or not (p_window_from <= p_receipt and p_receipt < p_window_until)
               or not (p_window_from <= v_tick and v_tick < p_window_until) then
                raise exception 'no qualified offer-open credential/grant for tuple' using errcode = '42501';
            end if;
            if not exists (
                select 1 from resolver.strict_admissions a
                 where a.requester = p_requester and a.resolver = p_resolver and a.origin = p_origin
                   and a.scope = p_scope and a.target = p_target
                   and a.generation = p_op_generation
                   and a.generation = p_expected_generation
                   and a.credential_id = p_credential_id
                   and a.grant_offer_open
                   and a.authority_revision = v_auth
                   and a.authority_revision = p_expected_authority_revision
                   and a.valid_from <= v_tick and v_tick < a.valid_until
                   and a.valid_from <= p_window_from and p_window_until <= a.valid_until
            ) then
                raise exception 'no qualified offer-open credential/grant for tuple' using errcode = '42501';
            end if;

            -- (2) Ownership: different owner => e05 BEFORE content comparison.
            select true, o.resolver, o.origin, o.scope, o.target, o.generation, o.created, o.deadline, o.operation_body
              into v_op_exists, v_op_resolver, v_op_origin, v_op_scope, v_op_target, v_op_gen, v_op_created, v_op_deadline, v_op_body
              from resolver.strict_operations o
             where o.requester = p_requester and o.operation_id = p_operation_id;
            if coalesce(v_op_exists, false) then
                if v_op_resolver is distinct from p_resolver or v_op_origin is distinct from p_origin
                   or v_op_scope is distinct from p_scope or v_op_target is distinct from p_target
                   or v_op_gen is distinct from p_op_generation then
                    return query select 'e05'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                    return;
                end if;
                -- Content conflict deferred until after retained-row custody
                -- and exact-retry resolution (finding 2 order proof: fresh
                -- live refusal precedes content/capability comparisons for a
                -- new attempt; exact retry still conflicts on changed bytes).
                v_op_content_conflict := (v_op_created is distinct from p_created
                   or v_op_deadline is distinct from p_deadline
                   or v_op_body is distinct from p_operation_body);
            end if;

            -- (3) Retained row lookup (for custody + exact retry).
            select f.request_body, f.response_body, f.issued, f.until, f.custody_ref
              into v_req_body, v_resp_body, v_issued, v_until, v_custody
              from resolver.strict_offers f
             where f.requester = p_requester and f.operation_id = p_operation_id and f.attempt_id = p_attempt_id;
            v_offer_found := found;

            -- (4a) Exact scoped journal evidence (finding 4): lookup by full
            -- equality on requester/operation/attempt identity, never LIKE prefix.
            select j.seq, j.detail into v_journal_seq, v_journal_detail
              from clock.journal j
             where j.event = 'strict-offer' and j.actor = 'lab_resolver'
               and j.detail = p_requester || '/' || p_operation_id || '/' || p_attempt_id
                   || ':' || encode(public.digest(p_operation_body, 'sha256'), 'hex')
                   || ':' || encode(public.digest(p_request_body, 'sha256'), 'hex')
                   || ':' || encode(public.digest(v_resp_body, 'sha256'), 'hex')
                   || ':' || coalesce(v_issued::text, '') || ':' || coalesce(v_until::text, '') || ':' || coalesce(v_custody, '')
             order by j.seq desc limit 1;
            select exists (select 1 from clock.journal j2
             where j2.event = 'strict-offer' and j2.actor = 'lab_resolver'
               and j2.detail like p_requester || '/' || p_operation_id || '/%') into v_journal_for_op;
            v_restarted := pg_catalog.pg_postmaster_start_time() is distinct from
              (select provisioned_at from clock.boot_identity where singleton);

            -- (2b) Restart guard applied only on the RETAINED attempt path:
            -- a fresh attempt under the same operation reaches one-live/cap/
            -- interval/capability below and writes no retained originals.
            if v_offer_found and coalesce(v_op_exists, false) then
                if pg_catalog.pg_postmaster_start_time() is distinct from
                   (select provisioned_at from clock.boot_identity where singleton) then
                    if p_exp_op_md5 is null or p_exp_req_md5 is null or p_exp_resp_md5 is null
                       or p_exp_issued is null or p_exp_until is null or p_exp_custody is null then
                        raise exception 'unproved custody: restart detected, retained expectation required' using errcode = '55000';
                    end if;
                end if;
            end if;

            -- (4) Custody expectation (Offer-specific, fail closed before release/writes).
            if p_exp_op_md5 is not null or p_exp_req_md5 is not null or p_exp_resp_md5 is not null
               or p_exp_issued is not null or p_exp_until is not null or p_exp_custody is not null then
                if p_exp_op_md5 is null or p_exp_req_md5 is null or p_exp_resp_md5 is null
                   or p_exp_issued is null or p_exp_until is null or p_exp_custody is null then
                    raise exception 'unproved custody: incomplete expectation' using errcode = '55000';
                end if;
                if not v_offer_found then
                    raise exception 'unproved custody: retained offer missing' using errcode = '55000';
                end if;
                if encode(public.digest(p_operation_body, 'sha256'), 'hex') is distinct from p_exp_op_md5
                   or encode(public.digest(v_req_body, 'sha256'), 'hex') is distinct from p_exp_req_md5
                   or encode(public.digest(v_resp_body, 'sha256'), 'hex') is distinct from p_exp_resp_md5
                   or v_issued is distinct from p_exp_issued or v_until is distinct from p_exp_until
                   or v_custody is distinct from p_exp_custody then
                    raise exception 'unproved custody: retained originals mismatch' using errcode = '55000';
                end if;
                v_expected_detail := p_requester || '/' || p_operation_id || '/' || p_attempt_id
                    || ':' || encode(public.digest(p_operation_body, 'sha256'), 'hex')
                    || ':' || encode(public.digest(v_req_body, 'sha256'), 'hex')
                    || ':' || encode(public.digest(v_resp_body, 'sha256'), 'hex')
                    || ':' || v_issued::text || ':' || v_until::text || ':' || v_custody;
                if v_journal_detail is distinct from v_expected_detail or v_journal_seq is null then
                    raise exception 'unproved custody: journal linkage mismatch' using errcode = '55000';
                end if;
                if p_exp_journal_seq is not null and v_journal_seq is distinct from p_exp_journal_seq then
                    raise exception 'unproved custody: journal sequence mismatch' using errcode = '55000';
                end if;
                if v_restarted and p_exp_journal_seq is null then
                    raise exception 'unproved custody: restart requires held journal sequence' using errcode = '55000';
                end if;
            end if;

            -- (4b) Post-restart unresolved identity (finding 4): if the boot
            -- identity differs and scoped journal evidence exists for this
            -- operation while either expected row is missing, the identity is
            -- unavailable BEFORE any fresh interpretation (including a new
            -- attempt ID). Absence is never read as freshness after restart.
            if v_restarted and v_journal_for_op then
                if not coalesce(v_op_exists, false) then
                    -- Operation row gone but scoped journal survives: unresolved
                    -- identity, refuse before any fresh interpretation.
                    raise exception 'unproved custody: retained originals missing after restart' using errcode = '55000';
                end if;
                if not v_offer_found and p_exp_journal_seq is not null then
                    -- Held record addresses THIS retained attempt but its Offer
                    -- row is missing: refuse, never recreate.
                    raise exception 'unproved custody: retained offer missing after restart' using errcode = '55000';
                end if;
            end if;

            -- (5) Exact retry before fresh capability checks.
            if v_offer_found then
                if v_req_body is distinct from p_request_body then
                    return query select 'conflict'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                    return;
                end if;
                if v_tick >= v_until then
                    return query select 'expired'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                    return;
                end if;
                return query select 'exact-retry'::text, v_generation, v_tick, v_resp_body, v_issued, v_until, v_custody;
                return;
            end if;

            -- A pending Open lives beyond its original reservation.
            if exists (select 1 from resolver.strict_opens o where o.requester = p_requester
                    and o.operation_id = p_operation_id and (v_tick < o.until or exists (
                      select 1 from resolver.provider_history(o.requester,o.operation_id,o.attempt_id,v_generation)
                        where kind='recorded'))) then
                return query select 'live-exists'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;

            -- Fresh attempts under a consumed/changed operation identity:
            -- content conflict is reported before fresh grant checks only when
            -- no live reservation governs the operation (one-live below wins
            -- for a fresh attempt while a live offer exists).
            if coalesce(v_op_content_conflict, false) then
                select count(*) into v_live2 from resolver.strict_offers f4
                 where f4.requester = p_requester and f4.operation_id = p_operation_id and v_tick < f4.until;
                if v_live2 = 0 then
                    return query select 'conflict'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                    return;
                end if;
            end if;

            -- (7) Fresh order (finding 2): one-live, THEN cap, THEN interval, THEN capability.
            select count(*) into v_live from resolver.strict_offers f3
             where f3.requester = p_requester and f3.operation_id = p_operation_id and v_tick < f3.until;
            if v_live >= 1 then
                return query select 'live-exists'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            select count(*) into v_cap from resolver.strict_offers f2
             where f2.requester = p_requester and f2.operation_id = p_operation_id;
            if v_cap >= 8 then
                return query select 'cap'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            if p_deadline - p_created <= 0 or p_deadline - p_created > 900
               or p_created > v_tick or v_tick >= p_deadline then
                return query select 'expired'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            -- (6) Negotiation LAST for fresh attempts (finding 3): resolve the
            -- independently provisioned capability snapshot scoped by tuple +
            -- generation + all three typed selectors at the checked revision.
            select complete, minimum_claims_json into v_scope_complete, v_min_claims
              from resolver.strict_capability_scopes c
             where c.requester = p_requester and c.resolver = p_resolver and c.origin = p_origin
               and c.scope = p_scope and c.target = p_target and c.generation = p_op_generation
               and c.profile_id = p_profile_id and c.profile_version = p_profile_version
               and c.action_type_id = p_action_type_id and c.action_type_version = p_action_version
               and c.policy_id = p_policy_id and c.policy_version = p_policy_version
               and c.authority_revision = v_auth;
            v_scope_found := found;
            if not v_scope_found then
                -- Exact selector record absent: if the tuple has ANY scope for
                -- this profile (selector/version/policy mismatch) it is a known
                -- incompatibility; no record for the profile at all is
                -- unavailable (E09-class, eligibility unresolved).
                if exists (select 1 from resolver.strict_capability_scopes c2
                    where c2.requester = p_requester and c2.resolver = p_resolver and c2.origin = p_origin
                      and c2.scope = p_scope and c2.target = p_target and c2.generation = p_op_generation
                      and c2.profile_id = p_profile_id) then
                    return query select 'incompatible'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                    return;
                end if;
                return query select 'unavailable'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            if not v_scope_complete then
                return query select 'unavailable'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            -- Floor: declared claims must include the held minimum.
            if exists (select 1 from jsonb_array_elements_text(v_min_claims::jsonb) need
                       where need not in (select jsonb_array_elements_text(p_claims_json::jsonb))) then
                return query select 'incompatible'::text, v_generation, v_tick, null::bytea, null::bigint, null::bigint, null::text;
                return;
            end if;
            v_issued_new := v_tick;
            v_until_new := least(v_tick + 60, p_deadline);
            -- Ordered subsequence: request-order pairs whose held method row is
            -- admitted AND whose claims cover the entire requested claim set.
            v_methods_json := (
                select replace(coalesce(jsonb_agg(elem order by ord), '[]'::jsonb)::text, ' ', '')
                  from (
                    select elem, ord from jsonb_array_elements(p_request_methods::jsonb) with ordinality as t(elem, ord)
                     where exists (
                        select 1 from resolver.strict_capability_methods m
                         where m.requester = p_requester and m.resolver = p_resolver and m.origin = p_origin
                           and m.scope = p_scope and m.target = p_target and m.generation = p_op_generation
                           and m.profile_id = p_profile_id and m.profile_version = p_profile_version
                           and m.action_type_id = p_action_type_id and m.action_type_version = p_action_version
                           and m.policy_id = p_policy_id and m.policy_version = p_policy_version
                           and m.method_id = (elem->>'id') and m.method_version = (elem->>'version')::bigint
                           and m.admitted
                           and not exists (select 1 from jsonb_array_elements_text(p_claims_json::jsonb) want
                                           where want not in (select jsonb_array_elements_text(m.claims_json::jsonb)))
                     )
                  ) s);
            v_ref_json := '{"attempt":"' || p_attempt_id || '","generation":' || p_op_generation::text
                || ',"operation":"' || p_operation_id || '","origin":"' || p_origin
                || '","requester":"' || p_requester || '","resolver":"' || p_resolver
                || '","scope":"' || p_scope || '","target":"' || p_target || '"}';
            v_response := convert_to(
                '{"commit":"' || p_operation_commit || '","issued":' || v_issued_new::text
                || ',"methods":' || v_methods_json || ',"ref":' || v_ref_json
                || ',"until":' || v_until_new::text || ',"v":1}', 'UTF8');
            v_offer_commit := rtrim(replace(replace(replace(encode(public.digest(convert_to(
                '{"data":"' || rtrim(replace(replace(replace(encode(v_response, 'base64'), chr(10), ''), '+', '-'), '/', '_'), '=')
                || '","domain":"ohpp.strict.1.offer"}', 'UTF8'), 'sha256'), 'base64'), chr(10), ''), '+', '-'), '/', '_'), '=');
            v_custody_new := 'custody:' || p_operation_id || '/' || p_attempt_id;

            if not coalesce(v_op_exists, false) then
                insert into resolver.strict_operations (requester, operation_id, resolver, origin, scope, target, generation, created, deadline, operation_body, operation_commit, authority_revision)
                values (p_requester, p_operation_id, p_resolver, p_origin, p_scope, p_target, p_op_generation,
                        p_created, p_deadline, p_operation_body, p_operation_commit, v_auth);
            end if;
            insert into resolver.strict_offers (requester, operation_id, attempt_id, request_body, response_body, offer_commit, issued, until, generation, custody_ref)
                values (p_requester, p_operation_id, p_attempt_id, p_request_body, v_response, v_offer_commit, v_issued_new, v_until_new, v_generation, v_custody_new);
            insert into clock.journal (generation, tick, authority_revision, resolver_revision, actor, event, detail)
                values (v_generation, v_tick, v_auth, v_res, 'lab_resolver', 'strict-offer',
                        p_requester || '/' || p_operation_id || '/' || p_attempt_id
                        || ':' || encode(public.digest(p_operation_body, 'sha256'), 'hex')
                        || ':' || encode(public.digest(p_request_body, 'sha256'), 'hex')
                        || ':' || encode(public.digest(v_response, 'sha256'), 'hex')
                        || ':' || v_issued_new::text || ':' || v_until_new::text || ':' || v_custody_new);
            return query select 'created'::text, v_generation, v_tick, v_response, v_issued_new, v_until_new, v_custody_new;
        end;
        $$;
        alter function resolver.reserve_offer(text, text, text, text, text, text, text, text, bigint, bigint, bigint, bytea, text, bytea, bigint, bigint, bigint, bigint, text, text, text, text, text, text, text, text, bigint, bigint, text, bigint, bigint, bigint, bigint, text, text, text, bigint, bigint, bigint, bigint) owner to postgres;
        revoke execute on function resolver.reserve_offer(text, text, text, text, text, text, text, text, bigint, bigint, bigint, bytea, text, bytea, bigint, bigint, bigint, bigint, text, text, text, text, text, text, text, text, bigint, bigint, text, bigint, bigint, bigint, bigint, text, text, text, bigint, bigint, bigint, bigint) from public;
        grant execute on function resolver.reserve_offer(text, text, text, text, text, text, text, text, bigint, bigint, bigint, bytea, text, bytea, bigint, bigint, bigint, bigint, text, text, text, text, text, text, text, text, bigint, bigint, text, bigint, bigint, bigint, bigint, text, text, text, bigint, bigint, bigint, bigint) to lab_resolver;
        grant select on resolver.strict_operations, resolver.strict_offers, resolver.strict_admissions, resolver.strict_capability_scopes, resolver.strict_capability_methods to lab_observer;
        revoke select, insert, update, delete on resolver.strict_operations, resolver.strict_offers, resolver.strict_admissions, resolver.strict_capability_scopes, resolver.strict_capability_methods from lab_clock, lab_resolver, lab_bank;
        """ + "\n" + StrictSessionSchema.Sql + "\n" + StrictProviderSchema.Sql;
}
