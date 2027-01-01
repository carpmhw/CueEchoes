# Portainer 部署

在 Portainer Web editor 貼上 Compose，主機免下載儲存庫。預設以 HTTPS 直連，僅允許內網來源。同機或容器內的 Nginx 請用[一般部署](../README.md)。

- Portainer 2.33 LTS 以上、Docker Standalone、Docker Engine 28 以上（`linux/amd64`）。不支援 Swarm、Podman 或 rootless Docker。
- 需有執行中的 ntfy，並能在主機以 Bash 執行 `sudo` 和 `docker`。

## 1. 選擇版本

從 [Releases](https://github.com/carpmhw/CueEchoes/releases) 選擇 `v1.1.0` 起的正式版，使用同版指南、Compose 和 GHCR 映像。`v1.0.0` 不支援設定碼。

## 2. 準備資料夾

`/srv/cueechoes` 可換成其他絕對路徑，之後的指令也要一起更換。容器以 UID 1654 執行，不會自動建立資料夾或調整權限：

```bash
sudo mkdir -p /srv/cueechoes/{data,keys,secrets}
sudo chown 1654:1654 /srv/cueechoes/{data,keys,secrets}
sudo chmod 700 /srv/cueechoes/{data,keys,secrets}
```

| 資料夾 | 內容 |
|---|---|
| `data` | 管理員帳號、操作紀錄、主題目錄、Token 備註與加密的測試收發憑證。請放在本機磁碟，不要使用 NFS 或 SMB |
| `keys` | Data Protection 金鑰、自簽憑證與私鑰 |
| `secrets` | ntfy Token 等秘密，容器只能讀取 |

## 3. 建立 Stack

1. 在 **Networks** 找到 ntfy 所在的網路名稱。ntfy 在其他主機時，先新增一個 bridge 網路，再使用它的名稱。
2. 選擇 **Stacks → Add stack**，名稱填 `cueechoes`。後面的指令以這個名稱為準。
3. 選擇 **Web editor**，貼上 [`compose.yaml`](compose.yaml) 的完整內容。
4. 在 **Environment variables → Advanced mode** 貼上下列六個必填欄位，替換 `<版本>`（例如 `v1.1.0`）、主機內網 IPv4、路徑、網路與 ntfy 位址。跨主機連接 ntfy 請用 HTTPS。

   ```text
   CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:<版本>
   CUEECHOES_STORAGE=/srv/cueechoes
   CUEECHOES_BIND=192.168.1.10
   CUEECHOES_ADDRESS=192.168.1.10
   NTFY_NETWORK=shared-ntfy
   Ntfy__Url=http://ntfy
   ```

5. 按下 **Deploy the stack**。

> [!IMPORTANT]
> 不要把密碼、Token 或私鑰填進環境變數，能開啟 Portainer 的人都看得到。

若與一般部署並存，另取 Stack 名稱，調整下方容器名稱，並為 `CUEECHOES_PORT`、`CUEECHOES_SUBNET`、`CUEECHOES_GATEWAY` 指定未使用的值。

## 4. 首次設定

部署後立即完成：

1. 在 **Containers** 開啟 `cueechoes-cueechoes-1` 的 **Logs**，找到最後一筆憑證 SHA-256 指紋與設定碼。
2. 從內網裝置開啟 `https://192.168.1.10:8088`，在瀏覽器的警告頁確認指紋相同再繼續。若不一致或無法核對，請停止操作。
3. 輸入設定碼，並設定至少 12 個字元的管理員密碼。完成後會直接登入，請把密碼存至密碼管理器。

設定碼只能使用一次，尚未使用時每次重新啟動都會更換。

> [!WARNING]
> 已經使用過的後台不應該再要求建立管理員。出現時代表掛載到錯誤的資料夾，請先停止容器並核對 `CUEECHOES_STORAGE`，不要繼續設定。

## 5. 連接 ntfy

**在 ntfy 容器產生 Token。** 到 **Containers → ntfy 的容器 → Console**，選 `/bin/sh`，按 **Connect**。若使用主機終端機，可改用 `docker exec -it 容器名稱 /bin/sh` 進入同一個容器。

1. 執行 `ntfy user list`，找出 `role: admin` 的帳號。這是 ntfy 的管理員，與步驟 4 的後台帳號分開。
2. 僅在沒有管理員時，執行 `ntfy user add --role=admin cueadmin` 並依提示設定密碼。
3. 將下方的 `cueadmin` 換成實際的 ntfy 管理員帳號，再執行指令。只複製 `tk_` 開頭的值，勿截圖或分享。

```bash
ntfy token add --label=cueechoes cueadmin
```

**在 CueEchoes 主機的 Bash 儲存檔案。** 離開容器 Console，確認已完成步驟 2。執行以下指令，出現提示時貼上 Token 並按 Enter。畫面不會顯示輸入的內容：

```bash
(
  read -rsp 'Token：' token || exit 1
  [ -n "$token" ] || exit 1
  printf '%s\n' "$token" | sudo install -o 1654 -g 1654 -m 0600 /dev/stdin /srv/cueechoes/secrets/ntfy-token
)
```

更新檔案不必重啟。重新整理總覽，開啟「帳號」確認資料可讀。容器健康檢查只涵蓋後台和本機資料庫。

### 登入後出現 `Ntfy:TokenFile`

1. 在 **Containers → CueEchoes 的容器 → Volumes** 確認 `${CUEECHOES_STORAGE}/secrets` 唯讀掛載到 `/run/secrets`。若只看到 `/data` 和 `/keys`，在 **Stacks → 對應的 Stack → Editor** 依 [Compose 範例](compose.yaml) 補上 `secrets` 掛載，保留原有資料卷，再按 **Update the stack**。
2. 在 **CueEchoes 容器**的 Console 以預設身分執行下列檢查。這只檢查檔案狀態，不顯示內容：

   ```sh
   f=/run/secrets/ntfy-token
   if [ -f "$f" ] && [ -r "$f" ] && [ -s "$f" ]; then echo '可讀且非空'; else echo '請檢查路徑、權限或空檔'; fi
   ```

3. 若檢查失敗，核對步驟 2 的目錄權限與步驟 5 的檔案擁有者（UID 1654）。若可讀仍出現提示，確認檔案只含一枚 `tk_` 開頭的管理 Token，不含引號、`Bearer` 或命令輸出的其他文字。

## 無法啟動

| 訊息 | 處理方式 |
|---|---|
| `required variable … is missing a value` | 填寫訊息中的環境變數 |
| `gw_priority` 不被接受 | Portainer 版本過舊，升級到 2.33 LTS 以上 |
| `bind source path does not exist` | 資料夾不存在，核對 `CUEECHOES_STORAGE` 與步驟 2 |
| `declared as external, but could not be found` | 核對 `NTFY_NETWORK`，填入 **Networks** 中的完整名稱 |
| `Pool overlaps` | 網段已被使用，加入 `CUEECHOES_SUBNET` 與 `CUEECHOES_GATEWAY` 並換成其他網段 |
| `Access to the path '/keys/…' is denied` | `keys` 的擁有者有誤，重新執行步驟 2 |
| `Access to the path '/data/…' is denied` | `data` 的擁有者有誤，重新執行步驟 2 |
| `無法獨占後台資料` | 有其他容器正在使用同一個 `data`，先停止它 |

瀏覽器顯示「這個位址不能使用後台」時，調整 `CUEECHOES_ALLOWED_SOURCES`。

## 修改設定

在 Stack 的 **Editor** 修改環境變數後，按下 **Update the stack**。只重新啟動容器不會套用。

| 目的 | 環境變數 |
|---|---|
| 開放修改 ntfy | `Writes__CreateUser=true` 等，見[開放修改功能](../README.md#開放修改功能) |
| 停用模板草稿編輯 | `NotificationTemplates__Enabled=false`，草稿仍可查看與匯出，見[安裝通知模板](../README.md#安裝通知模板) |
| 暫停 ntfy 寫入與測試通知 | `Writes__ReadOnly=true`，本機資料仍可修改 |
| 限制或加入來源 | `CUEECHOES_ALLOWED_SOURCES`，見[直接 HTTPS](../README.md#直接-https) |
| 使用自己的憑證 | `CUEECHOES_TLS_CERTIFICATE` 與 `CUEECHOES_TLS_KEY`，見[直接 HTTPS](../README.md#直接-https) |
| 由其他主機的 Nginx 轉送 | `CUEECHOES_TRUSTED_PROXY`，見[其他主機的 Nginx](../README.md#其他主機的-nginx) |

測試通知預設關閉。用精靈時在 Stack 設定 `Writes__ReadOnly=false`、`Writes__SendTest=true`、`Writes__CreateToken=true`；新建帳號才開 `Writes__CreateUser=true`，補權限才開 `Writes__SetAccess=true`。按 **Update the stack** 後到「測試通知」確認差異，逐主題驗證後啟用。既有檔案模式可繼續使用，參閱[開放修改功能](../README.md#開放修改功能)。

模板測試另需 `TestNotifications__AllowTemplates=true`，自訂通知另需 `TestNotifications__AllowCustom=true`。「通知範例」不需要任何開關。正式服務使用自己的唯寫 Token 直接向 ntfy 發送，見[接上正式服務](../README.md#接上正式服務)。

其他應用程式設定見 [`.env.example`](../.env.example)。略過 `COMPOSE_FILE` 和 `PROXY_NETWORK`。一般部署的 `secrets/cueechoes/` 對應 `/srv/cueechoes/secrets/`；`docker compose exec -T cueechoes` 改用 `docker exec cueechoes-cueechoes-1`。

## 維運

> [!IMPORTANT]
> 在 **Containers** 停止 `cueechoes-cueechoes-1`。**Stop this stack** 會移除容器，備份、還原與密碼復原指令將無法讀取容器設定。若誤停 Stack，請先重新啟動 Stack。

一般部署的 `data.sh` 與 `recover-admin.sh` 不適用於這裡，請使用以下指令。整個區塊一次貼上，任何一步失敗都會停止。

### 備份

`data` 與 `keys` 合併可還原測試憑證，須限權並分離保管。還原先保持唯讀，核對 ntfy 位址、帳號、權限、Token 遮罩與效期；上游已撤銷的 Token 不會恢復。遺失金鑰時保留紀錄並重新綁定。若需切回檔案，先核對檔案有效再明確切換。

```bash
app=cueechoes-cueechoes-1
backup=~/cueechoes-backup-$(date +%Y%m%d-%H%M%S)
(
  set -euo pipefail
  umask 077
  mkdir "$backup"
  docker inspect -f '{{.Config.Image}}' "$app" > "$backup/image"
  image=$(docker inspect -f '{{.Image}}' "$app")
  docker stop "$app"
  for folder in data keys; do
    docker run --rm --network none --volumes-from "$app:ro" --entrypoint tar "$image" -C / -cf - "$folder" > "$backup/$folder.tar"
  done
  cd "$backup"
  sha256sum -- * > SHA256SUMS
  echo "備份完成：$backup"
)
```

只有看到「備份完成」才可使用該備份。腳本不會自動重啟後台。升級或復原密碼前請保持停機，例行備份後執行：

```bash
docker start cueechoes-cueechoes-1
```

- 將備份安全複製到其他裝置。備份含資料庫、金鑰、憑證私鑰與映像名稱，不含映像本體。
- 另存 `secrets`、Stack 設定與 ntfy 資料。後台停機不影響通知收發。

### 還原

將 `backup` 換成要還原的備份目錄。指令會先核對檢查碼，再把目前的資料存到備份目錄內的 `replaced-*`，最後才取代資料：

```bash
app=cueechoes-cueechoes-1
backup=~/cueechoes-backup-20270101-120000
(
  set -euo pipefail
  umask 077
  cd "$backup"
  sha256sum --quiet --check SHA256SUMS
  replaced=replaced-$(date +%Y%m%d-%H%M%S)
  mkdir "$replaced"
  docker inspect -f '{{.Config.Image}}' "$app" > "$replaced/image"
  image=$(docker inspect -f '{{.Image}}' "$app")
  docker stop "$app"
  for folder in data keys; do
    docker run --rm --network none --volumes-from "$app:ro" --entrypoint tar "$image" -C / -cf - "$folder" > "$replaced/$folder.tar"
  done
  (cd "$replaced" && sha256sum -- * > SHA256SUMS)
  for folder in data keys; do
    docker run --rm -i --network none --volumes-from "$app" --entrypoint sh "$image" -c "find /$folder -mindepth 1 -delete && tar -C / -xpf -" < "$folder.tar"
  done
  echo "還原完成，請將 CUEECHOES_IMAGE 設為 $(cat image)"
)
```

看到「還原完成」後，**不要直接啟動容器**。先限制入口，還原備份當時的 Stack 設定與秘密：

1. 在 Stack 的環境變數將 `CUEECHOES_IMAGE` 設為指令列出的映像，並加入 `Writes__ReadOnly=true`。已有這一項時改成 `true`。
2. 按 **Update the stack**，以備份版本啟動並暫停 ntfy 寫入。核對前請勿修改本機資料。
3. 登入並核對總覽、帳號與操作紀錄。備份之後對 ntfy 做過的變更仍在 ntfy，但不在還原後的操作紀錄中。
4. 將 `Writes__ReadOnly` 改回原本的設定，並再次更新 Stack。

還原會帶回備份當時的管理員密碼。中途失敗時，排除原因後重新執行相同的指令。`replaced-*` 也是完整的備份，還原錯了可以用同樣的方式找回。

換到新主機時，先依本頁第 1–3 節建立 Stack，略過首次設定，直接還原。

### 升級與回退

1. 查看版本說明，[備份](#備份)並保持停止。
2. 將 `CUEECHOES_IMAGE` 改成新版本。此目錄的 `compose.yaml` 有變更時，也一併更新編輯器的內容。
3. 按下 **Update the stack**，確認可以登入、總覽的「後台版本」正確，而且操作紀錄還在。

升級後無法使用時，以升級前的備份執行[還原](#還原)，並把編輯器的內容改回舊版本。舊版可能無法讀取新版的資料，不要只改映像版本。

### 更換秘密

| 秘密 | 步驟 |
|---|---|
| ntfy 管理 Token | 建立新的 Token，重新執行[步驟 5](#5-連接-ntfy)。在總覽確認正常後，以 `docker exec <ntfy 容器> ntfy token remove <管理員帳號> <舊 Token>` 撤銷舊的 |
| 自備憑證 | **先**取代 `secrets/tls.key`，**再**取代 `secrets/tls.crt`，擁有者與權限和 `ntfy-token` 相同。不必重新啟動 |
| 自簽憑證 | 只在啟動時檢查，請在到期前 30 天內重啟。懷疑私鑰外洩時執行下方指令，再核對指紋 |
| 管理員密碼 | 登入後在「設定」更換 |

```bash
docker exec cueechoes-cueechoes-1 rm -r /keys/https && docker restart cueechoes-cueechoes-1
```

### 忘記管理員密碼

只有能在主機執行 `docker` 的人能復原。先[備份](#備份)並保持停止，再於主機的互動終端執行：

```bash
app=cueechoes-cueechoes-1
(
  set -euo pipefail
  image=$(docker inspect -f '{{.Image}}' "$app")
  data=$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/data"}}{{.Source}}{{end}}{{end}}' "$app")
  database=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$app" | grep '^Database__Path=')
  docker run --rm -it --name "$app-recovery" --network none --read-only --tmpfs /tmp \
    --cap-drop ALL --security-opt no-new-privileges --log-driver none \
    --env "$database" --mount "type=bind,source=$data,target=/data" "$image" recover-admin
)
```

兩次輸入相同的新密碼，至少 12 個字元，且與原密碼不同。輸入不會顯示，按 Esc 取消。不要透過參數、環境變數、檔案或管線提供密碼。

確認顯示重設成功後才啟動，再以新密碼登入：

```bash
docker start cueechoes-cueechoes-1
```

所有裝置都要重新登入，ntfy 不受影響。結果不明時保留備份，先核對登入與操作紀錄，不要直接重做。

### 停用

在 Portainer 移除 Stack，並撤銷後台使用的 ntfy Token。`/srv/cueechoes` 會保留，以相同的資料夾與設定重新建立 Stack 就能恢復。確定不再需要後才自行刪除。
