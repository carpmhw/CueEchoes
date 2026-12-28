<script setup lang="ts">
import { computed, ref } from 'vue'
import { submitChange, type ChangeResult } from '@/changes'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { formatDate, type NtfyToken, type NtfyUser } from '@/ntfy'
import ChangeDialog from './ChangeDialog.vue'

/** 建立或撤銷一枚 Token，有 token 時為撤銷；replacing 是換發時要換掉的那一枚，這一步仍只建立新的。開啟後內容固定。 */
const { user, token, replacing } = defineProps<{ user: NtfyUser; token?: NtfyToken; replacing?: NtfyToken }>()
defineEmits<{ done: [ChangeResult]; reload: []; close: [] }>()

const path = `/api/users/${encodeURIComponent(user.username)}/tokens`
const label = ref('')
// 刻意不預選：不到期的外洩後一直有效，會到期的會讓服務突然停止通知，必須由使用者決定。
const expiry = ref<'never' | 'days' | ''>('')
const days = ref('')
const expiresAt = computed(() => {
  const count = Number(days.value)
  return expiry.value === 'days' && Number.isInteger(count) && count >= 1 && count <= 3650 ? new Date(Date.now() + count * 86_400_000).toISOString() : ''
})

/** 送出建立或撤銷。後台沒有回應時明文已經遺失，因此補充如何善後。 */
async function send() {
  if (token) return submitChange('DELETE', `${path}/${token.id}`)
  const result = await submitChange('POST', path, { label: label.value, expiresInDays: expiry.value === 'days' ? Number(days.value) : null, version: user.version })
  return result.trackingId ? result : { ...result, message: `${result.message}如果清單出現用途為「${label.value.trim()}」的新 Token，請撤銷後重新建立，因為已經無法取得它的內容。` }
}
</script>

<template>
  <ChangeDialog
    :heading="token ? `撤銷「${user.username}」的 Token` : `為「${user.username}」${replacing ? '換發' : '建立'} Token`" :action="token ? '撤銷 Token' : '建立 Token'"
    :destructive="token !== undefined" :safe="token !== undefined" :send="send" @done="$emit('done', $event)" @reload="$emit('reload')" @close="$emit('close')"
  >
    <template v-if="token">
      <dl class="grid gap-1">
        <div class="flex flex-wrap gap-x-3">
          <dt class="text-muted-foreground">用途</dt>
          <dd class="min-w-0 font-bold wrap-anywhere">{{ token.label || '沒有填寫' }}</dd>
        </div>
        <div class="flex flex-wrap gap-x-3">
          <dt class="text-muted-foreground">Token</dt>
          <dd class="font-mono" translate="no">{{ token.masked }}</dd>
        </div>
        <div class="flex flex-wrap gap-x-3">
          <dt class="text-muted-foreground">最近使用</dt>
          <dd class="tabular-nums">{{ token.lastAccessAt ? formatDate(token.lastAccessAt) : '沒有紀錄' }}</dd>
        </div>
      </dl>
      <p>撤銷後立即失效且無法復原，使用它的服務不能再發送通知，也不能重新連線。同帳號的其他 Token 不受影響。</p>
      <p>如果是因為外洩而撤銷，請一併撤銷清單中不認得的 Token：持有 Token 的人可以自己再建立新的。</p>
      <p>已經連線的訂閱要等到中斷後才會停止接收。需要立即中斷時，請重新啟動 ntfy。</p>
    </template>
    <template v-else>
      <p v-if="replacing" class="wrap-anywhere">
        要換掉的是 <strong>{{ replacing.label || '沒有填寫用途' }}</strong> <span class="font-mono" translate="no">{{ replacing.masked }}</span>。
        <template v-if="replacing.expiresAt">舊的 Token {{ Date.parse(replacing.expiresAt) <= Date.now() ? '已到期' : `將於 ${formatDate(replacing.expiresAt)} 到期` }}。</template>
        這一步只建立新的 Token，等你確認切換完成後再另外撤銷舊的。
      </p>
      <p>Token 擁有這個帳號的所有權限。每個服務使用各自的 Token，之後才能單獨撤銷。</p>
      <div class="grid gap-1.5">
        <Label for="token-label">用途</Label>
        <p id="token-label-help" class="text-muted-foreground">例如使用它的服務名稱，最多 64 個字元。會顯示在清單與操作紀錄，不要填入密碼或 Token。</p>
        <Input id="token-label" v-model="label" name="token-label" required maxlength="64" autofocus autocomplete="off" spellcheck="false" aria-describedby="token-label-help" />
      </div>
      <fieldset>
        <legend class="font-medium">到期時間</legend>
        <p id="token-expiry-help" class="text-muted-foreground">建立後不能從後台修改。</p>
        <label class="flex min-h-9 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
          <input v-model="expiry" type="radio" name="expiry" value="never" required class="size-4.5 shrink-0" aria-describedby="token-expiry-help">
          不到期，直到撤銷為止
        </label>
        <label class="flex min-h-9 w-fit items-center gap-2.5 pointer-coarse:min-h-11">
          <input v-model="expiry" type="radio" name="expiry" value="days" required class="size-4.5 shrink-0" aria-describedby="token-expiry-help">
          指定天數後失效
        </label>
      </fieldset>
      <div v-if="expiry === 'days'" class="grid gap-1.5">
        <Label for="token-days">天數</Label>
        <p id="token-days-help" class="text-muted-foreground">1 到 3650 的整數。到期後服務會直接無法收發，後台不會發送提醒，請定期到「Token」頁查看快到期的項目。</p>
        <Input id="token-days" v-model="days" type="number" name="token-days" inputmode="numeric" min="1" max="3650" step="1" required autocomplete="off" class="max-w-32" aria-describedby="token-days-help" />
        <p role="status" class="tabular-nums">{{ expiresAt && `約在 ${formatDate(expiresAt)} 到期` }}</p>
      </div>
    </template>
  </ChangeDialog>
</template>
