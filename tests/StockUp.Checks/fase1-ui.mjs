
import { strict as assert } from "node:assert";
import { writeFile } from "node:fs/promises";
import { setTimeout as delay } from "node:timers/promises";

const [port, dest] = process.argv.slice(2);
assert.match(port ?? "", /^\d{1,5}$/);
const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const target = pages.find(page => page.type === "page" && /^https:\/\/0\.0\.0\.[01]\//.test(page.url));
assert.ok(target);
const socketUrl = new URL(target.webSocketDebuggerUrl);
assert.equal(socketUrl.hostname, "127.0.0.1");
assert.equal(socketUrl.port, port);
const socket = new WebSocket(socketUrl);
await new Promise((resolve, reject) => {
    socket.addEventListener("open", resolve, { once: true });
    socket.addEventListener("error", reject, { once: true });
});
let nextId = 0;
const pending = new Map();
socket.addEventListener("message", ({ data }) => {
    const { id, error, result } = JSON.parse(data);
    const job = pending.get(id);
    if (!job) return;
    pending.delete(id);
    clearTimeout(job.timeout);
    if (error) job.reject(new Error(error.message));
    else job.resolve(result);
});
function command(method, params = {}) {
    const id = ++nextId;
    return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => { pending.delete(id); reject(new Error(method)); }, 6000);
        pending.set(id, { resolve, reject, timeout });
        socket.send(JSON.stringify({ id, method, params }));
    });
}
async function evaluate(expression) {
    const result = await command("Runtime.evaluate", { expression, returnByValue: true });
    if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? expression);
    return result.result.value;
}
async function waitFor(expression, attempts = 65) {
    for (let i = 0; i < attempts; i++) {
        if (await evaluate(expression)) return;
        await delay(180);
    }
    throw new Error(`No apareció el estado: ${expression}`);
}
async function click(selector, label) {
    const result = await evaluate(`(() => {
        const element = [...document.querySelectorAll(${JSON.stringify(selector)})]
            .find(e => ${label === undefined ? 'true' : `e.textContent.trim().includes(${JSON.stringify(label)})`});
        if (!element || element.disabled) return false;
        element.click();return true;
    })()`);
    assert.ok(result, label ?? selector);
}
async function input(selector, value, event = "input") {
    await evaluate(`(() => {
        const control = document.querySelector(${JSON.stringify(selector)});
        control.value = ${JSON.stringify(value)};
        control.dispatchEvent(new Event(${JSON.stringify(event)}, { bubbles: true }));
    })()`);
}
async function screenshot(name) {
    await delay(180);
    const { data } = await command("Page.captureScreenshot", { format: "jpeg", quality: 80 });
    await writeFile(`${dest}/${name}.jpg`, Buffer.from(data, "base64"));
}
async function heading(name) {
    await waitFor(`document.querySelector("h1")?.textContent.trim() === ${JSON.stringify(name)}`);
}
const results = [];
try {
    await waitFor("Boolean(document.querySelector('.nav-item') && document.querySelector('link[href=\x22panel-a.css\x22]'))", 180);
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".dashboard-filters button", "Todos");
    await input(".dashboard-search input[type=search]", "");
    await waitFor("document.querySelectorAll('.overview-table tbody tr').length >= 4");
    assert.ok(await evaluate("document.querySelectorAll('.activity-list li').length > 0"));
    await command("Emulation.setDeviceMetricsOverride", { width: 1344, height: 756, deviceScaleFactor: 1, mobile: false });
    assert.ok(await evaluate("Boolean(document.querySelector('.warehouse-rack'))"));
    assert.ok(await evaluate("document.querySelector('.dashboard-stock').getBoundingClientRect().top === document.querySelector('.dashboard-aside').getBoundingClientRect().top"));
    assert.ok(await evaluate("document.querySelector('.dashboard-stock').getBoundingClientRect().width > 900"));
    assert.ok(await evaluate("Boolean(document.querySelector('.appearance-night'))"));
    assert.equal(await evaluate("document.querySelector('.theme-toggle').getAttribute('aria-pressed')"), "true");
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.overview-alert-button')).color"), "rgb(213, 233, 168)");
    await screenshot("windows-resumen");
    await click(".workspace-menu-trigger");
    await waitFor("document.querySelector('#stockup-menu').open");
    await click(".theme-toggle");
    await waitFor("!document.querySelector('.appearance-night')");
    assert.equal(await evaluate("document.querySelector('.theme-toggle').getAttribute('aria-pressed')"), "false");
    await click(".menu-close");
    await waitFor("!document.querySelector('#stockup-menu').open");
    await screenshot("windows-tema-claro");
    await click(".workspace-menu-trigger");
    await waitFor("document.querySelector('#stockup-menu').open");
    await click(".theme-toggle");
    await waitFor("Boolean(document.querySelector('.appearance-night'))");
    await click(".menu-close");
    await waitFor("!document.querySelector('#stockup-menu').open");
    results.push("Cambio entre tema oscuro y claro desde el panel");
    await input(".dashboard-search input[type=search]", "000126");
    await waitFor("document.querySelectorAll('.overview-table tbody tr').length === 1");
    await click(".overview-product", "Arroz a granel");
    await waitFor("document.querySelector('#overview-product-name')?.textContent.includes('Arroz a granel')");
    await waitFor("document.activeElement?.id === 'overview-product-name'");
    await click(".overview-detail button", "Cerrar ficha");
    await waitFor("document.activeElement?.id === 'dashboard-stock-title'");
    assert.equal(await evaluate("document.querySelector('.dashboard-search input').value"), "000126");
    await click("button", "Ver catálogo");
    await heading("Productos");
    assert.equal(await evaluate("document.querySelector('.search input').value"), "000126");
    await click("button", "Limpiar filtros");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await input(".dashboard-search input[type=search]", "");
    results.push("Resumen de dos columnas, búsqueda por SKU, apertura de producto y retorno con búsqueda conservada");
    await click(".dashboard-filters button", "Agotados");
    await waitFor("document.querySelectorAll('.overview-table tbody tr').length === 1");
    assert.equal(await evaluate("document.querySelector('.dashboard-filters button[aria-pressed=true]').textContent.trim()"), "Agotados (1)");
    assert.match(await evaluate("document.querySelector('.overview-table tbody tr').textContent"), /Cable USB/);
    await click("button", "Ver catálogo");
    await heading("Productos");
    assert.equal(await evaluate("document.querySelector('select[aria-label=\"Estado de existencias\"]').value"), "Empty");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".overview-alert-button", "Ver alertas");
    await waitFor("document.querySelectorAll('.overview-table tbody tr').length === 2");
    await click(".overview-product", "Cable USB");
    await waitFor("document.querySelector('#overview-product-name')?.textContent.includes('Cable USB')");
    await screenshot("windows-ficha-panel");
    await click(".overview-detail button", "Cerrar ficha");
    await waitFor("!document.querySelector('#overview-detail')");
    results.push("Los filtros conservan el estado al abrir el catálogo y las alertas abren el producto correspondiente");
    await click(".nav-item", "Productos");
    await heading("Productos");
    await click(".new-button", "Nuevo producto");
    await heading("Nuevo producto");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".dashboard-filters button", "Stock bajo");
    await click("button", "Ver catálogo");
    await heading("Productos");
    assert.equal(await evaluate("document.querySelector('select[aria-label=\"Estado de existencias\"]').value"), "Low");
    results.push("Alta de producto desde el catálogo y filtro de stock bajo desde el panel");
    await click("button", "Limpiar filtros");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".dashboard-filters button", "Todos");
    await click(".nav-item", "Productos");
    await heading("Productos");
    await input("input[type=search]", "000126");
    await waitFor("document.querySelectorAll('.catalog-item').length === 1");
    assert.match(await evaluate("document.querySelector('.catalog-item').textContent"), /Arroz a granel/);
    await click(".catalog-item");
    await heading("Detalle del producto");
    await click("button", "Ver historial");
    await heading("Historial");
    assert.equal(await evaluate("document.querySelector('.history-filters select').value"), "000126");
    assert.ok(await evaluate("document.querySelectorAll('.record').length > 0"));
    results.push("Búsqueda por SKU, detalle e historial del producto");
    await click(".nav-item", "Productos");
    await heading("Productos");
    assert.equal(await evaluate("document.querySelector('input[type=search]').value"), "000126");
    await click("button", "Limpiar filtros");
    await waitFor("document.querySelectorAll('.catalog-item').length >= 4");
    await screenshot("windows-productos");
    await click(".nav-item", "Movimientos");
    await heading("Registrar entrada");
    await input("#quantity", "0");
    await waitFor("!document.querySelector('.save').disabled");
    await click(".save");
    await waitFor("document.querySelector('[role=alert]')?.textContent.includes('Indica una cantidad')");
    results.push("El formulario rechaza cero sin guardar un movimiento");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".summary-link", "Movimientos locales");
    await heading("Sincronización");
    assert.match(await evaluate("document.querySelector('main').innerText"), /Sin configurar/);
    await click("button", "Ver pendientes");
    await heading("Historial");
    assert.equal(await evaluate("document.querySelector('select[aria-label=\x22Estado del movimiento\x22]').value"), "pending");
    results.push("Accesos del resumen y filtro de pendientes sin servidor");
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    await click(".overview-product", "Café molido");
    await waitFor("document.querySelector('#overview-product-name')?.textContent.includes('Café molido')");
    await click(".overview-detail-actions button", "Salida");
    await heading("Registrar salida");
    assert.equal(await evaluate("document.querySelector('#product').value"), "000125");
    await waitFor("document.querySelector('.exit-balances dd')?.textContent.includes('bolsas')");
    const startBalance = await evaluate("parseInt(document.querySelector('.exit-balances dd').textContent, 10)");
    assert.ok(startBalance >= 1);
    assert.ok(await evaluate("document.querySelector('.exit-balances').getBoundingClientRect().top < document.querySelector('#quantity').getBoundingClientRect().top"));
    await command("Network.enable");
    await command("Network.emulateNetworkConditions", { offline: true, latency: 0, downloadThroughput: 0, uploadThroughput: 0 });
    await waitFor("navigator.onLine === false");
    await input("#quantity", "1");
    const expectedBalance = startBalance - 1;
    await waitFor(`document.querySelector('.exit-review strong')?.textContent.trim() === '${expectedBalance} ${expectedBalance === 1 ? "bolsa" : "bolsas"}'`);
    await screenshot("windows-registrar-salida");
    await click(".save", "Registrar salida");
    await waitFor("document.querySelector('#exit-receipt-result')?.textContent.includes('Pendiente de sincronizar')");
    assert.equal(await evaluate("document.querySelector('.exit-receipt p strong').textContent.trim()"), "1 bolsa");
    await waitFor("document.activeElement?.classList.contains('exit-receipt')");
    assert.equal(await evaluate("parseInt(document.querySelector('.exit-balances dd').textContent, 10)"), startBalance - 1);
    assert.equal(await evaluate("navigator.onLine"), false);
    await screenshot("windows-salida-pendiente");
    results.push("Una salida sin red en el WebView actualiza el saldo local y anuncia que queda pendiente de sincronizar");
    await command("Emulation.setDeviceMetricsOverride", { width: 393, height: 820, deviceScaleFactor: 1, mobile: false });
    await input("#quantity", `${startBalance + 1}`);
    await waitFor("document.querySelector('.exit-review')?.textContent.includes('Saldo local insuficiente')");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
    await click(".movement-submit .secondary", "Corregir cantidad");
    await waitFor("document.activeElement?.id === 'quantity'");
    await screenshot("movil-salida-insuficiente");
    await click(".save", "Guardar para revisión");
    await waitFor("document.querySelector('#exit-receipt-result')?.textContent.includes('Retenida para revisión')");
    assert.equal(await evaluate("parseInt(document.querySelector('.exit-balances dd').textContent, 10)"), startBalance - 1);
    await click(".exit-receipt button", "Ver en historial");
    await heading("Historial");
    assert.equal(await evaluate("document.querySelector('.history-filters select').value"), "000125");
    assert.equal(await evaluate("document.querySelector('select[aria-label=\x22Estado del movimiento\x22]').value"), "held");
    assert.match(await evaluate("document.querySelector('.record .state-pill').textContent"), /Retenido/);
    results.push("Una salida con saldo insuficiente puede corregirse o guardarse para revisión y conserva el saldo");
    await command("Network.emulateNetworkConditions", { offline: false, latency: 0, downloadThroughput: -1, uploadThroughput: -1 });
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
    assert.ok(await evaluate("document.querySelector('.dashboard-activity').getBoundingClientRect().top > document.querySelector('.dashboard-stock').getBoundingClientRect().top"));
    await screenshot("movil-resumen");
    await click(".overview-product-card", "Café molido");
    await waitFor("Boolean(document.querySelector('#overview-detail'))");
    assert.equal(await evaluate("document.querySelector('.dashboard-stock').getClientRects().length"), 0);
    await screenshot("movil-ficha-panel");
    await click(".overview-detail button", "Cerrar ficha");
    await waitFor("Boolean(document.querySelector('.dashboard-stock').getClientRects().length)");
    await click(".nav-item", "Productos");
    await heading("Productos");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
    await screenshot("movil-productos");
    await command("Emulation.setDeviceMetricsOverride", { width: 320, height: 720, deviceScaleFactor: 1, mobile: false });
    await click(".nav-item", "Inicio");
    await heading("Panel de inventario");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
    assert.ok(await evaluate("document.querySelector('.overview-product-card').getBoundingClientRect().height >= 48"));
    await click(".overview-product-card", "Café molido");
    await waitFor("Boolean(document.querySelector('#overview-detail'))");
    await click(".overview-detail-actions button", "Salida");
    await heading("Registrar salida");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
    results.push("Inicio y Registrar salida sin desborde a 393 y 320 px");
    await writeFile(`${dest}/interacciones.json`, JSON.stringify(results, null, 2));
    console.log(results.join("\n"));
} finally {
    await command("Network.emulateNetworkConditions", { offline: false, latency: 0, downloadThroughput: -1, uploadThroughput: -1 }).catch(() => {});
    await command("Emulation.clearDeviceMetricsOverride").catch(() => {});
    socket.close();
}
