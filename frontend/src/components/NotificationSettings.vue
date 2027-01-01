<script setup lang="ts">
import { nextTick, onUnmounted, ref, shallowRef, useTemplateRef, watch } from 'vue'
import { request } from '@/session'
import { ApiError, describeError } from '@/api'
import { actions } from '@/audit'
import { useFetched } from '@/fetched'
import { permissions, type AccessRule, type NtfyUser, type Reading } from '@/ntfy'
import { Button } from '@/components/ui/button'

interface Credential { role: string; username: string; masked: string | null; expiresAt: string | null }
interface Settings {
  source: string; state: string; revision: number; enabled: boolean; candidate: string | null
  topics: string[]; deployed: string[]; accounts: NtfyUser[] | null; credentials: Credential[] | null
  canVerify: boolean; canCustom: boolean; canTemplate: boolean; hasKeys: boolean; restrictions: Record<string, string | null>
  version: Reading<string>; health: Reading<boolean>; verifiedAt: string | null; problem: string | null
}
interface Step {
  operation: string; username: string; topic: string | null; label: string | null; state: string
  trackingId: string | null; startedAt: string | null; permission?: string
}
interface Preview {
  id: string; revision: number; notifications: number; steps: Step[]; rules: AccessRule[]; days: number | null
  counts: Record<string, number>; defaultAccess: string; anonymous: { topic: string; permission: string | null }[]
}
interface Job {
  id: string; state: string; revision: number; steps: Step[]; credentials: Credential[]
  topics: { topic: string; verifiedAt: string | null }[]; warning: string | null
}
interface Proof {
  trackingId: string; published: 'accepted' | 'rejected' | 'unknown'; received: boolean
  publishReason: string | null; receiveReason: string | null; auditSaved: boolean; topic: string
}
/** locked 代表模板試送還在等結果。設定變更會讓那次結果失效，因此暫停操作。 */
defineProps<{ locked?: boolean }>()
const emit = defineEmits<{ changed: []; available: [revision: number | undefined]; templates: [revision: number | undefined] }>()
const root = '/api/test-notifications'
const states: Record<string, string> = {
  unset: '尚未設定', files: '檔案模式', configuring: '設定中', pending: '待驗證', active: '已啟用', disabled: '已停用', review: '需核對',
}
const { data, problem, pending, reload } = useFetched(async () => {
  const settings = await request<Settings>('GET', `${root}/settings`)
  const job = settings.candidate ? await request<Job>('GET', `${root}/setup/${settings.candidate}`) : null
  return { settings, job }
})
const expanded = ref(false)
const mode = ref('create')
const sender = ref('cueechoes-sender')
const receiver = ref('cueechoes-receiver')
const topics = ref('')
const days = ref(365)
const unlimited = ref(false)
const busy = ref(false)
const failure = ref('')
const notice = ref('')
const preview = shallowRef<Preview>()
const proof = shallowRef<Proof>()
const heading = useTemplateRef('heading')
const confirmation = shallowRef<{ planId: string; requestId: string; revision: number }>()
let left = false
onUnmounted(() => { left = true })
watch(data, value => {
  emit('available', value?.settings.canCustom ? value.settings.revision : undefined)
  emit('templates', value?.settings.canTemplate ? value.settings.revision : undefined)
  if (!value) return
  const { settings, job } = value
  if (settings.source === 'unset' || job) expanded.value = true
  if (!topics.value) topics.value = (settings.topics.length ? settings.topics : settings.deployed).join('\n')
})
watch(mode, choice => {
  sender.value = choice === 'create' ? 'cueechoes-sender' : ''
  receiver.value = choice === 'create' ? 'cueechoes-receiver' : ''
})

/** 頁首與斷線後的核對只讀取最新進度，不會重送確認。 */
async function refresh() {
  if (busy.value || pending.value) return
  preview.value = undefined
  await reload()
  if (!problem.value) {
    confirmation.value = undefined
    failure.value = ''
  }
}
// busy 供頁面暫停模板操作，設定完成時才不會清掉剛送出的結果。
defineExpose({ refresh, busy })

/** 每次切換步驟將焦點移至其標題，鍵盤使用者可從新內容繼續。 */
async function focusStep() {
  await nextTick()
  heading.value?.focus()
}

