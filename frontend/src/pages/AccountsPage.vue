<script setup lang="ts">
import { computed, ref, shallowRef } from 'vue'
import type { AccountChange, ChangeResult } from '@/changes'
import AccountChangeDialog from '@/components/AccountChangeDialog.vue'
import ChangeNotice from '@/components/ChangeNotice.vue'
import PageHeader from '@/components/PageHeader.vue'
import ReadingNotice from '@/components/ReadingNotice.vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { useFetched } from '@/fetched'
import { describePermission, describeProtection, describeRole, formatTime, type AccessList, type Capability, type NtfyUser, type Reading } from '@/ntfy'
import { request } from '@/session'

const { data, problem, pending, reload } = useFetched(async () => {
  const { users, access, capabilities } = await request<{ users: Reading<NtfyUser[]>; access: Reading<AccessList>; capabilities: Capability[] }>('GET', '/api/accounts')
  return { users, access, enabled: new Set(capabilities.filter((capability) => capability.enabled).map((capability) => capability.id)) }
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
const change = shallowRef<AccountChange>()
// 每次開啟都建立新的對話框。瀏覽器稍後才通知關閉，沿用同一個時，快速關閉再開啟會把新的也關掉。
const opened = ref(0)
const result = shallowRef<ChangeResult>()

/** 開啟表單，同時收起上一次的結果，避免誤認成這次的。 */
function open(next: AccountChange) {
  result.value = undefined
  change.value = next
  opened.value++
}

/** 顯示結果並重新讀取。不論成功與否都讀取，畫面才會是核對用的現況。 */
function finish(outcome: ChangeResult) {
  result.value = outcome
  void reload()
}

const writable = computed(() => ['users.create', 'users.password', 'users.delete', 'acl.set', 'acl.remove'].some((id) => data.value!.enabled.has(id)))
const filtered = computed(() => query.value.trim() !== '' || role.value !== '')
</script>

<template>
  <PageHeader title="帳號" :pending="pending" :problem="problem" :time="data?.users.lastSuccessAt ? `資料時間 ${formatTime(data.users.lastSuccessAt)}` : undefined" @reload="reload" />
  <ChangeNotice v-if="result" :key="result.trackingId ?? ''" :result="result" />
  <template v-if="data">
    <ReadingNotice :reading="data.users" />
    <template v-if="data.users.lastValue">
      <!-- 兩者來自同一次查詢；帳號也失敗時上面已經說明，不重複。 -->
      <ReadingNotice v-if="data.users.state === 'ok'" :reading="data.access" />

      <p v-if="!writable" class="mb-4">目前只能查看。各項操作停用的原因列在<RouterLink to="/" class="text-primary underline underline-offset-4">總覽</RouterLink>。</p>
      <Button v-if="data.enabled.has('users.create')" class="mb-4" @click="open({ kind: 'create' })">建立帳號</Button>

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
                  <dd class="flex flex-wrap items-center gap-2">
                    {{ describePermission(rule.permission) }}
                    <template v-if="!describeProtection(account)">
                      <span v-if="rule.provisioned" class="text-muted-foreground">由設定檔維護</span>
                      <span v-else-if="rule.topic.includes('*')" class="text-muted-foreground">萬用規則，只能查看</span>
                      <template v-else>
                        <Button v-if="data.enabled.has('acl.set')" variant="outline" size="sm" :aria-label="`變更 ${account.username} 對 ${rule.topic} 的權限`" @click="open({ kind: 'set', user: account, rule })">變更</Button>
                        <Button v-if="data.enabled.has('acl.remove')" variant="outline" size="sm" :aria-label="`移除 ${account.username} 對 ${rule.topic} 的規則`" @click="open({ kind: 'remove', user: account, rule })">移除</Button>
                      </template>
                    </template>
                  </dd>
                </template>
              </dl>
              <p v-if="account.role === 'user'" class="mt-3">
                <RouterLink :to="{ name: 'tokens', params: { username: account.username } }" class="text-primary underline underline-offset-4 pointer-coarse:inline-block pointer-coarse:py-2">查看 {{ account.username }} 的 Token</RouterLink>
              </p>
              <template v-if="writable">
                <p v-if="describeProtection(account)" class="mt-3 text-muted-foreground">{{ describeProtection(account) }}</p>
                <div v-else class="mt-4 flex flex-wrap gap-2">
                  <Button v-if="data.enabled.has('acl.set')" variant="outline" size="sm" :aria-label="`為 ${account.username} 新增規則`" @click="open({ kind: 'set', user: account })">新增規則</Button>
                  <Button v-if="data.enabled.has('users.password')" variant="outline" size="sm" :aria-label="`重設密碼：${account.username}`" @click="open({ kind: 'password', user: account })">重設密碼</Button>
                  <Button v-if="data.enabled.has('users.delete')" variant="destructive" size="sm" :aria-label="`刪除帳號：${account.username}`" @click="open({ kind: 'delete', user: account })">刪除帳號</Button>
                </div>
              </template>
            </div>
          </details>
        </li>
      </ul>
      <p class="mt-4 text-muted-foreground">
        適用於所有人的規則列在<RouterLink to="/topics" class="text-primary underline underline-offset-4">主題與規則</RouterLink>。
      </p>
    </template>
    <AccountChangeDialog v-if="change" :key="opened" :change="change" :access="data.access.lastValue" @done="finish" @reload="reload" @close="change = undefined" />
  </template>
</template>
