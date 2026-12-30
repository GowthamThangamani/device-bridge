#!/usr/bin/env bash
set -euo pipefail
umask 022

readonly APP_ROOT="/opt/device-bridge"
readonly RELEASES="${APP_ROOT}/releases"
readonly CURRENT="${APP_ROOT}/current"
readonly DATA_DIR="/var/lib/device-bridge"
readonly SERVICE_USER="device-bridge"
readonly SERVICE_GROUP="device-bridge"
readonly SERVICE_NAME="device-bridge-relay"
readonly PORT="8081"
readonly UNIT_PATH="/etc/systemd/system/${SERVICE_NAME}.service"
readonly NGINX_AVAILABLE="/etc/nginx/sites-available/device-bridge-relay"
readonly NGINX_ENABLED="/etc/nginx/sites-enabled/device-bridge-relay"
readonly ACME_ROOT="/var/www/letsencrypt"
readonly MANAGED_MARKER="# Managed by Device Bridge."

fail() {
  printf 'Device Bridge deployment failed: %s\n' "$*" >&2
  exit 1
}

if (( EUID != 0 )); then
  fail "run this script as root"
fi

if (( $# != 3 )); then
  fail "expected a release commit SHA, an archive path, and a relay domain"
fi

release_id="$1"
archive_path="$2"
relay_domain="$3"
if [[ ! "$release_id" =~ ^[0-9a-f]{40}$ ]]; then
  fail "release SHA is invalid"
fi
if [[ ! "$relay_domain" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}$ ]] ||
  (( ${#relay_domain} > 253 )); then
  fail "relay domain is invalid"
fi
if [[ "$archive_path" != "/tmp/device-bridge-relay-${release_id}.tar.gz" ]]; then
  fail "archive path does not match the release SHA"
fi
if [[ ! -f "$archive_path" || -L "$archive_path" || ! -s "$archive_path" ]]; then
  fail "release archive is missing or empty"
fi

readonly DOMAIN="$relay_domain"
readonly CERTIFICATE="/etc/letsencrypt/live/${DOMAIN}/fullchain.pem"
readonly CERTIFICATE_KEY="/etc/letsencrypt/live/${DOMAIN}/privkey.pem"

stage_dir=""
nginx_backup=""
hook_tmp=""
unit_tmp=""
cleanup() {
  if [[ -n "$stage_dir" && -d "$stage_dir" ]]; then
    rm -rf -- "$stage_dir"
  fi
  for temporary_file in "$nginx_backup" "$hook_tmp" "$unit_tmp"; do
    if [[ -n "$temporary_file" ]]; then
      rm -f -- "$temporary_file"
    fi
  done
  rm -f -- "$archive_path"
}
trap cleanup EXIT

for command_name in awk certbot chmod chown cmp cp curl dirname getent grep groupadd id install ln mktemp mv nginx node readlink rm runuser sed ss systemctl tar useradd; do
  if ! command -v "$command_name" >/dev/null 2>&1; then
    fail "required command is missing: ${command_name}"
  fi
done

node_bin="$(command -v node)"
if [[ ! "$node_bin" =~ ^/[A-Za-z0-9._/-]+$ ]]; then
  fail "Node.js executable path is not suitable for a systemd unit"
fi
node_major="$(node -p 'process.versions.node.split(".")[0]')"
if [[ ! "$node_major" =~ ^[0-9]+$ ]] || (( node_major < 22 )); then
  fail "Node.js 22 or later is required"
fi

systemctl is-active --quiet nginx || fail "Nginx is not active"
nginx -t

for path in "$APP_ROOT" /etc/nginx/sites-available /etc/nginx/sites-enabled; do
  if [[ -e "$path" && ! -d "$path" ]]; then
    fail "expected a directory at ${path}"
  fi
done
if [[ -L "$APP_ROOT" ]]; then
  fail "refusing to use a symlink for ${APP_ROOT}"
fi
if [[ -L "$RELEASES" ]]; then
  fail "refusing to use a symlink for ${RELEASES}"
fi
if [[ -L "$DATA_DIR" ]]; then
  fail "refusing to use a symlink for ${DATA_DIR}"
fi
if [[ -L "$NGINX_AVAILABLE" ]]; then
  fail "refusing to use a symlink for ${NGINX_AVAILABLE}"
fi
if [[ -e "$NGINX_AVAILABLE" ]]; then
  if [[ ! -f "$NGINX_AVAILABLE" ]] || ! grep -F -q -- "$MANAGED_MARKER" "$NGINX_AVAILABLE"; then
    fail "refusing to overwrite an unmanaged Nginx site file"
  fi
elif grep -R -F -q -- "$DOMAIN" /etc/nginx/sites-enabled /etc/nginx/conf.d 2>/dev/null; then
  fail "the relay domain is already configured outside the managed site file"
fi
if [[ -e "$NGINX_ENABLED" || -L "$NGINX_ENABLED" ]]; then
  if [[ ! -L "$NGINX_ENABLED" ]] || [[ "$(readlink -f "$NGINX_ENABLED")" != "$NGINX_AVAILABLE" ]]; then
    fail "refusing to replace an unmanaged Nginx site link"
  fi
fi
if [[ -L "$UNIT_PATH" ]]; then
  fail "refusing to replace a symlink at ${UNIT_PATH}"
fi
if [[ -e "$UNIT_PATH" ]] && ! grep -F -q -- "$MANAGED_MARKER" "$UNIT_PATH"; then
  fail "refusing to overwrite an unmanaged systemd unit"
fi
if [[ -L "$CURRENT" ]]; then
  previous_release="$(readlink -f "$CURRENT")"
  if [[ "$previous_release" != "${RELEASES}/"* ]]; then
    fail "current release symlink points outside the managed releases directory"
  fi
elif [[ -e "$CURRENT" ]]; then
  fail "refusing to replace a non-symlink current release path"
else
  previous_release=""
fi
if ss -ltn | awk '$4 ~ /:8081$/ { found = 1 } END { exit !found }' &&
  ! systemctl is-active --quiet "$SERVICE_NAME"; then
  fail "port ${PORT} is already in use by another service"
fi
if ! tar -tzf "$archive_path" >/dev/null; then
  fail "release archive is invalid"
fi
if tar -tzf "$archive_path" | grep -E '(^/|(^|/)\.\.(/|$))' >/dev/null; then
  fail "release archive contains an unsafe path"
fi

if ! getent group "$SERVICE_GROUP" >/dev/null 2>&1; then
  groupadd --system "$SERVICE_GROUP"
fi
if ! id -u "$SERVICE_USER" >/dev/null 2>&1; then
  useradd --system --gid "$SERVICE_GROUP" --home-dir "$DATA_DIR" \
    --no-create-home --shell /usr/sbin/nologin "$SERVICE_USER"
fi

install -d -o root -g root -m 0755 "$APP_ROOT" "$RELEASES"
install -d -o "$SERVICE_USER" -g "$SERVICE_GROUP" -m 0700 "$DATA_DIR"
install -d -o root -g root -m 0755 "${ACME_ROOT}/.well-known/acme-challenge"

release_dir="${RELEASES}/${release_id}"
if [[ -L "$release_dir" ]]; then
  fail "refusing to use a symlink as a release directory"
fi
if [[ -d "$release_dir" ]]; then
  if [[ ! -f "${release_dir}/dist/index.js" || ! -f "${release_dir}/package.json" ]]; then
    fail "an incomplete release already exists at ${release_dir}"
  fi
else
  stage_dir="$(mktemp -d "${RELEASES}/.stage-${release_id}.XXXXXX")"
  chown "$SERVICE_USER:$SERVICE_GROUP" "$stage_dir"
  chmod 0644 "$archive_path"
  if ! runuser -u "$SERVICE_USER" -- tar --no-same-owner --no-same-permissions \
    -xzf "$archive_path" -C "$stage_dir"; then
    rm -rf -- "$stage_dir"
    stage_dir=""
    fail "could not extract the release archive"
  fi
  if [[ ! -f "${stage_dir}/dist/index.js" || ! -f "${stage_dir}/package.json" ||
    ! -f "${stage_dir}/node_modules/better-sqlite3/build/Release/better_sqlite3.node" ]]; then
    rm -rf -- "$stage_dir"
    stage_dir=""
    fail "release archive is missing required relay files"
  fi
  chown -R root:root "$stage_dir"
  chmod -R a+rX,go-w "$stage_dir"
  mv "$stage_dir" "$release_dir"
  stage_dir=""
fi

(
  cd "$release_dir"
  runuser -u "$SERVICE_USER" -- "$node_bin" -e \
    'const Database = require("better-sqlite3"); const db = new Database(":memory:"); db.close();'
)

site_had_previous="false"
site_link_had_previous="false"
nginx_backup="$(mktemp)"
if [[ -e "$NGINX_AVAILABLE" ]]; then
  cp -p "$NGINX_AVAILABLE" "$nginx_backup"
  site_had_previous="true"
fi
if [[ -L "$NGINX_ENABLED" ]]; then
  site_link_had_previous="true"
fi

restore_nginx() {
  if [[ "$site_had_previous" == "true" ]]; then
    cp -p "$nginx_backup" "$NGINX_AVAILABLE"
  else
    rm -f -- "$NGINX_AVAILABLE"
  fi
  if [[ "$site_link_had_previous" != "true" ]]; then
    rm -f -- "$NGINX_ENABLED"
  fi
  if nginx -t && systemctl reload nginx; then
    return 0
  fi
  printf '%s\n' "Device Bridge deployment failed: Nginx rollback could not be reloaded." >&2
  return 1
}

config_ready="false"
if [[ -s "$CERTIFICATE" && -s "$CERTIFICATE_KEY" && -f "$NGINX_AVAILABLE" ]] &&
  grep -F -q 'listen 443 ssl;' "$NGINX_AVAILABLE" &&
  grep -F -q 'acme-challenge' "$NGINX_AVAILABLE"; then
  config_ready="true"
fi

if [[ "$site_link_had_previous" != "true" ]]; then
  ln -s "$NGINX_AVAILABLE" "$NGINX_ENABLED"
fi

if [[ "$config_ready" != "true" ]]; then
  cat > "$NGINX_AVAILABLE" <<'NGINX'
# Managed by Device Bridge.
server {
    listen 80;
    server_name __RELAY_DOMAIN__;

    location ^~ /.well-known/acme-challenge/ {
        root /var/www/letsencrypt;
        default_type text/plain;
        try_files $uri =404;
    }

    location / {
        return 404;
    }
}
NGINX
  sed -i "s|__RELAY_DOMAIN__|${DOMAIN}|g" "$NGINX_AVAILABLE"

  if ! nginx -t || ! systemctl reload nginx; then
    restore_nginx || true
    fail "could not activate the temporary ACME challenge site"
  fi
fi

certbot_hook="/etc/letsencrypt/renewal-hooks/deploy/device-bridge-reload-nginx"
install -d -o root -g root -m 0755 "$(dirname "$certbot_hook")"
hook_tmp="$(mktemp)"
cat > "$hook_tmp" <<'HOOK'
#!/bin/sh
set -eu
systemctl reload nginx
HOOK
if [[ -e "$certbot_hook" ]] && ! cmp -s "$hook_tmp" "$certbot_hook"; then
  rm -f -- "$hook_tmp"
  restore_nginx || true
  fail "refusing to overwrite an unmanaged Certbot deploy hook"
fi
install -o root -g root -m 0755 "$hook_tmp" "$certbot_hook"
rm -f -- "$hook_tmp"
hook_tmp=""

if ! certbot certonly --webroot --webroot-path "$ACME_ROOT" \
  --cert-name "$DOMAIN" -d "$DOMAIN" --non-interactive --agree-tos \
  --register-unsafely-without-email; then
  restore_nginx || true
  fail "Certbot could not issue or renew the relay certificate"
fi

unit_tmp="$(mktemp)"
cat > "$unit_tmp" <<UNIT
# Managed by Device Bridge.
[Unit]
Description=Device Bridge relay and MCP server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=${SERVICE_USER}
Group=${SERVICE_GROUP}
WorkingDirectory=${CURRENT}
Environment=NODE_ENV=production
Environment=HOST=127.0.0.1
Environment=PORT=${PORT}
Environment=DATA_DIR=${DATA_DIR}
ExecStart=${node_bin} ${CURRENT}/dist/index.js
Restart=on-failure
RestartSec=5
UMask=0077
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=${DATA_DIR}

[Install]
WantedBy=multi-user.target
UNIT
install -o root -g root -m 0644 "$unit_tmp" "$UNIT_PATH"
rm -f -- "$unit_tmp"
unit_tmp=""

cat > "$NGINX_AVAILABLE" <<'NGINX'
# Managed by Device Bridge.
server {
    listen 80;
    server_name __RELAY_DOMAIN__;

    location ^~ /.well-known/acme-challenge/ {
        root /var/www/letsencrypt;
        default_type text/plain;
        try_files $uri =404;
    }

    location / {
        return 301 https://$host$request_uri;
    }
}

server {
    listen 443 ssl;
    server_name __RELAY_DOMAIN__;

    ssl_certificate /etc/letsencrypt/live/__RELAY_DOMAIN__/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/__RELAY_DOMAIN__/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;

    client_max_body_size 26m;
    client_body_timeout 5m;

    location / {
        proxy_pass http://127.0.0.1:8081;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_buffering off;
        proxy_request_buffering off;
        proxy_connect_timeout 10s;
        proxy_read_timeout 31m;
        proxy_send_timeout 31m;
    }
}
NGINX
sed -i "s|__RELAY_DOMAIN__|${DOMAIN}|g" "$NGINX_AVAILABLE"

if ! nginx -t || ! systemctl reload nginx; then
  restore_nginx || true
  fail "could not activate the relay reverse proxy"
fi

rollback_service() {
  if [[ -n "$previous_release" && -d "$previous_release" ]]; then
    rollback_link="${APP_ROOT}/.current-rollback-$$"
    ln -sfn "$previous_release" "$rollback_link"
    mv -Tf "$rollback_link" "$CURRENT"
    systemctl restart "$SERVICE_NAME" || true
  else
    rm -f -- "$CURRENT"
    systemctl disable --now "$SERVICE_NAME" || true
  fi
}

next_link="${APP_ROOT}/.current-${release_id}.next"
if [[ -e "$next_link" && ! -L "$next_link" ]]; then
  restore_nginx || true
  fail "refusing to replace an unmanaged current-release staging path"
fi
ln -sfn "$release_dir" "$next_link"
mv -Tf "$next_link" "$CURRENT"

if ! systemctl daemon-reload || ! systemctl enable "$SERVICE_NAME" >/dev/null; then
  rollback_service
  restore_nginx || true
  fail "could not prepare the relay systemd service"
fi
if ! systemctl restart "$SERVICE_NAME"; then
  rollback_service
  restore_nginx || true
  systemctl --no-pager --full status "$SERVICE_NAME" || true
  fail "the relay service failed to start"
fi

health_response=""
for _ in {1..15}; do
  if health_response="$(curl --fail --silent --max-time 2 --resolve "${DOMAIN}:443:127.0.0.1" \
    "https://${DOMAIN}/healthz" 2>/dev/null)" &&
    [[ "$health_response" == *'"status":"ok"'* ]]; then
    break
  fi
  health_response=""
  sleep 2
done
if [[ -z "$health_response" ]]; then
  rollback_service
  restore_nginx || true
  systemctl --no-pager --full status "$SERVICE_NAME" || true
  fail "the HTTPS relay health check failed"
fi

printf 'Relay health: %s\n' "$health_response"
printf 'Deployed release: %s\n' "$release_id"
printf 'Relay URL: https://%s\n' "$DOMAIN"
