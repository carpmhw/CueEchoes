<script setup lang="ts">
import { reactive } from 'vue'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { importances, type TopicNote } from '@/ntfy'
import { saveTopic } from '@/topics'
import ChangeDialog from './ChangeDialog.vue'

/** 登錄或修改一筆主題，有 topic 時為修改；name 是從核對區帶入的名稱。只負責寫入，重讀清單與定位由頁面處理。 */
const { topic, name = '', registered } = defineProps<{ topic?: TopicNote; name?: string; registered: string[] }>()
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

/** 送出所有欄位。 */
const send = () => saveTopic(topic ? 'PUT' : 'POST', { ...draft, tags: lines(draft.tags), publishers: lines(draft.publishers), subscribers: lines(draft.subscribers) })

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
    <fieldset class="grid min-w-0 gap-3 sm:grid-cols-2" aria-describedby="topic-details-help">
      <legend class="mb-2 font-bold">補充資料（選填）</legend>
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
      <div v-for="field in listFields" :key="field.key" class="grid min-w-0 content-start gap-1.5" :class="{ 'sm:col-span-full': field.key === 'tags' }">
        <Label :for="`topic-${field.key}`">{{ field.label }}</Label>
        <textarea
          :id="`topic-${field.key}`" v-model="draft[field.key]" :name="field.key" rows="2" autocomplete="off" autocapitalize="off" spellcheck="false"
          class="field-sizing-content max-h-60 min-h-18 w-full min-w-0 rounded-md border border-input bg-card px-3 py-1.5 text-base" :aria-describedby="`topic-${field.key}-help`"
        />
        <p :id="`topic-${field.key}-help`" class="text-muted-foreground">{{ field.help }}</p>
      </div>
    </fieldset>
  </ChangeDialog>
</template>
