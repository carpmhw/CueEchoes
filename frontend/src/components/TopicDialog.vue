<script setup lang="ts">
import { computed, reactive, useTemplateRef } from 'vue'
import { ApiError } from '@/api'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { describePermission, importances, type Snapshot, type TopicNote } from '@/ntfy'
import { suggestAccounts } from '@/permissions'
import { saveTopic } from '@/topics'
import ChangeDialog from './ChangeDialog.vue'

/**
 * 登錄或修改一筆主題，有 topic 時為修改；name 是從核對區帶入的名稱。只負責寫入，重讀清單與定位由頁面處理。
 * snapshot 是頁面已讀到的規則，只用來建議帳號；還在讀取時兩者都沒有，讀取失敗時由 rulesProblem 說明。
 */
const { topic, name = '', registered, snapshot, rulesProblem } = defineProps<{ topic?: TopicNote; name?: string; registered: string[]; snapshot?: Snapshot; rulesProblem: string }>()
/** 完成時傳回主題名稱與結果說明，供頁面定位。 */
defineEmits<{ done: [name: string, message: string]; close: [] }>()

/** 清單欄位每行一項，標籤可以包含空白與逗號。轉成文字後再編輯，取消時不會動到清單。 */
const draft = reactive({
  name: topic?.name ?? name, description: topic?.description ?? '', serviceName: topic?.serviceName ?? '', category: topic?.category ?? '',
  environment: topic?.environment ?? '', importance: topic?.importance ?? '' as TopicNote['importance'],
  tags: topic?.tags.join('\n') ?? '', publishers: topic?.publishers.join('\n') ?? '', subscribers: topic?.subscribers.join('\n') ?? '',
})
const textFields = [
  { key: 'serviceName', id: 'topic-service', label: '服務名稱', maximum: 100 },
  { key: 'category', id: 'topic-category', label: '分類', maximum: 50 },
  { key: 'environment', id: 'topic-environment', label: '環境', maximum: 50 },
] as const
const listFields = [
  { key: 'tags', label: '標籤', help: '每行一個，最多 20 個，每個最多 32 字。' },
  { key: 'publishers', label: '預期發送帳號', help: '每行一個帳號名稱，最多 50 個。' },
  { key: 'subscribers', label: '預期訂閱帳號', help: '每行一個帳號名稱，最多 50 個。' },
] as const

/** 每行一項，略過空行。其餘規則由後台檢查並說明。 */
const lines = (text: string) => text.split('\n').map((line) => line.trim()).filter(Boolean)

const details = useTemplateRef('details')
/** 已填的補充欄位數。收合後看不到內容，要在標題旁說明。 */
const filled = computed(() => [...textFields, ...listFields, { key: 'importance' } as const].filter(({ key }) => draft[key].trim()).length)
/** 只決定開啟當下的狀態，之後由瀏覽器依使用者的操作切換。 */
const expanded = filled.value > 0

/** 對這個主題有專屬規則的帳號，隨名稱重列。 */
const suggested = computed(() => snapshot && suggestAccounts(snapshot, draft.name))
const unlisted = computed(() => rulesProblem || suggested.value?.problem)
/** 尚未選入任何一邊的帳號數；讀寫的帳號選進其中一邊就算處理過。 */
const waiting = computed(() => {
  const chosen = new Set([...lines(draft.publishers), ...lines(draft.subscribers)])
  return new Set([...suggested.value?.publishers ?? [], ...suggested.value?.subscribers ?? []].map(({ username }) => username).filter((username) => !chosen.has(username))).size
})

/** 選入或移除一個帳號。直接改欄位文字，不另存選取狀態，才不會與手動輸入的內容不一致。 */
function toggle(field: 'publishers' | 'subscribers', username: string) {
  const current = lines(draft[field])
  draft[field] = (current.includes(username) ? current.filter((item) => item !== username) : [...current, username]).join('\n')
}

/** 送出所有欄位，收合的也一樣。後台拒絕內容時展開，說明提到的欄位才看得到。 */
async function send() {
  try {
    await saveTopic(topic ? 'PUT' : 'POST', { ...draft, tags: lines(draft.tags), publishers: lines(draft.publishers), subscribers: lines(draft.subscribers) })
  } catch (error) {
    if (error instanceof ApiError && error.code === 'invalid-topic' && details.value) details.value.open = true
    throw error
  }
}

/** 已登錄的名稱要從清單編輯，避免不小心蓋掉原本的內容。清單可能過時，因此後台仍會再檢查一次。 */
function check() {
  if (!topic && registered.includes(draft.name)) return { problem: `「${draft.name}」已經登錄過，請在清單中編輯。`, field: '#topic-name' }
}
</script>

