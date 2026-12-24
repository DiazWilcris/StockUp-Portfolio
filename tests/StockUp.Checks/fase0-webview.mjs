
import { strict as assert } from "node:assert";
import { readFile, writeFile } from "node:fs/promises";
import { setTimeout as delay } from "node:timers/promises";

const [port, stage, evidencePath] = process.argv.slice(2);
assert.match(port ?? "", /^\d{1,5}$/);
assert.ok(["windows", "android", "reopen", "layout", "unit-write", "unit-read", "snapshot-read"].includes(stage));
const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find(target => target.type === "page" &&
    /^https:\/\/(0\.0\.0\.[01]|appassets\.androidplatform\.net)\//.test(target.url));
assert.ok(page, "No se encontró el WebView local de StockUp.");
const endpoint = new URL(page.webSocketDebuggerUrl);
assert.ok(["localhost", "127.0.0.1"].includes(endpoint.hostname) && endpoint.port === port);
const socket = new WebSocket(endpoint);
await new Promise((resolve, reject) => {
    socket.addEventListener("open", resolve, { once: true });
    socket.addEventListener("error", reject, { once: true });
});
let sequence = 0;
const waiting = new Map();
const origins = new Set();
socket.addEventListener("message", ({ data }) => {
    const message = JSON.parse(data);
    if (message.method === "Network.requestWillBeSent" && /^https?:/.test(message.params.request.url)) {
        origins.add(new URL(message.params.request.url).origin);
    }
    const pending = waiting.get(message.id);
    if (pending) {
        clearTimeout(pending.timeout);
        waiting.delete(message.id);
        if (message.error) pending.reject(new Error(message.error.message));
        else pending.resolve(message.result);
    }
});

function send(method, params = {}) {
    const id = ++sequence;
    return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => {
            waiting.delete(id);
            reject(new Error(`Tiempo agotado: ${method}`));
        }, 6000);
        waiting.set(id, { resolve, reject, timeout });
        socket.send(JSON.stringify({ id, method, params }));
    });
}

