<script setup lang="ts">
import EchoMark from './EchoMark.vue'

/** 登入前的頁面共用的外框。pending 只在等待驗證時為真，背景會隨之擴散。 */
defineProps<{ title: string; pending: boolean }>()
</script>

<template>
  <main class="entry" :data-pending="pending">
    <svg class="echo" viewBox="-400 -400 800 800" fill="none" stroke="currentColor" aria-hidden="true">
      <circle r="52" stroke-width="14" />
      <circle r="92" stroke-width="11" />
      <circle r="142" stroke-width="8.5" />
      <circle r="204" stroke-width="6.5" />
      <circle r="281" stroke-width="5" />
      <circle r="376" stroke-width="3.5" />
    </svg>

    <div class="panel">
      <p class="flex items-center gap-2 text-lg font-bold text-primary">
        <EchoMark class="size-7" />
        <span translate="no">CueEchoes</span>
      </p>
      <h1 class="text-3xl font-bold">{{ title }}</h1>
      <slot />
    </div>
  </main>
</template>

<style scoped>
.entry {
  position: relative;
  display: grid;
  min-block-size: 100dvh;
  align-items: start;
  overflow: clip;
  padding: clamp(2.5rem, 14dvh, 8rem) 1.5rem 2rem;
}

.panel {
  position: relative;
  display: grid;
  inline-size: 100%;
  max-inline-size: 22rem;
  gap: 1.25rem;
}

/* 訊號來源在右側畫面外緣，回聲越遠越細、越淡；只當背景，不影響表單的對比。 */
.echo {
  position: absolute;
  inset-block-end: -11rem;
  inset-inline-end: -11rem;
  inline-size: 30rem;
  color: var(--primary);
  pointer-events: none;
}

.echo circle {
  opacity: calc(0.9 - var(--step) * 0.15);
}

.echo circle:nth-child(1) { --step: 0; }
.echo circle:nth-child(2) { --step: 1; }
.echo circle:nth-child(3) { --step: 2; }
.echo circle:nth-child(4) { --step: 3; }
.echo circle:nth-child(5) { --step: 4; }
.echo circle:nth-child(6) { --step: 5; }

@media (width >= 56em) {
  .entry {
    align-items: center;
    padding-block: 2rem;
    padding-inline-start: max(4rem, 14vw);
  }

  .echo {
    inset-block: 50% auto;
    inset-inline-end: -14rem;
    inline-size: min(58rem, 74vw);
    translate: 0 -50%;
  }
}

/* 只在等待驗證時擴散，代表請求正在進行。 */
@media (prefers-reduced-motion: no-preference) {
  .entry[data-pending="true"] .echo circle {
    animation: echo 1.2s calc(var(--step) * 0.12s) ease-out infinite;
  }
}

@keyframes echo {
  40% {
    scale: 1.06;
    opacity: 1;
  }
}
</style>
