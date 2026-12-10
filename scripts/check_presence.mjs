import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

// Load the exact browser ES module without changing the package type of the project.
const moduleFile = new URL("../src/Lavka.Client/wwwroot/presence.js", import.meta.url);
const source = readFileSync(moduleFile).toString("base64");
const presence = await import("data:text/javascript;base64," + source);

const handlers = new Map();
const timers = new Map();
const reports = [];
const callbacks = [];
let nextTimer = 0;

function listen(name, handler) {
    handlers.set(name, handler);
}

function forget(name, handler) {
    assert.equal(handlers.get(name), handler);
    handlers.delete(name);
}

globalThis.window = {
    addEventListener: listen,
    removeEventListener: forget,
    setInterval(handler, milliseconds) {
        const id = ++nextTimer;
        timers.set(id, { handler, milliseconds });
        return id;
    },
    clearInterval(id) {
        timers.delete(id);
    },
    setTimeout: () => 1,
    clearTimeout() {},
};
globalThis.document = {
    baseURI: "http://127.0.0.1:5080/",
    visibilityState: "visible",
    addEventListener: listen,
    removeEventListener: forget,
};
globalThis.fetch = async (url, request) => {
    assert.equal(url.toString(), "http://127.0.0.1:5080/api/v1/game/presence");
    assert.equal(request.method, "POST");
    reports.push(JSON.parse(request.body));
    return { ok: true };
};

const settle = () => new Promise(resolve => setImmediate(resolve));
const tabId = "52d55ed4-66b6-40a3-a214-20ca012570fd";
presence.start({ invokeMethodAsync: async name => callbacks.push(name) }, tabId);
await settle();

assert.equal(timers.size, 1);
const [heartbeat] = timers.values();
assert.equal(heartbeat.milliseconds, 3000);
heartbeat.handler();
await settle();

document.visibilityState = "hidden";
handlers.get("visibilitychange")();
await settle();
heartbeat.handler();
await settle();

document.visibilityState = "visible";
handlers.get("visibilitychange")();
await settle();
presence.stop(tabId);
await settle();

assert.deepEqual(reports, [true, true, false, true, false].map(visible => ({ tabId, visible })));
assert.deepEqual(callbacks, ["OnVisibilityRestored", "OnVisibilityRestored"]);
assert.equal(timers.size, 0);
assert.equal(handlers.size, 0);
console.log("PASS: presence.js in Node with mocked DOM/fetch: 3 s heartbeat, hide, return, stop and cleanup.");
