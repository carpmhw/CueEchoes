<script setup lang="ts">
import { computed, onMounted, ref, useTemplateRef } from 'vue'
import { ApiError, describeError } from '@/api'
import { findEffectiveRule, submitChange, type AccountChange, type ChangeResult } from '@/changes'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { describePermission, permissions, type AccessList } from '@/ntfy'

/** 帳號與規則的變更表單。開啟後內容固定，送出時附上當時的帳號版本，由後台判斷是否已被他人修改。規則沒有完整取得時 access 為 null，這時後台不開放修改規則。 */
const { change, access } = defineProps<{ change: AccountChange; access: AccessList | null }>()
const emit = defineEmits<{ done: [ChangeResult]; reload: []; close: [] }>()

const dialog = useTemplateRef('dialog')
const username = ref('')
const password = ref('')
const revealed = ref(false)
const topic = ref('rule' in change && change.rule ? change.rule.topic : '')
const permission = ref(change.kind === 'set' && change.rule ? change.rule.permission : '')
const confirmation = ref('')
const pending = ref(false)
const problem = ref('')
const outdated = ref(false)

const name = 'user' in change ? change.user.username : ''
const heading = {
  create: '建立帳號', password: `重設「${name}」的密碼`, delete: `刪除「${name}」`, remove: `移除「${name}」的規則`,
  set: change.kind === 'set' && change.rule ? `變更「${name}」的權限` : `為「${name}」新增規則`,
}[change.kind]
const action = { create: '建立帳號', password: '重設密碼', delete: '刪除帳號', remove: '移除規則', set: '儲存權限' }[change.kind]

/** 送出後該主題實際會套用的規則。精確規則不一定優先，移除後也可能由其他規則放行，因此都要事先說明。 */
const effective = computed(() => {
  const others = access!.rules.filter((rule) => rule.username !== name || rule.topic !== topic.value)
  const planned = change.kind === 'set' ? [{ username: name, topic: topic.value, permission: permission.value, provisioned: false }] : []
  return findEffectiveRule([...others, ...planned], name, topic.value)
})
const overridden = computed(() => change.kind === 'set' && permission.value !== '' && effective.value?.topic.includes('*') && effective.value.permission !== permission.value)

onMounted(() => dialog.value!.showModal())

/** 依種類組成請求。 */
function send() {
  switch (change.kind) {
    case 'create':
      return submitChange('POST', '/api/users', { username: username.value, password: password.value })
    case 'password':
      return submitChange('POST', `/api/users/${encodeURIComponent(name)}/password`, { password: password.value, version: change.user.version })
    case 'delete':
      return submitChange('DELETE', `/api/users/${encodeURIComponent(name)}`, { confirmation: confirmation.value, version: change.user.version })
    case 'set':
      return submitChange('PUT', '/api/acl', { username: name, topic: topic.value, permission: permission.value, version: change.user.version })
    case 'remove':
      return submitChange('DELETE', '/api/acl', { username: name, topic: topic.value, version: change.user.version })
  }
}

/** 移到需要修正的欄位。 */
function focusField(id: string) {
  dialog.value!.querySelector<HTMLInputElement>(id)!.focus()
}

/** 送出一次。先關閉視窗再回報，焦點才會停在結果上而不是被帶回原本的按鈕。 */
async function submit() {
  if (pending.value) return
  if (change.kind === 'set' && !change.rule && access!.rules.some((rule) => rule.username === name && rule.topic === topic.value)) {
    problem.value = `「${topic.value}」已經有規則，請關閉後在該規則選擇「變更」。`
    focusField('#change-topic')
    return
  }
  if (change.kind === 'delete' && confirmation.value !== name) {
    problem.value = `輸入的名稱與「${name}」不同，沒有刪除。大小寫也必須相同。`
    focusField('#change-confirmation')
    return
  }
  pending.value = true
  problem.value = ''
  try {
    const result = await send()
    pending.value = false
    dialog.value?.close()
    emit('done', result)
  } catch (error) {
    problem.value = describeError(error)
    outdated.value = error instanceof ApiError && error.code === 'changed'
  } finally {
    pending.value = false
  }
}

/** 等待結果時不關閉，否則看不到變更是否成功。瀏覽器只允許攔截第一次 Esc，連按時會強制關閉，這時重新開啟。 */
function handleClose() {
  if (pending.value) dialog.value!.showModal()
  else emit('close')
}

/** 內容已經過時，重新讀取後從頭開始。 */
function refresh() {
  dialog.value!.close()
  emit('reload')
}
</script>

