/** 人工步驟適用的 ntfy 版本，與後端能力清單的實測版本相同。 */
export const manualVersion = '2.41.0'

/**
 * 上游網路 API 做不到的操作，改由管理員在 ntfy 主機上自行執行。這裡只是供閱讀的說明，後台不會執行任何指令。
 * 鍵值是能力清單提供的錨點，內容與 docs/compatibility.md 相同。
 */
export const manuals: Record<string, { commands: string; note: string }> = {
  'cli-角色': {
    commands: `docker compose exec <服務> ntfy user change-role <帳號> admin
docker compose exec <服務> ntfy user change-role <帳號> user
docker compose exec <服務> ntfy user list`,
    note: '升為管理員會刪除該帳號的所有規則，降回一般帳號後不會還原，請先記下現有規則。降級前確認還有其他管理員。由設定檔維護的帳號要改設定檔。',
  },
  'cli-token': {
    commands: `docker compose exec <服務> ntfy token add --expires=30d --label=<用途> <帳號>
docker compose exec <服務> ntfy token list <帳號>
docker compose exec <服務> ntfy token remove <帳號> <舊 Token>`,
    note: '先建立新 Token 並更新使用端，確認可用後再移除舊的。畫面會出現完整 Token，移除指令也會留在終端機的歷史紀錄，請在可信任的主機操作並於事後清除。',
  },
}
