import { reactive } from 'vue'
import { ApiError, send } from './api'

interface SessionState {
  authenticated: boolean
  antiforgeryToken: string
  setupRequired: boolean
  templatesEnabled: boolean
}

/**
 * 目前的登入狀態。expired 用來區分被動結束與主動登出。
 * templatesEnabled 決定是否顯示通知模板的入口。setupRequired 代表還沒有管理員；setupCompleted 代表等待設定時發現已由別處完成，登入頁據此說明。
 */
export const session = reactive({
  loaded: false, authenticated: false, expired: false, passwordChanged: false, setupRequired: false, setupCompleted: false, templatesEnabled: false,
})

// 只留在記憶體，不寫入瀏覽器儲存空間。
let antiforgeryToken = ''
let anonymousRefresh: Promise<void> | undefined

/** 向後台確認登入狀態並取得屬於目前身分的防偽權杖。 */
export async function refreshSession() {
  const state = await send<SessionState>('GET', '/api/session', '')
  antiforgeryToken = state.antiforgeryToken
  if (session.setupRequired && !state.setupRequired) session.setupCompleted = !state.authenticated
  Object.assign(session, { loaded: true, authenticated: state.authenticated, setupRequired: state.setupRequired, templatesEnabled: state.templatesEnabled })
}

/** 以設定碼建立管理員並直接登入。別處已經完成時不算失敗，由更新後的狀態帶到登入頁。 */
export async function setUpAdmin(code: string, password: string) {
  try {
    await sendWithToken('POST', '/api/session/setup', { code, password })
  } catch (error) {
    if (!(error instanceof ApiError && error.code === 'setup-completed')) throw error
  }
  await refreshSession()
}

/** 以密碼登入。防偽權杖綁定身分，登入後要重新取得。後台改用空白資料時不算失敗，由更新後的狀態帶到首次設定頁。 */
export async function signIn(password: string) {
  if (!antiforgeryToken) await (anonymousRefresh ?? refreshSession())
  try {
    await sendWithToken('POST', '/api/session', { password })
  } catch (error) {
    if (!(error instanceof ApiError && error.code === 'setup-required')) throw error
  }
  Object.assign(session, { expired: false, passwordChanged: false, setupCompleted: false })
  await refreshSession()
}

/** 登出。工作階段早已失效時結果相同，視為完成。 */
export async function signOut() {
  try {
    await sendWithToken('DELETE', '/api/session')
  } catch (error) {
    if (!(error instanceof ApiError && error.status === 401)) throw error
  }
  await finishSession(false)
}

/** 成功改密已在伺服器撤銷所有票證，無須再送登出。 */
export async function changePassword(currentPassword: string, newPassword: string) {
  await request('POST', '/api/session/password', { currentPassword, newPassword })
  await finishSession(true)
}

/** 登入頁立即可用，若此時送出登入則共用同一次匿名查詢，避免舊回應蓋掉新身分。 */
async function finishSession(passwordChanged: boolean) {
  antiforgeryToken = ''
  Object.assign(session, { authenticated: false, expired: false, passwordChanged })
  try {
    anonymousRefresh = refreshSession()
    await anonymousRefresh
  } catch (error) {
    // 已經登出，只是還沒取得新權杖；下次登入時會再換新，不可回報成登出失敗。
    if (!(error instanceof ApiError)) throw error
  } finally {
    anonymousRefresh = undefined
  }
}

/** 登入後所有功能共用的請求方式。收到 401 代表工作階段已結束，由路由帶回登入頁。 */
export async function request<T>(method: string, path: string, body?: unknown, attachment?: string): Promise<T> {
  try {
    return attachment ? await send<T>(method, path, '', body, attachment) : await sendWithToken<T>(method, path, body)
  } catch (error) {
    if (error instanceof ApiError && error.status === 401) {
      // 登入端點驗證匿名身分，不能沿用已撤銷工作階段的權杖。
      antiforgeryToken = ''
      Object.assign(session, { authenticated: false, expired: true })
    }
    throw error
  }
}

/** 權杖失效時先換新再回報錯誤。不自動重送，變更是否再次執行由使用者決定。 */
async function sendWithToken<T>(method: string, path: string, body?: unknown): Promise<T> {
  try {
    return await send<T>(method, path, antiforgeryToken, body)
  } catch (error) {
    if (error instanceof ApiError && error.code === 'antiforgery') {
      try {
        await refreshSession()
      } catch (refreshError) {
        // 換不到新權杖時下次操作會再試。仍回報原本的錯誤，它才說明了這次操作確定沒有執行。
        if (!(refreshError instanceof ApiError)) throw refreshError
      }
    }
    throw error
  }
}
