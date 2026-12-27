#!/usr/bin/env bash
# 僅以已停止的部署容器識別映像及資料卷，避免重新建置或載入服務的機密。
set -euo pipefail
[[ $# == 0 && -t 0 && -t 1 ]] || { echo '請直接從本機終端執行，不接受參數或重導。' >&2; exit 2; }
cd "$(dirname "$0")"
endpoint=$(docker context inspect --format '{{.Endpoints.docker.Host}}')
[[ $endpoint == unix://* && ${DOCKER_HOST:-$endpoint} == unix://* ]] || { echo '只允許本機 Docker。' >&2; exit 1; }
export CUEECHOES_ENV_FILE=${CUEECHOES_ENV_FILE:-.env}
if [[ -f $CUEECHOES_ENV_FILE ]]; then export COMPOSE_ENV_FILES=$CUEECHOES_ENV_FILE; fi
container=$(docker compose ps -aq cueechoes)
[[ -n $container && $(docker inspect -f '{{.State.Status}}' "$container") == exited ]] ||
    { echo '請先完成停機備份，保留已停止的後台容器。' >&2; exit 1; }
image=$(docker inspect -f '{{.Image}}' "$container")
# 只取停止容器的資料庫設定，不套用可能已改過的 .env，也不轉交服務憑證。
database=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$container" |
    awk 'tolower($0) ~ /^database(__|:)path=/ { sub(/^[^=]*=/,""); print; count++ } END { if (count != 1) exit 1 }') ||
    { echo '無法確認部署使用的資料庫。' >&2; exit 1; }
[[ $database == /data/* && $database != */../* ]] || { echo '復原僅支援 /data 資料卷內的資料庫。' >&2; exit 1; }
project=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$container")
volume=$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Name}}{{end}}{{end}}' "$container")
docker volume inspect "$volume" >/dev/null
exec docker run --rm -it --name "$project-recovery" --network none --read-only --tmpfs /tmp \
    --cap-drop ALL --security-opt no-new-privileges --log-driver none \
    --env "Database__Path=$database" --mount "type=volume,source=$volume,target=/data" "$image" recover-admin
