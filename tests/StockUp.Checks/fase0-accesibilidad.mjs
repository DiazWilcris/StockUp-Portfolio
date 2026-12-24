
import { strict as assert } from "node:assert";
import { writeFile } from "node:fs/promises";

const [port, output] = process.argv.slice(2);
assert.match(port ?? "", /^\d{1,5}$/);
const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find(item => /^https:\/\/(0\.0\.0\.[01]|appassets\.androidplatform\.net)\//.test(item.url));
assert.ok(page, "Falta el WebView local de StockUp.");
const url = new URL(page.webSocketDebuggerUrl);
assert.ok(["localhost", "127.0.0.1"].includes(url.hostname) && url.port === port);
const socket = new WebSocket(url);
await new Promise((resolve, reject) => {
    socket.addEventListener("open", resolve, { once: true });
    socket.addEventListener("error", reject, { once: true });
});
let next = 0;
const pending = new Map();
socket.addEventListener("message", ({ data }) => {
    const { id, result, error } = JSON.parse(data);
    const request = pending.get(id);
    if (!request) return;
    pending.delete(id);
    clearTimeout(request.timeout);
    if (error) request.reject(new Error(error.message));
    else request.resolve(result);
});
function send(method, params = {}) {
    const id = ++next;
    return new Promise((resolve, reject) => {
        const timeout = setTimeout(() => { pending.delete(id); reject(new Error(method)); }, 8000);
        pending.set(id, { timeout, resolve, reject });
        socket.send(JSON.stringify({ id, method, params }));
    });
}
const normalize = node => ({
    role: node.role?.value,
    name: node.name?.value,
    description: node.description?.value,
    properties: Object.fromEntries((node.properties ?? []).map(property => [property.name, property.value?.value]))
});
try {
    const tree = (await send("Accessibility.getFullAXTree")).nodes.filter(node => !node.ignored).map(normalize);
    const relevant = tree.filter(node => ["heading", "combobox", "textbox", "button", "alert", "status", "region"].includes(node.role));
    for (const [role, name] of [
        ["combobox", /^Producto de prueba/], ["combobox", /^Tipo de movimiento/], ["textbox", /^Cantidad/], ["button", /^Guardar/]
    ]) {
        assert.ok(relevant.some(node => node.role === role && name.test(node.name ?? "")), `Control sin nombre: ${name}`);
    }
    const input = relevant.find(node => node.role === "textbox" && /^Cantidad/.test(node.name ?? ""));
    assert.ok(input.description, "Falta la ayuda de cantidad en el árbol accesible.");
    const { result: { value: dom } } = await send("Runtime.evaluate", {
        returnByValue: true,
        expression: `(() => {
            return {
                focused: document.activeElement?.textContent?.trim() || document.activeElement?.id,
                alerts: [...document.querySelectorAll('[role=alert]:not(#blazor-error-ui)')].map(el => el.innerText),
                status: [...document.querySelectorAll('[role=status]')].map(el => el.innerText),
                heading: document.querySelector('h1')?.innerText,
                contrastSamples: ['.notice.error', '.notice.warning', '.status.warning', '.primary', '#quantity-help']
                    .flatMap(selector => {
                        const el = document.querySelector(selector);
                        if (!el) return [];
                        let bg = el;
                        while (bg && ['rgba(0, 0, 0, 0)', 'transparent'].includes(getComputedStyle(bg).backgroundColor)) {
                            bg = bg.parentElement;
                        }
                        const cs = getComputedStyle(el);
                        return [{ selector, foreground: cs.color, background: bg ? getComputedStyle(bg).backgroundColor : 'rgb(255, 255, 255)', opacity: cs.opacity }];
                    })
            };
        })()`
    });
    assert.equal(dom.heading, "Inventario de prueba");
    const luminance = raw => {
        const rgb = raw.match(/[\d.]+/g)?.slice(0, 3).map(Number);
        assert.ok(rgb?.length === 3, raw);
        const linear = rgb.map(value => {
            const channel = value / 255;
            return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
        });
        return linear[0] * 0.2126 + linear[1] * 0.7152 + linear[2] * 0.0722;
    };
    for (const sample of dom.contrastSamples) {
        if (sample.opacity !== "1") continue;
        const values = [luminance(sample.foreground), luminance(sample.background)].sort((a, b) => b - a);
        sample.ratio = Number(((values[0] + 0.05) / (values[1] + 0.05)).toFixed(2));
    }
    await writeFile(output, JSON.stringify({ relevant, ...dom }, null, 2));
    console.log(JSON.stringify({
        quantity: input.name, help: input.description, alerts: dom.alerts,
        status: dom.status.filter(Boolean), contrast: dom.contrastSamples
    }, null, 2));
} finally {
    socket.close();
}
