import dayjs from 'dayjs';

import { isToolNavKey } from '../../shared/constants';
import { collectLayoutKeys } from './navLayoutHelpers';

export const NAV_CONFIG_KEY = 'VRCX_customNavMenuLayoutList';

export function generateNavFolderId() {
    if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
        return `nav-folder-${crypto.randomUUID()}`;
    }

    return `nav-folder-${dayjs().toISOString()}-${Math.random().toString().slice(2, 4)}`;
}

export function createNavDefinitionMap(definitions = []) {
    const map = new Map();
    definitions.forEach((definition) => {
        if (definition?.key) {
            map.set(definition.key, definition);
        }
    });
    return map;
}

export function buildNavDefinitionsForLayout(
    baseDefinitions = [],
    dashboardDefinitions = [],
    layout = [],
    hiddenKeys = []
) {
    const keysInLayout = collectLayoutKeys(layout);
    const hiddenSet = new Set(Array.isArray(hiddenKeys) ? hiddenKeys : []);
    const visibleBaseDefinitions = baseDefinitions.filter(
        (definition) => !isToolNavKey(definition.key) || keysInLayout.has(definition.key)
    );
    const visibleDashboardDefinitions = dashboardDefinitions.filter(
        (definition) => keysInLayout.has(definition.key) || hiddenSet.has(definition.key)
    );

    return [...visibleBaseDefinitions, ...visibleDashboardDefinitions];
}

/**
 * @param {any} repository
 * @param {any} fallbackLayout
 * @param {object} config
 * @param {string} config.configKey
 * @param {(key: string) => boolean} config.filterHiddenKey
 * @returns {Promise<{ layout: any; hiddenKeys: any[] }>}
 */
// Nav keys whose features no longer exist in the web build; layouts stored by
// older versions may still reference them.
const REMOVED_NAV_KEYS = new Set(['game-log', 'vrchat-config', 'tool-vrchat-config']);

function sanitizeNavLayout(layout) {
    if (!Array.isArray(layout)) {
        return layout;
    }
    return layout
        .filter((entry) => !(entry?.type === 'item' && REMOVED_NAV_KEYS.has(entry.key)))
        .map((entry) =>
            entry?.type === 'folder' && Array.isArray(entry.items)
                ? { ...entry, items: entry.items.filter((key) => !REMOVED_NAV_KEYS.has(key)) }
                : entry
        );
}

export async function loadStoredNavConfig(
    repository,
    fallbackLayout,
    { configKey = NAV_CONFIG_KEY, filterHiddenKey = (_key) => true }
) {
    let layout = fallbackLayout;
    let hiddenKeys = [];

    const storedValue = await repository.getString(configKey);
    if (!storedValue) {
        return { layout, hiddenKeys };
    }

    try {
        const parsed = JSON.parse(storedValue);
        if (Array.isArray(parsed)) {
            layout = sanitizeNavLayout(parsed);
        } else if (Array.isArray(parsed?.layout)) {
            layout = sanitizeNavLayout(parsed.layout);
            hiddenKeys = Array.isArray(parsed.hiddenKeys) ? parsed.hiddenKeys.filter(filterHiddenKey) : [];
        }
    } catch {
        // keep defaults
    }

    return { layout, hiddenKeys };
}
