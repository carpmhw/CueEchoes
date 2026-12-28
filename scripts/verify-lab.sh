#!/usr/bin/env bash
# 從乾淨的複本建置映像，在隔離環境執行契約、部署與瀏覽器測試，結束時只清理本次建立的資源。
# 密碼與 Token 都由測試當場產生。結果與遮罩後的診斷放在 artifacts/verify-lab/。
set -euo pipefail
cd "$(dirname "$0")/.."

# 測試程式也會檢查，這裡先擋下，才不會白白建置。
if [ -n "${CUEECHOES_LAB_URL:-}" ] && ! [[ $CUEECHOES_LAB_URL =~ ^http://127\.0\.0\.1:[0-9]+/?$ ]]; then
    echo '拒絕執行：CUEECHOES_LAB_URL 只能是 http://127.0.0.1:<埠號>，驗收不會連到既有的服務。' >&2
    exit 2
fi

root=$PWD
run=v$(od -An -N4 -tx1 /dev/urandom | tr -d ' \n')
prefix=cueechoes-lab-$run
work=$(mktemp -d "/tmp/$prefix-XXXX")
report=$root/artifacts/verify-lab
step_pid=

# 測試的暫存檔也放在同一個目錄，中斷後才能一併刪除。
export TMPDIR=$work/tmp CUEECHOES_LAB_RUN=$run CUEECHOES_LAB_IMAGE=cueechoes-lab:$run CUEECHOES_VERSION=lab-$run
# 不留下以暫存目錄為工作目錄的常駐建置程序。
export MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false DOTNET_CLI_USE_MSBUILD_SERVER=0
# 由這裡產生瀏覽器測試的密碼，才能從工具的輸出遮罩。
E2E_PASSWORD=$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')
export E2E_PASSWORD
mkdir "$work/tmp" "$work/repo" "$work/logs"

# 依名稱前綴清理。測試正常結束時已自行刪除，這裡處理中斷與失敗。
# shellcheck disable=SC2086 # 刻意拆成多個名稱
clean() {
    local names tag
    names=$(docker ps -aq --filter "name=^$prefix"); [ -z "$names" ] || docker rm -f $names
    names=$(docker network ls -q --filter "name=^$prefix"); [ -z "$names" ] || docker network rm $names
    names=$(docker volume ls -q --filter "name=^$prefix"); [ -z "$names" ] || docker volume rm $names
    # Portainer 部署的資料夾由容器的執行身分擁有，以只掛載本次暫存目錄的容器取回，才能讀取與刪除。
    if [ -n "$(find "$work/tmp" ! -user "$(id -u)" -print -quit 2> /dev/null)" ]; then
        docker run --rm --user 0 --network none -v "$work/tmp:/work" --entrypoint chown "$CUEECHOES_LAB_IMAGE" -R "$(id -u):$(id -g)" /work
    fi
    # 備份腳本建立的標籤記在備份目錄內，只刪除這些，不碰其他備份。
    for tag in $(find "$work/tmp" -name image -type f -exec cat {} +) $(docker images --format '{{.Repository}}:{{.Tag}}' "cueechoes-lab:$run*"); do
        docker image rm "$tag" || true
    done
}

# Token、本次的密碼，以及啟動日誌中的首次設定碼。
secret_pattern="tk_[-_A-Za-z0-9]{29}|$E2E_PASSWORD|[A-HJKMNP-Z2-9]{4}(-[A-HJKMNP-Z2-9]{4}){2}"

# 不論成功、失敗或中斷都會執行。
finish() {
    local status=$?
    trap '' INT TERM HUP
    set +e
    if [ -n "$step_pid" ] && kill -0 "$step_pid" 2> /dev/null; then
        # 先讓測試自行清理，逾時才強制結束。
        kill -TERM -- "-$step_pid"
        for _ in {1..20}; do kill -0 -- "-$step_pid" 2> /dev/null || break; sleep 0.5; done
        kill -KILL -- "-$step_pid" 2> /dev/null
    fi
    clean > /dev/null
    rm -rf "$report"
    mkdir -p "$report"
    cp -R "$work/logs" "$report/"
    [ ! -d "$work/repo/artifacts" ] || cp -R "$work/repo/artifacts/." "$report/"
    # 測試已各自遮罩，這裡是最後一道檢查，涵蓋建置與測試工具的輸出。
    grep -rlZE "$secret_pattern" "$report" | xargs -0r sed -i -E "s/$secret_pattern/***/g"
    rm -rf "$work"
    [ "$status" -eq 0 ] && echo "驗收通過，結果在 $report" || echo "驗收沒有通過，遮罩後的診斷在 $report" >&2
    exit "$status"
}
trap finish EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap 'exit 129' HUP

# 在獨立的程序群組執行，收到中斷時才能連同子程序一起結束。
step() {
    local name=$1 status=0; shift
    echo "== $name"
    setsid "$@" > "$work/logs/$name.log" 2>&1 &
    step_pid=$!
    wait "$step_pid" || status=$?
    step_pid=
    if [ "$status" -ne 0 ]; then
        echo "$name 失敗：" >&2
        tail -n 60 "$work/logs/$name.log" | sed -E "s/$secret_pattern/***/g" >&2
        exit "$status"
    fi
}

# 只取版控與尚未加入版控的檔案，本機的憑證、資料庫與建置產物都不會帶入。
git ls-files -z --cached --others --exclude-standard | tar --null --ignore-failed-read -T - -cf - 2> /dev/null | tar -xf - -C "$work/repo"
cd "$work/repo"

step 設定檢查 docker compose -f deploy/compose.yaml config --quiet
step 建置映像 docker build --progress plain --build-arg CUEECHOES_VERSION -t "$CUEECHOES_LAB_IMAGE" .
step 契約與部署測試 dotnet test tests/contract
cd frontend
step 安裝前端套件 npm ci --no-audit --no-fund
step 安裝瀏覽器 npx playwright install ${CI:+--with-deps} chromium
step 瀏覽器測試 npm run e2e
grep -hE '總計:|Total:|passed|skipped' "$work/logs/契約與部署測試.log" "$work/logs/瀏覽器測試.log"
