<script setup lang="ts">
import { nextTick, reactive, ref, useTemplateRef } from 'vue'
import { describeError } from '@/api'
import PageHeader from '@/components/PageHeader.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { describePermission, formatTime, type AccessList, type Reading, type TopicNote } from '@/ntfy'
import { request } from '@/session'

// 分開讀取：ntfy 沒有回應時，本機的主題說明仍能立即顯示與修改。
const { data: topics, problem: topicsProblem, reload: reloadTopics } = useFetched(() => request<TopicNote[]>('GET', '/api/topics'))
const { data: access, problem: accessProblem, pending, reload: reloadAccess } = useFetched(() => request<Reading<AccessList>>('GET', '/api/acl'))

const form = useTemplateRef('form')
const undo = useTemplateRef<HTMLElement>('undo')
const draft = reactive({ name: '', description: '', editing: false })
const saving = ref(false)
const formProblem = ref('')
const message = ref('')
const removed = ref<TopicNote>()

/** 移到表單欄位，讓鍵盤與螢幕閱讀器使用者直接接著輸入。等待期間可能已離開頁面，那時不需要移動。 */
async function focusField(id: string) {
  await nextTick()
  form.value?.querySelector<HTMLInputElement>(id)?.focus()
}

/** 清空表單，回到登錄新主題的狀態。 */
function resetDraft() {
  Object.assign(draft, { name: '', description: '', editing: false })
  formProblem.value = ''
}

/** 沿用同一份表單修改說明，名稱固定不變。 */
function edit(topic: TopicNote) {
  Object.assign(draft, { ...topic, editing: true })
  formProblem.value = ''
  void focusField('#topic-description')
}

/** 執行一次變更並更新清單，傳回是否成功。按鈕保持可聚焦，因此在這裡擋下重複送出。 */
async function change(action: () => Promise<unknown>, done: string) {
  if (saving.value) return false
  saving.value = true
  removed.value = undefined
  formProblem.value = message.value = ''
  try {
    await action()
    message.value = done
    await reloadTopics()
    return true
  } catch (error) {
    formProblem.value = describeError(error)
    return false
  } finally {
    saving.value = false
  }
}

const save = (topic: TopicNote) => request('PUT', `/api/topics/${encodeURIComponent(topic.name)}`, { description: topic.description })

/** 登錄或修改。已登錄的名稱要從清單編輯，避免不小心蓋掉原本的說明。 */
async function submit() {
  if (!draft.editing && topics.value!.some((topic) => topic.name === draft.name)) {
    formProblem.value = `「${draft.name}」已經登錄過，請在清單中編輯。`
    return focusField('#topic-name')
  }
  const saved = await change(() => save(draft), draft.editing ? `已更新「${draft.name}」的說明。` : `已登錄「${draft.name}」。`)
  if (!saved) return
  resetDraft()
  await focusField('#topic-name')
}

/** 只刪除後台的說明，可以復原，因此不另外詢問。原本的按鈕會消失，焦點移到復原。 */
async function remove(topic: TopicNote) {
  if (!await change(() => request('DELETE', `/api/topics/${encodeURIComponent(topic.name)}`), `已移除「${topic.name}」的說明。`)) return
  if (draft.name === topic.name) resetDraft()
  await offerUndo(topic)
}

/** 顯示復原並移入焦點；操作期間可能已離開頁面，那時不需要移動。 */
async function offerUndo(topic: TopicNote) {
  removed.value = topic
  await nextTick()
  undo.value?.focus()
}

/** 把剛移除的說明加回來。失敗時保留復原，否則內容就找不回來了。 */
async function restore(topic: TopicNote) {
  if (await change(() => save(topic), `已復原「${topic.name}」。`)) return focusField('#topic-name')
  message.value = `「${topic.name}」的說明還沒有復原。`
  await offerUndo(topic)
}
</script>

