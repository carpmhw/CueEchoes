<script setup lang="ts">
import { onMounted, useTemplateRef } from 'vue'
import evidence from '../../../examples/notifications/evidence.json'
import rootBody from '../../../examples/notifications/pve-root-body.json?raw'
import templateBody from '../../../examples/notifications/pve-template-body.json?raw'
import CopyButton from '@/components/CopyButton.vue'
import StateMark from '@/components/StateMark.vue'
import { Button } from '@/components/ui/button'
import { describeIncompatibility, fieldsOf, formatPayload, nameOf, sources, type NotificationExample } from '@/examples'
import { session } from '@/session'

/** 一筆範例的內容、預期結果與服務設定。切換範例時由頁面重新建立。 */
const { example } = defineProps<{ example: NotificationExample }>()
defineEmits<{ close: [] }>()
const heading = useTemplateRef('heading')
onMounted(() => heading.value!.focus())

const { template, expected } = example
const source = sources[example.source]!
const json = formatPayload(example)
/** 反例的原因由目前的規則算出，不直接引用資料中的標示。 */
const problem = describeIncompatibility(example, json)
const file = `${example.id}.json`

// 固定的占位網址與環境變數，不帶入這個後台知道的任何位址、主題或憑證。
const url = `https://ntfy.example.com/${template ? `cueechoes-test?template=${template}` : ''}`
// 反例不提供發送指令，換上真實網址後就會直接送出。
/** Cloudflare 送到轉送入口，再由後台送到 ntfy；curl 直接送到 ntfy，只用來確認模板。 */
const relayed = example.source === 'Cloudflare'
/** 示範格式與圖示的根路徑範例。服務本身不會送出這種內容，不能當成 Webhook 設定。 */
const options = template ? {} : example.payload as { markdown?: boolean; icon?: string }
const usages = [
  { label: 'Webhook 網址', text: relayed ? 'https://hooks.example.com/v1/webhooks/cloudflare' : url },
  { label: relayed ? '直接送到 ntfy 的 curl 指令' : ' curl 指令', text: `curl -H "Authorization: Bearer $NTFY_TOKEN" -H "Content-Type: application/json" --data-binary @${file} "${url}"` },
].slice(options.markdown ? 1 : 0, problem ? 1 : 2)
// PVE 沒有跳脫 Markdown 的函式，因此只提供純文字的 Body。
const body = example.source === 'Proxmox' && !options.markdown ? (template ? templateBody : rootBody).trim() : ''
/** PVE 與 ntfy 都使用雙大括號，說明哪一層先處理。 */
const bodyNote = template ? 'ntfy 收到後，才用 ce-proxmox.yml 裡有句點的 {{ .title }} 產生通知。這個方式會把內容中的 \\n（反斜線加 n）換成換行，例如 C:\\temp\\new 會被拆成兩行；根路徑方式會原樣保留。' : '主題請換成自己的。'

const install = template?.startsWith('ce-') ? `在「通知模板」把參考模板 ${template} 複製成同名草稿並匯出，由管理員裝到 ntfy 的 template-dir，再到測試通知登錄這個名稱。${relayed ? '試送成功後，才把部署設定 Relay__Cloudflare__Template 改成這個名稱並重新部署。' : ''}`
  : template ? 'ntfy 內建，不需要安裝。有同名檔案時會覆蓋內建輸出。' : '不需要模板。'
const priority = expected.priority ? `優先度 ${expected.priority}${relayed && template ? '，由模板固定' : template ? '，由模板依 severity 決定' : '，固定值'}` : '優先度 3，模板沒有指定，使用 ntfy 預設'
const tags = 'tags' in example.payload ? (example.payload.tags as string[]).join('、') : ''

/** 各層的實測狀態。反例不送出，因此只有資料結構這一層。 */
const layers = [
  { name: '資料結構', passed: true },
  { name: '隔離 ntfy', passed: evidence.layers.isolated },
  { name: '模擬 Webhook', passed: evidence.layers.webhook },
  { name: '真實來源', passed: evidence.layers.device },
].filter((_, index) => !problem || index === 0)

/** 下載測試資料。內容來自頁面本身，不需要連線。 */
function download() {
  const anchor = document.createElement('a')
  anchor.href = URL.createObjectURL(new Blob([`${json}\n`], { type: 'application/json' }))
  anchor.download = file
  anchor.click()
  setTimeout(() => URL.revokeObjectURL(anchor.href), 1000)
}

const link = 'inline-flex min-h-9 items-center text-primary underline underline-offset-4 pointer-coarse:min-h-11'
const code = 'block rounded-md border bg-background p-3 font-mono text-sm whitespace-pre-wrap wrap-anywhere'
const row = 'grid gap-x-4 border-t py-2 @min-[32rem]:grid-cols-[7rem_minmax(0,1fr)]'
</script>

