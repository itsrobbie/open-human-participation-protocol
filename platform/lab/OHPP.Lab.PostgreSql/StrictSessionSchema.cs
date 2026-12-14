namespace OHPP.Lab.PostgreSql;

/// <summary>Runtime has only function access. The checkpoint and transaction lock
/// span lookup, local method evaluation, durable first Open and the journal.</summary>
internal static class StrictSessionSchema
{
    internal const string Sql = """
        alter table resolver.strict_admissions add column grant_read boolean not null default false;
        create table resolver.strict_exchanges (
            origin text not null, requester text not null, exchange text not null,
            fingerprint text not null, expires bigint not null,
            primary key (origin, requester, exchange)
        );
        create table resolver.strict_opens (
            requester text not null, operation_id text not null, attempt_id text not null,
            original bytea not null, snapshot bytea not null, until bigint not null,
            primary key (requester, operation_id, attempt_id),
            foreign key (requester, operation_id, attempt_id)
                references resolver.strict_offers (requester, operation_id, attempt_id)
        );
        create trigger strict_opens_fence before insert on resolver.strict_opens
            for each row execute function clock.require_fence();
        create trigger strict_exchanges_fence before insert or update on resolver.strict_exchanges
            for each row execute function clock.require_fence();
        grant select on resolver.strict_opens, resolver.strict_exchanges to lab_observer;
        revoke all on resolver.strict_opens, resolver.strict_exchanges from public, lab_resolver, lab_bank, lab_clock;

        create function resolver.session_access(c jsonb, original bytea default null, snapshot bytea default null)
        returns table (error text, operation_body bytea, offer_body bytea, saved_open bytea, saved_snapshot bytea, recorded bytea)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare
            r jsonb := c->'reference';
            cp jsonb := c->'checkpoint';
            t bigint := (cp->>'Tick')::bigint;
            g bigint := (cp->>'Generation')::bigint;
            a bigint := (cp->>'AuthorityRevision')::bigint;
            revision bigint := (cp->>'ResolverRevision')::bigint;
            principal text := r->>'Requester';
            op text := r->>'Operation';
            att text := r->>'Attempt';
            route text := c->>'route';
            identity_key text := principal || '/' || op || '/' || att || ':';
            prior resolver.strict_exchanges%rowtype;
            held resolver.strict_offers%rowtype;
            opened resolver.strict_opens%rowtype;
            owned resolver.strict_operations%rowtype;
            stored_detail text;
            expires bigint;
        begin
            if session_user <> 'lab_resolver' then raise insufficient_privilege; end if;
            perform clock.require_read_committed();
            perform pg_advisory_xact_lock(7,42424242);
            perform clock.validate_checkpoint(g,t,a,revision,cp->>'JournalHash',null,null,null);
            error := 'E05';
            if route is null or route not in ('offer','open','read') or not exists (
                select 1 from resolver.strict_admissions d
                where d.requester = principal and d.resolver = r->>'Resolver' and d.origin = r->>'Origin'
                  and d.scope = r->>'Scope' and d.target = r->>'Target'
                  and d.generation = g and g = (r->>'Generation')::bigint
                  and d.credential_id = c->>'key' and d.authority_revision = a
                  and (route = 'read' or d.grant_offer_open)
                  and (route = 'offer' or d.grant_read)
                  and d.valid_from <= (c->>'start')::bigint and (c->>'end')::bigint <= d.valid_until
                  and (c->>'start')::bigint <= (c->>'created')::bigint
                  and (c->>'created')::bigint <= (c->>'receipt')::bigint
                  and (c->>'receipt')::bigint <= t and t < (c->>'expires')::bigint
                  and t < (c->>'end')::bigint
            ) then return next; return; end if;

            select * into owned from resolver.strict_operations o where o.requester=principal and o.operation_id=op;
            if found then
                if owned.resolver is distinct from r->>'Resolver' or owned.origin is distinct from r->>'Origin'
                   or owned.scope is distinct from r->>'Scope' or owned.target is distinct from r->>'Target'
                   or owned.generation <> g then return next; return; end if;
            elsif route <> 'offer' then return next; return;
            end if;
            select * into prior from resolver.strict_exchanges e
              where e.origin=r->>'Origin' and e.requester=principal and e.exchange=c->>'exchange';
            if found and prior.expires > t then
                if prior.fingerprint is distinct from c->>'fingerprint' then
                    error := 'E06'; return next; return;
                end if;
            else
                insert into resolver.strict_exchanges values
                    (r->>'Origin',principal,c->>'exchange',c->>'fingerprint',(c->>'expires')::bigint)
                on conflict (origin, requester, exchange) do update
                    set fingerprint=excluded.fingerprint, expires=excluded.expires;
            end if;
            if route = 'offer' then error := null; return next; return; end if;
            select * into held from resolver.strict_offers f
              where f.requester=principal and f.operation_id=op and f.attempt_id=att;
            if not found then return next; return; end if;
            if not exists (select 1 from clock.journal j where j.event='strict-offer' and j.generation=g
              and j.detail = identity_key || encode(public.digest(owned.operation_body,'sha256'),'hex')
              || ':' || encode(public.digest(held.request_body,'sha256'),'hex')
              || ':' || encode(public.digest(held.response_body,'sha256'),'hex')
              || ':' || held.issued || ':' || held.until || ':' || held.custody_ref) then
                error := 'E09'; return next; return;
            end if;
            select * into opened from resolver.strict_opens s
              where s.requester=principal and s.operation_id=op and s.attempt_id=att;
            select j.detail into stored_detail from clock.journal j
              where j.event='strict-open' and j.generation=g and starts_with(j.detail,identity_key);
            if opened.original is not null then
                if stored_detail is distinct from identity_key || encode(public.digest(opened.original,'sha256'),'hex')
                    || ':' || encode(public.digest(opened.snapshot,'sha256'),'hex') || ':' || opened.until then
                    error := 'E09'; return next; return;
                end if;
            elsif stored_detail is not null then
                error := 'E09'; return next; return;
            elsif route='read' then return next; return;
            elsif original is not null then
                expires := least(t+300, owned.deadline);
                if snapshot is null or t < held.issued or t >= held.until or t >= expires
                   or (convert_from(snapshot,'UTF8')::jsonb->>'Until')::bigint is distinct from expires
                   or (convert_from(snapshot,'UTF8')::jsonb->>'Opened')::bigint is distinct from t then
                    error := 'E09'; return next; return;
                end if;
                if not exists (
                    select 1 from resolver.strict_producers d, lateral
                      (select convert_from(snapshot,'UTF8')::jsonb as val) data
                    where d.requester=owned.requester and d.resolver=owned.resolver and d.origin=owned.origin
                      and d.scope=owned.scope and d.target=owned.target and d.generation=g
                      and d.method=val#>>'{Method,Id}' and d.version=(val#>>'{Method,Version}')::bigint
                      and d.principal=val#>>'{Producer,Principal}' and d.revision=(val#>>'{Producer,Revision}')::bigint
                      and d.submit and d.valid_from<=t and t<d.valid_until
                ) then error := 'E08'; return next; return; end if;
                insert into resolver.strict_opens values (principal,op,att,original,snapshot,expires)
                  returning * into opened;
                insert into clock.journal(generation,tick,authority_revision,resolver_revision,actor,event,detail)
                  values(g,t,a,revision,'lab_resolver','strict-open',identity_key
                    || encode(public.digest(original,'sha256'),'hex') || ':'
                    || encode(public.digest(snapshot,'sha256'),'hex') || ':' || expires);
            end if;
            error := null;
            operation_body := owned.operation_body;
            offer_body := held.response_body;
            saved_open := opened.original;
            saved_snapshot := opened.snapshot;
            select h.reply into recorded from resolver.provider_history(principal,op,att,g) h where h.kind='recorded';
            return next;
        end;
        $$;
        revoke execute on function resolver.session_access(jsonb,bytea,bytea) from public;
        grant execute on function resolver.session_access(jsonb,bytea,bytea) to lab_resolver;
        """;
}
