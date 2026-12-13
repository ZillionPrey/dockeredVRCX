/**
 * Self-heal stale open tabs.
 *
 * The served index.html references the entry bundle by content-hashed name
 * (assets/index-<hash>.js). Comparing that name against a freshly fetched
 * copy of the shell detects a deployment; open tabs reload themselves.
 * Without this, long-lived tabs (especially on mobile browsers, where the
 * pull-to-refresh gesture never fires on a fixed-viewport SPA) keep running
 * the bundle they booted with until the user happens to force a reload.
 *
 * No-op in dev mode, where no hashed entry bundle exists.
 */

const ENTRY_PATTERN = /assets\/(index-[\w-]+\.js)/;
const CHECK_INTERVAL_MS = 5 * 60 * 1000;

function currentEntryName() {
    const script = document.querySelector('script[type="module"][src*="assets/index-"]');
    const match = script?.getAttribute('src')?.match(ENTRY_PATTERN);
    return match ? match[1] : null;
}

let checking = false;

async function checkForNewVersion() {
    const current = currentEntryName();
    if (!current || checking) return;
    checking = true;
    try {
        const response = await fetch('./', { cache: 'no-store' });
        if (!response.ok) return;
        const match = (await response.text()).match(ENTRY_PATTERN);
        if (match && match[1] !== current) {
            location.reload();
        }
    } catch {
        // Offline or a bridge hiccup; the next tick tries again.
    } finally {
        checking = false;
    }
}

document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible') {
        checkForNewVersion();
    }
});

setInterval(checkForNewVersion, CHECK_INTERVAL_MS);
