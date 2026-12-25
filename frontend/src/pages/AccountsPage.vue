<script setup lang="ts">
import { computed, ref } from 'vue'
import PageHeader from '@/components/PageHeader.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { describePermission, describeRole, formatTime, type AccessList, type NtfyUser, type Reading } from '@/ntfy'
import { request } from '@/session'

const { data, problem, pending, reload } = useFetched(async () => {
  const [users, access] = await Promise.all([
    request<Reading<NtfyUser[]>>('GET', '/api/users'),
    request<Reading<AccessList>>('GET', '/api/acl'),
  ])
  return { users, access }
})
const query = ref('')
const role = ref('')

const accounts = computed(() => (data.value!.users.lastValue ?? []).map((user) => ({
  ...user,
  // 規則取不到時保持 undefined，畫面不能顯示成沒有規則。
  rules: data.value!.access.lastValue?.rules.filter((rule) => rule.username === user.username),
})))
const matches = computed(() => accounts.value.filter((account) =>
  account.username.toLowerCase().includes(query.value.trim().toLowerCase()) && (role.value === '' || account.role === role.value)))
const filtered = computed(() => query.value.trim() !== '' || role.value !== '')
</script>

<template>
  <PageHeader title="帳號" :pending="pending" :problem="problem" :time="data?.users.lastSuccessAt ? `資料時間 ${formatTime(data.users.lastSuccessAt)}` : undefined" @reload="reload" />
  <template v-if="data">
    <ReadingNotice :reading="data.users" />
    <template v-if="data.users.lastValue">
      <!-- 兩者來自同一次查詢；帳號也失敗時上面已經說明，不重複。 -->
      <ReadingNotice v-if="data.users.state === 'ok'" :reading="data.access" />

      <search class="mb-4 flex flex-wrap gap-x-4 gap-y-3">
        <div class="grid min-w-[min(12rem,100%)] flex-1 gap-1.5">
          <Label for="account-query">搜尋帳號</Label>
          <Input id="account-query" v-model="query" type="search" name="query" autocomplete="off" autocapitalize="off" spellcheck="false" />
        </div>
        <div class="grid gap-1.5">
          <Label for="account-role">角色</Label>
          <select id="account-role" v-model="role" name="role" class="min-h-10 rounded-md border border-input bg-card px-3 text-base text-foreground pointer-coarse:min-h-11">
            <option value="">全部</option>
            <option value="admin">管理員</option>
            <option value="user">一般帳號</option>
          </select>
        </div>
      </search>
      <p role="status" class="mb-2 text-muted-foreground tabular-nums">
        {{ filtered ? `符合 ${matches.length} 個，共 ${accounts.length} 個帳號` : `共 ${accounts.length} 個帳號` }}
      </p>

      <p v-if="matches.length === 0 && filtered">沒有符合的帳號，請調整搜尋文字或角色。</p>
      <p v-else-if="matches.length === 0">ntfy 目前沒有任何帳號。</p>
      <ul v-else>
        <li v-for="account in matches" :key="account.username" class="border-t last:border-b">
          <details>
            <summary class="min-h-11 cursor-pointer py-2.5">
              <span class="font-bold wrap-anywhere" translate="no">{{ account.username }}</span>
              <span class="ml-3">{{ describeRole(account.role) }}</span>
              <span v-if="account.role !== 'admin'" class="ml-3 text-muted-foreground tabular-nums">{{ account.rules ? `${account.rules.length} 條規則` : '規則無法取得' }}</span>
              <span v-if="account.provisioned" class="ml-3 text-muted-foreground">由設定檔維護</span>
            </summary>
            <div class="pt-1.5 pb-4 pl-4">
              <p v-if="account.role === 'admin'">管理員可以讀寫所有主題，不受規則限制。</p>
              <p v-else-if="!account.rules">這次沒有取得完整的規則，不代表這個帳號沒有規則。</p>
              <p v-else-if="account.rules.length === 0">
                沒有自己的規則，依序套用所有人的規則與預設權限（{{ describePermission(data.access.lastValue!.defaultAccess) }}）。
              </p>
              <dl v-else class="grid w-fit max-w-full grid-cols-[minmax(0,auto)_auto] gap-x-6 gap-y-1.5">
                <template v-for="rule in account.rules" :key="rule.topic">
                  <dt class="font-mono wrap-anywhere" translate="no">{{ rule.topic }}</dt>
                  <dd>{{ describePermission(rule.permission) }}</dd>
                </template>
              </dl>
            </div>
          </details>
        </li>
      </ul>
      <p class="mt-4 text-muted-foreground">
        適用於所有人的規則列在<RouterLink to="/topics" class="text-primary underline underline-offset-4">主題與規則</RouterLink>。
      </p>
    </template>
  </template>
</template>
