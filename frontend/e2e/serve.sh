#!/usr/bin/env bash
# 以臨時資料庫、憑證與密碼啟動後台，結束時全部刪除。先執行 npm run build 才有前端產物。
set -euo pipefail
cd "$(dirname "$0")/../../backend/CueEchoes.Api"
umask 077
work=$(mktemp -d)
server=
trap '[ -z "$server" ] || { kill "$server" 2> /dev/null || true; wait "$server" || true; }; rm -rf "$work"' EXIT
trap 'exit 0' TERM INT

printf '%s\n' "$E2E_PASSWORD" > "$work/admin-password"
printf '%s\n' "$E2E_TOKEN" > "$work/ntfy-token"
# 測試收發用的帳號由替身視為一般帳號，內容只需要符合格式。
for role in publisher subscriber; do printf 'tk_%.29s\n' "$(openssl rand -hex 15)" > "$work/$role-token"; done
unset E2E_PASSWORD E2E_TOKEN
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
    -keyout "$work/key.pem" -out "$work/cert.pem" 2> /dev/null
dotnet build --configuration Release --verbosity quiet

dotnet bin/Release/net10.0/CueEchoes.Api.dll --environment Production \
    --contentroot "$PWD" \
    --Database:Path="$work/data/admin.db" --Admin:PasswordFile="$work/admin-password" \
    --Ntfy:Url="http://127.0.0.1:$E2E_NTFY_PORT" --Ntfy:TokenFile="$work/ntfy-token" \
    --Writes:CreateUser=true --Writes:ResetPassword=true --Writes:DeleteUser=true --Writes:SetAccess=true --Writes:RemoveAccess=true \
    --Writes:CreateToken=true --Writes:RevokeToken=true --Writes:SendTest=true \
    --TestNotifications:Topics:0=lab-alerts --TestNotifications:Topics:1=lab-home --TestNotifications:Topics:2=lab-nas --TestNotifications:Topics:3=lab-ups \
    --TestNotifications:PublisherTokenFile="$work/publisher-token" --TestNotifications:SubscriberTokenFile="$work/subscriber-token" \
    --Kestrel:Endpoints:Https:Url="https://127.0.0.1:$E2E_PORT" \
    --Kestrel:Endpoints:Https:Certificate:Path="$work/cert.pem" \
    --Kestrel:Endpoints:Https:Certificate:KeyPath="$work/key.pem" &
server=$!
wait "$server"
