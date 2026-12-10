/**
 * VRCX web bridge
 *
 * Replaces the Electron preload surface (window.interopApi / window.electron)
 * for browser access. Injected into index.html by the VRCX-Web host.
 *
 * - window.interopApi.callDotNetMethod(className, methodName, args) is proxied
 *   over a WebSocket to the .NET backend (same call surface as node-api-dotnet).
 * - window.electron gets best-effort browser equivalents; desktop-only features
 *   (window management, tray, VR overlay, native dialogs) become no-ops.
 */
(() => {
    'use strict';

    // Platform flags, mirroring the Electron preload / Cef injection
    window.WINDOWS = false;
    window.LINUX = true;

    // Resolve /interop against the page path so the app also works behind a
    // reverse proxy mounted under a sub-path (hash routing never changes the path).
    const basePath = location.pathname.endsWith('/')
        ? location.pathname
        : location.pathname.replace(/\/[^/]*$/, '/');
    const wsUrl =
        (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + basePath + 'interop';

    let ws = null;
    let nextId = 1;
    let reconnectDelay = 1000;
    const pending = new Map(); // id -> { resolve, reject }
    const queue = []; // calls waiting for an open connection

    function connect() {
        try {
            ws = new WebSocket(wsUrl);
        } catch (e) {
            scheduleReconnect();
            return;
        }

        ws.onopen = () => {
            reconnectDelay = 1000;
            while (queue.length > 0) {
                const call = queue.shift();
                send(call);
            }
        };

        ws.onmessage = (event) => {
            let message;
            try {
                message = JSON.parse(event.data);
            } catch (e) {
                console.error('VRCX web bridge: failed to parse message', e);
                return;
            }

            const entry = pending.get(message.id);
            if (!entry) return;
            pending.delete(message.id);

            if (message.error !== undefined && message.error !== null) {
                entry.reject(new Error(message.error));
            } else {
                entry.resolve(message.result);
            }
        };

        ws.onclose = () => {
            ws = null;
            // fail everything still waiting for a response; queued calls survive a reconnect
            for (const entry of pending.values()) {
                entry.reject(new Error('VRCX web bridge connection lost'));
            }
            pending.clear();
            scheduleReconnect();
        };

        ws.onerror = () => {
            // onclose follows; nothing to do here
        };
    }

    function scheduleReconnect() {
        setTimeout(() => {
            connect();
            reconnectDelay = Math.min(reconnectDelay * 2, 5000);
        }, reconnectDelay);
    }

    function send(call) {
        ws.send(JSON.stringify({ id: call.id, className: call.className, methodName: call.methodName, args: serializeArgs(call.args) }));
    }

    function serializeArgs(args) {
        if (!Array.isArray(args)) return [];
        return args.map(serializeValue);
    }

    function serializeValue(value) {
        if (value === null || value === undefined) return null;
        if (value instanceof Map) {
            // SQLite parameter bags arrive as Map on the Linux path
            const obj = {};
            for (const [key, item] of value) {
                obj[key] = serializeValue(item);
            }
            return obj;
        }
        if (Array.isArray(value)) return value.map(serializeValue);
        if (value instanceof Date) return value.toISOString();
        if (typeof value === 'object') return value; // plain objects pass through JSON
        return value;
    }

    window.interopApi = {
        callDotNetMethod(className, methodName, args) {
            return new Promise((resolve, reject) => {
                const call = { id: nextId++, className, methodName, args };
                pending.set(call.id, { resolve, reject });
                if (ws && ws.readyState === WebSocket.OPEN) {
                    send(call);
                } else {
                    queue.push(call);
                }
            });
        }
    };

    connect();

    // ------------------------------------------------------------------
    // window.electron shims (see src-electron/preload.js for the real API)
    // ------------------------------------------------------------------
    const neverFires = () => () => {};

    async function requestNotificationPermission() {
        try {
            if ('Notification' in window && Notification.permission === 'default') {
                await Notification.requestPermission();
            }
        } catch (e) {
            // ignored
        }
    }

    window.electron = {
        getArch: async () => 'x64',
        getClipboardText: async () => {
            try {
                return await navigator.clipboard.readText();
            } catch (e) {
                return '';
            }
        },
        getNoUpdater: async () => true,
        setTrayIconNotification: async () => {},
        flashWindow: async () => {},
        setThemeSource: async () => {},
        onSystemThemeChanged: (callback) => {
            if (!window.matchMedia) return () => {};
            const mediaQuery = window.matchMedia('(prefers-color-scheme: dark)');
            const handler = (event) => callback(null, event.matches);
            mediaQuery.addEventListener('change', handler);
            return () => mediaQuery.removeEventListener('change', handler);
        },
        // native file/folder pickers do not exist in the browser; callers treat '' as cancel
        openFileDialog: async () => '',
        openDirectoryDialog: async () => '',
        onWindowPositionChanged: neverFires,
        onWindowSizeChanged: neverFires,
        onWindowStateChange: neverFires,
        desktopNotification: async (title, body, icon) => {
            try {
                if (!('Notification' in window)) return;
                await requestNotificationPermission();
                if (Notification.permission !== 'granted') return;
                new Notification(title, { body: body || '', icon: icon || undefined });
            } catch (e) {
                console.error('VRCX web bridge: desktop notification failed', e);
            }
        },
        restartApp: () => {
            location.reload();
        },
        getOverlayWindow: async () => null,
        updateVr: async () => {},
        ipcRenderer: {
            // 'launch-command' is only emitted by the desktop shell; never fires in web mode
            on: () => undefined
        }
    };
})();