<template>
  <section id="example-card" aria-labelledby="example-heading" class="@container min-w-0 rounded-md border bg-card p-4 wrap-anywhere">
    <div class="mb-3 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
      <h2 id="example-heading" ref="heading" tabindex="-1" class="min-w-0 text-lg font-bold">{{ nameOf(example) }}</h2>
      <Button type="button" variant="outline" size="sm" @click="$emit('close')">取消</Button>
    </div>

    <div v-if="problem" class="mb-4 flex gap-2.5 rounded-md border bg-background p-3">
      <StateMark tone="warning" class="mt-1" />
      <div class="min-w-0">
        <p class="font-bold">與範例不相容：{{ problem }}</p>
        <p>這是反例，送出前就會擋下，因此不提供試送。這是範例的規則，不代表 ntfy 也會拒絕。</p>
      </div>
    </div>
    <div v-else class="mb-4 border-s-4 border-primary ps-3">
      <h3 class="font-bold">預期結果</h3>
      <p>標題包含：{{ expected.titleIncludes }}</p>
      <p class="whitespace-pre-wrap">本文包含：{{ expected.messageIncludes }}</p>
      <p>{{ priority }}{{ tags ? `，標籤 ${tags}` : '' }}</p>
      <p v-if="options.markdown">格式 Markdown，只套用到本文。動態內容若含 * [ ] ` 等符號，可能改變格式或產生連結，正式服務請先確認內容來源。</p>
      <p v-if="options.icon">圖示 <span translate="no">{{ options.icon }}</span> 是示意網址，使用前請換成自己的 PNG 或 JPEG。</p>
    </div>

    <h3 class="mb-1 font-bold">測試資料</h3>
    <pre id="example-payload" translate="no" :class="code">{{ json }}</pre>
    <div class="mt-3 mb-5 flex flex-wrap items-center gap-x-4 gap-y-2">
      <Button type="button" variant="outline" class="h-auto max-w-full whitespace-normal" @click="download">下載 {{ file }}</Button>
      <RouterLink v-if="template && !problem && session.templatesEnabled" :to="{ path: '/templates', query: { example: example.id } }" :class="link">到通知模板編輯</RouterLink>
      <RouterLink v-if="!problem" :to="{ path: '/test', query: { example: example.id } }" :class="link">{{ template ? '到測試通知試送' : '到測試通知，填入自訂通知' }}</RouterLink>
    </div>

    <h3 class="mb-1 font-bold">範例資訊</h3>
    <dl class="mb-5 border-b">
      <div :class="row"><dt class="text-muted-foreground">資料來源</dt><dd>{{ source.origin }}</dd></div>
      <div :class="row"><dt class="text-muted-foreground">發送者</dt><dd>{{ options.markdown ? '後台的自訂通知，或自己的腳本' : source.sender }}</dd></div>
      <div :class="row"><dt class="text-muted-foreground">必要欄位</dt><dd><ul class="flex flex-wrap gap-x-3"><li v-for="field in fieldsOf(example)" :key="field"><code translate="no">{{ field }}</code></li></ul></dd></div>
      <div :class="row"><dt class="text-muted-foreground">模板</dt><dd><code v-if="template" translate="no">{{ template }}</code><template v-else>不使用，直接 POST 到 ntfy 根路徑</template></dd></div>
      <div :class="row"><dt class="text-muted-foreground">安裝需求</dt><dd>{{ install }}</dd></div>
      <div :class="row"><dt class="text-muted-foreground">範例版本</dt><dd>{{ evidence.version }}</dd></div>
      <div :class="row">
        <dt class="text-muted-foreground">最近實測</dt>
        <dd>
          <ul>
            <li v-for="layer in layers" :key="layer.name" class="flex items-center gap-2"><StateMark :tone="layer.passed ? 'good' : 'warning'" />{{ layer.name }}：{{ layer.passed ? '已通過' : '未驗證' }}</li>
          </ul>
          <p class="text-muted-foreground tabular-nums">{{ evidence.verifiedAt }}，ntfy v{{ evidence.ntfy }}。{{ problem ? '反例不會送到 ntfy。' : '' }}</p>
        </dd>
      </div>
    </dl>

    <h3 class="mb-1 font-bold">服務設定</h3>
    <p v-if="options.markdown" class="mb-2">這是自訂通知的示範，不是 Proxmox VE 或 Grafana 的設定。正式服務請使用同一來源的其他範例。</p>
    <p v-else-if="source.note" class="mb-2">{{ source.note }}</p>
    <div v-for="usage in usages" :key="usage.label" class="mb-3">
      <p class="font-medium">{{ usage.label }}</p>
      <code :class="code" translate="no">{{ usage.text }}</code>
      <CopyButton :label="usage.label" :text="usage.text" />
    </div>
    <div v-if="body" class="mb-3">
      <p class="font-medium">PVE 的 Body</p>
      <pre :class="code" translate="no">{{ body }}</pre>
      <CopyButton label="PVE 的 Body" :text="body" />
      <p class="mt-1">這裡的變數由 PVE 在送出前換成實際內容，escape 負責跳脫雙引號、反斜線與換行。{{ bodyNote }}在後台測試時，請使用上方已展開的資料。</p>
    </div>
    <p v-if="relayed" class="mb-2">開關與投遞結果在<RouterLink to="/relay" class="text-primary underline underline-offset-4">Webhook 轉送</RouterLink>。從這裡試送只能確認 ntfy 與模板，不能代替 Cloudflare 的 Save and Test。</p>
    <p>每個服務各用一個 ntfy 帳號，只給需要的主題唯寫權限，Token 存在{{ relayed ? '後台的唯讀憑證檔，不交給 Cloudflare' : '該服務的秘密欄位' }}。並到<RouterLink to="/permissions" class="text-primary underline underline-offset-4">權限檢查</RouterLink>確認匿名與預設權限不能寫入這個主題。</p>
  </section>
</template>