<template>
  <PageHeader title="主題與規則" :pending="pending" :problem="topicsProblem || accessProblem" :time="access?.lastSuccessAt ? `資料時間 ${formatTime(access.lastSuccessAt)}` : undefined" @reload="reloadTopics(); reloadAccess()" />
  <section v-if="topics" class="mb-10" aria-labelledby="topics-heading">
    <h2 id="topics-heading" class="text-lg font-bold">已登錄的主題</h2>
    <p class="mb-3">你自己記下的主題用途，只存在後台。ntfy 不提供主題清單，因此這裡不是所有使用中的主題。</p>

    <div role="status">
      <p v-if="message" class="mb-3 flex flex-wrap items-center gap-x-4 gap-y-2">
        {{ message }}
        <button v-if="removed" ref="undo" type="button" class="text-primary underline underline-offset-4 pointer-coarse:min-h-11" @click="restore(removed)">復原</button>
      </p>
    </div>

    <p v-if="topics.length === 0" class="mb-4 text-muted-foreground">還沒有登錄任何主題。</p>
    <ul v-else class="mb-5">
      <li v-for="topic in topics" :key="topic.name" class="flex flex-wrap items-center gap-x-4 gap-y-2 border-t py-2.5 last:border-b">
        <div class="min-w-[min(10rem,100%)] flex-1">
          <p class="font-mono font-bold wrap-anywhere" translate="no">{{ topic.name }}</p>
          <p class="wrap-anywhere">{{ topic.description }}</p>
        </div>
        <div class="flex gap-2">
          <Button variant="outline" size="sm" :aria-label="`編輯 ${topic.name}`" @click="edit(topic)">編輯</Button>
          <Button variant="outline" size="sm" :aria-label="`移除 ${topic.name}`" @click="remove(topic)">移除</Button>
        </div>
      </li>
    </ul>

    <form ref="form" class="grid gap-3 rounded-md border bg-card p-4" aria-labelledby="topic-form-heading" @submit.prevent="submit">
      <h3 id="topic-form-heading" class="font-bold">{{ draft.editing ? '修改說明' : '登錄主題' }}</h3>
      <div class="grid gap-1.5">
        <Label for="topic-name">主題名稱</Label>
        <Input
          id="topic-name" v-model="draft.name" name="topic" required maxlength="64" pattern="[\-_A-Za-z0-9]+" class="font-mono read-only:opacity-70"
          :readonly="draft.editing" autocomplete="off" autocapitalize="off" spellcheck="false" aria-describedby="topic-name-help"
        />
        <p id="topic-name-help" class="text-muted-foreground">英文字母、數字、- 與 _，不含萬用字元 *。</p>
      </div>
      <div class="grid gap-1.5">
        <Label for="topic-description">用途說明</Label>
        <Input id="topic-description" v-model="draft.description" name="description" required maxlength="200" autocomplete="off" />
      </div>
      <p v-if="formProblem" role="alert" class="text-destructive">{{ formProblem }}</p>
      <div class="flex flex-wrap gap-2">
        <Button type="submit" :aria-disabled="saving">{{ draft.editing ? '儲存說明' : '登錄' }}</Button>
        <Button v-if="draft.editing" type="button" variant="outline" @click="resetDraft(); focusField('#topic-name')">取消修改</Button>
      </div>
    </form>
  </section>

  <section v-if="access" aria-labelledby="rules-heading">
    <h2 id="rules-heading" class="text-lg font-bold">ntfy 的權限規則</h2>
    <p class="mb-3">
      含有 * 的是萬用規則，會套用到所有符合的主題，數量不等於主題數。要修改單一主題的規則，請到<RouterLink to="/accounts" class="text-primary underline underline-offset-4">帳號</RouterLink>展開該帳號。
    </p>
    <ReadingNotice :reading="access" />
    <template v-if="access.lastValue">
      <p class="mb-3">沒有任何規則符合時：<strong>{{ describePermission(access.lastValue.defaultAccess) }}</strong></p>
      <p v-if="access.lastValue.rules.length === 0">ntfy 目前沒有任何權限規則。</p>
      <div v-else class="rules">
        <table class="w-full">
          <caption class="pb-2 text-left text-muted-foreground tabular-nums">共 {{ access.lastValue.rules.length }} 條規則</caption>
          <thead>
            <tr class="text-left">
              <th scope="col">主題樣式</th>
              <th scope="col">適用帳號</th>
              <th scope="col">權限</th>
              <th scope="col">來源</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="rule in access.lastValue.rules" :key="`${rule.username} ${rule.topic}`">
              <th scope="row" class="text-left">
                <span class="font-mono wrap-anywhere" translate="no">{{ rule.topic }}</span>
                <span v-if="rule.topic.includes('*')" class="ml-2 rounded-sm bg-accent px-1.5 py-0.5 text-sm font-normal whitespace-nowrap text-accent-foreground">萬用</span>
              </th>
              <td data-label="適用帳號">
                <template v-if="rule.username === '*'">所有人</template>
                <span v-else class="wrap-anywhere" translate="no">{{ rule.username }}</span>
              </td>
              <td data-label="權限">{{ describePermission(rule.permission) }}</td>
              <td data-label="來源">{{ rule.provisioned ? '設定檔' : '手動設定' }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <p class="mt-3 text-muted-foreground">「所有人」的規則也適用於沒有對應規則的登入帳號，不只是匿名使用者。</p>
    </template>
  </section>
</template>

<style scoped>
.rules {
  container-type: inline-size;
}

.rules :is(th, td) {
  border-block-end: 1px solid var(--border);
  padding-block: 0.5rem;
  padding-inline-end: 1rem;
  vertical-align: baseline;
}

/* 放不下四欄時每條規則自成一段，欄名改放在各值前面。 */
@container (width < 34rem) {
  .rules thead {
    display: none;
  }

  .rules :is(tbody, tr, th, td) {
    display: block;
  }

  .rules tr {
    border-block-end: 1px solid var(--border);
    padding-block: 0.625rem;
  }

  .rules :is(th, td) {
    border: 0;
    padding: 0;
  }

  .rules td::before {
    content: attr(data-label) "：";
    color: var(--muted-foreground);
  }
}
</style>
