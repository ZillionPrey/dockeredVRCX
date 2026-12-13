import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';

const mocks = vi.hoisted(() => ({
    configRepository: {
        getString: vi.fn(),
        setString: vi.fn()
    },
    toast: vi.fn()
}));

vi.mock('../../services/config', () => ({
    default: mocks.configRepository
}));

vi.mock('vue-sonner', () => ({
    toast: mocks.toast
}));

vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (key) => key
    })
}));

function flushPromises() {
    return new Promise((resolve) => setTimeout(resolve, 0));
}

import { useVRCXUpdaterStore } from '../vrcxUpdater';

const GITHUB_URL = 'https://api.github.com/repos/ZillionPrey/dockeredVRCX/commits?per_page=1';

function mockGithubCommit(sha, message = 'Newest commit') {
    globalThis.fetch.mockResolvedValue({
        ok: true,
        status: 200,
        json: async () => [
            {
                sha,
                commit: { message: `${message}\nBody lines are ignored`, author: { date: '2026-01-01' } },
                html_url: `https://github.com/ZillionPrey/dockeredVRCX/commit/${sha}`
            }
        ]
    });
}

function makeStore(commit) {
    vi.stubEnv('VITE_GIT_COMMIT', commit);
    setActivePinia(createPinia());
    return useVRCXUpdaterStore();
}

describe('useVRCXUpdaterStore', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        vi.spyOn(console, 'error').mockImplementation(() => {});
        mocks.configRepository.getString.mockImplementation((key, defaultValue) => Promise.resolve(defaultValue ?? ''));
        mocks.configRepository.setString.mockResolvedValue(undefined);
        globalThis.AppApi = {
            GetVersion: vi.fn().mockResolvedValue('2026.1.0')
        };
        // Default: GitHub unreachable, so the automatic check during init fails quietly.
        globalThis.fetch = vi.fn().mockResolvedValue({ ok: false, status: 404 });
    });

    afterEach(() => {
        vi.unstubAllEnvs();
        vi.unstubAllGlobals();
        vi.restoreAllMocks();
    });

    test('noUpdater when the build has no commit stamp', async () => {
        const store = makeStore('');
        await flushPromises();

        expect(store.noUpdater).toBe(true);
        expect(await store.checkForVRCXUpdate()).toBe(false);
        expect(globalThis.fetch).not.toHaveBeenCalled();
    });

    test('detects a newer commit and notifies once', async () => {
        mockGithubCommit('deadbeefcafe1234567890abcdef1234567890');
        const store = makeStore('abc1234');
        await flushPromises();

        expect(globalThis.fetch).toHaveBeenCalledWith(GITHUB_URL);
        expect(store.latestCommit.sha).toBe('deadbeefcafe1234567890abcdef1234567890');
        expect(store.latestCommit.message).toBe('Newest commit');
        expect(store.pendingVRCXUpdate).toBe(true);
        expect(mocks.toast).toHaveBeenCalledTimes(1);
        expect(mocks.toast.mock.calls[0][0]).toBe('nav_menu.update_available');
        expect(mocks.toast.mock.calls[0][1].description).toBe('Newest commit');
    });

    test('stays quiet when the deployed commit is current', async () => {
        mockGithubCommit('deadbeefcafe1234567890abcdef1234567890');
        const store = makeStore('deadbee');
        await flushPromises();

        expect(store.pendingVRCXUpdate).toBe(false);
        expect(mocks.toast).not.toHaveBeenCalled();
    });

    test('loads the stored VRCX id', async () => {
        mocks.configRepository.getString.mockImplementation((key, defaultValue) => {
            if (key === 'VRCX_id') {
                return Promise.resolve('stored-id');
            }
            return Promise.resolve(defaultValue ?? '');
        });
        const store = makeStore('abc1234');
        await flushPromises();

        expect(store.vrcxId).toBe('stored-id');
        expect(mocks.configRepository.setString).not.toHaveBeenCalledWith('VRCX_id', expect.anything());
    });

    test('falls back to a generated UUID when crypto.randomUUID is unavailable', async () => {
        vi.stubGlobal('crypto', {
            getRandomValues: (array) => {
                for (let i = 0; i < array.length; i++) {
                    array[i] = (i * 13) & 0xff;
                }
                return array;
            }
        });
        const store = makeStore('abc1234');
        await flushPromises();

        expect(store.vrcxId).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
        expect(mocks.configRepository.setString).toHaveBeenCalledWith('VRCX_id', store.vrcxId);
    });
});
