const sessions = new Map();

export function start(dotNet, tabId) {
    stop(tabId);
    const url = new URL("api/v1/game/presence", document.baseURI);
    let visible = false;
    let active = true;
    let request = Promise.resolve();
    let lastReport = null;

    function send(present) {
        const controller = new AbortController();
        const timeout = window.setTimeout(() => controller.abort(), 2500);
        return fetch(url, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ tabId, visible: present }),
            keepalive: true,
            signal: controller.signal,
        }).then(response => response.ok, () => false)
          .finally(() => window.clearTimeout(timeout));
    }

    function report(present, notify) {
        // Serialize reports from this page so a late heartbeat does not undo release.
        request = request.then(async () => {
            if (present && (!active || !visible)) return;
            const success = await send(present);
            if (active && present && visible && (notify || success !== lastReport)) {
                lastReport = success;
                void dotNet.invokeMethodAsync("OnVisibilityRestored").catch(() => {});
            }
        });
    }

    function update() {
        const next = document.visibilityState === "visible";
        if (next === visible) return;
        visible = next;
        report(visible, visible);
    }

    function leaving() {
        visible = false;
        // Issue release now. The browser may discard queued work after pagehide.
        void send(false);
    }

    const timer = window.setInterval(() => {
        if (document.visibilityState === "visible") report(true, false);
    }, 3000);

    document.addEventListener("visibilitychange", update);
    window.addEventListener("pagehide", leaving);
    window.addEventListener("pageshow", update);
    sessions.set(tabId, () => {
        active = false;
        window.clearInterval(timer);
        document.removeEventListener("visibilitychange", update);
        window.removeEventListener("pagehide", leaving);
        window.removeEventListener("pageshow", update);
        leaving();
    });
    update();
}

export function stop(tabId) {
    const cleanup = sessions.get(tabId);
    if (cleanup) {
        cleanup();
        sessions.delete(tabId);
    }
}
