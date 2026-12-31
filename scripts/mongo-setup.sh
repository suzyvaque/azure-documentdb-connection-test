#!/usr/bin/env bash
# MongoDB Community 8.0 node setup for the capability benchmark (Linux CustomScript extension, runs as root).
# Idempotent: safe to re-run (e.g. when bench.bicep is redeployed with another node count).
#
#   mongo-setup.sh <index> <count> <keyVaultName> [adminUser=benchadmin]
#
# - mongodb-org 8.0 from repo.mongodb.org (Ubuntu 24.04 noble), packages held
# - Premium SSD v2 data disk (LUN 0; NVMe on Das_v6, SCSI elsewhere) -> XFS, /data (fstab nofail), /data/db owned by mongodb, readahead 32 sectors
# - TLS cert/key, CA and replica-set keyfile from Key Vault (VM managed identity, private endpoint)
# - /etc/mongod.conf: requireTLS, replSet rs0, authorization + keyFile, dbPath /data/db; everything else default
# - OS tuning per the MongoDB 8.0 production notes: THP ENABLED (8.0 uses the per-CPU TCMalloc; 7.0 and older
#   want it disabled), glibc rseq off for mongod, vm.swappiness=1
# - connection limits for the 50,000-connection hold test (one thread per connection in mongod): LimitNOFILE/LimitNPROC 200000,
#   TasksMax infinity, kernel.pid_max / threads-max / vm.max_map_count raised, somaxconn 65535, net.maxIncomingConnections 120000
# - node 1 only: rs.initiate (mongo-01, priority 2) and the admin user (root) via the localhost exception
# - /usr/local/sbin/bench-mongosh: mongosh helper for scripts/bench-ops.ps1 (reads the admin password from
#   Key Vault on the node; it is never passed on a command line)
# Log: /var/log/mongo-setup.log. Secret values are never printed.
set -euo pipefail

IDX="${1:?usage: mongo-setup.sh <index> <count> <keyVaultName> [adminUser]}"
COUNT="${2:?node count}"
KV="${3:?key vault name}"
ADMIN_USER="${4:-benchadmin}"

LOG=/var/log/mongo-setup.log
exec > >(tee -a "$LOG") 2>&1
log() { echo "$(date -u +%Y-%m-%dT%H:%M:%SZ) [mongo-setup] [$(hostname)] $*"; }
log "start: index=$IDX count=$COUNT kv=$KV adminUser=$ADMIN_USER"

export DEBIAN_FRONTEND=noninteractive
APT=(apt-get -y -q -o DPkg::Lock::Timeout=900)

# ---------- 1. packages ----------
"${APT[@]}" update
"${APT[@]}" install gnupg curl xfsprogs python3
if [ ! -s /usr/share/keyrings/mongodb-server-8.0.gpg ]; then
  curl -fsSL https://pgp.mongodb.com/server-8.0.asc | gpg --batch --yes -o /usr/share/keyrings/mongodb-server-8.0.gpg --dearmor
fi
echo "deb [ arch=amd64,arm64 signed-by=/usr/share/keyrings/mongodb-server-8.0.gpg ] https://repo.mongodb.org/apt/ubuntu noble/mongodb-org/8.0 multiverse" \
  > /etc/apt/sources.list.d/mongodb-org-8.0.list
if ! dpkg -s mongodb-org >/dev/null 2>&1; then
  "${APT[@]}" update
  "${APT[@]}" install mongodb-org
fi
# Same version for the whole benchmark (no unattended upgrades of the server).
apt-mark hold mongodb-org mongodb-org-database mongodb-org-server mongodb-mongosh mongodb-org-mongos mongodb-org-tools >/dev/null 2>&1 || true
log "mongod $(mongod --version 2>/dev/null | sed -n 1p || true)"

