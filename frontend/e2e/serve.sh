#!/usr/bin/env bash
# 以臨時資料庫、憑證與密碼啟動後台，結束時全部刪除。
# E2E_FIRST_SETUP=true 時不提供密碼檔，啟動後等待以日誌的設定碼建立管理員。
# 指定 CUEECHOES_LAB_IMAGE 時測試該映像，否則使用本機建置，要先執行 npm run build 才有前端產物。
set -euo pipefail
cd "$(dirname "$0")/../../backend/CueEchoes.Api"
umask 077
work=$(mktemp -d)
server=
trap '[ -z "$server" ] || { kill "$server" 2> /dev/null || true; wait "$server" || true; }; rm -rf "$work"' EXIT
trap 'exit 0' TERM INT

[ "${E2E_FIRST_SETUP:-}" = true ] || printf '%s\n' "$E2E_PASSWORD" > "$work/admin-password"
printf '%s\n' "$E2E_TOKEN" > "$work/ntfy-token"
# 測試收發用的帳號由替身視為一般帳號，內容只需要符合格式。
for role in publisher subscriber; do printf 'tk_%.29s\n' "$(openssl rand -hex 15)" > "$work/$role-token"; done
relay=()
if [ -n "${E2E_RELAY_PORT:-}" ]; then
    printf '%s\n' "$E2E_RELAY_SECRET" > "$work/relay-secret"
    printf 'tk_%.29s\n' "$(openssl rand -hex 15)" > "$work/relay-token"
    relay=(--Relay:Enabled=true --Relay:Port="$E2E_RELAY_PORT" --Relay:Cloudflare:SecretFile="$work/relay-secret" --Relay:Cloudflare:PublisherTokenFile="$work/relay-token")
fi
unset E2E_PASSWORD E2E_TOKEN E2E_RELAY_SECRET
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
    -keyout "$work/key.pem" -out "$work/cert.pem" 2> /dev/null
if [ -n "${CUEECHOES_LAB_IMAGE:-}" ]; then
    # 使用主機網路才能連到測試程式提供的 ntfy 替身。以目前的使用者執行，才能讀寫暫存目錄。
    admin=(docker run --rm --name "cueechoes-lab-$CUEECHOES_LAB_RUN-e2e" --network host --user "$(id -u):$(id -g)" --read-only --tmpfs /tmp
        -v "$work:$work" "$CUEECHOES_LAB_IMAGE" --DataProtection:Path="$work/keys")
else
    dotnet build --configuration Release --verbosity quiet
    admin=(dotnet bin/Release/net10.0/CueEchoes.Api.dll --contentroot "$PWD" --DataProtection:Path="$work/keys")
fi

writes=${E2E_WRITES:-true}
"${admin[@]}" --environment Production \
    --Database:Path="$work/data/admin.db" --Admin:PasswordFile="$work/admin-password" \
    --Ntfy:Url="http://127.0.0.1:$E2E_NTFY_PORT" --Ntfy:TokenFile="$work/ntfy-token" \
    --Writes:CreateUser="$writes" --Writes:ResetPassword="$writes" --Writes:DeleteUser="$writes" --Writes:SetAccess="$writes" --Writes:RemoveAccess="$writes" \
    --Writes:CreateToken="$writes" --Writes:RevokeToken="$writes" --Writes:SendTest="$writes" --TestNotifications:AllowCustom="$writes" \
    --TestNotifications:AllowTemplates="$writes" \
    --TestNotifications:Topics:0=lab-alerts --TestNotifications:Topics:1=lab-home --TestNotifications:Topics:2=lab-nas --TestNotifications:Topics:3=lab-ups \
    --TestNotifications:PublisherTokenFile="$work/publisher-token" --TestNotifications:SubscriberTokenFile="$work/subscriber-token" \
    "${relay[@]}" \
    --Kestrel:Endpoints:Https:Url="https://127.0.0.1:$E2E_PORT" \
    --Kestrel:Endpoints:Https:Certificate:Path="$work/cert.pem" \
    --Kestrel:Endpoints:Https:Certificate:KeyPath="$work/key.pem" &
server=$!
wait "$server"
