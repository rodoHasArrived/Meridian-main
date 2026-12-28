#!/usr/bin/env bash
# Run from the repo root. PostgreSQL is disposable and has no network.
set -euo pipefail
id=$(docker run -d --rm --network none -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16.14-alpine)
trap 'docker rm -f "$id" >/dev/null' EXIT
for attempt in {1..60}; do
    if docker exec "$id" pg_isready -h 127.0.0.1 -U postgres >/dev/null; then break; fi
    sleep 1
done
dir=src/Meridian.Storage/SecurityMaster/Migrations
{
    echo 'begin; create schema options; set local search_path = options, pg_catalog;
          create table securities(security_id uuid primary key);'
    cat "$dir/006_security_master_option_reference_projection.sql"
    cat <<'SQL'
insert into option_contract_projection (contract_symbol, option_chain_id, underlying_symbol,
    put_call, strike, expiry_date, multiplier, lifecycle_stat, updated_at, version)
select 'C'||i, 'chain'||(i%500), 'ABC', 'Call', i, '2028-06-01', 100, 'Listed', now(), 1
from generate_series(1,50000) i;
insert into option_series_projection
select option_chain_id,contract_symbol,underlying_symbol,expiry_date,strike,put_call
from option_contract_projection;
analyze option_series_projection;
analyze option_contract_projection;
SQL
    for phase in before after; do
        if [[ $phase == after ]]; then
            cat "$dir/085_option_series_contract_index.sql"
        fi
        echo "\\echo $phase"
        cat <<'SQL'
savepoint probe;
explain (analyze,buffers,timing off) delete from option_series_projection where contract_symbol='C342';
rollback to probe;
explain (analyze,buffers,timing off) delete from option_contract_projection where contract_symbol='C342';
do $$
begin
    if (select count(*) from option_series_projection) <> 49999
        or exists (select from option_series_projection where contract_symbol='C342') then
        raise exception 'incorrect cascade';
    end if;
end $$;
rollback to probe;
SQL
    done
    echo 'rollback;'
} | sed 's/__SCHEMA__/options/g' | docker exec -i "$id" psql -qX -v ON_ERROR_STOP=1 -U postgres