# ---------- 2. data disk -> /data (XFS) ----------
LABEL=mongodata
if [ -z "$(blkid -L "$LABEL" 2>/dev/null || true)" ]; then
  DEV=""
  # NVMe (Das_v6): azure-vm-utils udev links /dev/disk/azure/data/by-lun/N; SCSI sizes: /dev/disk/azure/scsi1/lunN.
  for link in /dev/disk/azure/data/by-lun/0 /dev/disk/azure/scsi1/lun0; do
    if [ -e "$link" ]; then DEV="$(readlink -f "$link")"; break; fi
  done
  if [ -z "$DEV" ]; then
    # Fallback (e.g. no azure-vm-utils links): the unpartitioned, unformatted 512 GiB disk (nvme0n2 / sdc ...).
    for d in $(lsblk -dbnpo NAME,TYPE | awk '$2=="disk"{print $1}'); do
      size=$(lsblk -dbno SIZE "$d")
      children=$(lsblk -no NAME "$d" | wc -l)
      fstype=$(blkid -o value -s TYPE "$d" 2>/dev/null || true)
      if [ "$size" -eq $((512 * 1024 * 1024 * 1024)) ] && [ "$children" -eq 1 ] && [ -z "$fstype" ]; then DEV="$d"; break; fi
    done
  fi
  [ -n "$DEV" ] || { log "FAIL: data disk not found"; exit 1; }
  if [ -n "$(lsblk -no NAME "$DEV" | sed -n '2p')" ] || [ -n "$(blkid -o value -s TYPE "$DEV" 2>/dev/null || true)" ]; then
    log "FAIL: $DEV has partitions or a filesystem but no label $LABEL; not formatting it"; exit 1
  fi
  log "formatting $DEV as XFS ($LABEL)"
  mkfs.xfs -q -L "$LABEL" "$DEV"
  udevadm settle
fi
DEV="$(blkid -L "$LABEL")"
mkdir -p /data
grep -q "LABEL=$LABEL" /etc/fstab || echo "LABEL=$LABEL /data xfs defaults,noatime,nofail 0 2" >> /etc/fstab
mountpoint -q /data || mount /data
# Readahead 32 sectors (16 KiB) on the data disk, also after reboots.
echo "ACTION==\"add|change\", SUBSYSTEM==\"block\", ENV{ID_FS_LABEL}==\"$LABEL\", ATTR{queue/read_ahead_kb}=\"16\"" > /etc/udev/rules.d/99-mongodata-readahead.rules
blockdev --setra 32 "$DEV"
mkdir -p /data/db
chown mongodb:mongodb /data/db
log "data disk $DEV mounted at /data ($(df -h --output=size /data | tail -n1 | tr -d ' ')), readahead $(blockdev --getra "$DEV")"

# ---------- 3. OS tuning ----------
cat > /etc/systemd/system/enable-transparent-huge-pages.service <<'EOF'
[Unit]
Description=Enable Transparent Hugepages (THP) for MongoDB 8.0
DefaultDependencies=no
After=sysinit.target local-fs.target
Before=mongod.service

[Service]
Type=oneshot
ExecStart=/bin/sh -c 'echo always | tee /sys/kernel/mm/transparent_hugepage/enabled > /dev/null && echo defer+madvise | tee /sys/kernel/mm/transparent_hugepage/defrag > /dev/null && echo 0 | tee /sys/kernel/mm/transparent_hugepage/khugepaged/max_ptes_none > /dev/null && echo 1 | tee /proc/sys/vm/overcommit_memory > /dev/null'

[Install]
WantedBy=basic.target
EOF
cat > /etc/sysctl.d/90-mongodb.conf <<'EOF'
vm.swappiness = 1
# capacity test: up to ~100k connections (one mongod thread each)
kernel.pid_max = 4194303
kernel.threads-max = 1000000
vm.max_map_count = 1048576
net.core.somaxconn = 65535
net.ipv4.tcp_max_syn_backlog = 65535
EOF
sysctl -q -p /etc/sysctl.d/90-mongodb.conf
mkdir -p /etc/systemd/system/mongod.service.d
cat > /etc/systemd/system/mongod.service.d/10-bench.conf <<'EOF'
[Unit]
RequiresMountsFor=/data
After=enable-transparent-huge-pages.service

[Service]
Environment=GLIBC_TUNABLES=glibc.pthread.rseq=0
LimitNOFILE=200000
LimitNPROC=200000
TasksMax=infinity
EOF
systemctl daemon-reload
systemctl enable --now enable-transparent-huge-pages.service >/dev/null 2>&1
systemctl start enable-transparent-huge-pages.service
log "THP $(cat /sys/kernel/mm/transparent_hugepage/enabled), swappiness $(cat /proc/sys/vm/swappiness), pid_max $(cat /proc/sys/kernel/pid_max), max_map_count $(cat /proc/sys/vm/max_map_count)"

