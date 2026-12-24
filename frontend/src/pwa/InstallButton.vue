<script setup lang="ts">
import { onMounted, onScopeDispose, ref } from "vue";

import { mountInstallGuide, type InstallGuideHandle } from "@/pwa/installGuide";

// Floating entry to the shared, Vue-free PWA install guide (`installGuide.ts`). All platform steps,
// `beforeinstallprompt` capture and snooze persistence live there so the exact same card can also render
// inside the public `#boot` page without pulling Vue into the bootstrap bundle.
//
// Placement: fixed bottom-LEFT inside `installGuide.ts` (`.couchcoop-pwa-guide--floating`), using the same
// safe-area inset and z-index (…644, under the picker gear …645 and the settings/latency layers) as before.
const props = defineProps<{
  /** Optional locale override (`zh-Hans` => Chinese, otherwise English). Defaults to `<html lang>`. */
  locale?: string;
}>();

const host = ref<HTMLElement | null>(null);
let guide: InstallGuideHandle | undefined;

onMounted(() => {
  if (!host.value) return;
  guide = mountInstallGuide(host.value, {
    mode: "floating",
    locale: () => props.locale ?? document.documentElement.getAttribute("lang") ?? "en"
  });
});

onScopeDispose(() => {
  guide?.dispose();
  guide = undefined;
});
</script>

<template>
  <div ref="host" class="pwa-install-guide-host" />
</template>
