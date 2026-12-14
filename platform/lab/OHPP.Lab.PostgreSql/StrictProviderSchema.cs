namespace OHPP.Lab.PostgreSql;

internal static class StrictProviderSchema
{
    internal const string Sql = """
        create table resolver.strict_producers (
            requester text not null, resolver text not null, origin text not null,
            scope text not null, target text not null, generation bigint not null,
            method text not null, version bigint not null, principal text not null,
            revision bigint not null, stage_write boolean not null, stage_read boolean not null,
            submit boolean not null, valid_from bigint not null, valid_until bigint not null,
            primary key(requester,resolver,origin,scope,target,generation,method,version,principal,revision)
        );
        create table resolver.strict_provider_events (
            requester text not null, operation_id text not null, attempt_id text not null,
            kind text not null check (kind in ('arrival','stage','recorded')),
            tick bigint not null, original bytea not null, reply bytea not null,
            primary key(requester,operation_id,attempt_id,kind),
            foreign key(requester,operation_id,attempt_id) references resolver.strict_opens
        );
        create trigger strict_provider_fence before insert on resolver.strict_provider_events
            for each row execute function clock.require_fence();
        grant select on resolver.strict_provider_events, resolver.strict_producers to lab_observer;
        revoke all on resolver.strict_provider_events, resolver.strict_producers from public, lab_resolver, lab_bank, lab_clock;

        -- Each event commits its exact bytes to the retained journal. A missing
        -- row, missing entry, changed clock or changed original refuses recovery.
        create function resolver.provider_history(p text, op text, att text, g bigint)
        returns setof resolver.strict_provider_events
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare e resolver.strict_provider_events%rowtype; n int := 0;
                prefix text := p || '/' || op || '/' || att || ':';
        begin
            for e in select * from resolver.strict_provider_events h
                where h.requester=p and h.operation_id=op and h.attempt_id=att loop
                if not exists (select 1 from clock.journal j where j.generation=g and j.tick=e.tick
                    and j.actor='lab_resolver' and j.event='strict-' || e.kind
                    and j.detail=prefix || encode(public.digest(e.original,'sha256'),'hex')
                    || ':' || encode(public.digest(e.reply,'sha256'),'hex')) then
                    raise exception 'missing provider custody' using errcode='55000';
                end if;
                n := n+1;
                return next e;
            end loop;
            if n <> (select count(*) from clock.journal j where j.generation=g and j.actor='lab_resolver'
                and j.event in ('strict-arrival','strict-stage','strict-recorded') and starts_with(j.detail,prefix)) then
                raise exception 'incomplete provider history' using errcode='55000';
            end if;
        end;
        $$;
        revoke execute on function resolver.provider_history from public;

        create function resolver.provider_access(c jsonb, original bytea, reply bytea)
        returns table(error text, state bytea, kind text, tick bigint, request_body bytea, result bytea)
        language plpgsql security definer set search_path = pg_catalog, clock, resolver as $$
        declare
            r jsonb := c->'Reference'; cp jsonb := c->'checkpoint';
            p text := r->>'Requester'; op text := r->>'Operation'; att text := r->>'Attempt';
            t bigint := (cp->>'Tick')::bigint; g bigint := (cp->>'Generation')::bigint;
            a bigint := (cp->>'AuthorityRevision')::bigint; rev bigint := (cp->>'ResolverRevision')::bigint;
            cmd text := c->>'command'; v jsonb; o resolver.strict_opens%rowtype;
            prefix text := p || '/' || op || '/' || att || ':';
            h resolver.strict_provider_events%rowtype;
            existing boolean := false;
        begin
            if session_user <> 'lab_resolver' then raise insufficient_privilege; end if;
            perform clock.require_read_committed();
            perform pg_advisory_xact_lock(7,42424242);
            perform clock.validate_checkpoint(g,t,a,rev,cp->>'JournalHash',null,null,null);
            error := 'E05';
            select * into o from resolver.strict_opens x where x.requester=p and x.operation_id=op and x.attempt_id=att;
            if not found then return next; return; end if;
            v := convert_from(o.snapshot,'UTF8')::jsonb;
            if v->'Reference' is distinct from r or v->>'Binding' is distinct from c->>'Binding'
               or v#>>'{Producer,Principal}' is distinct from c->>'Principal'
               or g <> (r->>'Generation')::bigint or not exists (
                 select 1 from resolver.strict_producers d where d.requester=p and d.resolver=r->>'Resolver'
                   and d.origin=r->>'Origin' and d.scope=r->>'Scope' and d.target=r->>'Target'
                   and d.generation=g and d.principal=c->>'Principal'
                   and d.method=v#>>'{Method,Id}' and d.version=(v#>>'{Method,Version}')::bigint
                   and d.revision=(v#>>'{Producer,Revision}')::bigint and d.valid_from<=t and t<d.valid_until
                   and case cmd when 'arrival' then d.stage_write when 'stage' then d.stage_write and d.stage_read
                            when 'stage-read' then d.stage_read when 'recorded' then d.submit else false end
               ) then return next; return; end if;
            if not exists (select 1 from clock.journal j where j.event='strict-open' and j.generation=g
                and j.detail=prefix || encode(public.digest(o.original,'sha256'),'hex') || ':'
                || encode(public.digest(o.snapshot,'sha256'),'hex') || ':' || o.until) then
                error := 'E09'; return next; return;
            end if;
            state := o.snapshot; error := null;
            for h in select * from resolver.provider_history(p,op,att,g) loop
                if original is null then
                    existing := true;
                    kind := h.kind; tick := h.tick; request_body := h.original; result := h.reply;
                    return next;
                elsif h.kind = cmd or h.kind='recorded' then
                    raise exception 'already recorded' using errcode='55000';
                end if;
            end loop;
            if original is null then
                if not existing then return next; end if;
                return;
            end if;
            if cmd='stage-read' or t>=o.until or t<(v->>'Opened')::bigint or reply is null then
                error := 'E09'; return next; return;
            end if;
            insert into resolver.strict_provider_events values(p,op,att,cmd,t,original,reply);
            insert into clock.journal(generation,tick,authority_revision,resolver_revision,actor,event,detail)
              values(g,t,a,rev,'lab_resolver','strict-' || cmd,prefix
                || encode(public.digest(original,'sha256'),'hex') || ':' || encode(public.digest(reply,'sha256'),'hex'));
            return next;
        end;
        $$;
        revoke execute on function resolver.provider_access from public;
        grant execute on function resolver.provider_access to lab_resolver;
        """;
}