# ---------- 4. Key Vault helpers (also used by bench-mongosh) ----------
cat > /etc/mongo-bench.conf <<EOF
KV_NAME=$KV
ADMIN_USER=$ADMIN_USER
NODE_INDEX=$IDX
EOF
chmod 0644 /etc/mongo-bench.conf

cat > /usr/local/lib/bench-kv.sh <<'EOF'
# Sourced. kv_secret_to_file <kvName> <secretName> <path>: writes the secret value to <path> (never to stdout).
# Retries for ~15 min: the VM role assignment on the Key Vault can take a few minutes to propagate.
kv_secret_to_file() {
  local kv="$1" name="$2" path="$3" hdr resp i
  hdr="$(mktemp /run/kvhdr.XXXXXX)"; resp="$(mktemp /run/kvresp.XXXXXX)"
  chmod 0600 "$hdr" "$resp"
  for i in $(seq 1 90); do
    if curl -sf -H Metadata:true -o "$resp" \
         'http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fvault.azure.net' \
       && python3 -c 'import json,sys; print("Authorization: Bearer " + json.load(open(sys.argv[1]))["access_token"])' "$resp" > "$hdr" \
       && curl -sf -H @"$hdr" -o "$resp" "https://${kv}.vault.azure.net/secrets/${name}?api-version=7.4" \
       && python3 -c 'import json,sys; open(sys.argv[2],"w").write(json.load(open(sys.argv[1]))["value"])' "$resp" "$path"; then
      rm -f "$hdr" "$resp"; return 0
    fi
    sleep 10
  done
  rm -f "$hdr" "$resp"
  echo "Key Vault read failed: ${name}" >&2
  return 1
}
EOF
chmod 0644 /usr/local/lib/bench-kv.sh
# shellcheck source=/dev/null
. /usr/local/lib/bench-kv.sh

# ---------- 5. TLS material + keyfile ----------
umask 077
install_secret() { # <secret> <path> <mode>
  local tmp; tmp="$(mktemp /etc/.bench.XXXXXX)"
  kv_secret_to_file "$KV" "$1" "$tmp"
  if [ -f "$2" ] && cmp -s "$tmp" "$2"; then rm -f "$tmp"; else mv -f "$tmp" "$2"; CHANGED=1; fi
  chown mongodb:mongodb "$2"; chmod "$3" "$2"
}
CHANGED=0
install_secret bench-mongo-tls-pem /etc/mongod-tls.pem 0600
install_secret bench-mongo-tls-ca /etc/mongod-ca.pem 0644
install_secret bench-mongo-keyfile /etc/mongod-keyfile 0400
umask 022
log "TLS certificate, CA and keyfile installed from Key Vault (changed=$CHANGED)"

# ---------- 6. mongod.conf ----------
NEWCONF="$(mktemp)"
cat > "$NEWCONF" <<'EOF'
# Written by scripts/mongo-setup.sh (capability benchmark). Defaults everywhere else (WiredTiger cache default).
storage:
  dbPath: /data/db
systemLog:
  destination: file
  logAppend: true
  path: /var/log/mongodb/mongod.log
net:
  port: 27017
  bindIp: 0.0.0.0
  maxIncomingConnections: 120000
  tls:
    mode: requireTLS
    certificateKeyFile: /etc/mongod-tls.pem
    CAFile: /etc/mongod-ca.pem
    allowConnectionsWithoutCertificates: true
processManagement:
  timeZoneInfo: /usr/share/zoneinfo
replication:
  replSetName: rs0
security:
  authorization: enabled
  keyFile: /etc/mongod-keyfile
EOF
if ! cmp -s "$NEWCONF" /etc/mongod.conf; then mv -f "$NEWCONF" /etc/mongod.conf; chmod 0644 /etc/mongod.conf; CHANGED=1; else rm -f "$NEWCONF"; fi

systemctl enable mongod >/dev/null 2>&1
if systemctl is-active --quiet mongod; then
  if [ "$CHANGED" -eq 1 ]; then log "config changed: restarting mongod"; systemctl restart mongod; fi
else
  systemctl start mongod
fi