/** 只提交計畫識別碼；顯示的差異不能被當作上游寫入指令。 */
async function run(action: string, topic?: string) {
  if (!data.value || busy.value || pending.value) return
  const { settings, job } = data.value
  const revision = settings.revision
  busy.value = true
  failure.value = notice.value = ''
  proof.value = undefined
  const planning = action === 'plan' || action === 'rotate'
  try {
    if (planning) {
      const expiry = unlimited.value ? null : days.value
      preview.value = action === 'rotate'
        ? await request<Preview>('POST', `${root}/rotate`, { revision, days: expiry })
        : await request<Preview>('POST', `${root}/setup/plan`, {
          revision, mode: mode.value, sender: sender.value, receiver: receiver.value, days: expiry,
          topics: topics.value.split(/[\s,]+/).filter(Boolean),
        })
    } else if (action === 'apply') {
      confirmation.value = {
        revision: preview.value!.revision, planId: preview.value!.id, requestId: crypto.randomUUID(),
      }
      const applied = await request<Job>('POST', `${root}/setup/apply`, confirmation.value)
      notice.value = applied.warning ?? ''
    } else if (job) {
      const result = await request<Proof | Job>('POST', `${root}/setup/${job.id}/${action}`, { revision, topic })
      if (action === 'verify') proof.value = result as Proof
      if (action === 'resume') notice.value = (result as Job).warning ?? ''
      if (action === 'cancel') notice.value = '已取消。請至帳號與操作紀錄核對已建立的資源。'
      if (action === 'activate') notice.value = '已啟用。舊 Token 保留在帳號頁，確認用途後可另行撤銷。'
    } else {
      await request('PUT', `${root}/settings`, { action, revision, topic })
    }
  } catch (error) {
    failure.value = describeError(error)
    if (planning && error instanceof ApiError && error.status === 409 && !left) await reload()
    if (!planning) failure.value += ' 請核對作業進度及操作紀錄，系統不會自動重送。'
  } finally {
    if (!planning && !left) {
      preview.value = undefined
      await reload()
      if (!problem.value) confirmation.value = undefined
      if (!left) emit('changed')
    }
    busy.value = false
    if (!left) await focusStep()
  }
}
</script>

