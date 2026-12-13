import { computed, ref } from 'vue';
import { defineStore } from 'pinia';
import { toast } from 'vue-sonner';
import { useI18n } from 'vue-i18n';

import { getWhatsNewRelease, normalizeReleaseVersion } from '../shared/constants/whatsNewReleases';

import configRepository from '../services/config';

// The web build is stamped with its git commit at Docker build time
// (VITE_GIT_COMMIT). Update detection compares that stamp against the latest
// commit on the repository's default branch via the GitHub API.
const GITHUB_REPO = import.meta.env.VITE_GIT_REPO || 'ZillionPrey/dockeredVRCX';

const emptyWhatsNewDialog = () => ({
    visible: false,
    titleKey: '',
    subtitleKey: '',
    items: []
});

// crypto.randomUUID requires a secure context; LAN deployments run on plain
// http, so fall back to getRandomValues (available everywhere).
function randomUuid() {
    if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
        return crypto.randomUUID();
    }
    const bytes = new Uint8Array(16);
    crypto.getRandomValues(bytes);
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

export const useVRCXUpdaterStore = defineStore('VRCXUpdater', () => {
    const { t } = useI18n();

    const appVersion = ref('');
    const deployedCommit = ref((import.meta.env.VITE_GIT_COMMIT || '').trim().slice(0, 7));
    const noUpdater = computed(() => !deployedCommit.value);
    const checkingForVRCXUpdate = ref(false);
    const updateDialogVisible = ref(false);
    const latestCommit = ref(null);
    const notifiedCommitSha = ref('');
    const pendingVRCXUpdate = computed(() => {
        const sha = latestCommit.value?.sha;
        if (!deployedCommit.value || !sha) {
            return false;
        }
        return !sha.startsWith(deployedCommit.value);
    });

    // Desktop branch concept; kept as a constant so settings code that reads
    // it (Sentry nightly gates, etc.) keeps working.
    const branch = ref('Stable');
    const vrcxId = ref('');
    const whatsNewDialog = ref(emptyWhatsNewDialog());

    const currentVersion = computed(() => appVersion.value.replace(' (Linux)', ''));

    async function initVRCXUpdaterSettings() {
        appVersion.value = await AppApi.GetVersion();
        await loadVrcxId();

        if (await shouldAnnounceCurrentVersion()) {
            const shown = await showWhatsNewDialog();
            if (shown) {
                await markCurrentVersionAsSeen();
            }
        } else {
            await syncCurrentVersionState();
        }

        await checkForVRCXUpdate();
    }

    async function loadVrcxId() {
        if (!vrcxId.value) {
            vrcxId.value = await configRepository.getString('VRCX_id', '');
        }
        if (!vrcxId.value) {
            vrcxId.value = randomUuid();
            await configRepository.setString('VRCX_id', vrcxId.value);
        }
    }

    async function hasVersionChanged() {
        const lastVersion = await configRepository.getString('VRCX_lastVRCXVersion', '');
        return lastVersion !== currentVersion.value;
    }

    async function markCurrentVersionAsSeen() {
        await configRepository.setString('VRCX_lastVRCXVersion', currentVersion.value);
    }

    async function syncCurrentVersionState() {
        if (await hasVersionChanged()) {
            await markCurrentVersionAsSeen();
            return true;
        }
        return false;
    }

    async function shouldAnnounceCurrentVersion() {
        if (branch.value !== 'Stable' || !isRecognizedStableReleaseVersion()) {
            return false;
        }
        const lastVersion = await configRepository.getString('VRCX_lastVRCXVersion', '');
        return Boolean(lastVersion) && lastVersion !== currentVersion.value;
    }

    function isRecognizedStableReleaseVersion() {
        return Boolean(normalizeReleaseVersion(currentVersion.value));
    }

    async function showWhatsNewDialog() {
        const release = getWhatsNewRelease(currentVersion.value);

        if (!release) {
            whatsNewDialog.value = emptyWhatsNewDialog();
            return false;
        }

        whatsNewDialog.value = {
            visible: true,
            titleKey: release.titleKey,
            subtitleKey: release.subtitleKey,
            items: release.items.map((item) => ({ ...item }))
        };

        return true;
    }

    function closeWhatsNewDialog() {
        whatsNewDialog.value.visible = false;
    }

    async function checkForVRCXUpdate() {
        if (noUpdater.value) {
            return false;
        }
        checkingForVRCXUpdate.value = true;
        try {
            const response = await fetch(`https://api.github.com/repos/${GITHUB_REPO}/commits?per_page=1`);
            if (!response.ok) {
                throw new Error(`GitHub API responded ${response.status}`);
            }
            const json = await response.json();
            const commit = Array.isArray(json) ? json[0] : null;
            if (!commit || !commit.sha) {
                throw new Error('Unexpected GitHub API response');
            }
            latestCommit.value = {
                sha: commit.sha,
                message: commit.commit?.message?.split('\n')[0] || '',
                date: commit.commit?.author?.date || '',
                url: commit.html_url || `https://github.com/${GITHUB_REPO}/commit/${commit.sha}`
            };
            if (pendingVRCXUpdate.value && notifiedCommitSha.value !== commit.sha) {
                notifiedCommitSha.value = commit.sha;
                toast(t('nav_menu.update_available'), {
                    description: latestCommit.value.message,
                    duration: 8000,
                    action: {
                        label: t('dialog.vrcx_updater.view'),
                        onClick: () => showVRCXUpdateDialog()
                    }
                });
            }
            return pendingVRCXUpdate.value;
        } catch (error) {
            console.error('Failed to check for updates', error);
            return false;
        } finally {
            checkingForVRCXUpdate.value = false;
        }
    }

    function showVRCXUpdateDialog() {
        updateDialogVisible.value = true;
        void checkForVRCXUpdate();
    }

    function closeUpdateDialog() {
        updateDialogVisible.value = false;
    }

    function restartVRCX(isUpgrade) {
        if (!LINUX) {
            AppApi.RestartApplication(isUpgrade);
        } else {
            window.electron.restartApp();
        }
    }

    initVRCXUpdaterSettings();

    return {
        appVersion,
        currentVersion,
        deployedCommit,
        noUpdater,
        checkingForVRCXUpdate,
        updateDialogVisible,
        latestCommit,
        pendingVRCXUpdate,
        branch,
        vrcxId,
        whatsNewDialog,

        checkForVRCXUpdate,
        showVRCXUpdateDialog,
        closeUpdateDialog,
        showWhatsNewDialog,
        closeWhatsNewDialog,
        restartVRCX
    };
});
