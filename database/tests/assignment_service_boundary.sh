#!/usr/bin/env bash
# Exercise real PostgreSQL login identities on a disposable, network-isolated server.
set -euo pipefail
export LC_ALL=C
pg=$(docker run --detach --rm --network none --env POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -fv "$pg" >/dev/null' EXIT
for attempt in {1..120}; do
    if docker exec "$pg" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
as_login() {
    local who=$1
    shift
    docker exec -i "$pg" psql -XqAt -U "$who" -d postgres -v ON_ERROR_STOP=1 -v VERBOSITY=verbose "$@"
}
owner() { as_login directory_owner "$@"; }
provision() {
    owner -v schema=Directory -v service="$1" <database/operations/grant_assignment_service.sql
}
deprovision() {
    owner -v schema=Directory -v service="$1" <database/operations/revoke_assignment_service.sql
}
decline() {
    local reason=$1 output
    shift
    if output=$("$@" 2>&1) || ! grep -Fq "$reason" <<< "$output"; then
        printf 'Expected %s. Received %s\n' "$reason" "$output" >&2
        exit 1
    fi
}
as_login postgres <<'SQL'
create role directory_owner login;
create role service_a login;
create role service_b login;
create role outsider login;
create role untrusted login;
create role privileged login bypassrls;
create schema "Directory" authorization directory_owner;
SQL
migrations=src/Meridian.Identity/Migrations
migrate() {
    { echo 'begin;'; sed 's/__SCHEMA__/"Directory"/g' "$1"; echo; echo 'commit;'; } | owner
}
owner -c 'alter default privileges revoke execute on functions from public'
migrate "$migrations/001_user_access_assignment.sql"
owner <<'SQL'
-- In the host this table belongs to the shared migration runner.
create table "Directory".identity_access_schema_migrations (
    filename text primary key, checksum text, applied_at timestamptz not null default now());
grant usage on schema "Directory" to outsider;
grant select,insert,update on "Directory".user_access_assignment to outsider;
insert into "Directory".user_access_assignment
    (assignment_id, principal_id, principal_kind, scope_kind, scope_id, role, permission_names,
     permission_mask, effective_from, granted_by, rationale, correlation_id, version, created_at_utc, updated_at_utc)
select gen_random_uuid(), login, 'User', scope, gen_random_uuid(), 'Viewer', '[]',
    0, now(), 'operator', 'fixture', login, 1, now(), now()
from (values ('reader-a','Company'), ('reader-b','Fund')) as fixture(login,scope);
SQL
migrate "$migrations/002_assignment_service_boundary.sql"
read_directory='select count(*) from "Directory".user_access_assignment'
activate='select "Directory".activate_assignment_service_isolation()'
[[ $(as_login outsider -c "$read_directory") == 2 ]]
decline 'No identity service login' owner -c "$activate"
decline 'no rows returned' provision privileged
decline 'no rows returned' provision outsider
as_login postgres -c 'grant service_a to outsider'
decline 'no rows returned' provision service_a
as_login postgres -c 'revoke service_a from outsider'
provision service_a
provision service_b
as_login postgres -c 'grant service_b to untrusted'
decline 'Stale, privileged or unprovisioned' owner -c "$activate"
as_login postgres -c 'revoke service_b from untrusted'
for privilege in insert update; do
    owner -c "revoke $privilege on \"Directory\".user_access_assignment from service_a"
    decline 'Stale, privileged or unprovisioned' owner -c "$activate"
    owner -c "grant $privilege on \"Directory\".user_access_assignment to service_a"
done
as_login service_a -c 'select filename, checksum from "Directory".identity_access_schema_migrations'
decline 42501 as_login service_a -c 'select * from "Directory".identity_access_schema_migrations'
decline 42501 as_login service_a -c 'update "Directory".identity_access_schema_migrations set checksum=null'

decline 42501 as_login service_a -c "$activate"
owner -c 'create policy legacy on "Directory".user_access_assignment using (true)'
decline 'Existing identity directory policies' owner -c "$activate"
owner -c 'drop policy legacy on "Directory".user_access_assignment'
owner -c 'grant truncate on "Directory".user_access_assignment to service_b'
decline 'Stale, privileged or unprovisioned' owner -c "$activate"
[[ $(as_login outsider -c "$read_directory") == 2 ]]
owner -c 'revoke truncate on "Directory".user_access_assignment from service_b'
owner -c 'grant update on "Directory".user_access_assignment to service_b with grant option'
decline 'Stale, privileged or unprovisioned' owner -c "$activate"
owner -c 'revoke grant option for update on "Directory".user_access_assignment from service_b'
owner -c 'grant select on "Directory".user_access_assignment to public'
decline 'Stale, privileged or unprovisioned' owner -c "$activate"
owner -c 'revoke select on "Directory".user_access_assignment from public'
owner -c "$activate"
[[ $(as_login service_a -c "$read_directory") == 2 ]]
as_login service_a <<'SQL'
update "Directory".user_access_assignment set version=2 where principal_id='reader-b' and version=1;
insert into "Directory".user_access_assignment
    (assignment_id, principal_id, principal_kind, scope_kind, role, permission_names, permission_mask,
     effective_from, granted_by, rationale, correlation_id, version, created_at_utc, updated_at_utc)
values (gen_random_uuid(),'reader-c','User','Global','Viewer','[]',0,now(),'operator','fixture','c',1,now(),now())
on conflict (assignment_id) do nothing;
SQL
[[ $(as_login service_b -c 'select sum(version) from "Directory".user_access_assignment') == 4 ]]
decline 42501 as_login service_a -c 'delete from "Directory".user_access_assignment'
decline 42501 as_login service_a -c 'select * from "Directory".assignment_service_logins'
decline 42501 as_login outsider -c "$read_directory"
# Even an accidental new permissive policy or SET ROLE cannot satisfy the restrictive policy.
owner -c 'grant execute on function "Directory".require_assignment_service() to outsider'
owner -c 'create policy accidental on "Directory".user_access_assignment using (true)'
decline 'not an identity directory service' as_login outsider -c "set app.tenant_id='other'; $read_directory"
decline 42501 as_login outsider -c 'update "Directory".user_access_assignment set version=99'
decline 42501 as_login outsider -c 'insert into "Directory".user_access_assignment select * from "Directory".user_access_assignment'
as_login postgres -c 'grant service_a to untrusted'
decline 'not an identity directory service' as_login untrusted -c "set role service_a; $read_directory"
as_login postgres -c 'revoke service_a from untrusted'
owner -c 'drop policy accidental on "Directory".user_access_assignment'
# A prepared statement cannot cache directory membership across statements.
as_login postgres <<'SQL'
set session authorization service_a;
prepare read_dir as select count(*) from "Directory".user_access_assignment;
execute read_dir;
reset session authorization;
delete from "Directory".assignment_service_logins where login_name='service_a';
set session authorization service_a;
do $$
begin
    execute 'execute read_dir';
    raise exception 'Prepared statement retained membership';
exception when insufficient_privilege then null;
end
$$;
SQL
as_login postgres -c 'alter role service_b rename to retired_service'
decline 'not an identity directory service' as_login retired_service -c "$read_directory"
as_login postgres -c 'create role service_b login'
owner -c 'grant usage on schema "Directory" to service_b; grant select on "Directory".user_access_assignment to service_b; grant execute on function "Directory".require_assignment_service() to service_b'
decline 'not an identity directory service' as_login service_b -c "$read_directory"
decline 'no rows returned' deprovision service_b
as_login postgres -c 'drop owned by service_b; drop role service_b; alter role retired_service rename to service_b'
deprovision service_b
decline 42501 as_login service_b -c "$read_directory"
[[ $(owner -c 'select sum(version) from "Directory".user_access_assignment') == 4 ]]
[[ $(owner -c 'select count(*) from "Directory".assignment_service_logins') == 0 ]]
echo 'Directory upgrade, service writes, policy cutover, stale roles and revocation passed.'