<template>
  <ChangeDialog
    :heading="topic ? `編輯「${topic.name}」` : '登錄主題'" :action="topic ? '儲存修改' : '登錄'" wide
    :send="send" :check="check" @done="$emit('done', draft.name, `已${topic ? '更新' : '登錄'}「${draft.name}」。`)" @close="$emit('close')"
  >
    <!-- 名稱不能修改，標題已經寫出來，編輯時不放一個不能用的欄位。 -->
    <div v-if="!topic" class="grid gap-1.5">
      <Label for="topic-name">主題名稱</Label>
      <Input
        id="topic-name" v-model="draft.name" name="topic" required maxlength="64" pattern="[\-_A-Za-z0-9]+" class="font-mono" :autofocus="!name"
        autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="topic-name-help"
      />
      <p id="topic-name-help" class="text-muted-foreground">英文字母、數字、- 與 _，不含萬用字元 *。</p>
    </div>
    <div class="grid gap-1.5">
      <Label for="topic-description">用途說明</Label>
      <Input id="topic-description" v-model="draft.description" name="description" required maxlength="200" :autofocus="Boolean(topic || name)" autocomplete="off" />
    </div>
    <!-- 收合的欄位仍在表單內，離開前的詢問與送出都會包含。 -->
    <details ref="details" :open="expanded" class="min-w-0 border-y">
      <summary class="cursor-pointer py-2.5 pointer-coarse:min-h-11">
        <span class="mr-3 font-bold">補充資料（選填）</span>
        <span v-if="filled || waiting" class="text-muted-foreground tabular-nums">{{ [filled && `已填 ${filled} 項`, waiting && `${waiting} 個帳號可選入`].filter(Boolean).join('，') }}</span>
      </summary>
      <div role="group" aria-label="補充資料" aria-describedby="topic-details-help" class="grid min-w-0 gap-3 pt-1.5 pb-4 sm:grid-cols-2">
        <p id="topic-details-help" class="text-muted-foreground sm:col-span-full">內容會以純文字進入備份，不要填入密碼或 Token。帳號不必已經存在。</p>
        <div v-for="field in textFields" :key="field.key" class="grid min-w-0 content-start gap-1.5">
          <Label :for="field.id">{{ field.label }}</Label>
          <Input :id="field.id" v-model="draft[field.key]" :name="field.key" :maxlength="field.maximum" autocomplete="off" />
        </div>
        <div class="grid min-w-0 content-start gap-1.5">
          <Label for="topic-importance">重要度</Label>
          <select id="topic-importance" v-model="draft.importance" name="importance" class="min-h-10 min-w-0 rounded-md border border-input bg-card px-3 text-base text-foreground pointer-coarse:min-h-11">
            <option v-for="(label, value) in importances" :key="value" :value="value">{{ label }}</option>
          </select>
        </div>
        <template v-for="field in listFields" :key="field.key">
          <template v-if="field.key === 'publishers'">
            <p v-if="unlisted" class="text-muted-foreground sm:col-span-full">目前無法列出可選入的帳號，仍可自行輸入。原因：{{ unlisted }}</p>
            <p v-else-if="suggested?.uncertain" class="text-muted-foreground sm:col-span-full">目前無法確認實際權限，帳號依規則所寫的權限分類，寫為拒絕的不列出。</p>
          </template>
          <div class="grid min-w-0 content-start gap-1.5" :class="{ 'sm:col-span-full': field.key === 'tags' }">
            <Label :for="`topic-${field.key}`">{{ field.label }}</Label>
            <textarea
              :id="`topic-${field.key}`" v-model="draft[field.key]" :name="field.key" rows="2" autocomplete="off" autocapitalize="off" spellcheck="false"
              class="field-sizing-content max-h-60 min-h-18 w-full min-w-0 rounded-md border border-input bg-card px-3 py-1.5 text-base" :aria-describedby="`topic-${field.key}-help`"
            />
            <p :id="`topic-${field.key}-help`" class="text-muted-foreground">{{ field.help }}</p>
            <div v-if="field.key !== 'tags' && suggested?.[field.key].length" role="group" :aria-label="`可選入的${field.label}`" class="grid gap-1.5">
              <p>這個主題有規則的帳號：</p>
              <div class="flex flex-wrap gap-1.5">
                <button
                  v-for="{ username, permission } in suggested[field.key]" :key="username" type="button" :aria-pressed="lines(draft[field.key]).includes(username)"
                  class="flex min-h-9 max-w-full gap-1.5 rounded-md border border-dashed border-input px-2.5 py-1 text-start before:font-bold before:text-primary before:content-['+'/''] hover:bg-accent hover:text-accent-foreground aria-pressed:border-solid aria-pressed:border-primary aria-pressed:bg-accent aria-pressed:text-accent-foreground aria-pressed:before:content-['✓'/''] pointer-coarse:min-h-11 pointer-coarse:items-center"
                  @click="toggle(field.key, username)"
                >
                  <span class="min-w-0 wrap-anywhere"><span translate="no">{{ username }}</span>（{{ describePermission(permission) }}）</span>
                </button>
              </div>
            </div>
          </div>
        </template>
      </div>
    </details>
  </ChangeDialog>
</template>
