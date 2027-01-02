# ntfy 端的共用網路設定

適用於同一台主機上，ntfy 與 CueEchoes 各自是一個 Portainer Stack 的情況。請先依指南[準備共用網路](README.md#準備共用網路)。既有部署請從[遷移步驟](README.md#遷移到共用網路)開始，不要直接套用本頁。

> [!IMPORTANT]
> 以下都是片段，**不能單獨部署**。請合併到完整的 ntfy Stack，保留原有的映像、掛載、埠與環境變數。

## 合併片段

```yaml
services:
  ntfy:
    networks:
      default: {}
      notify:
        aliases:
          - ntfy

networks:
  default: {}
  notify:
    name: ${NTFY_NETWORK:?請填入預建的共用網路名稱}
    external: true
```

在 **ntfy Stack** 的環境變數加入 `NTFY_NETWORK=shared-ntfy`。兩個 Stack 的變數互不相通，CueEchoes Stack 也要填相同的名稱。

`external: true` 表示網路由管理者建立，移除 Stack 時會保留。外部網路只能有 `name` 和 `external`，`internal` 已在建立網路時決定。

### 從 compose.ntfy.yaml 複製

[`compose.ntfy.yaml`](../compose.ntfy.yaml) 供命令列使用，會自行建立網路，請不要修改原檔。只在 Portainer 的副本把最下方的 `notify` 換成：

```yaml
  notify:
    name: ${NTFY_NETWORK:?請填入預建的共用網路名稱}
    external: true
```

服務已經接入 `default` 和 `notify`，不必再加。具名資料卷會隨 Stack 名稱改變，搬移既有服務前請先還原資料。

### 合併到其他 ntfy 範本

- 服務不叫 `ntfy` 時，改用實際的服務名稱，別名仍填 `ntfy`。
- 原本沒有寫 `networks` 的服務隱含使用 `default`。加入共用網路後必須明確列出 `default`，否則會失去對外連線與發布的埠。
- 保留原有的代理網路、`gw_priority`、固定位址與掛載。
- `services`、`networks` 和服務名稱在同一份 YAML 只能各出現一次，請合併內容，不要整段貼在檔尾。服務的 `networks` 若是清單寫法（`- default`），整段改成上方的對應寫法。
- 同一個共用網路只能有一個服務使用 `ntfy` 別名。

例如原本已有代理網路：

```yaml
services:
  ntfy:
    networks:
      default: {}
      proxy:
        gw_priority: 1
      notify:
        aliases:
          - ntfy

networks:
  default: {}
  proxy:
    external: true
    name: example-proxy
  notify:
    name: ${NTFY_NETWORK:?請填入預建的共用網路名稱}
    external: true
```

## 過渡設定

只在遷移期間使用，讓 ntfy 同時接在新舊兩個網路。保留 `notify` 的原定義與原變數，以另一個名稱 `shared` 加入新網路：

```yaml
services:
  ntfy:
    networks:
      default: {}
      notify: {}
      shared:
        aliases:
          - ntfy

networks:
  default: {}
  notify:
    name: ${NTFY_NETWORK:-shared-ntfy}
    internal: true
  shared:
    name: ${NTFY_SHARED_NETWORK:?請填入新的共用網路名稱}
    external: true
```

- 在 ntfy Stack 加入 `NTFY_SHARED_NETWORK=shared-ntfy-v2`，**不要更動原本的 `NTFY_NETWORK`**，否則會提前改掉舊網路。
- 原 Stack 沒有 `notify` 時，刪除這兩處的 `notify`。原定義與上方不同時，以原定義為準。
- 所有使用者都移到新網路後，改用[合併片段](#合併片段)並刪除 `NTFY_SHARED_NETWORK`。
