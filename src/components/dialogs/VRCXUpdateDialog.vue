<template>
    <Dialog :open="updateDialogVisible" @update:open="(open) => !open && closeUpdateDialog()">
        <DialogContent class="sm:max-w-lg">
            <DialogHeader>
                <DialogTitle>{{ t('dialog.vrcx_updater.header') }}</DialogTitle>
            </DialogHeader>
            <div class="mt-2 flex min-w-0 flex-col gap-3 text-sm">
                <div class="flex flex-col gap-1">
                    <div class="flex items-center justify-between gap-2">
                        <span class="text-muted-foreground">{{ t('dialog.vrcx_updater.deployed') }}</span>
                        <span class="font-mono text-xs">
                            {{ appVersion || '-' }}{{ deployedCommit ? ` · ${deployedCommit}` : '' }}
                        </span>
                    </div>
                    <div v-if="latestCommit" class="flex items-center justify-between gap-2">
                        <span class="text-muted-foreground">{{ t('dialog.vrcx_updater.latest_commit') }}</span>
                        <a
                            :href="latestCommit.url"
                            target="_blank"
                            rel="noopener noreferrer"
                            class="font-mono text-xs underline underline-offset-2">
                            {{ latestCommit.sha.slice(0, 7) }}
                        </a>
                    </div>
                </div>

                <Alert v-if="pendingVRCXUpdate" class="min-w-0">
                    <AlertDescription>
                        <p class="font-medium">{{ t('dialog.vrcx_updater.update_available_title') }}</p>
                        <p v-if="latestCommit && latestCommit.message" class="mt-1 text-xs">
                            {{ latestCommit.message }}
                        </p>
                        <p class="mt-2 text-xs text-muted-foreground">
                            {{ t('dialog.vrcx_updater.update_instructions_note') }}
                        </p>
                        <pre class="mt-1 whitespace-pre-wrap break-words rounded-md bg-muted p-2 text-xs"><code>git pull
VITE_GIT_COMMIT=$(git rev-parse HEAD) docker compose up -d --build</code></pre>
                    </AlertDescription>
                </Alert>
                <p v-else class="text-xs text-muted-foreground">
                    {{ t('dialog.vrcx_updater.latest_version') }}
                </p>
            </div>

            <DialogFooter>
                <Button variant="secondary" :disabled="checkingForVRCXUpdate" @click="checkForVRCXUpdate">
                    {{
                        checkingForVRCXUpdate ? t('dialog.vrcx_updater.checking') : t('dialog.vrcx_updater.check_again')
                    }}
                </Button>
                <Button @click="closeUpdateDialog">{{ t('dialog.vrcx_updater.close') }}</Button>
            </DialogFooter>
        </DialogContent>
    </Dialog>
</template>

<script setup>
    import { storeToRefs } from 'pinia';
    import { useI18n } from 'vue-i18n';

    import { Alert, AlertDescription } from '@/components/ui/alert';
    import { Button } from '@/components/ui/button';
    import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';

    import { useVRCXUpdaterStore } from '../../stores';

    const { t } = useI18n();

    const vrcxUpdaterStore = useVRCXUpdaterStore();
    const { appVersion, deployedCommit, latestCommit, pendingVRCXUpdate, checkingForVRCXUpdate, updateDialogVisible } =
        storeToRefs(vrcxUpdaterStore);
    const { checkForVRCXUpdate, closeUpdateDialog } = vrcxUpdaterStore;
</script>
