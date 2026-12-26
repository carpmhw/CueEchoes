#!/usr/bin/env bash
# 備份與回復後台的資料與金鑰，不會讀寫 ntfy。
#   data.sh backup <新目錄> [--keep-stopped]   備份後恢復執行；升級前加上 --keep-stopped
#   data.sh restore <備份目錄>                 以備份當時的映像與資料，用唯讀方式啟動
set -euo pipefail
umask 077

fail() { echo "失敗：$*" >&2; exit 1; }

action=${1:-} target=${2:-} option=${3:-}
[[ $action =~ ^(backup|restore)$ && -n $target && ( -z $option || "$action $option" = 'backup --keep-stopped' ) ]] || { sed -n '2,4s/^# //p' "$0" >&2; exit 2; }
target=$(realpath -m -- "$target")
cd "$(dirname "$0")"
export CUEECHOES_ENV_FILE=${CUEECHOES_ENV_FILE:-.env}
if [ -f "$CUEECHOES_ENV_FILE" ]; then export COMPOSE_ENV_FILES=$CUEECHOES_ENV_FILE; fi

# 以指定的映像讀寫資料卷。沿用服務的掛載與執行身分，不需要知道資料卷的名稱，也不需要 root。
in_volumes() { local image=$1; shift; CUEECHOES_IMAGE=$image docker compose run --rm --no-deps -T --entrypoint "$1" cueechoes "${@:2}"; }

# 停止後台再執行後續步驟，資料庫與尚未合併的交易紀錄才會一致。原本在執行時，中途失敗或中斷都會恢復。
stop_service() {
    if [ -n "$container" ] && [ "$(docker inspect -f '{{.State.Running}}' "$container")" = true ]; then
        # 中斷時容器可能還在停止，要先等它停完才能重新啟動。
        trap 'docker compose stop cueechoes; docker compose up -d --no-recreate --no-build --wait cueechoes' EXIT
    fi
    docker compose stop cueechoes
}

# 把目前的資料、金鑰、設定與指定的映像存成完整的備份。
save() {
    local directory=$1 image volume
    image=cueechoes:backup-$(date -u +%Y%m%dT%H%M%SZ)
    # 先記下名稱再加標籤，中途失敗時才找得到要刪除的標籤。有標籤的映像不會在重新建置後被清除。
    echo "$image" > "$directory/image"
    docker tag "$2" "$image"
    docker image inspect -f '{{.Id}}' "$image" > "$directory/image-id"
    for volume in data keys; do in_volumes "$image" tar -C / -cf - "$volume" < /dev/null > "$directory/$volume.tar"; done
    if [ -f "$CUEECHOES_ENV_FILE" ]; then cp "$CUEECHOES_ENV_FILE" "$directory/env"; fi
    (cd "$directory" && sha256sum -- * > SHA256SUMS)
}

container=$(docker compose ps -aq cueechoes)

if [ "$action" = backup ]; then
    [ ! -e "$target" ] || fail "$target 已經存在，請指定新的目錄。"
    [ -n "$container" ] || fail '找不到後台的容器。'
    mkdir -p "$target"
    stop_service
    save "$target" "$(docker inspect -f '{{.Image}}' "$container")"
    if [ -n "$option" ]; then trap - EXIT; fi
    echo "備份完成：$target"
    exit
fi

[ -f "$target/SHA256SUMS" ] || fail "$target 不是完整的備份。"
(cd "$target" && sha256sum --quiet --check SHA256SUMS) || fail '備份內容與當時不同。'
image=$(< "$target/image")
[ "$(docker image inspect -f '{{.Id}}' "$image" 2> /dev/null)" = "$(< "$target/image-id")" ] || fail "找不到備份當時的映像 $image。"
replaced=$target/replaced-$(date -u +%Y%m%dT%H%M%SZ)
mkdir "$replaced"
stop_service
# 先保留目前的資料，回復錯了還能找回來。
current=$image
if [ -n "$container" ]; then current=$(docker inspect -f '{{.Image}}' "$container"); fi
save "$replaced" "$current"
trap 'echo "回復沒有完成，後台可能已停止。排除原因後重新執行相同的指令；回復前的資料在 $replaced，也可以用 restore 回復。" >&2' EXIT
for volume in data keys; do
    in_volumes "$image" sh -c "find /$volume -mindepth 1 -delete && tar -C / -xpf -" < "$target/$volume.tar"
done
CUEECHOES_IMAGE=$image CUEECHOES_READ_ONLY=true docker compose up -d --no-build --wait cueechoes
trap - EXIT
cat <<END
已回復並以唯讀方式啟動。回復前的資料在 $replaced
核對登入、總覽與操作紀錄後，執行以下指令恢復原本的寫入設定：
  docker tag $image $(docker compose config --images cueechoes)
  docker compose up -d --no-build --wait
升級時改過 .env 的話，先改回原本的內容，再重新查看映像名稱。
ntfy 的帳號、規則與 Token 不會跟著回復，要依操作紀錄自行核對。
END