<template>
  <div class="mt-6 min-w-0 border-t pt-4 wrap-anywhere">
    <p v-if="problem" role="alert">{{ problem }}</p>
    <Button v-if="problem" variant="outline" :disabled="pending || busy || locked" @click="refresh">
      {{ confirmation ? `核對作業 ${confirmation.planId}` : '重新讀取設定' }}
    </Button>
    <template v-if="data">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <h2 class="font-bold">收發設定 · {{ states[data.settings.state] }}</h2>
        <Button variant="outline" aria-controls="notification-settings" :aria-expanded="expanded" :disabled="busy"
          @click="expanded = !expanded">{{ expanded ? '收合設定' : '管理設定' }}</Button>
      </div>
      <p class="mt-2 text-muted-foreground">目前主題：{{ data.settings.topics.join('、') || '無' }}</p>
      <p v-if="data.settings.problem">{{ data.settings.problem }}</p>
      <p v-for="c in data.settings.credentials" :key="c.role">
        {{ c.role === 'publisher' ? '發送' : '接收' }}：{{ c.username }} · {{ c.masked }} · {{ c.expiresAt ? new Date(c.expiresAt).toLocaleString() + ' 到期' : '不到期' }}
      </p>
      <p v-if="data.settings.verifiedAt">最近驗證：{{ new Date(data.settings.verifiedAt).toLocaleString() }}</p>
      <div v-show="expanded" id="notification-settings" class="mt-4 grid grid-cols-1 gap-3">
        <h3 ref="heading" tabindex="-1" class="text-lg font-bold">{{ preview ? '核對變更' : data.job ? states[data.job.state] : '設定收發帳號' }}</h3>
        <p role="status">{{ busy ? '正在處理，請稍候…' : notice }}</p>
        <p v-if="failure" role="alert" class="text-destructive">{{ failure }}</p>
        <p>ntfy：{{ data.settings.health.state === 'ok' ? '已連線' : data.settings.health.reason }} ·
          {{ data.settings.version.state === 'ok' ? data.settings.version.lastValue : data.settings.version.reason }}</p>
        <p v-if="!data.settings.hasKeys">請部署者設定持久化 DataProtection:Path 金鑰目錄。</p>
        <details v-if="Object.values(data.settings.restrictions).some(Boolean)">
          <summary>部署限制（只需開放本次動作）</summary>
          <p v-for="reason in Object.values(data.settings.restrictions).filter(Boolean)" :key="reason!">{{ reason }}</p>
        </details>
        <p v-if="locked">正在等待模板試送結果，暫時不能變更收發設定。</p>
        <fieldset v-if="expanded" :disabled="busy || pending || !!problem || locked" class="grid min-w-0 grid-cols-1 gap-3">
          <template v-if="preview">
            <p>共 {{ preview.steps.length }} 項變更。確認後建立資源；接著需手動發送 {{ preview.notifications }} 則驗證通知。</p>
            <p>專用 Token：{{ preview.days ? `${preview.days} 天後到期` : '不到期' }}</p>
            <ol class="list-decimal pl-6">
              <li v-for="(step, i) in preview.steps" :key="i">{{ actions[step.operation] }}：{{ step.username }}
                <template v-if="step.topic"> / {{ step.topic }}（{{ step.permission === 'write-only' ? '唯寫' : '唯讀' }}）</template>
              </li>
            </ol>
            <p v-for="(count, name) in preview.counts" :key="name">{{ name }} 現有 {{ count }} 枚 Token</p>
            <p>預設權限：{{ permissions[preview.defaultAccess] }}。其他主題、萬用或匿名規則可能額外開放存取，請只用合成資料。</p>
            <p v-for="item in preview.anonymous" :key="item.topic">{{ item.topic }} 匿名：{{ item.permission ? permissions[item.permission] : '無法判定' }}
              <strong v-if="item.permission !== 'deny-all'">警告：未登入者可能讀取或發送訊息。</strong>
            </p>
            <p v-for="(rule, i) in preview.rules" :key="i">{{ rule.username }} / {{ rule.topic }}：{{ permissions[rule.permission] }}</p>
            <div class="flex flex-wrap gap-2">
              <Button @click="run('apply')">確認執行</Button>
              <Button variant="outline" @click="preview = undefined; focusStep()">返回編輯</Button>
            </div>
          </template>
          <template v-else-if="data.job">
            <p v-for="c in data.job.credentials" :key="c.role">候選{{ c.role === 'publisher' ? '發送' : '接收' }}：{{ c.username }} {{ c.masked }}</p>
            <ol class="list-decimal pl-6">
              <li v-for="(step, i) in data.job.steps" :key="i">
                {{ actions[step.operation] }} {{ step.username }} {{ step.topic }} {{ step.label }} ·
                {{ step.state === 'done' ? '完成' : step.state === 'waiting' ? '未執行' : '需核對' }}
                {{ step.startedAt ? new Date(step.startedAt).toLocaleString() : '' }}
                <RouterLink v-if="step.trackingId" class="underline" :to="{ path: '/audit', query: { trackingId: step.trackingId } }">{{ step.trackingId }}</RouterLink>
              </li>
            </ol>
            <p v-if="data.job.state === 'review'">請依追蹤碼、時間與帳號核對可能遺留的資源。不可只憑標籤判定成功。</p>
            <Button v-if="data.job.state === 'configuring'" @click="run('resume')">繼續未執行的步驟</Button>
            <template v-if="data.job.state === 'pending'">
              <p>每次只送一則固定通知，訂閱者可能收到。所有主題驗證通過後才可啟用。</p>
              <div v-for="t in data.job.topics" :key="t.topic" class="flex flex-wrap items-center gap-2">
                <span>{{ t.topic }} · {{ t.verifiedAt ? '已驗證' : '待驗證' }}</span>
                <Button variant="outline" :disabled="!data.settings.canVerify" :aria-label="`發送驗證通知到 ${t.topic}`" @click="run('verify', t.topic)">發送驗證通知</Button>
              </div>
              <p v-if="proof" role="status">{{ proof.topic }} · ntfy {{ { accepted: '已接受', rejected: '拒絕', unknown: '未知' }[proof.published] }}
                {{ proof.publishReason }} · 後台{{ proof.received ? '已收到' : '未驗證' }} {{ proof.receiveReason }} · 手機需人工確認。
                {{ proof.auditSaved ? '' : '結果未保存，請記下追蹤碼。' }} {{ proof.trackingId }}</p>
              <Button :disabled="!data.settings.canVerify || data.job.topics.some(t => !t.verifiedAt)" @click="run('activate')">啟用綁定</Button>
            </template>
            <p>取消只會放棄候選，不刪帳號、規則或 Token。</p>
            <Button variant="outline" @click="run('cancel')">取消設定</Button>
          </template>
          <template v-else>
            <div class="flex flex-wrap gap-2">
              <Button v-if="data.settings.enabled" variant="outline" @click="run('disable')">停用測試通知</Button>
              <Button v-if="data.settings.source === 'local' && !data.settings.enabled" variant="outline" @click="run('enable')">恢復測試通知</Button>
              <Button v-if="data.settings.deployed.length && (data.settings.source !== 'files' || !data.settings.enabled)" variant="outline" @click="run('files')">核對並切回檔案</Button>
            </div>
            <template v-if="data.settings.source === 'local'">
              <div v-for="name in data.settings.topics" :key="name" class="flex flex-wrap items-center gap-2">
                {{ name }} <Button variant="outline" :aria-label="`移除主題 ${name}`" @click="run('remove', name)">移除主題</Button>
              </div>
              <p>移除只影響本機試送。新增主題請選用現有帳號，重新驗證新的一組憑證。</p>
            </template>
            <form class="grid grid-cols-1 gap-4" @submit.prevent="run('plan')">
              <fieldset class="flex flex-wrap gap-4">
                <legend class="mb-2 font-medium">設定方式</legend>
                <label><input v-model="mode" name="mode" type="radio" value="create"> 自動建立</label>
                <label><input v-model="mode" name="mode" type="radio" value="existing"> 使用現有帳號</label>
              </fieldset>
              <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
                <template v-if="mode === 'create'">
                  <label>發送帳號<input v-model.trim="sender" name="sender" required maxlength="64" autocomplete="off" spellcheck="false"></label>
                  <label>接收帳號<input v-model.trim="receiver" name="receiver" required maxlength="64" autocomplete="off" spellcheck="false"></label>
                </template>
                <template v-else>
                  <label v-for="role in ['發送', '接收']" :key="role">{{ role }}帳號
                    <select required :name="role" autocomplete="off" :value="role === '發送' ? sender : receiver" @change="role === '發送' ? sender = ($event.target as HTMLSelectElement).value : receiver = ($event.target as HTMLSelectElement).value">
                      <option value="">選擇一般帳號</option>
                      <option v-for="user in data.settings.accounts" :key="user.username" :value="user.username" :disabled="user.provisioned || user.role !== 'user'">{{ user.username }}{{ user.provisioned ? '（設定檔維護）' : user.role !== 'user' ? '（受保護）' : '' }}</option>
                    </select>
                  </label>
                </template>
              </div>
              <label>允許主題（每行一個）<textarea v-model="topics" name="topics" required rows="3" autocomplete="off" spellcheck="false" /></label>
              <p v-if="data.settings.deployed.length">部署允許：{{ data.settings.deployed.join('、') }}</p>
              <label>專用 Token 效期（天）<input v-model.number="days" name="days" autocomplete="off" type="number" required min="1" max="3650" :disabled="unlimited"></label>
              <label><input v-model="unlimited" name="unlimited" type="checkbox"> 明確選擇不到期</label>
              <div class="flex flex-wrap gap-2">
                <Button type="submit" :disabled="!data.settings.hasKeys">預覽差異</Button>
                <Button v-if="data.settings.source === 'local'" type="button" variant="outline" @click="run('rotate')">依目前綁定預覽換發</Button>
              </div>
            </form>
          </template>
        </fieldset>
        <p class="flex flex-wrap gap-4 text-primary underline">
          <RouterLink to="/accounts">帳號</RouterLink><RouterLink to="/permissions">權限檢查</RouterLink><RouterLink to="/tokens">核對與撤銷 Token</RouterLink>
        </p>
      </div>
    </template>
  </div>
</template>

<style scoped>
input:not([type="radio"], [type="checkbox"]), select, textarea {
  display: block;
  width: 100%;
  min-width: 0;
  padding: .5rem;
  border: 1px solid var(--muted-foreground);
  border-radius: .375rem;
  background: var(--card);
  color: var(--foreground);
}
button { white-space: normal; height: auto; min-height: 2.5rem; max-width: 100%; }
</style>
