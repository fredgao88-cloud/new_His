#!/usr/bin/env bash
set -euo pipefail

cd ~/new-his

# Read read-only credentials from existing hospital_agent_api container env (zero hardcoded secrets)
HIS_USER=$(docker inspect hospital_agent_api --format '{{range .Config.Env}}{{println .}}{{end}}' | grep '^HIS_USER=' | cut -d= -f2-)
HIS_PASS=$(docker inspect hospital_agent_api --format '{{range .Config.Env}}{{println .}}{{end}}' | grep '^HIS_PASS=' | cut -d= -f2-)
HIS_DB=$(docker inspect hospital_agent_api --format '{{range .Config.Env}}{{println .}}{{end}}' | grep '^HIS_DB=' | cut -d= -f2-)
HIS_PORT=$(docker inspect hospital_agent_api --format '{{range .Config.Env}}{{println .}}{{end}}' | grep '^HIS_PORT=' | cut -d= -f2-)

HIS_DB="${HIS_DB:-his}"
HIS_PORT="${HIS_PORT:-1433}"
PG_PASS="${NEWHIS_PG_PASSWORD:-NewHisPg@2026!}"

LEGACY_CONN="Server=192.168.20.2,${HIS_PORT};Database=${HIS_DB};User Id=${HIS_USER};Password=${HIS_PASS};Encrypt=False;TrustServerCertificate=True;ApplicationIntent=ReadOnly;"
PG_CONN="Host=newhis-postgres;Port=5432;Database=newhis;Username=postgres;Password=${PG_PASS}"

# Legacy SQL Server 2008/2012 on 192.168.20.2 requires OpenSSL SECLEVEL=0 / TLSv1 for pre-login handshake
cat > /tmp/newhis_openssl_legacy.cnf << 'EOF'
openssl_conf = openssl_init

[openssl_init]
ssl_conf = ssl_sect

[ssl_sect]
system_default = system_default_sect

[system_default_sect]
MinProtocol = TLSv1
CipherString = DEFAULT:@SECLEVEL=0
EOF

echo "=== [1/3] Running master data & pharmacy stock sync from 192.168.20.2 (READ-ONLY) ==="
docker run --rm --network new-his_default \
  -v ~/new-his/backend:/src \
  -v /tmp/newhis_openssl_legacy.cnf:/tmp/openssl_legacy.cnf:ro \
  -w /src/NewHis.LegacyMigrator \
  -e "OPENSSL_CONF=/tmp/openssl_legacy.cnf" \
  -e "LEGACY_HIS_CONNECTION=${LEGACY_CONN}" \
  -e "NEWHIS_DB_CONNECTION=${PG_CONN}" \
  mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet run --configuration Release

echo "=== [2/3] Running full live clinical state restoration from 192.168.20.2 (READ-ONLY) ==="
docker run --rm --network new-his_default \
  -v ~/new-his/backend:/src \
  -v /tmp/newhis_openssl_legacy.cnf:/tmp/openssl_legacy.cnf:ro \
  -w /src/NewHis.LegacyMigrator \
  -e "OPENSSL_CONF=/tmp/openssl_legacy.cnf" \
  -e "LEGACY_HIS_CONNECTION=${LEGACY_CONN}" \
  -e "NEWHIS_DB_CONNECTION=${PG_CONN}" \
  mcr.microsoft.com/dotnet/sdk:8.0 \
  dotnet run --configuration Release --no-build -- --restore-state

rm -f /tmp/newhis_openssl_legacy.cnf

echo "=== [3/3] Cleaning 2023 legacy junk test patients & verifying latest dates ==="
docker exec newhis-postgres psql -U postgres -d newhis -c "
DELETE FROM pat_patient p
WHERE p.mrn IN ('m20230000740','m20230000741','m20230000742','m20230000743','m20230000744')
  AND NOT EXISTS (SELECT 1 FROM op_registration r WHERE r.patient_id = p.id)
  AND NOT EXISTS (SELECT 1 FROM ip_admission a WHERE a.patient_id = p.id);

SELECT 'latest_ip_admit' AS metric, MAX(admitted_at)::text AS val FROM ip_admission
UNION ALL SELECT 'latest_op_reg', MAX(created_at)::text FROM op_registration
UNION ALL SELECT 'active_in_ward', COUNT(*)::text FROM ip_admission WHERE status = 'IN_WARD'
UNION ALL SELECT 'total_ip_admissions', COUNT(*)::text FROM ip_admission
UNION ALL SELECT 'total_ip_orders', COUNT(*)::text FROM ip_order
UNION ALL SELECT 'total_patients', COUNT(*)::text FROM pat_patient
UNION ALL SELECT 'total_stock_batches', COUNT(*)::text FROM inv_stock_batch;
"
