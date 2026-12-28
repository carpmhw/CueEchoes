# Portainer 部署

把一份 Compose 貼到 Portainer 就能執行後台，主機不需要儲存庫。後台以直接 HTTPS 提供，預設只允許內網來源。

適合已經用 Portainer 管理容器的主機。要搭配同一台主機或容器內的 Nginx 時，請改用[一般部署](../README.md)。

需要：

- Portainer 2.33 LTS 以上，環境為 Docker Standalone。不支援 Swarm、Podman 與 rootless Docker。
- Docker Engine 28 以上，`linux/amd64`。
- 執行中的 ntfy。
- 能在主機以 `sudo` 建立資料夾，並執行 `docker` 指令。以下指令都在 Bash 執行。

## 1. 選擇版本

從 [Releases](https://github.com/carpmhw/CueEchoes/releases) 選擇 `v1.0.0` **之後**的正式版本，`v1.0.0` 不支援首次設定碼。將此頁面的標籤也切換到相同版本，再取得 Compose 與操作指令。

映像公開在 GHCR，不需要登入，也不需要在 Portainer 加入 Registry。

## 2. 準備資料夾

`/srv/cueechoes` 可換成其他絕對路徑，之後的指令也要一起更換。容器以 UID 1654 執行，不會自動建立資料夾或調整權限：

```bash
sudo mkdir -p /srv/cueechoes/{data,keys,secrets}
sudo chown 1654:1654 /srv/cueechoes/{data,keys,secrets}
sudo chmod 700 /srv/cueechoes/{data,keys,secrets}
```

| 資料夾 | 內容 |
|---|---|
| `data` | 管理員帳號、操作紀錄、主題目錄與 Token 備註。請放在本機磁碟，不要使用 NFS 或 SMB |
| `keys` | 工作階段金鑰、自簽憑證與私鑰 |
| `secrets` | ntfy Token 等秘密，容器只能讀取 |

## 3. 建立 Stack

1. 在 **Networks** 找到 ntfy 所在的網路名稱。ntfy 在其他主機時，先新增一個 bridge 網路，再使用它的名稱。
2. 選擇 **Stacks → Add stack**，名稱填 `cueechoes`。後面的指令以這個名稱為準。
3. 選擇 **Web editor**，貼上 [`compose.yaml`](compose.yaml) 的完整內容。
4. 在 **Environment variables** 切換到 **Advanced mode**，貼上並改成你的內容。`192.168.1.10` 是這台主機的內網 IPv4：

   ```text
   CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:<版本>
   CUEECHOES_STORAGE=/srv/cueechoes
   CUEECHOES_BIND=192.168.1.10
   CUEECHOES_ADDRESS=192.168.1.10
   NTFY_NETWORK=shared-ntfy
   Ntfy__Url=http://ntfy
   ```

5. 按下 **Deploy the stack**。

六項都必須填寫。`Ntfy__Url` 是後台在該網路連到 ntfy 的位址；ntfy 在其他主機時請使用 `https`。

> [!IMPORTANT]
> 不要把密碼、Token 或私鑰填進環境變數，能開啟 Portainer 的人都看得到。

與[一般部署](../README.md)的預設埠和網段相同，兩者不能直接在同一台主機並存。需要並存時，加入 `CUEECHOES_PORT`、`CUEECHOES_SUBNET` 與 `CUEECHOES_GATEWAY`，三項都換成沒有使用的值。

## 4. 首次設定

部署後立即完成：

1. 在 **Containers** 開啟 `cueechoes-cueechoes-1` 的 **Logs**，找到最後一筆憑證 SHA-256 指紋與設定碼。
2. 從內網裝置開啟 `https://192.168.1.10:8088`，在瀏覽器的警告頁確認指紋相同再繼續。若不一致或無法核對，請停止操作。
3. 輸入設定碼，並設定至少 12 個字元的管理員密碼。完成後會直接登入，請把密碼存至密碼管理器。

設定碼只能使用一次，尚未使用時每次重新啟動都會更換。

> [!WARNING]
> 已經使用過的後台不應該再要求建立管理員。出現時代表掛載到錯誤的資料夾，請先停止容器並核對 `CUEECHOES_STORAGE`，不要繼續設定。

## 5. 連接 ntfy

在 ntfy 的主機為 ntfy 管理員建立專用 Token：

```bash
docker exec <ntfy 容器> ntfy token add --label=cueechoes <管理員帳號>
```

回到後台的主機執行以下指令，出現提示時貼上 `tk_` 開頭的 Token。畫面不會顯示輸入的內容：

```bash
(
  read -rsp 'Token：' token
  printf '%s\n' "$token" | sudo install -o 1654 -g 1654 -m 0600 /dev/stdin /srv/cueechoes/secrets/ntfy-token
)
```

不必重新啟動。數秒後重新整理總覽，確認 ntfy 顯示正常。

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
| 暫停所有修改 | `Writes__ReadOnly=true` |
| 限制或加入來源 | `CUEECHOES_ALLOWED_SOURCES`，見[直接 HTTPS](../README.md#直接-https) |
| 使用自己的憑證 | `CUEECHOES_TLS_CERTIFICATE` 與 `CUEECHOES_TLS_KEY`，見[直接 HTTPS](../README.md#直接-https) |
| 由其他主機的 Nginx 轉送 | `CUEECHOES_TRUSTED_PROXY`，見[其他主機的 Nginx](../README.md#其他主機的-nginx) |

其他設定與 [`.env.example`](../.env.example) 相同，但不要填寫 `COMPOSE_FILE`。一般部署手冊提到的 `secrets/cueechoes/`，在這裡是 `/srv/cueechoes/secrets/`；`docker compose exec cueechoes` 改為 `docker exec cueechoes-cueechoes-1`。

## 維運

> [!IMPORTANT]
> 要停止服務時，在 **Containers** 停止 `cueechoes-cueechoes-1`，不要使用 **Stop this stack**。後者會移除容器，下方的備份、還原與復原指令需要沿用該容器的設定，就無法執行。資料夾不受影響，重新啟動 Stack 即可恢復。

一般部署的 `data.sh` 與 `recover-admin.sh` 不適用於這裡，請使用以下指令。整個區塊一次貼上，任何一步失敗都會停止。

### 備份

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

沒有看到「備份完成」時，這份備份不能使用。不論成功與否，後台都會保持停止。平常備份後恢復執行，升級前則先保持停止：

```bash
docker start cueechoes-cueechoes-1
```

- 備份目錄只有自己可讀，內含管理員帳號、憑證私鑰與當時的映像版本。請複製一份到其他裝置。
- `secrets` 與 Stack 的環境變數不在備份內，請另外保管。
- ntfy 的資料要另外備份。備份期間通知不受影響。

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

後台此時仍是停止的，**不要直接啟動容器**：

1. 在 Stack 的環境變數將 `CUEECHOES_IMAGE` 設為指令列出的映像，並加入 `Writes__ReadOnly=true`。已有這一項時改成 `true`。
2. 按下 **Update the stack**，後台會以備份當時的版本唯讀啟動。
3. 登入並核對總覽、帳號與操作紀錄。備份之後對 ntfy 做過的變更仍在 ntfy，但不在還原後的操作紀錄中。
4. 將 `Writes__ReadOnly` 改回原本的設定，並再次更新 Stack。

還原會帶回備份當時的管理員密碼。中途失敗時，排除原因後重新執行相同的指令。`replaced-*` 也是完整的備份，還原錯了可以用同樣的方式找回。

換到新主機時，先完成步驟 1 到 3，但不要進行首次設定，再執行還原。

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
| 自簽憑證 | 自動更新。懷疑私鑰外洩時執行下方指令，再重新核對指紋 |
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
