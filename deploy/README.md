# 部署手冊

後台連到既有的 ntfy。新安裝按下方步驟即可直接使用 HTTPS，無須 Nginx、網域或自備 TLS 憑證。已有部署請直接看[升級](#升級)。除另有說明外，指令都在 CueEchoes 的 `deploy/` 執行。

以 Portainer 管理容器、主機沒有儲存庫時，請改看 [Portainer 部署](portainer/README.md)。它有自己的 Compose 與維運指令，本手冊的 `data.sh` 與 `recover-admin.sh` 只適用於這裡的安裝方式。

`.env` 只保留一行 `COMPOSE_FILE`。下表列出各模式的值，選用 Nginx 時請在啟動前替換範例設定。

| 連線方式 | `COMPOSE_FILE` | 後台入口 |
|---|---|---|
| [直接 HTTPS](#直接-https)（新安裝預設） | `compose.yaml:compose.https.yaml` | `https://<主機 IP>:8088` |
| [其他主機的 Nginx](#其他主機的-nginx) | `compose.yaml:compose.https.yaml` | HTTPS，另指定受信代理 |
| [同一台主機的 Nginx](#同一台主機的-nginx) | `compose.yaml` | `127.0.0.1:8088` |
| [Nginx 也在容器內](#nginx-也在容器內) | `compose.yaml:compose.proxy-network.yaml` | 共用網路，不發布主機埠 |

## 安裝

需要以 root 執行的 Docker Engine 28 以上與 Compose 2.33.1 以上。發佈的映像只支援 `linux/amd64`，其他平台請[從原始碼建置](#從原始碼建置)。

**1. 準備設定**

從 [Releases](https://github.com/carpmhw/CueEchoes/releases) 查出最新的正式版本，取得相同版本的部署檔：

```bash
git clone https://github.com/carpmhw/CueEchoes.git
cd CueEchoes/deploy
git checkout v1.0.0      # 換成最新的正式版本
cp .env.example .env
docker network ls        # 確認 ntfy 所在的網路，填入 NTFY_NETWORK
```

ntfy 在其他主機時沒有共用的網路，先用 `docker network create cueechoes-ntfy` 建立，再填入這個名稱。

`Ntfy__Url` 是後台在該網路連到 ntfy 的位址，例如 `http://ntfy`。

直接 HTTPS 請編輯 `.env` 既有欄位。以下以主機內網 IPv4 `192.168.1.10` 為例，請換成實際位址：

```text
COMPOSE_FILE=compose.yaml:compose.https.yaml
CUEECHOES_BIND=192.168.1.10
CUEECHOES_ADDRESS=192.168.1.10
CUEECHOES_PORT=8088
```

預設只允許內網來源。使用 VPN 或自備憑證時，先看[直接 HTTPS](#直接-https)。只有直接 HTTPS 與遠端 Nginx 需要填寫上述兩個位址欄位。

> [!WARNING]
> 使用 `http` 時管理 Token 以明文傳輸，只適合同一台主機的容器網路。ntfy 在其他主機時請用 `https`。

**2. 準備 ntfy Token**

在 CueEchoes 的 `deploy/` 建立存放秘密的目錄。目錄不存在時無法啟動：

```bash
install -d -m 0700 secrets
install -d -m 0755 secrets/cueechoes
```

在 **ntfy 的部署目錄**為 ntfy 管理員建立專用 Token。若使用 `compose.ntfy.yaml`，請在 `docker compose` 後加上 `-f compose.ntfy.yaml`。

```bash
docker compose exec ntfy ntfy token add --label=cueechoes <管理員帳號>
```

回到 CueEchoes 的 `deploy/`，將 `tk_` 開頭的 Token 存入 `secrets/cueechoes/ntfy-token`，再設定權限：

```bash
chmod 0644 secrets/cueechoes/ntfy-token
```

外層目錄只有自己可以進入，內層檔案才能讓容器的執行身分（UID 1654）讀取。兩層的權限都不能省略。

也可以先啟動並建立管理員，之後再存入 Token，不必重新啟動。沒有 Token 時仍可登入，但只會顯示診斷。

**3. 啟動**

```bash
docker compose config --quiet
docker compose pull
docker compose up -d --no-build --wait
docker compose ps
docker compose logs cueechoes
```

設定檢查若指出缺少 `CUEECHOES_BIND` 或 `CUEECHOES_ADDRESS`，先補齊再啟動。直接 HTTPS 應只發布指定 IPv4 的 `8088` 到容器 `8443`。

拉取時出現 `denied` 或 `unauthorized`，代表映像沒有公開。向映像的管理者取得權限，再以只有 `read:packages` 權限的 GitHub classic token 登入：

```bash
docker login ghcr.io -u <GitHub 帳號>     # 在提示中貼上 token，不要寫在指令裡
```

**4. 建立管理員**

啟動後立即在可信的部署主機取得憑證指紋與一次性設定碼：

```bash
docker compose logs cueechoes | grep -E '指紋|設定碼'
```

1. 開啟 `https://<主機 IP>:8088`。使用自簽憑證時，瀏覽器會警告憑證不受信任。
2. 比對瀏覽器顯示的 SHA-256 指紋與日誌最後一筆。若不一致或無法核對，請停止操作；確認一致後才接受警告。
3. 輸入日誌最後一筆設定碼，並設定至少 12 個字元的管理員密碼。完成後會直接登入，請把密碼存至密碼管理器。

設定碼只能使用一次，尚未使用時每次重新啟動都會更換。使用 Nginx 時先完成對應設定，再從代理的 HTTPS 網址操作；建立管理員之前，不要對其他人開放代理入口。

> [!WARNING]
> 已經使用過的後台不應該再要求建立管理員。出現時代表掛載到錯誤或空白的資料，請先執行 `docker compose stop`，核對專案名稱與資料卷，不要繼續設定。

### 以密碼檔建立管理員

自動化部署可以改用密碼檔，不必開啟瀏覽器。`v1.0.0` 不支援設定碼，也要使用這個方式。在第一次啟動前建立：

```bash
openssl rand -base64 24 > secrets/cueechoes/admin-password
chmod 0644 secrets/cueechoes/admin-password
```

有密碼檔時不會產生設定碼，內容不合規則會拒絕啟動。把密碼另存至密碼管理器，看到日誌出現「管理員已建立」後執行 `rm secrets/cueechoes/admin-password`。

## 連線方式

### 直接 HTTPS

沿用[安裝](#安裝)的設定，瀏覽器直連時不要設定 `CUEECHOES_TRUSTED_PROXY`。`CUEECHOES_BIND` 是主機監聽的 IPv4；`CUEECHOES_ADDRESS` 是寫入自簽憑證的 IP 或英文名稱，多個以逗號分隔。

- 憑證保存在金鑰卷，升級或重建容器後不變，效期 825 天。
- 變更 `CUEECHOES_ADDRESS`，或在到期前 30 天內重新啟動，會產生新的憑證並再次出現警告。只在啟動時檢查，連續執行超過效期時要自行重新啟動。

**使用自己的憑證**：把憑證（含中繼憑證）與未加密的私鑰存成 `secrets/cueechoes/tls.crt` 與 `tls.key`，權限 `0644`，並在 `.env` 加入：

```text
CUEECHOES_TLS_CERTIFICATE=/run/secrets/tls.crt
CUEECHOES_TLS_KEY=/run/secrets/tls.key
```

憑證無法使用時後台會拒絕啟動，不會改用自簽憑證。

**限制來源**：預設只接受內網位址，其他來源會收到 403。可以用 `CUEECHOES_ALLOWED_SOURCES` 縮小或加入 VPN 網段：

```text
CUEECHOES_ALLOWED_SOURCES=192.168.1.0/24,100.64.0.0/10
```

直接 HTTPS 的 Compose 在 `CUEECHOES_ALLOWED_SOURCES` 未設定或為空字串時會傳入 `private`。若直接設定後端的 `Access:AllowedSources`，未設定或空字串代表後台不額外限制來源。

每項前後可以留空白，例如 `private, 100.64.0.0/10`。後台收到純空白、只有逗號或含空項目的清單（例如 `,private`、`private,`、`private,,100.64.0.0/10`、`private, ,100.64.0.0/10`）會拒絕啟動，並在日誌指出 `Access:AllowedSources`。

> [!IMPORTANT]
> - Docker 發布的埠不受 `ufw` 的一般規則限制。需要以防火牆阻擋時，依 [Docker 的說明](https://docs.docker.com/engine/network/packet-filtering-firewalls/)設定 `DOCKER-USER`。
> - 不要綁定 IPv6 位址，也不要使用 rootless Docker。兩者可能讓所有連線看起來都來自內網，來源限制與登入限流會失效。
> - 從這台主機本身連線時，來源可能顯示為容器閘道。縮小來源範圍後仍要在本機使用時，加入 `172.31.88.1/32`。

### Nginx 日誌與套用方式

同機和遠端範例都在 HTTP、HTTPS 專用 `server` 將 `error_log` 導向 `/dev/null`。原生錯誤行可能含完整查詢與來源頁，無法用 `log_format` 遮罩。這會捨棄該站的連線與 TLS 錯誤細節，保留全域啟動診斷。存取日誌可依時間、方法、不含參數的路徑、回應狀態與 `upstream` 狀態查找 502；再核對後台是否啟動、位址及信任的憑證。

更新時備份原設定，依部署方式套用對應範例的 `log_format` 及兩個 `server` 的日誌設定，保留自己的網域、憑證與來源限制。確認上層代理、其他日誌及收集器也不記錄原始網址、來源頁或回應內容。在 Nginx 所在主機或容器執行 `nginx -t`，通過後執行 `nginx -s reload`。用假條件查詢及下載操作紀錄，核對存取、錯誤與容器日誌均無假條件。

### 其他主機的 Nginx

先完成[直接 HTTPS](#直接-https) 的設定，再於 `.env` 加入 Nginx 主機的 IP：

```text
CUEECHOES_TRUSTED_PROXY=192.168.1.2/32
```

啟動後匯出後台的憑證，複製到 Nginx 主機的 `/etc/nginx/certs/`。匯出的內容不含私鑰。

```bash
docker compose exec -T cueechoes cat /keys/https/cueechoes.crt > cueechoes.crt
```

以 [nginx/cueechoes-remote.conf](nginx/cueechoes-remote.conf) 為範本，改成自己的網域、憑證與後台位址。

- 自簽憑證重新產生後，Nginx 會回應 502，要重新匯出並重新載入 Nginx。
- 後台使用自備憑證時，`proxy_ssl_trusted_certificate` 改成簽發者的憑證，`proxy_ssl_name` 改成憑證內的名稱。
- 內網的其他裝置仍可直接連到後台。要強制經過 Nginx 時，以防火牆只允許 Nginx 主機。

### 同一台主機的 Nginx

將 `.env` 的選檔改為 `COMPOSE_FILE=compose.yaml`，移除 `CUEECHOES_TRUSTED_PROXY`，沿用容器閘道的信任設定。以 [nginx/cueechoes.conf](nginx/cueechoes.conf) 為範本，改成自己的網域與憑證。

後台只接受 Nginx 轉送的 HTTPS 請求。出現「後台只能經由 HTTPS 使用」時，檢查 Nginx 是否送出 `X-Forwarded-Proto`，以及來源是否符合 `CUEECHOES_TRUSTED_PROXY`。

### Nginx 也在容器內

把 Nginx 加入共用的內部網路並指定固定位址。將 `.env` 的選檔改為 `COMPOSE_FILE=compose.yaml:compose.proxy-network.yaml`，填入 `PROXY_NETWORK` 與 `CUEECHOES_TRUSTED_PROXY`（只填 Nginx 的固定位址加 `/32`）。後台不發布主機埠，Nginx 改連 `http://cueechoes:8080`。

### 切換連線方式

1. 先完成升級，確認原入口可登入。[備份](#備份)資料，保存原 `.env` 及代理設定。
2. 依[模式表](#部署手冊)替換 `COMPOSE_FILE`，移除舊模式的代理與網路設定，填妥新模式欄位。確認 shell 沒有同名變數覆蓋 `.env`。
3. 使用備份保留的本機映像，避免 `latest` 已改指其他版本。將 `backup` 換成本次備份目錄，在 Bash 執行：

   ```bash
   backup=~/cueechoes-backup-$(date +%F)
   image=$(cat "$backup/image") &&
     id=$(cat "$backup/image-id") &&
     [ -n "$id" ] && [ "$(docker image inspect -f '{{.Id}}' "$image")" = "$id" ] &&
     docker compose config --quiet &&
     CUEECHOES_IMAGE="$image" docker compose up -d --no-build --pull never --wait
   ```

   若檢查失敗，請先核對備份目錄與本機映像。成功後用 `docker compose ps` 核對發布位址與埠，再核對憑證並用原帳號登入。上述映像指定只對這次啟動生效，日後執行 `up` 前請確認 `.env` 的映像版本。
4. 若切換失敗，還原原 `.env` 與代理設定，重做第 3 步。保留資料卷與金鑰卷，不要執行 `down -v`。若憑證已更新，請重新核對指紋及遠端代理信任。

### 安全界線

- 使用同一台主機的 Nginx 時，能在這台主機上執行程式的人可以直接連到 `127.0.0.1:8088` 並冒充 Nginx，略過來源限制與登入限流，但仍需要管理員密碼。主機上有不受信任的使用者時，請改用直接 HTTPS 或容器內的 Nginx。
- 不要把監控埠（`Metrics__Listen`）發布到主機或交給 Nginx 轉送。讓 Alloy 加入後台的容器網路。

## 開放修改功能

在 `.env` 把需要的 `Writes__*` 改成 `true`，再執行 `docker compose up -d --wait`。需要暫停所有修改時，把 `Writes__ReadOnly` 改成 `true`；主題用途與 Token 備註只存在後台，仍可編輯。

`Writes__SendTest` 另外需要專用的測試主題與兩個一般帳號，在 ntfy 的部署目錄建立：

```bash
docker compose exec ntfy ntfy user add cueechoes-sender
docker compose exec ntfy ntfy user add cueechoes-receiver
docker compose exec ntfy ntfy access cueechoes-sender <測試主題> write-only
docker compose exec ntfy ntfy access cueechoes-receiver <測試主題> read-only
docker compose exec ntfy ntfy token add --label=cueechoes-test cueechoes-sender
docker compose exec ntfy ntfy token add --label=cueechoes-test cueechoes-receiver
```

兩枚 Token 分別存成 `secrets/cueechoes/test-publisher-token` 與 `test-subscriber-token`，權限 `0644`，並在 `.env` 填入 `TestNotifications__Topics__0`。

## 更換憑證

| 憑證 | 步驟 |
|---|---|
| ntfy 管理 Token | 建立新的 Token，覆寫 `ntfy-token`，在總覽確認正常後，以 `ntfy token remove <管理員帳號> <舊 Token>` 撤銷舊的。不必重新啟動 |
| 測試 Token | 覆寫對應的檔案，發送一次測試後撤銷舊的。不必重新啟動 |
| Nginx 的 TLS 憑證 | 更新 Nginx 的憑證並重新載入，與後台無關 |
| 後台的自備憑證 | **先**取代 `tls.key`，**再**取代 `tls.crt`，約 10 秒後核對瀏覽器顯示的是新憑證。不必重新啟動，但切換時新連線可能短暫中斷；順序相反時可能繼續使用舊憑證，重新啟動即可 |
| 後台的自簽憑證 | 自動更新。懷疑私鑰外洩時執行 `docker compose exec cueechoes rm -r /keys/https`，再執行 `docker compose restart` |
| 管理員密碼 | 在「設定」輸入現用密碼、新密碼及確認。成功後所有裝置均須重新登入。忘記密碼時依下節復原 |
| Data Protection 金鑰 | 自動輪替。懷疑外洩時停止後台、清空金鑰卷再啟動，自簽憑證也會重新產生 |

總覽的「後台憑證檔」依連線方式顯示。只由 Nginx 提供 TLS、後台沒有套用 `compose.https.yaml` 時，顯示「由代理提供」。套用時只讀取 `CUEECHOES_TLS_CERTIFICATE` 指定的公開憑證，沒有指定時是金鑰卷的自簽憑證，不讀取私鑰，也不檢查連線。它不代表瀏覽器看到的憑證：

- 剛更換檔案時，後台可能還在使用舊憑證。
- 經由 Nginx 使用時，瀏覽器看到的是 Nginx 的憑證，要在 Nginx 主機查核：

  ```bash
  openssl x509 -noout -enddate -in <Nginx 的憑證檔>
  ```

## 忘記管理員密碼

只有能在部署主機操作本機 Docker 及資料卷的人能復原。限制這些權限與備份的存取。請使用已正常啟動並完成資料庫升級的版本，在 `deploy/` 的互動終端依序執行。腳本依停止容器的 `Database__Path` 選取 `/data` 卷內的資料庫。保留停止的容器，不要執行 `down`、刪庫或清除資料卷。密碼檔與設定碼都無法覆寫既有帳號。

```bash
./data.sh backup ~/cueechoes-before-reset-$(date +%Y%m%d-%H%M%S) --keep-stopped
./recover-admin.sh
# 確認顯示重設成功並記下追蹤碼後才啟動
docker compose up -d --wait cueechoes
```

備份須使用新目錄。兩次輸入相同的單行新密碼（至少 12 字元，須與原密碼不同，前後空白會保留）。輸入不回顯，按 Esc 取消。不要透過參數、環境變數、檔案或管線提供密碼。復原容器沒有網路，只掛載後台資料卷。重啟後以新密碼登入，核對操作紀錄、主題用途與憑證；原工作階段已失效，ntfy 收發與帳號權限不受影響。

命令失敗時先檢查服務是否停止、資料卷權限、磁碟空間及映像與資料庫版本。若中斷或結果不明，保留備份，依追蹤碼核對操作紀錄及登入結果，勿直接重送。必要時用 `./data.sh restore <備份目錄>` 回復相符映像和資料。**還原會帶回備份時的密碼與稽核紀錄**，請先限制入口，確認或重新更換密碼後再開放。

## 備份

```bash
./data.sh backup ~/cueechoes-backup-$(date +%F)
```

後台會停止幾秒，通知不受影響。備份目錄只有自己可讀，包含：

| 檔案 | 內容 |
|---|---|
| `data.tar` | 管理員帳號、操作紀錄、主題目錄（含帳號註記）、Token 備註 |
| `keys.tar` | Data Protection 金鑰、自簽憑證與私鑰 |
| `env` | 當時的 `.env` |
| `image`、`image-id` | 當時的映像標籤與 digest |
| `SHA256SUMS` | 內容檢查碼 |

- `secrets/cueechoes/` 內的密碼檔、ntfy Token、自備 TLS 憑證與私鑰不在備份內，請另外保管。後台產生的自簽憑證與私鑰已包含在 `keys.tar`。
- 備份存在主機，後台讀不到，總覽因此不顯示備份時間。在主機進入備份目錄，核對日期與內容：

  ```bash
  ls -l && sha256sum -c SHA256SUMS
  ```

- 映像只留在這台主機的 `cueechoes:backup-*` 標籤。要在其他主機回復時，用 `docker save` 一併保存。
- 刪除舊備份時，一併以 `docker image rm` 刪除對應的標籤。
- ntfy 的資料要另外備份。

## 升級

**保留原 `.env`，不要重新複製 `.env.example`。** 舊設定未指定 `COMPOSE_FILE` 時，仍只開放回環埠給同機 Nginx。原本指定的直接 HTTPS、遠端代理或容器代理也會沿用。若自動化每次都覆蓋設定，請先改為保留原檔或明確指定原模式。

停止後台前，先檢查來源清單，移除多餘的逗號與空項目。若沒有留下有效項目，請明確填入 `private` 或允許的網段，並確認管理員的位址在允許範圍內。

```bash
./data.sh backup ~/cueechoes-before-upgrade --keep-stopped
git fetch --tags
git checkout v1.1.0      # 換成最新的正式版本
docker compose pull
docker compose up -d --no-build --wait
```

`latest` 是最新的正式版本，部署檔也要使用同一個版本。不要用 `git pull` 取得 `main` 的部署檔，內容可能比映像新。

不要省略 `--no-build`，否則找不到映像時可能改在主機建置。已[固定版本](#固定版本)時，備份後先把 `.env` 的標籤改成新版本。

原本在主機建置的部署，備份後先把 `.env` 的 `CUEECHOES_IMAGE` 改成 `ghcr.io/carpmhw/cueechoes:latest`，再執行 `docker compose pull`。

確認可以登入、總覽的「後台版本」與部署檔的版本相同，而且操作紀錄還在。

### 固定版本

備份後修改 `.env`，之後拉取與重新啟動都會維持這個版本。部署檔也要以 `git checkout` 切換到相同版本：

```text
CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:v1.0.0
```

總覽的「後台版本」就是映像的標籤。顯示提交代號時，代表映像是已合併但尚未發版的內容，標籤要加上 `sha-`，例如 `1a2b3c4` 對應 `sha-1a2b3c4`。

請使用標籤，不要使用 `@sha256:` 開頭的 digest，否則[回復](#升級失敗時回復)時無法恢復映像名稱。舊版可能無法讀取新版的資料，要退回舊版時請從備份回復，不要只改標籤。

### 從原始碼建置

把 `.env` 的 `CUEECHOES_IMAGE` 改成 `cueechoes:local`，安裝與升級時以下列指令取代 `docker compose pull`：

```bash
CUEECHOES_VERSION=$(git describe --tags --always --dirty) docker compose build
```

`CUEECHOES_VERSION` 會寫入映像，顯示在總覽的「後台版本」：有標籤時是標籤，否則是提交代號，結尾的 `-dirty` 代表含有未提交的修改。明確指定 `1.0.0` 或 `v1.0.0` 都會原樣顯示。省略或留空時仍可建置，總覽會顯示「無法辨識」，可用 `docker compose images` 對照建置紀錄查核映像。

## 升級失敗時回復

備份之後切換過連線方式時，先依備份的 `env` 改回 `.env` 的連線設定，否則舊版可能無法啟動。部署檔也要切換回升級前的版本。

```bash
git checkout v1.0.0      # 換成升級前的版本
./data.sh restore ~/cueechoes-before-upgrade
```

腳本會核對備份內容，先保存目前的資料，再以舊映像與舊資料**唯讀**啟動。`.env` 不會自動還原，升級時改過的其他設定也依備份的 `env` 改回。

1. 登入，查看總覽、帳號與操作紀錄。
2. 比對 ntfy 的差異。備份之後做過的帳號、規則與 Token 變更仍在 ntfy，但不在回復後的操作紀錄中。回復前的資料在腳本列出的 `replaced-*` 目錄。
3. 執行腳本列出的 `docker tag` 與 `docker compose up`，恢復原本的映像名稱與修改設定。不要把 `CUEECHOES_IMAGE` 改成 `cueechoes:backup-*`，下次建置會覆寫這份備份的映像。

執行第 3 步之前，其他 `docker compose up` 會換回升級失敗的映像，也會解除唯讀。

使用 `latest` 時，第 3 步只把這台主機的 `latest` 改回舊版。修正版發佈前不要執行 `docker compose pull`，否則會再次取得升級失敗的版本；也可以改為[固定版本](#固定版本)，使用前一版的標籤。

`replaced-*` 也是完整的備份。回復錯了可以再執行 `./data.sh restore <replaced-* 目錄>` 找回。回復中途失敗時，排除原因後重新執行相同的指令。

## 停用

```bash
docker compose down        # 保留資料與金鑰
```

要一併刪除資料與金鑰時加上 `-v`。兩者都不影響 ntfy。最後記得撤銷後台使用的 Token。