async function evaluate(expression) {
    const result = await send("Runtime.evaluate", { expression, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? result.exceptionDetails.text);
    return result.result.value;
}

async function until(expression, accept = Boolean) {
    for (let attempt = 0; attempt < 60; attempt++) {
        let value;
        try { value = await evaluate(expression); }
        catch (error) {
            if (!/context|target navigated/i.test(error.message)) throw error;
        }
        if (accept(value)) return value;
        await delay(180);
    }
    throw new Error(`No se cumplió la condición: ${expression}`);
}

const state = `(() => {
    const balance = document.querySelector('.balance strong')?.textContent ?? '';
    return {
        balance: Number.parseFloat(balance.replace(',', '.')),
        count: document.querySelectorAll('.history li').length,
        ids: [...document.querySelectorAll('.operation-id')].map(p => p.textContent.trim()),
        units: [...document.querySelectorAll('.unit-metadata')].map(p => p.textContent.trim()),
        network: document.querySelector(".diagnostics div:nth-child(2) dd")?.textContent,
        text: document.querySelector('main')?.innerText ?? '',
        width: innerWidth,
        overflow: document.documentElement.scrollWidth > document.documentElement.clientWidth
    };
})()`;

async function choose(selector, value) {
    await evaluate(`(() => {
        const field = document.querySelector(${JSON.stringify(selector)});
        field.value = ${JSON.stringify(value)};
        field.dispatchEvent(new Event('change', {bubbles:true}));
    })()`);
    await until(`document.querySelector(${JSON.stringify(selector)}).value === ${JSON.stringify(value)}`);
}

async function typeQuantity(value) {
    await evaluate(`(() => {
        const field = document.querySelector('#quantity');
        field.value = ${JSON.stringify(value)};
        field.dispatchEvent(new Event('input', {bubbles:true}));
    })()`);
    await until("!document.querySelector('.primary').disabled");
}

async function save(value, verify) {
    await typeQuantity(value);
    await evaluate("document.querySelector('.primary').click()");
    return until(state, verify);
}

async function selectRice() {
    await choose("#product", "000126");
    await until("document.querySelector('.product-detail').textContent.includes('65.00')");
}

async function checkUnitMetadata(reopened) {
    const baseline = reopened ? JSON.parse(await readFile(evidencePath, "utf8")) : null;
    const products = [
        { sku: "000126", price: "65.00", quantity: "1,25", added: 1.25, symbol: "kg", precision: 2 },
        { sku: "000125", price: "350.00", quantity: "2", added: 2, symbol: "bolsa", precision: 0 }
    ];
    const legacy = "Movimiento anterior · Versión de unidad y precisión sin registrar";

    for (const product of products) {
        await choose("#product", product.sku);
        await until(`document.querySelector('.product-detail').textContent.includes(${JSON.stringify(product.price)})`);
        const starting = await until(state, s => Number.isFinite(s?.balance));
        const expectedMetadata = `Unidad ${product.symbol} · Versión 1 · Precisión: ${product.precision} decimales`;
        let final;
        if (baseline) {
            final = starting;
            assert.equal(final.balance, baseline.results[product.sku].balance);
            assert.deepEqual(final.ids, baseline.results[product.sku].ids);
            assert.deepEqual(final.units, baseline.results[product.sku].units);
        } else {
            assert.equal(starting.units.length, starting.count);
            assert.ok(starting.units.every(label => label === legacy));
            await choose("#kind", "Entry");
            final = await save(product.quantity, s => s?.count === starting.count + 1);
            assert.equal(Math.round(final.balance * 100), Math.round((starting.balance + product.added) * 100));
            assert.deepEqual(final.ids.slice(1), starting.ids);
            assert.deepEqual(final.units.slice(1), starting.units);
        }
        assert.equal(final.units[0], expectedMetadata);
        assert.ok(final.units.slice(1).every(label => label === legacy));
        await evaluate("document.querySelector('.history li details').open = true");
        await until(state, s => s?.text.includes(expectedMetadata));
        evidence.results[product.sku] = { balance: final.balance, ids: final.ids, units: final.units };
        evidence.checked.push(`${product.sku}: versión 1, precisión ${product.precision}, historial conservado`);
    }
    const path = reopened ? evidencePath.replace(/\.json$/, "-reopen.json") : evidencePath;
    await writeFile(path, JSON.stringify(evidence, null, 2));
}

async function checkInventorySnapshot() {
    const before = JSON.parse(await readFile(evidencePath, "utf8"));
    const metadata = new Map((before.units ?? []).map(unit => [unit.id, unit]));
    for (const product of [{ sku: "000125", price: "350.00", oldPrecision: 0 }, { sku: "000126", price: "65.00", oldPrecision: 2 }]) {
        await choose("#product", product.sku);
        await until(`document.querySelector('.product-detail').textContent.includes(${JSON.stringify(product.price)})`);
        const moves = before.dataset.movements.filter(move => move.sku === product.sku);
        const actual = await until(state, value => value?.count === moves.length && Number.isFinite(value.balance));
        const actualIds = [...moves].reverse().map(move => `ID ${move.id}`);
        assert.deepEqual(actual.ids, actualIds);
        const expectedBalance = moves.filter(move => !move.held).reduce((total, move) => {
            const precision = metadata.get(move.id)?.unit_precision ?? product.oldPrecision;
            return total + (move.kind === "Entry" ? 1 : -1) * move.quantity / 10 ** precision;
        }, 0);
        assert.ok(Math.abs(actual.balance - expectedBalance) < 1e-9);
        evidence.results[product.sku] = { count: actual.count, balance: actual.balance, ids: actual.ids };
    }
    evidence.checked.push("El historial visible coincide con los identificadores y saldos del respaldo previo");
    await writeFile(evidencePath.replace(/\.json$/, "-interfaz.json"), JSON.stringify(evidence, null, 2));
}
const evidence = { stage, page: new URL(page.url).origin, checked: [], results: {} };

try {
    await send("Network.enable");
    await until("document.querySelector('h1')?.textContent === 'Inventario de prueba'");
    await selectRice();
    if (stage === "snapshot-read") {
        await checkInventorySnapshot();
    } else if (stage === "unit-write" || stage === "unit-read") {
        await checkUnitMetadata(stage === "unit-read");
    } else if (stage === "layout") {
        await send("Emulation.setDeviceMetricsOverride", { width: 360, height: 740, deviceScaleFactor: 1, mobile: false });
        const narrow = await until(state, s => s?.width === 360);
        assert.equal(narrow.overflow, false);
        assert.ok(await evaluate("document.querySelectorAll('select, input, .primary').length === 4"));
        assert.match(narrow.text, /RD\$ 65\.00 por kg/);
        await evaluate("document.querySelector('#product').focus()");
        await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
        await send("Input.dispatchKeyEvent", { type: "keyUp", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
        await until("document.activeElement.id === 'kind'");
        await send("Input.dispatchKeyEvent", { type: "keyDown", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
        await send("Input.dispatchKeyEvent", { type: "keyUp", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
        await until("document.activeElement.id === 'quantity'");
        evidence.checked.push("Ancho emulado de 360 px sin desborde y navegación por Tab a tipo y cantidad");
        evidence.results.narrow = narrow;
        await writeFile(evidencePath, JSON.stringify(evidence, null, 2));
    } else if (stage === "reopen") {
        const before = JSON.parse(await readFile(evidencePath, "utf8"));
        const after = await until(state, s => s?.count === before.results.final.count);
        assert.equal(after.balance, before.results.final.balance);
        assert.deepEqual(after.ids, before.results.final.ids);
        evidence.checked.push("Reapertura conserva saldo, historial e identificadores");
        evidence.results.reopen = after;
        await writeFile(evidencePath.replace(/\.json$/, "-reopen.json"), JSON.stringify(evidence, null, 2));
    } else {
        if (stage === "windows") {
            await send("Network.emulateNetworkConditions", {
                offline: true, latency: 0, downloadThroughput: 0, uploadThroughput: 0
            });
            await send("Page.reload", { ignoreCache: true });
            await until("document.querySelector('h1')?.textContent === 'Inventario de prueba'");
            await selectRice();
            evidence.checked.push("Recarga y recursos del WebView con red emulada sin conexión");
        }
        if (stage === "android") {
            const offline = await until(state, s => s?.network === "Sin conexión");
            assert.match(offline.text, /Sin configurar/);
            assert.equal(offline.overflow, false);
            evidence.checked.push("Inicio del prototipo en Android sin conexión y sin desborde horizontal");
        }

        const initial = await until(state, s => Number.isFinite(s?.balance));
        await choose("#kind", "Entry");
        const added = await save("10,25", s => s?.count === initial.count + 1);
        assert.equal(added.balance, initial.balance + 10.25);
        assert.match(added.text, /Pendiente · incluida en el saldo local/);
        await choose("#kind", "Exit");
        const removed = await save("3,15", s => s?.count === initial.count + 2);
        assert.equal(Math.round(removed.balance * 100), Math.round(initial.balance * 100) + 710);
        const held = await save(String((removed.balance + 1).toFixed(2)), s => s?.count === initial.count + 3);
        assert.equal(held.balance, removed.balance);
        assert.match(held.text, /Retenida para revisión/);
        assert.match(held.text, /puede diferir del físico/);
        evidence.checked.push("Entrada y salida fraccionarias, y salida retenida sin descuento");

        await typeQuantity("1,234");
        await evaluate("document.querySelector('.primary').click()");
        const invalid = await until(state, s => s?.text.includes("máximo de 2 decimales"));
        assert.equal(invalid.count, held.count);
        assert.equal(invalid.balance, held.balance);
        evidence.checked.push("Preserva el saldo ante una precisión inválida");

        await evaluate("document.querySelectorAll('.history li')[2].querySelector('summary').click()");
        await evaluate("document.querySelectorAll('.history li')[2].querySelector('.actions button').click()");
        await until(state, s => s?.text.includes("Respuesta simulada: Sin respuesta"));
        await evaluate("document.querySelectorAll('.history li')[2].querySelectorAll('.actions button')[2].click()");
        await until(state, s => s?.text.includes("Respuesta simulada: Aceptación simulada"));
        await evaluate("document.querySelectorAll('.history li')[2].querySelectorAll('.actions button')[2].click()");
        const final = await until(state, s => s?.text.includes("Respuesta simulada: Aceptación simulada"));
        assert.equal(final.count, held.count);
        assert.equal(final.balance, held.balance);
        assert.deepEqual(final.ids, held.ids);
        assert.match(final.text, /Saldo confirmado por el servidor: desconocido/);
        assert.ok([...origins].every(origin => origin === evidence.page));
        evidence.checked.push("Sin respuesta y aceptación simulada repetida conservan IDs, saldo y número de movimientos");
        evidence.results.initial = initial;
        evidence.results.final = final;
        evidence.results.origins = [...origins];
        await writeFile(evidencePath, JSON.stringify(evidence, null, 2));
    }
    console.log(evidence.checked.join("\n"));
} finally {
    if (stage === "windows") {
        await send("Network.emulateNetworkConditions", {
            offline: false, latency: 0, downloadThroughput: -1, uploadThroughput: -1
        }).catch(() => {});
    }
    if (stage === "layout") await send("Emulation.clearDeviceMetricsOverride").catch(() => {});
    socket.close();
}