<template>
  <dialog
    ref="dialog" aria-labelledby="change-heading" class="m-auto w-[min(30rem,calc(100%-2rem))] overflow-y-auto overscroll-contain rounded-md border bg-card p-5 text-foreground backdrop:overflow-hidden backdrop:overscroll-contain backdrop:bg-black/60"
    @cancel="pending && $event.preventDefault()" @close="handleClose"
  >
    <form class="grid gap-4" aria-labelledby="change-heading" @submit.prevent="submit">
      <h2 id="change-heading" class="text-xl font-bold wrap-anywhere">{{ heading }}</h2>

      <template v-if="change.kind === 'create'">
        <p>建立的是一般帳號，還沒有任何規則。建立後再為它新增需要的主題。</p>
        <div class="grid gap-1.5">
          <Label for="change-username">帳號名稱</Label>
          <p id="change-username-help" class="text-muted-foreground">英文字母、數字與 - _ . + @，最多 64 個字元。建立後不能改名。</p>
          <Input
            id="change-username" v-model="username" name="username" required maxlength="64" pattern="[\-_.+@A-Za-z0-9]+" autofocus
            autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="change-username-help"
          />
        </div>
      </template>

      <template v-if="change.kind === 'password'">
        <p>舊密碼會立即失效，使用它的服務要改用新密碼。</p>
        <p>這個帳號既有的 Token 不受影響，仍然可以使用。</p>
        <!-- 讓密碼管理員知道這是哪個帳號的新密碼，避免覆蓋後台管理員的密碼。 -->
        <input class="sr-only" type="text" name="username" autocomplete="username" :value="name" readonly tabindex="-1" aria-hidden="true">
      </template>

      <template v-if="change.kind === 'create' || change.kind === 'password'">
        <div class="grid gap-1.5">
          <Label for="change-password">新密碼</Label>
          <p id="change-password-help" class="text-muted-foreground">至少 12 個字元，最多 72 個位元組（中文字每個占 3 個）。送出後不能再查看。</p>
          <Input
            id="change-password" v-model="password" name="password" :type="revealed ? 'text' : 'password'" required minlength="12" :autofocus="change.kind === 'password'"
            autocomplete="new-password" autocapitalize="off" spellcheck="false" aria-describedby="change-password-help"
          />
        </div>
        <label class="flex w-fit items-center gap-2 pointer-coarse:min-h-11">
          <input v-model="revealed" type="checkbox" class="size-4.5">
          顯示密碼
        </label>
      </template>

      <template v-if="change.kind === 'set'">
        <div class="grid gap-1.5">
          <Label for="change-topic">主題名稱</Label>
          <p id="change-topic-help" class="text-muted-foreground">單一主題，英文字母、數字、- 與 _，不含萬用字元 *。</p>
          <Input
            id="change-topic" v-model="topic" name="topic" required maxlength="64" pattern="[\-_A-Za-z0-9]+" class="font-mono read-only:opacity-70" :readonly="change.rule !== undefined"
            :autofocus="change.rule === undefined" autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="change-topic-help"
          />
        </div>
        <fieldset>
          <legend class="font-medium">權限</legend>
          <label v-for="(label, value) in permissions" :key="value" class="flex min-h-9 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
            <input v-model="permission" type="radio" name="permission" :value="value" required class="size-4.5" :autofocus="change.rule?.permission === value">
            {{ label }}
            <span class="text-muted-foreground">{{ { 'read-write': '可以發送與接收', 'read-only': '只能接收', 'write-only': '只能發送', 'deny-all': '不能發送也不能接收' }[value] }}</span>
          </label>
        </fieldset>
        <p role="status">
          <template v-if="overridden">
            <strong>這條規則可能不會生效。</strong>萬用規則 <span class="font-mono wrap-anywhere" translate="no">{{ effective!.topic }}</span> 會優先，實際權限會是{{ describePermission(effective!.permission) }}。萬用規則要在 ntfy 主機上修改。
          </template>
        </p>
      </template>

      <template v-if="change.kind === 'remove'">
        <p>要移除 <span class="font-mono font-bold wrap-anywhere" translate="no">{{ topic }}</span> 的{{ describePermission(change.rule.permission) }}規則。</p>
        <p v-if="effective">
          移除後改為套用{{ effective.username === '*' ? '所有人的' : '' }}規則 <span class="font-mono wrap-anywhere" translate="no">{{ effective.topic }}</span>：<strong>{{ describePermission(effective.permission) }}</strong>。
        </p>
        <p v-else>移除後沒有其他規則符合，改為套用預設權限：<strong>{{ describePermission(access!.defaultAccess) }}</strong>。</p>
      </template>

      <template v-if="change.kind === 'delete'">
        <p>這個帳號的所有規則與 Token 會一併刪除，使用它的服務會立即無法收發通知。刪除後無法復原。</p>
        <div class="grid gap-1.5">
          <Label for="change-confirmation">輸入帳號名稱以確認</Label>
          <Input id="change-confirmation" v-model="confirmation" name="confirmation" required autofocus autocomplete="off" autocapitalize="off" spellcheck="false" />
        </div>
      </template>

      <p v-if="problem" role="alert" class="text-destructive">{{ problem }}</p>
      <div class="flex flex-wrap gap-2">
        <Button v-if="outdated" type="button" @click="refresh">關閉並重新整理</Button>
        <Button v-else type="submit" :variant="change.kind === 'delete' || change.kind === 'remove' ? 'destructive' : 'default'" :aria-disabled="pending">{{ pending ? '正在處理…' : action }}</Button>
        <Button type="button" variant="outline" :aria-disabled="pending" :autofocus="change.kind === 'remove'" @click="pending || dialog!.close()">取消</Button>
      </div>
    </form>
  </dialog>
</template>