# ---------- 7. bench-mongosh helper ----------
cat > /usr/local/sbin/bench-mongosh <<'EOF'
#!/usr/bin/env bash
# bench-mongosh [--noauth] '<javascript>'   (root only; local mongod over TLS)
# Authenticates as the bench admin with the password read from Key Vault into the environment of mongosh only.
set -euo pipefail
. /etc/mongo-bench.conf
. /usr/local/lib/bench-kv.sh
NOAUTH=0
if [ "${1:-}" = "--noauth" ]; then NOAUTH=1; shift; fi
JS="${1:?javascript}"
OPTS=(--quiet --tls --tlsCAFile /etc/mongod-ca.pem --host localhost --port 27017)
if [ "$NOAUTH" -eq 1 ]; then exec mongosh "${OPTS[@]}" --eval "$JS"; fi
PWF="$(mktemp /run/benchpw.XXXXXX)"; chmod 0600 "$PWF"
trap 'rm -f "$PWF"' EXIT
kv_secret_to_file "$KV_NAME" bench-mongo-admin-pw "$PWF"
BENCH_USER="$ADMIN_USER" BENCH_PW="$(cat "$PWF")" mongosh "${OPTS[@]}" \
  --eval "db.getSiblingDB('admin').auth(process.env.BENCH_USER, process.env.BENCH_PW); $JS"
EOF
chmod 0700 /usr/local/sbin/bench-mongosh

# Wait until mongod answers hello over TLS (no auth needed).
msh_out() { /usr/local/sbin/bench-mongosh --noauth "$1" 2>/dev/null | tail -n1 || true; }
for i in $(seq 1 120); do
  [ "$(msh_out 'db.hello().ok')" = "1" ] && break
  [ "$i" -eq 120 ] && { log "FAIL: mongod did not answer within 10 min (see /var/log/mongodb/mongod.log)"; exit 1; }
  sleep 5
done
log "mongod answers on 27017 (TLS)"
log "mongod limits: $(awk '/open files|processes/{print $1,$2,$3,$4,$5}' /proc/$(pidof mongod)/limits | tr '\n' ';')"

# ---------- 8. replica set + admin user (node 1 only) ----------
if [ "$IDX" -eq 1 ]; then
  SETNAME="$(msh_out 'db.hello().setName || ""')"
  if [ -z "$SETNAME" ]; then
    log "initiating replica set rs0 with mongo-01:27017 (priority 2)"
    /usr/local/sbin/bench-mongosh --noauth "JSON.stringify(rs.initiate({_id: 'rs0', members: [{_id: 0, host: 'mongo-01:27017', priority: 2}]}))"
  else
    log "replica set already initiated ($SETNAME)"
  fi
  for i in $(seq 1 60); do
    [ "$(msh_out 'db.hello().isWritablePrimary')" = "true" ] && break
    [ "$i" -eq 60 ] && { log "FAIL: mongo-01 did not become primary"; exit 1; }
    sleep 5
  done
  PWF="$(mktemp /run/benchpw.XXXXXX)"; chmod 0600 "$PWF"
  kv_secret_to_file "$KV" bench-mongo-admin-pw "$PWF"
  # Auth works -> user exists. Otherwise create it through the localhost exception (only while no user exists).
  AUTH="$(BENCH_USER="$ADMIN_USER" BENCH_PW="$(cat "$PWF")" mongosh --quiet --tls --tlsCAFile /etc/mongod-ca.pem --host localhost \
       --eval "try { db.getSiblingDB('admin').auth(process.env.BENCH_USER, process.env.BENCH_PW); print('AUTH-OK') } catch (e) { print('AUTH-NO') }" 2>/dev/null || true)"
  if [ "${AUTH##*$'\n'}" = "AUTH-OK" ]; then
    log "admin user $ADMIN_USER already exists"
  else
    log "creating admin user $ADMIN_USER (root) via the localhost exception"
    BENCH_USER="$ADMIN_USER" BENCH_PW="$(cat "$PWF")" mongosh --quiet --tls --tlsCAFile /etc/mongod-ca.pem --host localhost \
      --eval "db.getSiblingDB('admin').createUser({user: process.env.BENCH_USER, pwd: process.env.BENCH_PW, roles: [{role: 'root', db: 'admin'}], mechanisms: ['SCRAM-SHA-256']}); print('USER-CREATED')"
  fi
  rm -f "$PWF"
else
  log "node $IDX of $COUNT: mongod started; scripts/bench-ops.ps1 -Action MongoAddMembers adds it to rs0"
fi

log "done"
