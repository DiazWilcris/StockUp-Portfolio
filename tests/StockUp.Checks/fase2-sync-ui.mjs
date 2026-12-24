import { strict as assert } from "node:assert";
import { spawn } from "node:child_process";
import { createHash, randomUUID } from "node:crypto";
import { once } from "node:events";
import { copyFile, mkdir, readFile, unlink, writeFile } from "node:fs/promises";
import { createServer as createHttpServer } from "node:http";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { DatabaseSync } from "node:sqlite";
import { fileURLToPath } from "node:url";
import { setTimeout as delay } from "node:timers/promises";

const args = process.argv.slice(2);
const cancelOnly = args[0] === "--cancel";
const adjustmentsOnly = args[0] === "--adjustments";
const adjustmentActionsOnly = args[0] === "--adjustment-actions";
const auditOnly = args[0] === "--audit";
const permissionsOnly = args[0] === "--permissions";
const usersOnly = args[0] === "--users";
const reactivateOnly = args[0] === "--reactivate";
const sessionOnly = args[0] === "--session";
const demoSessionOnly = args[0] === "--demo-session";
const inventoryRolesOnly = args[0] === "--inventory-roles";
const initialImportOnly = args[0] === "--initial-import";
const catalogFiltersOnly = args[0] === "--catalog-filters";
const stockAlertsOnly = args[0] === "--stock-alerts";
const overviewTotalsOnly = args[0] === "--overview-totals";
const syncPairOnly = args[0] === "--sync-pair";
const integralPairOnly = args[0] === "--integral-pair";
const offlineReopenOnly = args[0] === "--offline-reopen-pair";
const deviceLossOnly = args[0] === "--device-loss-pair";
const onlineExitsOnly = args[0] === "--online-exits";
const onlineExitsWindowsOnly = args[0] === "--online-exits-windows";
const confirmedStockOnly = args[0] === "--confirmed-stock";
const confirmedStockWindowsOnly = args[0] === "--confirmed-stock-windows";
const catalogSyncOnly = args[0] === "--catalog-sync";
const catalogSyncWindowsOnly = args[0] === "--catalog-sync-windows";
const catalogEditsOnly = args[0] === "--catalog-edits";
const catalogEditsWindowsOnly = args[0] === "--catalog-edits-windows";
const catalogReviewOnly = args[0] === "--catalog-review-pair";
const pilotPairOnly = args[0] === "--pilot-pair";
const pilotCatalogOnly = args[0] === "--pilot-catalog-pair";
const interfacePairOnly = args[0] === "--interface-pair";
const compactScreensOnly = args[0] === "--compact-screens-pair";
const wifiIconOnly = args[0] === "--wifi-icon-pair";
const workspaceReviewOnly = args[0] === "--workspace-review-pair";
const portfolioOnly = args[0] === "--portfolio";
const [appPath, checksPath, screenshotPath, reviewScreenshot, approvalScreenshot, rejectionScreenshot] =
    (cancelOnly || adjustmentsOnly || adjustmentActionsOnly || auditOnly || permissionsOnly || usersOnly || reactivateOnly || sessionOnly || demoSessionOnly ||
        inventoryRolesOnly || initialImportOnly || catalogFiltersOnly || stockAlertsOnly || overviewTotalsOnly ||
        syncPairOnly || integralPairOnly || offlineReopenOnly || deviceLossOnly || onlineExitsOnly || onlineExitsWindowsOnly ||
        confirmedStockOnly || confirmedStockWindowsOnly || catalogSyncOnly || catalogSyncWindowsOnly ||
        catalogEditsOnly || catalogEditsWindowsOnly || catalogReviewOnly || pilotPairOnly || pilotCatalogOnly ||
        interfacePairOnly || compactScreensOnly || wifiIconOnly || workspaceReviewOnly || portfolioOnly ? args.slice(1) : args)
        .map(path => path === "-" ? undefined : resolve(path));
assert.ok(appPath && checksPath, "Indica las rutas del ejecutable de Windows y de StockUp.Checks.dll.");
const session = randomUUID().replaceAll("-", "");
const folder = join(tmpdir(), "StockUp-SyncLab-" + session);
const children = new Set();
let socket;
let api;
let desktop;

function start(file, args, options = {}) {
    const child = spawn(file, args, { windowsHide: true, ...options });
    children.add(child);
    child.once("exit", () => children.delete(child));
    return child;
}

async function stop(child) {
    if (!children.has(child)) return;
    const exited = once(child, "exit");
    child.kill();
    await exited;
}

async function startApi(paired = false, sessionId = session) {
    api = start("dotnet", [checksPath, paired ? "--serve-sync-pair" : "--serve-sync-desktop", sessionId]);
    const ready = new Promise((resolve, reject) => {
        api.stdout.on("data", chunk => {
            if (String(chunk).includes("API local lista")) resolve();
        });
        api.stderr.on("data", chunk => process.stderr.write(chunk));
        api.once("error", reject);
        api.once("exit", code => reject(new Error(`La API terminó con código ${code}`)));
    });
    await Promise.race([ready, delay(12000, undefined, { ref: false }).then(() => { throw new Error("API sin respuesta"); })]);
}

async function waitFor(check, label) {
    for (let attempt = 0; attempt < 95; attempt++) {
        if (await check()) return;
        await delay(170);
    }
    throw new Error(`No se observó: ${label}`);
}

async function openDesktop(profile = "Reviewer", sessionId = session, useDemoSignIn = false) {
    const probe = createServer();
    probe.listen(0, "127.0.0.1");
    await once(probe, "listening");
    const port = probe.address().port;
    await new Promise(resolve => probe.close(resolve));
    desktop = start(appPath, [], {
        cwd: dirname(appPath),
        env: { ...process.env, STOCKUP_SYNC_LAB: sessionId,
            STOCKUP_DEMO_AUTOMATIC_SIGN_IN: useDemoSignIn ? "1" : "0",
            WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: `--remote-debugging-port=${port} --remote-debugging-address=127.0.0.1` }
    });
    const view = await connectWebView(port, "WebView2 de StockUp");
    socket = view.socket;
    if (profile) await signInDesktop(view, profile, true);
    return view;
}

async function connectWebView(port, label) {
    let page;
    await waitFor(async () => {
        try {
            const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
            page = pages.find(page => page.type === "page" && /^https:\/\/0\.0\.0\.[01]\//.test(page.url));
            return Boolean(page);
        } catch { return false; }
    }, label);
    const target = new URL(page.webSocketDebuggerUrl);
    assert.equal(target.host, `127.0.0.1:${port}`);
    const webview = new WebSocket(target);
    await new Promise((resolve, reject) => {
        webview.addEventListener("open", resolve, { once: true });
        webview.addEventListener("error", reject, { once: true });
    });
    let id = 0;
    const pending = new Map();
    webview.addEventListener("message", ({ data }) => {
        const response = JSON.parse(data);
        const request = pending.get(response.id);
        if (!request) return;
        pending.delete(response.id);
        clearTimeout(request.timeout);
        if (response.error) request.reject(new Error(response.error.message));
        else request.resolve(response.result);
    });
    function command(method, params = {}) {
        return new Promise((resolve, reject) => {
            const requestId = ++id;
            const timeout = setTimeout(() => { pending.delete(requestId); reject(new Error(method)); }, 6000);
            pending.set(requestId, { resolve, reject, timeout });
            webview.send(JSON.stringify({ id: requestId, method, params }));
        });
    }
    async function evaluate(expression) {
        const result = await command("Runtime.evaluate", { expression, returnByValue: true });
        if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description ?? expression);
        return result.result.value;
    }
    const view = { command, evaluate, socket: webview };
    await waitFor(() => evaluate("Boolean(document.querySelector('#session-login, .summary-link[aria-label*=sincronización]'))"),
        "inicio de sesión o inventario restaurado");
    return view;
}

async function click(view, selector, label) {
    await waitFor(() => view.evaluate(`(() => {
        const matches = [...document.querySelectorAll(${JSON.stringify(selector)})].filter(item =>
            item.textContent.includes(${JSON.stringify(label ?? "")}) ||
            item.getAttribute("aria-label")?.includes(${JSON.stringify(label ?? "")}));
        const element = matches.find(item => item.getClientRects().length > 0);
        if (!element && matches.some(item => item.closest('#stockup-menu:not([open])'))) {
            document.querySelector('.workspace-menu-trigger')?.click();
            return false;
        }
        if (!element || element.matches(":disabled")) return false;
        element.click();
        return true;
    })()`), label ?? selector);
}

async function counts(view, numbers) {
    try {
        await waitFor(() => view.evaluate(
            `[...document.querySelectorAll('[data-sync-count]')].map(e => Number(e.textContent)).join(',') === "${numbers}"`), numbers);
    } catch (error) {
        throw new Error(await view.evaluate("document.querySelector('.sync-overview')?.innerText || document.body.innerText"), { cause: error });
    }
}

async function setControl(view, selector, value, event = "input") {
    await waitFor(() => view.evaluate(`Boolean(document.querySelector(${JSON.stringify(selector)}))`), selector);
    await view.evaluate(`(() => {
        const control = document.querySelector(${JSON.stringify(selector)});
        control.value = ${JSON.stringify(value)};
        control.dispatchEvent(new Event(${JSON.stringify(event)}, { bubbles: true }));
    })()`);
}

async function openUserAccountDetails(view) {
    await waitFor(() => view.evaluate("Boolean(document.querySelector('.users-account-details'))"), "datos de la cuenta");
    if (!await view.evaluate("document.querySelector('.users-account-details').open")) {
        await click(view, ".users-account-details>summary");
        await waitFor(() => view.evaluate("document.querySelector('.users-account-details').open"), "datos de la cuenta abiertos");
    }
}

async function withApiUnavailable(action) {
    const endpointFile = join(folder, "puerto.txt");
    const endpoint = await readFile(endpointFile, "utf8");
    await unlink(endpointFile);
    try { await action(); }
    finally { await writeFile(endpointFile, endpoint); }
}

async function capture(view, destination, width = 1360, height = 1000) {
    await view.command("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
    const screenshot = await view.command("Page.captureScreenshot", { format: "png" });
    await writeFile(destination, Buffer.from(screenshot.data, "base64"));
}

async function reviewStatus(view, text, selector = "[role=status]") {
    await waitFor(() => view.evaluate(
        `document.querySelector(${JSON.stringify(".review-panel " + selector)})?.textContent.includes(${JSON.stringify(text)})`), text);
}

async function readLabProfile(profile) {
    if (typeof profile !== "string") return profile;
    const credentials = JSON.parse(await readFile(join(folder, "identidades.json"), "utf8"));
    const credential = credentials[profile];
    assert.match(credential, /^[a-fA-F0-9]{64}$/);
    const logins = { Reviewer: "revisor-lab", Approver: "aprobador-lab", Observer: "consulta-lab", Administrator: "administrador-lab" };
    return { login: logins[profile], credential };
}

async function submitSignIn(view, profile) {
    const account = await readLabProfile(profile);
    await setControl(view, "#session-login", account.login);
    await setControl(view, "#session-credential", account.credential);
    await click(view, ".session-form button", "Entrar");
}

async function signInDesktop(view, profile, replaceRestoredSession = false) {
    if (replaceRestoredSession && await view.evaluate("Boolean(document.querySelector('.session-exit'))"))
        await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"),
        "formulario de acceso disponible");
    await submitSignIn(view, profile);
    try {
        await waitFor(() => view.evaluate("Boolean(document.querySelector('.summary-link[aria-label*=sincronización]'))"), "panel de inventario");
    } catch (error) {
        const message = await view.evaluate("document.querySelector('.session-card [role=alert]')?.textContent");
        if (message) throw new Error(message, { cause: error });
        throw error;
    }
}

async function labHttp(path, command, accessToken, includeLab = true) {
    const port = await readFile(join(folder, "puerto.txt"), "utf8");
    assert.match(port, /^\d+$/);
    const headers = { "Content-Type": "application/json" };
    if (includeLab) headers["X-StockUp-Lab"] = session;
    if (accessToken) headers.Authorization = `Bearer ${accessToken}`;
    return fetch(`http://127.0.0.1:${port}${path}`, {
        method: command === undefined ? "GET" : "POST",
        headers,
        body: JSON.stringify(command)
    });
}

async function callLab(path, profile, command) {
    if (!profile) return labHttp(path, command, undefined, false);
    const signedIn = await labHttp("/sync/auth/sign-in", await readLabProfile(profile));
    if (!signedIn.ok) return signedIn;
    return labHttp(path, command, (await signedIn.json()).accessToken);
}

function postToLab(path, command, profile = "Reviewer") {
    return callLab(path, profile, command);
}

function postReview(id, command, profile) {
    return postToLab(`/sync/reviews/${id}`, command, profile);
}

function postApproval(id, command, profile) {
    return postToLab(`/sync/reviews/${id}/approvals`, command, profile);
}

function postRejection(id, command, profile) {
    return postToLab(`/sync/reviews/${id}/rejections`, command, profile);
}

function postCancellation(id, command, profile) {
    return postToLab(`/sync/reviews/${id}/cancellations`, command, profile);
}

async function createConflict(sku, unit, quantity) {
    const id = randomUUID();
    const response = await postToLab("/sync/movements", { id, device: "windows-lab", sku, kind: 1, quantity, unit,
        recordedAt: new Date().toISOString(), note: "Salida ficticia para el listado de ajustes." }, "Reviewer");
    assert.equal(response.status, 200);
    assert.equal((await response.json()).result.decision, 1);
    return id;
}

async function requestAdjustment(operation, expectedVersion, physicalCount, expectedBalance, expectedUnit, reason) {
    const id = randomUUID();
    const response = await postReview(operation, { id, expectedVersion, action: 2, reason, physicalCount,
        expectedBalance, expectedUnit });
    assert.equal(response.status, 200);
    return id;
}

async function createAdjustmentFixtures() {
    const coffee = { symbol: "bolsa", version: 1, precision: 0 };
    const rice = { symbol: "kg", version: 1, precision: 2 };
    const operation = await createConflict("000125", coffee, 4);
    const cancelled = await requestAdjustment(operation, 0, "1", 2, coffee, "Recuento preliminar para revisar.");
    assert.equal((await postCancellation(operation, { id: randomUUID(), requestId: cancelled, expectedVersion: 1,
        reason: "Retiré el primer recuento para verificarlo." }, "Reviewer")).status, 200);

    const rejected = await requestAdjustment(operation, 2, "3", 2, coffee, "Se propusieron tres bolsas en el segundo recuento.");
    assert.equal((await postReview(operation, { id: randomUUID(), expectedVersion: 3, action: 0,
        reason: "Verificar la segunda anotación de almacén.", physicalCount: null, expectedBalance: 2, expectedUnit: coffee })).status, 200);
    assert.equal((await postRejection(operation, { id: randomUUID(), requestId: rejected, expectedVersion: 4,
        reason: "El segundo recuento duplicaba una bolsa." }, "Approver")).status, 200);

    const approved = await requestAdjustment(operation, 5, "0", 2, coffee, "Se verificó que no quedan bolsas.");
    assert.equal((await postApproval(operation, { id: randomUUID(), requestId: approved, expectedVersion: 6,
        reason: "Confirmé el recuento final y la diferencia." }, "Approver")).status, 200);

    const pendingCase = await createConflict("000126", rice, 40);
    await requestAdjustment(pendingCase, 0, "1,25", 0, rice, "Recuento de 1,25 kg pendiente de aprobación.");
}

async function testAdjustmentRegister() {
    await startApi();
    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Ajustes");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-register .empty')?.textContent.includes('Aún no hay')"),
        "listado inicial vacío");
    await createAdjustmentFixtures();
    await click(view, ".adjustment-toolbar button", "Actualizar");
    await waitFor(() => view.evaluate("document.querySelectorAll('.adjustment-item').length === 4"), "cuatro solicitudes");
    console.log("OK Ajustes carga las cuatro solicitudes desde la API local, incluso las que se originaron fuera de la cola del dispositivo.");

    const filters = [
        ["Pending", "Pendiente", "Recuento de 1,25 kg", "Sin decisión de ajuste"],
        ["Approved", "Aprobada", "Se verificó que no quedan bolsas.", "Confirmé el recuento final y la diferencia."],
        ["Rejected", "Rechazada", "Se propusieron tres bolsas", "El segundo recuento duplicaba una bolsa."],
        ["Cancelled", "Cancelada", "Recuento preliminar para revisar.", "Retiré el primer recuento para verificarlo."]
    ];
    for (const [filter, status, reason, decision] of filters) {
        await setControl(view, "#adjustment-status", filter, "change");
        await waitFor(() => view.evaluate(
            `document.querySelectorAll('.adjustment-item').length === 1 &&
            document.querySelector('.adjustment-item summary .state-pill')?.textContent === ${JSON.stringify(status)}`), status);
        const summary = await view.evaluate("document.querySelector('.adjustment-item summary').textContent");
        assert.ok(!summary.includes(reason));
        assert.ok(summary.includes("Revisor autorizado de prueba"));
        if (status === "Pendiente") assert.match(summary, /\+1[.,]25 kg/);
        await click(view, ".adjustment-item summary");
        await waitFor(() => view.evaluate("document.querySelector('.adjustment-item')?.open"), "historial desplegado");
        const history = await view.evaluate("document.querySelector('.adjustment-detail').textContent");
        assert.ok(history.includes("Historial del ajuste") && history.includes(reason));
        if (status === "Pendiente") {
            assert.equal(await view.evaluate("document.querySelectorAll('.adjustment-detail li').length"), 1);
        } else {
            assert.ok(history.includes(decision));
            assert.ok(!filters.some(([, other, , otherDecision]) => other !== status && history.includes(otherDecision)));
        }
        if (status === "Rechazada") assert.ok(history.includes("Verificar la segunda anotación de almacén."));
        if (status === "Aprobada") assert.match(history, /Movimiento de ajuste [\da-f-]+/);
    }
    console.log("OK Los filtros separan los cuatro estados. Cada solicitud conserva su motivo, sus notas y la decisión que realmente le corresponde.");

    await setControl(view, "#adjustment-status", "", "change");
    await waitFor(() => view.evaluate("document.querySelectorAll('.adjustment-item').length === 4"), "vista de todas las solicitudes");
    if (screenshotPath) {
        await openAdjustment(view, "Se propusieron tres");
        await capture(view, screenshotPath);
    }

    await view.command("Emulation.setDeviceMetricsOverride", { width: 420, height: 820, deviceScaleFactor: 1, mobile: false });
    assert.equal(await view.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), true);
    await view.command("Emulation.clearDeviceMetricsOverride");

    await stop(api);
    await click(view, ".adjustment-toolbar button", "Actualizar");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-register [role=alert]')?.textContent.includes('última consulta')"),
        "aviso de consulta anterior");
    assert.equal(await view.evaluate("document.querySelectorAll('.adjustment-item').length"), 4);
    console.log("OK La vista cabe en una ventana angosta y conserva la última consulta de la sesión cuando la API deja de responder.");

    await startApi();
    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".nav-item", "Ajustes");
    await waitFor(() => view.evaluate("document.querySelectorAll('.adjustment-item').length === 4"), "historial tras reabrir");
    const central = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(central.prepare("SELECT COUNT(*) AS total FROM sync_review_event").get().total, 8);
        assert.equal(central.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 1);
        assert.equal(central.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 0);
    } finally { central.close(); }
    console.log("OK Las solicitudes siguen visibles al reabrir Windows. Consultar el listado no modifica los saldos ni la auditoría.");
}

async function testAdjustmentAudit() {
    await startApi();
    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Auditoría");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-audit .empty')?.textContent.includes('Aún no se han registrado')"),
        "auditoría vacía");
    await createAdjustmentFixtures();
    await click(view, ".audit-toolbar button", "Actualizar");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 7"), "siete eventos de ajuste");

    const rows = await view.evaluate(`[...document.querySelectorAll('.audit-table tbody tr')].map(row => ({
        actor: row.cells[1].textContent.trim(),
        action: row.cells[2].textContent.trim(),
        reason: row.querySelector('.audit-description').textContent.trim(),
        request: row.querySelector('.audit-reference').lastChild.textContent.trim(),
        timestamp: row.querySelector('time').dateTime
    }))`);
    assert.equal(rows.filter(row => row.action === "Solicitud").length, 4);
    assert.equal(new Set(rows.map(row => row.request)).size, 4);
    assert.ok(rows.every(row => row.reason && row.request && Number.isFinite(Date.parse(row.timestamp))));
    assert.ok(rows.every((row, index) => index === 0 || Date.parse(rows[index - 1].timestamp) >= Date.parse(row.timestamp)));
    for (const [action, actor, reason] of [
        ["Aprobación", "Aprobador autorizado de prueba", "Confirmé el recuento final y la diferencia."],
        ["Rechazo", "Aprobador autorizado de prueba", "El segundo recuento duplicaba una bolsa."],
        ["Cancelación", "Revisor autorizado de prueba", "Retiré el primer recuento para verificarlo."]
    ]) {
        const decision = rows.find(row => row.action === action);
        assert.equal(decision.actor, actor);
        assert.equal(decision.reason, reason);
        assert.ok(rows.some(row => row.action === "Solicitud" && row.request === decision.request));
    }
    console.log("OK Auditoría reúne solicitudes, aprobaciones, rechazos y cancelaciones con usuario, fecha, motivo e ID de solicitud.");

    await click(view, ".audit-filter-options>summary", "Filtros");
    await setControl(view, "#audit-user", "id:aprobador-lab", "change");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 2"), "acciones del aprobador");
    assert.equal(await view.evaluate("[...document.querySelectorAll('.audit-table tbody tr')].every(row => row.cells[1].textContent.includes('Aprobador autorizado'))"), true);
    await setControl(view, "#audit-action", "RejectAdjustment", "change");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 1 && document.querySelector('.audit-table tbody tr .state-pill')?.textContent === 'Rechazo'"),
        "filtros combinados");
    await setControl(view, "#audit-user", "id:revisor-lab", "change");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-audit .empty')?.textContent.includes('No hay eventos con estos filtros')"),
        "resultado vacío de los filtros");
    await click(view, ".audit-toolbar button", "Limpiar filtros");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 7"), "filtros limpios");
    console.log("OK Los filtros por usuario y acción se combinan, muestran el estado vacío y se limpian juntos.");

    if (screenshotPath) await capture(view, screenshotPath);
    await view.command("Emulation.setDeviceMetricsOverride", { width: 430, height: 820, deviceScaleFactor: 1, mobile: false });
    assert.equal(await view.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), true);
    assert.equal(await view.evaluate("getComputedStyle(document.querySelector('.audit-scroll')).display"), "none");
    assert.equal(await view.evaluate("document.querySelectorAll('.audit-events summary').length"), 7);
    await view.command("Emulation.clearDeviceMetricsOverride");

    await stop(api);
    await click(view, ".audit-toolbar button", "Actualizar");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-audit [role=alert]')?.textContent.includes('última consulta')"),
        "consulta anterior identificada");
    assert.equal(await view.evaluate("document.querySelectorAll('.audit-table tbody tr').length"), 7);
    await startApi();
    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".nav-item", "Auditoría");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 7"), "auditoría tras reabrir");
    const central = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(central.prepare("SELECT COUNT(*) AS total FROM sync_review_event").get().total, 8);
        assert.equal(central.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 1);
        assert.equal(central.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 0);
    } finally { central.close(); }
    console.log("OK Reabrir StockUp conserva los eventos. La consulta y los filtros no generan movimientos ni cambian el saldo.");
}

async function testUserPermissions() {
    await startApi();
    const target = "consulta-lab";
    const path = `/sync/reviews/users/${target}/permissions`;
    const permissions = { canResolve: false, canRequestAdjustment: true, canApprove: true, canRecordMovements: true };
    const command = { id: randomUUID(), expectedVersion: 0, permissions };
    for (const profile of ["Observer", "Reviewer", "Approver"]) {
        const response = await postToLab(path, command, profile);
        assert.equal(response.status, 403);
        assert.match(await response.json(), /Solo el administrador/);
    }
    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel fieldset')?.disabled"), "permisos de solo consulta");
    assert.equal(await view.evaluate("document.querySelector('.users-panel button.primary') === null"), true);
    console.log("OK Los perfiles sin administración tienen solo consulta y la API rechaza los cambios directos.");

    const databasePath = join(folder, "servidor.db");
    const fault = new DatabaseSync(databasePath);
    try {
        fault.exec("CREATE TRIGGER test_abort_permission BEFORE INSERT ON lab_permission_audit BEGIN SELECT RAISE(ABORT, 'Fallo ficticio de auditoría'); END");
        assert.equal((await postToLab(path, command, "Administrator")).status, 500);
        assert.equal(fault.prepare("SELECT COUNT(*) AS total FROM lab_user_permissions").get().total, 0);
        assert.equal(fault.prepare("SELECT COUNT(*) AS total FROM lab_permission_audit").get().total, 0);
    } finally {
        fault.exec("DROP TRIGGER IF EXISTS test_abort_permission");
        fault.close();
    }
    console.log("OK Si falla la escritura de Auditoría se revierte también el cambio de permisos.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Administrator");
    await click(view, ".nav-item", "Usuarios");
    await setControl(view, "#permissions-user", target, "change");
    await waitFor(() => view.evaluate("document.querySelector('#permissions-user')?.value === 'consulta-lab' && document.querySelector('#permission-approve')?.checked === false"),
        "permisos iniciales del usuario seleccionado");
    await click(view, "#permission-request");
    await click(view, "#permission-record");
    await click(view, "#permission-approve");
    await stop(api);
    await click(view, ".users-panel button", "Guardar permisos");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel [role=alert]')?.textContent.includes('No se pudo confirmar')"),
        "cambio pendiente de confirmar");
    await startApi();
    await click(view, ".users-panel button", "Reintentar cambio");
    await waitFor(() => view.evaluate("[...document.querySelectorAll('.users-panel .users-version')].some(row => row.textContent.trim() === 'Versión de permisos 1')"),
        "primera versión de permisos");
    assert.equal(await view.evaluate("document.querySelector('#permission-approve').checked"), true);
    if (screenshotPath) await capture(view, screenshotPath);
    await click(view, ".users-panel button", "Ver Auditoría");
    await waitFor(() => view.evaluate("document.querySelector('.audit-table tbody')?.textContent.includes('Cambio de permisos')"),
        "cambio de permisos en auditoría");
    const history = await view.evaluate("document.querySelector('.audit-table tbody').textContent");
    assert.match(history, /Administrador de prueba/);
    assert.match(history, /Usuario de consulta de prueba/);
    assert.match(history, /Solicitar ajustes pasó de denegado a permitido/);
    assert.match(history, /Aprobar y rechazar ajustes pasó de denegado a permitido/);
    if (reviewScreenshot) await capture(view, reviewScreenshot);
    console.log("OK El administrador guarda desde Windows y Auditoría muestra el usuario, quién lo cambió y los valores anteriores y nuevos.");

    let persisted = new DatabaseSync(databasePath, { readOnly: true });
    try {
        assert.equal(persisted.prepare("SELECT COUNT(*) AS total FROM lab_permission_audit").get().total, 1);
        const originalCommand = JSON.parse(persisted.prepare("SELECT request FROM lab_permission_audit").get().request);
        assert.equal((await postToLab(path, originalCommand, "Administrator")).status, 200);
        assert.equal(persisted.prepare("SELECT COUNT(*) AS total FROM lab_permission_audit").get().total, 1);
        assert.equal(persisted.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
    } finally { persisted.close(); }

    const rice = { symbol: "kg", version: 1, precision: 2 };
    const requestCase = await createConflict("000126", rice, 40);
    const deniedReview = await postReview(requestCase, { id: randomUUID(), expectedVersion: 0, action: 0,
        reason: "Revisión sin permiso de resolver", physicalCount: null, expectedBalance: 0, expectedUnit: rice }, "Observer");
    assert.equal(deniedReview.status, 403);
    const otherRequest = await postReview(requestCase, { id: randomUUID(), expectedVersion: 0, action: 2,
        reason: "Solicitud con permiso expreso", physicalCount: "1,25", expectedBalance: 0, expectedUnit: rice }, "Observer");
    assert.equal(otherRequest.status, 200);

    const approveCase = await createConflict("000126", rice, 60);
    const request = await requestAdjustment(approveCase, 0, "0,5", 0, rice, "Solicitud de otro usuario");
    const approval = { id: randomUUID(), requestId: request, expectedVersion: 1, reason: "Recuento confirmado" };
    assert.equal((await postApproval(approveCase, approval, "Observer")).status, 200);
    console.log("OK Los permisos nuevos se aplican en la API. Solicitar ajustes es independiente de resolver conflictos.");

    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel fieldset')?.disabled === false && document.querySelector('#permission-approve')?.checked"),
        "permisos vigentes al regresar");
    await click(view, "#permission-approve");
    await click(view, ".users-panel button", "Guardar permisos");
    await waitFor(() => view.evaluate("[...document.querySelectorAll('.users-panel .users-version')].some(row => row.textContent.trim() === 'Versión de permisos 2')"),
        "versión tras revocar");
    const freshCase = await createConflict("000126", rice, 60);
    const freshRequest = await requestAdjustment(freshCase, 0, "0,75", 50, rice, "Solicitud después de revocar");
    assert.equal((await postApproval(freshCase, { ...approval, id: randomUUID(), requestId: freshRequest }, "Observer")).status, 403);
    assert.equal((await postToLab(path, { ...command, id: randomUUID() }, "Administrator")).status, 409);

    socket.close();
    await stop(desktop);
    view = await openDesktop("Administrator");
    await click(view, ".nav-item", "Auditoría");
    await setControl(view, "#audit-action", "PermissionChange", "change");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 2"), "dos cambios auditados");
    assert.match(await view.evaluate("document.querySelector('.audit-table tbody').textContent"), /Aprobar y rechazar ajustes pasó de permitido a denegado/);
    console.log("OK La revocación se aplica al siguiente intento. Auditoría conserva los dos cambios al reabrir, sin duplicar el reintento.");
}

async function testUserAccounts(reactivate = false) {
    await startApi();
    const usersPath = "/sync/reviews/users";
    const forbiddenCreate = { id: randomUUID(), expectedVersion: 0, name: "Usuario ficticio", login: "nuevo-perfil" };
    for (const [path, command] of [[usersPath, forbiddenCreate],
        [`${usersPath}/consulta-lab/profile`, forbiddenCreate], [`${usersPath}/consulta-lab/deactivate`, forbiddenCreate]]) {
        assert.equal((await postToLab(path, command, "Observer")).status, 403);
    }
    assert.equal((await postToLab(`${usersPath}/administrador-lab/deactivate`,
        { id: randomUUID(), expectedVersion: 0 }, "Administrator")).status, 409);
    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel fieldset')?.disabled"), "acceso de consulta");
    assert.equal(await view.evaluate("document.querySelector('.users-panel').textContent.includes('Nuevo usuario')"), false);
    console.log("OK Los perfiles sin administración no pueden crear, editar ni desactivar. El administrador de prueba permanece activo.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Administrator");
    await click(view, ".nav-item", "Usuarios");
    await click(view, ".users-panel button", "Nuevo usuario");
    const oldName = "Ana operadora de prueba";
    await setControl(view, "#account-name", oldName);
    await setControl(view, "#account-login", "ana-prueba");
    await stop(api);
    await click(view, ".account-editor button", "Guardar usuario");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel [role=alert]')?.textContent.includes('No se pudo confirmar')"), "alta por reintentar");
    await startApi();
    await click(view, ".account-editor button", "Reintentar operación");
    await waitFor(() => view.evaluate("document.querySelector('#account-credential') !== null"), "credencial local de cuenta nueva");
    const credential = await view.evaluate("document.querySelector('#account-credential').value");
    assert.match(credential, /^stockup-lab-[a-fA-F0-9]{64}$/);
    const identity = { login: "ana-prueba", credential };
    const profile = await (await callLab(usersPath, identity)).json();
    const userId = profile.identity.id;
    assert.equal(profile.identity.name, oldName);
    assert.equal(profile.users.length, 1);
    assert.equal(profile.users[0].active, true);
    await setControl(view, "#permissions-user", "administrador-lab", "change");
    await waitFor(() => view.evaluate("document.querySelector('#account-credential') === null"), "credencial retirada al cambiar de cuenta");
    await setControl(view, "#permissions-user", userId, "change");
    await waitFor(() => view.evaluate("document.querySelector('#permissions-user')?.value !== 'administrador-lab' && document.querySelector('#permission-request')?.checked === false"),
        "permisos de la nueva cuenta seleccionada");
    console.log("OK El alta desde Windows entrega una credencial local que autentica a la nueva cuenta.");

    await click(view, "#permission-request");
    await click(view, "#permission-record");
    await click(view, ".users-panel button", "Guardar permisos");
    await waitFor(() => view.evaluate("document.querySelector('.users-version:last-of-type')?.textContent.includes('1')"),
        "permiso efectivo de la nueva cuenta");
    const unit = { symbol: "bolsa", version: 1, precision: 0 };
    const operationId = randomUUID();
    const movement = { id: operationId, device: "windows-lab", sku: "000125", kind: 1, quantity: 4,
        unit, recordedAt: new Date().toISOString(), note: "Movimiento ficticio de la cuenta nueva" };
    const received = await postToLab("/sync/movements", movement, identity);
    assert.equal(received.status, 200);
    assert.equal((await received.json()).result.decision, 1);
    const adjustment = { id: randomUUID(), expectedVersion: 0, action: 2, reason: "Recuento registrado por Ana antes de editar.",
        physicalCount: "1", expectedBalance: 2, expectedUnit: unit };
    assert.equal((await postReview(operationId, adjustment, identity)).status, 200);

    await openUserAccountDetails(view);
    await click(view, ".users-panel button", "Editar usuario");
    const newName = "Ana inventario de prueba";
    await setControl(view, "#account-name", newName);
    await setControl(view, "#account-login", "ana-inventario");
    await click(view, ".account-editor button", "Guardar usuario");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel [role=status]')?.textContent.includes('Usuario actualizado')"),
        "edición confirmada");
    identity.login = "ana-inventario";
    const edited = await (await callLab(usersPath, identity)).json();
    assert.equal(edited.identity.id, userId);
    assert.equal(edited.identity.name, newName);
    assert.equal(edited.users[0].login, "ana-inventario");
    assert.equal(edited.users[0].permissions.canRequestAdjustment, true);
    console.log("OK Editar nombre y acceso conserva la identidad, la credencial y los permisos existentes.");

    await openUserAccountDetails(view);
    await click(view, ".users-panel button", "Desactivar usuario");
    await click(view, ".account-editor button", "Confirmar desactivación");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel [role=status]')?.textContent.includes('Usuario desactivado')"),
        "desactivación confirmada");
    assert.equal(await view.evaluate("document.querySelector('#permissions-user').value"), userId);
    assert.match(await view.evaluate("document.querySelector('#permissions-user').selectedOptions[0].textContent"), /Ana inventario de prueba.*Desactivada/);
    assert.equal((await callLab(usersPath, identity)).status, 401);
    assert.equal((await postToLab("/sync/movements", { ...movement, id: randomUUID() }, identity)).status, 401);
    assert.equal((await postReview(operationId, { ...adjustment, id: randomUUID() }, identity)).status, 401);
    if (screenshotPath && !reactivate) await capture(view, screenshotPath);
    console.log("OK Desactivar bloquea la credencial anterior en consultas, movimientos y ajustes.");

    await click(view, ".users-panel button", "Ver Auditoría");
    await waitFor(() => view.evaluate("document.querySelector('.audit-table tbody')?.textContent.includes('Desactivación de usuario')"),
        "auditoría de la cuenta");
    const audit = await view.evaluate("document.querySelector('.audit-table tbody').textContent");
    for (const label of ["Alta de usuario", "Edición de usuario", "Desactivación de usuario", oldName, newName, "Administrador de prueba"]) {
        assert.ok(audit.includes(label));
    }
    assert.ok(!audit.includes(credential));
    if (reviewScreenshot && !reactivate) await capture(view, reviewScreenshot);

    const db = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        const events = db.prepare("SELECT event, fingerprint FROM lab_account_audit WHERE user_id = ?").all(userId);
        assert.equal(events.length, 3);
        assert.ok(events.every(row => !row.event.includes(credential) && row.fingerprint !== credential));
        assert.equal(db.prepare("SELECT active FROM lab_users WHERE id = ?").get(userId).active, 0);
        const authored = JSON.parse(db.prepare("SELECT event FROM sync_review_event WHERE operation_id = ?").get(operationId).event);
        assert.equal(authored.ActorId, userId);
        assert.equal(authored.Actor, oldName);
        assert.equal(db.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
    } finally { db.close(); }
    await stop(api);
    await startApi();
    assert.equal((await callLab(usersPath, identity)).status, 401);
    console.log("OK Al reiniciar, la cuenta sigue desactivada y su historial conserva la autoría original y los tres cambios.");
    if (!reactivate) return;

    const reactivatePath = `${usersPath}/${userId}/reactivate`;
    const command = { id: randomUUID(), expectedVersion: 3 };
    for (const actor of ["Observer", "Reviewer", "Approver"]) {
        assert.equal((await postToLab(reactivatePath, command, actor)).status, 403);
    }
    assert.equal((await postToLab(reactivatePath, command, identity)).status, 401);
    const databasePath = join(folder, "servidor.db");
    const accountSql = "SELECT id, name, login, active, version, credential_hash FROM lab_users WHERE id = ?";
    const historySql = "SELECT event FROM sync_review_event WHERE operation_id = ?";
    const permissionsSql = "SELECT version, permissions FROM lab_user_permissions WHERE user_id = ?";
    const before = new DatabaseSync(databasePath);
    let inactive, permissions, authored;
    try {
        inactive = before.prepare(accountSql).get(userId);
        permissions = before.prepare(permissionsSql).get(userId);
        authored = before.prepare(historySql).get(operationId);
        before.exec("CREATE TRIGGER test_abort_reactivation BEFORE INSERT ON lab_account_audit BEGIN SELECT RAISE(ABORT, 'Fallo ficticio de auditoría'); END");
        assert.equal((await postToLab(reactivatePath, command, "Administrator")).status, 500);
        assert.deepEqual(before.prepare(accountSql).get(userId), inactive);
        assert.equal(before.prepare("SELECT COUNT(*) AS total FROM lab_account_audit WHERE user_id = ?").get(userId).total, 3);
    } finally {
        before.exec("DROP TRIGGER IF EXISTS test_abort_reactivation");
        before.close();
    }
    console.log("OK Solo el administrador puede reactivar. Si falla Auditoría, la cuenta permanece desactivada.");

    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel')?.getAttribute('aria-busy') === 'false'"), "permisos actualizados");
    await click(view, ".users-panel button", "Reactivar usuario");
    await click(view, ".account-editor button", "Confirmar reactivación");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel [role=status]')?.textContent.includes('Usuario reactivado')"),
        "reactivación confirmada");
    assert.equal(await view.evaluate("document.querySelector('#permissions-user').value"), userId);
    assert.equal(await view.evaluate("document.querySelector('#permission-request').checked"), true);
    assert.equal(await view.evaluate("document.querySelector('#permission-approve').checked"), false);
    if (screenshotPath) await capture(view, screenshotPath);

    const reactivated = await (await callLab(usersPath, identity)).json();
    assert.equal(reactivated.identity.id, userId);
    assert.equal(reactivated.identity.canRequestAdjustment, true);
    assert.equal(reactivated.users[0].active, true);
    const after = new DatabaseSync(databasePath, { readOnly: true });
    let event;
    try {
        assert.deepEqual({ ...after.prepare(accountSql).get(userId) }, { ...inactive, active: 1, version: 4 });
        assert.deepEqual(after.prepare(permissionsSql).get(userId), permissions);
        assert.deepEqual(after.prepare(historySql).get(operationId), authored);
        const history = after.prepare("SELECT event FROM lab_account_audit WHERE user_id = ? ORDER BY rowid").all(userId);
        assert.equal(history.length, 4);
        event = JSON.parse(history.at(-1).event);
        assert.equal(event.Action, 3);
        assert.equal(event.ActorId, "administrador-lab");
        assert.equal(event.Before.Active, false);
        assert.equal(event.After.Active, true);
    } finally { after.close(); }
    for (const response of await Promise.all([1, 2].map(() =>
        postToLab(reactivatePath, { ...command, id: event.Id }, "Administrator")))) {
        assert.equal(response.status, 200);
    }
    assert.equal((await postToLab(reactivatePath, { id: randomUUID(), expectedVersion: 4 }, "Administrator")).status, 409);
    const anotherOperation = await createConflict("000125", unit, 5);
    assert.equal((await postReview(anotherOperation, { ...adjustment, id: randomUUID(),
        reason: "Solicitud con el permiso original tras reactivar." }, identity)).status, 200);
    console.log("OK La cuenta recupera la misma credencial y puede solicitar ajustes con su permiso anterior.");

    await click(view, ".users-panel button", "Ver Auditoría");
    await setControl(view, "#audit-action", "UserReactivate", "change");
    await waitFor(() => view.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 1 && document.querySelector('.audit-table tbody')?.textContent.includes('Reactivación de usuario')"),
        "un solo evento de reactivación");
    assert.match(await view.evaluate("document.querySelector('.audit-table tbody').textContent"), /Administrador de prueba.*Ana inventario de prueba/s);
    if (reviewScreenshot) await capture(view, reviewScreenshot);
    await stop(api);
    await startApi();
    assert.equal((await callLab(usersPath, identity)).status, 200);
    console.log("OK Auditoría conserva responsable y cuenta afectada. Los reintentos no duplican el evento y el acceso persiste tras reiniciar.");
}

async function testSignInAndOut() {
    await startApi();
    let view = await openDesktop(null);
    const workspace = ".app-frame";
    const loginError = ".session-card [role=alert]";
    const users = "/sync/reviews/users";
    assert.equal(await view.evaluate(`document.querySelector('${workspace}') === null`), true);
    assert.equal((await labHttp(users)).status, 401);
    await submitSignIn(view, { login: "consulta-lab", credential: "credencial-incorrecta" });
    await waitFor(() => view.evaluate(`document.querySelector('${loginError}')?.textContent.includes('no son válidos')`),
        "rechazo de credencial incorrecta");
    assert.equal(await view.evaluate("document.querySelector('#session-credential').value"), "");
    console.log("OK La aplicación empieza cerrada y rechaza credenciales incorrectas sin mostrar el inventario.");

    await signInDesktop(view, "Observer");
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel fieldset')?.disabled"), "permisos de consulta");
    assert.equal(await view.evaluate("document.querySelector('.users-panel').textContent.includes('Nuevo usuario')"), false);
    const database = join(folder, "servidor.db");
    const userSessionsSql = "SELECT COUNT(*) AS total FROM lab_sessions WHERE user_id = ?";
    const observerSessions = () => {
        const db = new DatabaseSync(database, { readOnly: true });
        try { return db.prepare(userSessionsSql).get("consulta-lab").total; }
        finally { db.close(); }
    };
    assert.equal(observerSessions(), 1);
    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-card [role=status]')?.textContent.includes('Sesión cerrada')"),
        "cierre confirmado");
    assert.equal(observerSessions(), 0);
    assert.equal(await view.evaluate(`document.querySelector('${workspace}') === null`), true);
    if (screenshotPath) await capture(view, screenshotPath);
    console.log("OK Cerrar sesión oculta el inventario y revoca la sesión en el servidor local.");

    await signInDesktop(view, "Administrator");
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel')?.textContent.includes('Nuevo usuario')"),
        "controles de administración");
    if (reviewScreenshot) await capture(view, reviewScreenshot);
    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"), "formulario tras salir del administrador");
    await signInDesktop(view, "Observer");
    console.log("OK Al cambiar de usuario, StockUp vuelve a mostrar solo los permisos de la cuenta que inició sesión.");

    const observerLogin = await readLabProfile("Observer");
    const savedToken = (await (await labHttp("/sync/auth/sign-in", observerLogin)).json()).accessToken;
    assert.equal((await labHttp(users, undefined, savedToken)).status, 200);
    assert.equal((await postToLab(`${users}/consulta-lab/deactivate`, { id: randomUUID(), expectedVersion: 0 }, "Administrator")).status, 200);
    assert.equal(observerSessions(), 0);
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate(`document.querySelector('${loginError}')?.textContent.includes('desactivada')`),
        "sesión invalidada al consultar la API");
    assert.equal(await view.evaluate(`document.querySelector('${workspace}') === null`), true);
    await submitSignIn(view, "Observer");
    await waitFor(() => view.evaluate(`document.querySelector('${loginError}')?.textContent.includes('Esta cuenta está desactivada')`),
        "inicio bloqueado para cuenta desactivada");
    assert.equal((await labHttp(users, undefined, savedToken)).status, 401);
    console.log("OK Una cuenta desactivada pierde sus sesiones y no puede volver a entrar.");

    assert.equal((await postToLab(`${users}/consulta-lab/reactivate`, { id: randomUUID(), expectedVersion: 1 }, "Administrator")).status, 200);
    assert.equal((await labHttp(users, undefined, savedToken)).status, 401);
    await signInDesktop(view, "Observer");
    await stop(api);
    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-card [role=status]')?.textContent.includes('no confirmó')"),
        "cierre local sin conexión");
    assert.equal(await view.evaluate(`document.querySelector('${workspace}') === null`), true);
    console.log("OK Reactivar exige una sesión nueva. Con la API detenida, el cierre local retira el acceso a la pantalla.");
}

async function testInventoryRoles() {
    await startApi();
    const view = await openDesktop("Observer");
    const unit = { symbol: "bolsa", version: 1, precision: 0 };
    const centralPath = join(folder, "servidor.db");
    assert.equal(await view.evaluate("[...document.querySelectorAll('.nav-item')].some(b => b.textContent.includes('Movimientos'))"), false);
    await click(view, ".nav-item", "Productos");
    await waitFor(() => view.evaluate("document.querySelector('h1')?.textContent === 'Productos'"), "catálogo de consulta");
    assert.equal(await view.evaluate("document.querySelector('.new-button') === null"), true);
    const rejected = await postToLab("/sync/movements", { id: randomUUID(), device: "windows-lab", sku: "000125",
        kind: 1, quantity: 1, unit, recordedAt: new Date().toISOString(), note: "Prueba ficticia de consulta" }, "Observer");
    assert.equal(rejected.status, 403);
    console.log("OK Consulta puede ver el inventario. La API bloquea el registro en línea sin permiso de movimientos.");

    async function switchTo(profile) {
        await click(view, ".session-exit", "Cerrar sesión");
        await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"), "formulario tras salir");
        await signInDesktop(view, profile);
    }

    await switchTo("Approver");
    await click(view, ".nav-item", "Productos");
    await click(view, ".new-button", "Nuevo producto");
    await setControl(view, "form input[maxlength='80']", "Artículo de prueba de roles", "change");
    await setControl(view, "form input[maxlength='45']", "Pruebas", "change");
    await setControl(view, "form input[inputmode=decimal]", "40", "change");
    await click(view, "form button[type=submit]", "Guardar producto");
    await waitFor(() => view.evaluate("document.querySelector('.detail-heading')?.textContent.includes('Artículo de prueba de roles')"),
        "producto creado por Encargado");
    await click(view, "button.secondary", "Editar producto");
    await waitFor(() => view.evaluate("document.querySelector('h1')?.textContent.includes('Editar producto')"), "edición de Encargado");
    assert.equal(await view.evaluate("document.querySelector('form input[inputmode=decimal]').disabled"), true);
    assert.equal(await view.evaluate("[...document.querySelectorAll('form label')].find(label => label.textContent.includes('Producto activo')).querySelector('input').disabled"), true);
    await setControl(view, "form input[maxlength='80']", "Artículo editado por Encargado", "change");
    await click(view, "form button[type=submit]", "Guardar producto");
    await waitFor(() => view.evaluate("document.querySelector('.detail-heading')?.textContent.includes('Artículo editado por Encargado')"),
        "producto editado por Encargado");
    await switchTo("Administrator");
    await click(view, ".nav-item", "Productos");
    await click(view, ".catalog-item", "Artículo editado por Encargado");
    await click(view, "button.secondary", "Editar producto");
    await waitFor(() => view.evaluate("document.querySelector('form input[inputmode=decimal]')?.disabled === false"), "precio editable por administrador");
    assert.equal(await view.evaluate("[...document.querySelectorAll('form label')].find(label => label.textContent.includes('Producto activo')).querySelector('input').disabled"), false);
    await setControl(view, "form input[inputmode=decimal]", "45", "change");
    await click(view, "form button[type=submit]", "Guardar producto");
    await waitFor(() => view.evaluate("document.querySelector('.detail-grid')?.textContent.includes('45.00')"), "precio guardado por administrador");
    console.log("OK El Encargado crea y edita productos. El cambio de precio y estado de un producto existente queda reservado al Administrador.");

    await switchTo("Reviewer");
    await click(view, ".nav-item", "Productos");
    await waitFor(() => view.evaluate("document.querySelector('h1')?.textContent === 'Productos'"), "catálogo de Operador");
    assert.equal(await view.evaluate("document.querySelector('.new-button') === null"), true);
    await click(view, ".connection");
    await counts(view, "2,0,0");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,1,1");
    await click(view, ".nav-item", "Movimientos");
    await click(view, ".segments button", "Salida");
    await setControl(view, "#product", "000125", "change");
    await setControl(view, "#quantity", "1");
    await click(view, ".exit-note summary", "Añadir observación");
    const note = "Salida sin conexión para validar revocación";
    await setControl(view, "#exit-observation", note);
    await stop(api);
    await click(view, "form button[type=submit]", "Registrar salida");
    await waitFor(() => view.evaluate("document.querySelector('#exit-receipt-title') !== null"), "salida guardada sin conexión");

    const local = new DatabaseSync(join(folder, "dispositivo.db"), { readOnly: true });
    let recorded;
    try {
        recorded = local.prepare(`SELECT m.id, m.quantity, a.user_id, a.permission_version FROM movement m
            JOIN movement_note n ON n.operation_id = m.id JOIN movement_authorization a ON a.operation_id = m.id WHERE n.note = ?`).get(note);
        assert.equal(recorded.quantity, 1);
        assert.equal(recorded.user_id, "revisor-lab");
        assert.equal(recorded.permission_version, 0);
    } finally { local.close(); }

    await startApi();
    const changePath = "/sync/reviews/users/revisor-lab/permissions";
    const permissions = { canResolve: true, canRequestAdjustment: true, canApprove: true, canRecordMovements: false };
    assert.equal((await postToLab(changePath, { id: randomUUID(), expectedVersion: 0, permissions }, "Administrator")).status, 200);
    await click(view, ".connection");
    await counts(view, "1,1,1");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,1,2");
    const conflict = "section[aria-labelledby=sync-review-title]";
    assert.match(await view.evaluate(`document.querySelector('${conflict}').textContent`), /Cambió el permiso para registrar movimientos/);
    assert.equal(await view.evaluate("[...document.querySelectorAll('.nav-item')].some(b => b.textContent.includes('Movimientos'))"), false);
    if (screenshotPath) await capture(view, screenshotPath);

    const center = new DatabaseSync(centralPath, { readOnly: true });
    let receipt;
    try {
        receipt = center.prepare("SELECT payload, decision, sequence FROM sync_receipt WHERE id = ?").get(recorded.id);
        assert.equal(receipt.decision, "PermissionChanged");
        assert.equal(JSON.parse(receipt.payload).Note, note);
        assert.equal(JSON.parse(receipt.payload).Authorization.UserId, recorded.user_id);
        assert.equal(center.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
    } finally { center.close(); }
    assert.equal((await postToLab("/sync/movements", JSON.parse(receipt.payload), "Administrator")).status, 403);
    assert.equal((await postToLab(changePath, { id: randomUUID(), expectedVersion: 1,
        permissions: { ...permissions, canRecordMovements: true } }, "Administrator")).status, 200);
    const replays = await Promise.all([1, 2].map(() => postToLab("/sync/movements", JSON.parse(receipt.payload), "Reviewer")));
    for (const replay of replays) {
        assert.equal(replay.status, 200);
        const ack = await replay.json();
        assert.equal(ack.result.decision, 5);
        assert.equal(ack.result.sequence, receipt.sequence);
    }
    const persisted = new DatabaseSync(centralPath, { readOnly: true });
    try {
        assert.equal(persisted.prepare("SELECT COUNT(*) AS total FROM sync_receipt WHERE id = ?").get(recorded.id).total, 1);
        assert.equal(persisted.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
    } finally { persisted.close(); }
    console.log("OK La salida sin conexión se conserva una sola vez para revisión. Otra cuenta no puede enviarla y restaurar el permiso no aplica el movimiento retenido.");
}

async function testSyncPair({ withRecovery, withOnlineExits, windowsOnly, withConfirmedStock, withCatalogSync, withCatalogEdits,
    withCatalogReview, withPilot, withPilotCatalog, withInterface, withCompactScreens, withNetworkIcon, withWorkspaceReview,
    withOfflineReopen, withDeviceLoss }) {
    const adb = screenshotPath;
    if (!windowsOnly) assert.ok(adb, "Indica adb.exe como tercer argumento de la prueba entre equipos.");
    const androidPackage = "local.stockup.synclab";
    async function android(args, input = "", binary = false) {
        const child = start(adb, ["-d", ...args]);
        const stdout = [];
        const stderr = [];
        child.stdout.on("data", chunk => stdout.push(chunk));
        child.stderr.on("data", chunk => stderr.push(chunk));
        child.stdin.end(input);
        const [code] = await once(child, "close");
        const output = Buffer.concat(stdout);
        if (code !== 0) throw new Error(`ADB ${args[0]} (${code}): ${Buffer.concat([...stdout, ...stderr]).toString("utf8").trim()}`);
        return binary ? output : output.toString("utf8").trim();
    }

    await startApi(true);
    const portFile = join(folder, "puerto.txt");
    let upstream = Number(await readFile(portFile, "utf8"));
    const attempts = new Map();
    const interrupted = new Set();
    const devices = new Set(["windows-lab", "android-lab"]);
    let firstStockReply;
    let replayStock = false;
    let catalogResponseDropped = false;
    let editResponseDropped = false;
    const reviewAttempts = [];
    const proxy = createHttpServer(async (request, response) => {
        try {
            if (!request.url.startsWith("/sync/")) { response.writeHead(404).end(); return; }
            const chunks = [];
            for await (const chunk of request) chunks.push(chunk);
            const body = Buffer.concat(chunks);
            const headers = Object.fromEntries(["authorization", "content-type", "x-stockup-lab"]
                .filter(name => request.headers[name]).map(name => [name, request.headers[name]]));
            if (withConfirmedStock && request.url === "/sync/stock" && replayStock) {
                replayStock = false;
                response.writeHead(200, { "content-type": "application/json" }).end(firstStockReply);
                return;
            }
            const upstreamResponse = await fetch(`http://127.0.0.1:${upstream}${request.url}`, {
                method: request.method, headers, body: body.length ? body : undefined, redirect: "manual"
            });
            const reply = Buffer.from(await upstreamResponse.arrayBuffer());
            if (withCatalogReview && request.method === "POST" && request.url.startsWith("/sync/catalog/reviews/") &&
                upstreamResponse.ok && JSON.parse(body).action === 2) {
                reviewAttempts.push(JSON.parse(body));
                if (reviewAttempts.length === 1) {
                    response.writeHead(200, { "content-type": "application/json", "content-length": reply.length });
                    response.write(reply.subarray(0, 8));
                    setTimeout(() => response.destroy(), 100).unref();
                    return;
                }
            }
            if (withCatalogSync && request.method === "POST" && request.url === "/sync/catalog" && upstreamResponse.ok &&
                !catalogResponseDropped && JSON.parse(reply).product?.openingReceipt) {
                catalogResponseDropped = true;
                response.writeHead(200, { "content-type": "application/json", "content-length": reply.length });
                response.write(reply.subarray(0, 8));
                setTimeout(() => response.destroy(), 100).unref();
                return;
            }
            if (withCatalogEdits && request.method === "POST" && request.url === "/sync/catalog/edits" && upstreamResponse.ok &&
                !editResponseDropped && JSON.parse(reply).revision === 1) {
                editResponseDropped = true;
                response.writeHead(200, { "content-type": "application/json", "content-length": reply.length });
                response.write(reply.subarray(0, 8));
                setTimeout(() => response.destroy(), 100).unref();
                return;
            }
            if (withConfirmedStock && request.url === "/sync/stock" && upstreamResponse.ok && !firstStockReply)
                firstStockReply = reply;
            const isOnlineExit = withOnlineExits && request.url === "/sync/exits" && upstreamResponse.ok && JSON.parse(reply).receipt;
            if (request.method === "POST" && (request.url === "/sync/movements" || isOnlineExit) && upstreamResponse.ok) {
                const operation = JSON.parse(body);
                const sent = attempts.get(operation.id) ?? [];
                sent.push({ operation, response: JSON.parse(reply) });
                attempts.set(operation.id, sent);
                const deliveryKey = request.url + "/" + operation.device;
                if (!withCatalogSync && !withCatalogEdits && !withCatalogReview && !withPilot && !withPilotCatalog && !withCompactScreens &&
                    devices.has(operation.device) && !interrupted.has(deliveryKey)) {
                    interrupted.add(deliveryKey);
                    response.writeHead(200, { "content-type": "application/json", "content-length": reply.length });
                    response.write(reply.subarray(0, 8));
                    setTimeout(() => response.destroy(), 100).unref();
                    return;
                }
            }
            const contentType = upstreamResponse.headers.get("content-type");
            response.writeHead(upstreamResponse.status, contentType ? { "content-type": contentType } : {});
            response.end(reply);
        } catch {
            response.destroy();
        }
    });
    proxy.listen(0, "127.0.0.1");
    await once(proxy, "listening");
    const endpoint = `tcp:${proxy.address().port}`;
    let adbReverse = false;
    let devtoolsPort;
    let phone;

    async function connectPhone(profile = "Reviewer") {
        const component = (await android(["shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
            "-c", "android.intent.category.LAUNCHER", androidPackage])).split(/\r?\n/).at(-1);
        assert.ok(component.startsWith(androidPackage + "/"), component);
        await android(["shell", "am", "start", "-W", "-n", component]);
        let pid;
        await waitFor(async () => {
            try { pid = await android(["shell", "pidof", androidPackage]); return /^\d+$/.test(pid); }
            catch { return false; }
        }, "proceso Android de StockUp Pruebas");
        devtoolsPort = await android(["forward", "tcp:0", `localabstract:webview_devtools_remote_${pid}`]);
        phone = await connectWebView(Number(devtoolsPort), "WebView del Redmi");
        if (!profile) return;
        try {
            await signInDesktop(phone, profile, true);
        } catch (error) {
            const message = await phone.evaluate("document.querySelector('.session-card [role=alert]')?.textContent");
            throw new Error(message || "El Redmi no pudo iniciar la sesión de prueba.", { cause: error });
        }
    }

    async function recordOffline(view, kind, sku, quantity, label, retained = false) {
        await click(view, ".nav-item", "Movimientos");
        await click(view, ".segments button", kind);
        await setControl(view, "#product", sku, "change");
        await setControl(view, "#quantity", quantity);
        await click(view, "form button[type=submit]", label);
        try {
            await waitFor(() => view.evaluate(kind === "Salida" ?
                `document.querySelector('#exit-receipt-result')?.textContent.includes('${retained ? "Retenida para revisión" : "Pendiente de sincronizar"}')` :
                "document.querySelector('.feedback')?.textContent.includes('Movimiento guardado')"), label);
        } catch (error) {
            const status = await view.evaluate("document.querySelector('.feedback [role=alert], #exit-receipt-result, .exit-layout [role=status]')?.innerText");
            throw new Error(status || "No apareció el resultado del movimiento sin conexión.", { cause: error });
        }
        await click(view, ".connection");
    }

    function central(directory = folder) {
        const db = new DatabaseSync(join(directory, "servidor.db"), { readOnly: true });
        try {
            return {
                coffee: db.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance,
                rice: db.prepare("SELECT balance FROM sync_balance WHERE sku = '000126'").get().balance,
                receipts: db.prepare("SELECT id, decision, sequence FROM sync_receipt ORDER BY sequence").all()
                    .map(row => [row.id, row.decision, row.sequence])
            };
        } finally { db.close(); }
    }

    async function exerciseOnlineExits(windows) {
        async function tryExit(view, quantity) {
            await click(view, ".nav-item", "Movimientos");
            await click(view, ".segments button", "Salida");
            await setControl(view, "#product", "000125", "change");
            await setControl(view, "#quantity", quantity);
            await click(view, "form button[type=submit]", "Registrar salida");
        }

        async function expectBlocked(view, balance) {
            await waitFor(() => view.evaluate(`document.querySelector('.feedback [role=alert]')?.textContent
                .includes("Salida bloqueada. El saldo confirmado es de ${balance}")`), "bloqueo por el saldo confirmado");
            assert.equal(await view.evaluate("document.querySelector('#exit-receipt-title')"), null);
        }

        await tryExit(windows, "6");
        await expectBlocked(windows, 5);
        assert.deepEqual(central(), { coffee: 5, rice: 0, receipts: [] });
        await tryExit(windows, "4");
        await waitFor(() => windows.evaluate("document.querySelector('.feedback [role=alert]')?.textContent.includes('Reintenta esta misma salida')"),
            "respuesta de la salida conectada interrumpida");
        const applied = central();
        assert.equal(applied.coffee, 1);
        assert.equal(applied.receipts.length, 1);
        assert.equal(applied.receipts[0][1], "Applied");
        const local = new DatabaseSync(join(folder, "dispositivo.db"), { readOnly: true });
        try {
            assert.equal(local.prepare("SELECT COUNT(*) AS total FROM movement WHERE kind = 'Exit'").get().total, 0);
            assert.equal(local.prepare("SELECT COUNT(*) AS total FROM pending_online_exit").get().total, 1);
        } finally { local.close(); }
        windows.socket.close();
        await stop(desktop);
        windows = await openDesktop("Administrator");
        await click(windows, ".nav-item", "Movimientos");
        await click(windows, ".segments button", "Salida");
        await click(windows, "form button[type=submit]", "Reintentar confirmación");
        await waitFor(() => windows.evaluate("document.querySelector('#exit-receipt-title')?.textContent.includes('Salida confirmada')"),
            "recibo recuperado tras reiniciar Windows");
        assert.deepEqual(central(), applied);
        const repeated = attempts.get(applied.receipts[0][0]);
        assert.equal(repeated.length, 2);
        assert.deepEqual(repeated[0], repeated[1]);

        if (phone) {
            await tryExit(phone, "3");
            await expectBlocked(phone, 1);
            assert.match(await phone.evaluate("document.querySelector('.exit-balances dd').textContent"), /5 bolsas/);
            await click(phone, ".connection");
            await counts(phone, "0,0,0");
            assert.deepEqual(central(), applied);
        }
        console.log(`OK ${phone ? "La PC y el Redmi bloquearon" : "La PC bloqueó"} los excesos con conexión. El reintento tras reiniciar Windows recuperó la salida válida una sola vez.`);

        await unlink(portFile);
        if (phone) {
            await android(["reverse", "--remove", endpoint]);
            adbReverse = false;
            proxy.closeAllConnections();
        }
        await recordOffline(windows, "Salida", "000125", "2", "Registrar salida", true);
        await counts(windows, "1,1,0");
        if (phone) {
            await recordOffline(phone, "Salida", "000125", "3", "Registrar salida");
            await counts(phone, "1,0,0");
        }
        assert.deepEqual(central(), applied);

        await writeFile(portFile, String(proxy.address().port));
        if (phone) {
            await android(["reverse", "--no-rebind", endpoint, endpoint]);
            adbReverse = true;
        }
        const offlineSenders = phone ? [[windows, "0,1,1"], [phone, "0,0,1"]] : [[windows, "0,1,1"]];
        for (const [view, after] of offlineSenders) {
            await click(view, ".sync-overview button", "Enviar movimientos");
            await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=alert]') !== null"), "recibo de sincronización interrumpido");
            await click(view, ".sync-overview button", "Reintentar envío");
            await counts(view, after);
        }
        const checked = central();
        assert.equal(checked.coffee, 1);
        assert.deepEqual(checked.receipts.map(([, decision]) => decision), ["Applied", ...offlineSenders.map(() => "InsufficientStock")]);
        for (const [first, retry] of attempts.values()) assert.deepEqual(first, retry);
        const reviewDevice = phone ?? windows;
        await click(reviewDevice, "section[aria-labelledby=sync-review-title] button.secondary", "Revisar conflicto");
        await waitFor(() => reviewDevice.evaluate("Boolean(document.querySelector('#review-reason'))"), "conflicto para revisión");
        console.log("OK Las salidas registradas sin conexión quedaron para revisión tras los reintentos. El saldo confirmado siguió en 1.");
    }

    async function importFixture(view) {
        const fixture = join(folder, "inventario-validacion.csv");
        await writeFile(fixture, "SKU;Nombre;Categoría;Precio DOP;Cantidad;Unidad;Mínimo\n" +
            "SU-VALIDACION;Caja ficticia;Empaque;30;8;unidad;3");
        await click(view, ".nav-item", "Productos");
        await click(view, "button.secondary", "Importar inventario inicial");
        await waitFor(() => view.evaluate("Boolean(document.querySelector('#initial-inventory-file'))"), "selector CSV");
        const { root } = await view.command("DOM.getDocument");
        const { nodeId } = await view.command("DOM.querySelector", { nodeId: root.nodeId, selector: "#initial-inventory-file" });
        await view.command("DOM.setFileInputFiles", { nodeId, files: [fixture] });
        await click(view, ".initial-inventory button.primary", "Confirmar importación");
        await waitFor(() => view.evaluate("document.querySelector('.initial-import-result')?.textContent.includes('guardados: 1')"),
            "movimiento inicial registrado en Windows");
    }

    async function expectStock(view, sku, local, confirmed) {
        await click(view, ".nav-item", "Productos");
        await setControl(view, "#catalog-search", sku);
        await waitFor(() => view.evaluate(`[...document.querySelectorAll(".catalog-item")].some(row =>
            row.textContent.includes(${JSON.stringify(sku)}) &&
            row.querySelector('[data-stock="local"]')?.textContent.trim() === ${JSON.stringify(local)} &&
            row.querySelector('[data-stock="confirmed"]')?.textContent.trim() === ${JSON.stringify(confirmed)})`),
            `saldo de ${sku}: local ${local}, confirmado ${confirmed}`);
        await click(view, ".catalog-item", sku);
        await waitFor(() => view.evaluate(`document.querySelector('.detail-grid [data-stock="local"]')?.textContent.trim() === ${JSON.stringify(local)} &&
            document.querySelector('.detail-grid [data-stock="confirmed"]')?.textContent.trim() === ${JSON.stringify(confirmed)}`),
            `ficha de ${sku} con ambos saldos`);
        await click(view, ".connection");
    }

    async function refreshStock(view) {
        await click(view, ".sync-overview button", "Actualizar saldos");
        try {
            await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=status]')?.textContent.toLowerCase().includes('saldos confirmados')"),
                "saldo actualizado sin enviar movimientos");
        } catch (error) {
            throw new Error(await view.evaluate("document.querySelector('.sync-overview')?.innerText"), { cause: error });
        }
    }

    async function exerciseCatalogSync(windows) {
        await click(windows, ".nav-item", "Productos");
        await click(windows, ".new-button", "Nuevo producto");
        await setControl(windows, "form input[maxlength='80']", "Bolsa ficticia de papel", "change");
        await setControl(windows, "form input[maxlength='45']", "Empaque", "change");
        await click(windows, "form input[type=checkbox]");
        await setControl(windows, "form input[maxlength='24']", "000941", "change");
        await setControl(windows, "form input[inputmode=decimal]", "12.50", "change");
        await click(windows, "form button[type=submit]", "Guardar producto");
        await waitFor(() => windows.evaluate("document.querySelector('.detail-heading')?.textContent.includes('Bolsa ficticia de papel')"),
            "producto nuevo en Windows");

        await recordOffline(windows, "Entrada", "000941", "3", "Registrar entrada");
        await waitFor(() => windows.evaluate("document.querySelector('#catalog-pending')?.textContent === '1'"), "alta por compartir");
        await counts(windows, "0,0,0");
        await importFixture(windows);
        await click(windows, ".connection");
        await waitFor(() => windows.evaluate("document.querySelector('#catalog-pending')?.textContent === '2'"), "dos altas por compartir");

        await click(windows, ".sync-overview button", "Sincronizar catálogo");
        await waitFor(() => windows.evaluate("document.querySelector('.sync-overview [role=alert]') !== null"), "respuesta del alta interrumpida");
        assert.equal(catalogResponseDropped, true);
        const db = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
        try {
            assert.equal(db.prepare("SELECT COUNT(*) AS total FROM sync_catalog").get().total, 2);
            assert.equal(db.prepare("SELECT balance FROM sync_balance WHERE sku = 'SU-VALIDACION'").get().balance, 8);
            assert.equal(db.prepare("SELECT balance FROM sync_balance WHERE sku = '000941'").get().balance, 0);
            assert.equal(db.prepare("SELECT COUNT(*) AS total FROM sync_receipt").get().total, 1);
        } finally { db.close(); }

        if (phone) {
            await click(phone, ".summary-link[aria-label*=sincronización]");
            await refreshStock(phone);
            await expectStock(phone, "SU-VALIDACION", "8 unidades", "8 unidades");
            await expectStock(phone, "000941", "0 unidades", "0 unidades");
        }

        await click(windows, ".sync-overview button");
        await waitFor(() => windows.evaluate(`document.querySelector('#catalog-pending')?.textContent === '0' &&
            document.querySelector('.sync-overview [role=status]')?.textContent.toLowerCase().includes('saldos confirmados')`), "catálogo y movimientos sincronizados");
        await expectStock(windows, "SU-VALIDACION", "8 unidades", "8 unidades");
        await expectStock(windows, "000941", "3 unidades", "3 unidades");

        if (phone) {
            await refreshStock(phone);
            await expectStock(phone, "000941", "3 unidades", "3 unidades");
            await expectStock(phone, "SU-VALIDACION", "8 unidades", "8 unidades");
            await refreshStock(phone);
            await click(phone, ".nav-item", "Productos");
            await setControl(phone, "#catalog-search", "SU-VALIDACION");
            await click(phone, ".catalog-item", "SU-VALIDACION");
            await click(phone, ".actions button", "Ver historial");
            await waitFor(() => phone.evaluate(`[...document.querySelectorAll('.movements .record')].length === 1 &&
                document.querySelector('.movements .record')?.textContent.includes('Inventario inicial')`),
                "un solo movimiento inicial en el historial del Redmi");
        }

        const collision = await postToLab("/sync/catalog", {
            id: randomUUID(), device: "android-lab", actorId: "administrador-lab", opening: null,
            product: { sku: "000941", name: "Otro producto ficticio", category: "Empaque", price: 29, minimum: 0,
                unit: { symbol: "unidad", version: 1, precision: 0 }, active: true }
        }, "Administrator");
        assert.equal(collision.status, 200);
        assert.match((await collision.json()).reviewReason, /SKU ya está registrado/);
        await refreshStock(windows);
        const finalDb = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
        try {
            assert.deepEqual(finalDb.prepare("SELECT sku FROM sync_catalog ORDER BY sku").all().map(row => row.sku), ["000941", "SU-VALIDACION"]);
            assert.equal(finalDb.prepare("SELECT balance FROM sync_balance WHERE sku = 'SU-VALIDACION'").get().balance, 8);
            assert.equal(finalDb.prepare("SELECT balance FROM sync_balance WHERE sku = '000941'").get().balance, 3);
            assert.equal(finalDb.prepare("SELECT COUNT(*) AS total FROM sync_receipt").get().total, 2);
            assert.equal(finalDb.prepare("SELECT COUNT(*) AS total FROM sync_catalog_conflict").get().total, 1);
        } finally { finalDb.close(); }
        console.log(`OK ${phone ? "El Redmi recibió las altas con el mismo SKU" : "Windows publicó ambas altas"}. Reintentar no duplicó el SKU, la entrada ni el inventario inicial.`);
    }

    async function exerciseCatalogEdits(windows) {
        const sku = "SU-VALIDACION";
        const originalName = "Caja ficticia";
        const editedName = "Caja ficticia reforzada";

        async function openProduct(view, name) {
            await click(view, ".nav-item", "Productos");
            await setControl(view, "#catalog-search", sku);
            await click(view, ".catalog-item", name);
            await waitFor(() => view.evaluate(`document.querySelector('.detail-heading strong, .detail-heading h2') !== null &&
                document.querySelector('.detail-heading')?.textContent.includes(${JSON.stringify(name)})`), "ficha del mismo SKU");
        }

        async function history(view, count) {
            await click(view, ".actions button", "Ver historial");
            await waitFor(() => view.evaluate(`document.querySelector('h1')?.textContent.trim() === 'Historial' &&
                document.querySelectorAll('.movements .record details > .operation-id:first-of-type').length === ${count}`),
                "historial del producto editado");
            return view.evaluate("[...document.querySelectorAll('.movements .record')].map(row => row.querySelector('.operation-id').textContent.trim()).sort()");
        }

        function serverState() {
            const db = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
            try {
                return {
                    stock: db.prepare("SELECT balance, unit_version FROM sync_balance WHERE sku = ?").get(sku),
                    receipts: db.prepare("SELECT id, payload, balance_after FROM sync_receipt ORDER BY sequence").all(),
                    product: db.prepare("SELECT id, payload FROM sync_catalog WHERE sku = ?").get(sku),
                    edits: db.prepare("SELECT revision, payload FROM sync_catalog_edit ORDER BY revision").all()
                };
            } finally { db.close(); }
        }

        await importFixture(windows);
        await click(windows, ".connection");
        await click(windows, ".sync-overview button", "Sincronizar catálogo");
        await counts(windows, "0,1,0");
        if (phone) {
            await click(phone, ".summary-link[aria-label*=sincronización]");
            await refreshStock(phone);
        }
        const writer = phone ?? windows;
        await recordOffline(writer, "Entrada", sku, "1", "Registrar entrada");
        await click(writer, ".sync-overview button", "Enviar movimientos");
        await counts(writer, "0,2,0");
        if (phone) await refreshStock(windows);
        const before = serverState();
        assert.equal(before.stock.balance, 9);
        assert.equal(before.receipts.length, 2);
        const windowsHistoryCount = phone ? 1 : 2;
        await openProduct(windows, originalName);
        const windowsIds = await history(windows, windowsHistoryCount);
        let phoneIds;
        if (phone) {
            await openProduct(phone, originalName);
            phoneIds = await history(phone, 2);
        }

        await openProduct(windows, originalName);
        await click(windows, ".actions button", "Editar producto");
        await waitFor(() => windows.evaluate(`Boolean(document.querySelector('form input[maxlength="24"]:disabled, form select:disabled'))`),
            "SKU y unidad protegidos en la ficha compartida");
        assert.ok(await windows.evaluate(`document.querySelector('form input[maxlength="24"]').disabled && document.querySelector('form select').disabled`));
        await setControl(windows, 'form input[maxlength="80"]', editedName, "change");
        await setControl(windows, 'form input[maxlength="45"]', "Cajas reforzadas", "change");
        await setControl(windows, "form input[inputmode=decimal]", "35.50", "change");
        await withApiUnavailable(async () => {
            await click(windows, "form button[type=submit]", "Guardar producto");
            await waitFor(() => windows.evaluate(`document.querySelector('.detail-heading')?.textContent.includes(${JSON.stringify(editedName)})`),
                "edición guardada sin acceso a la API");
        });
        if (phone) {
            await openProduct(phone, originalName);
            assert.match(await phone.evaluate("document.querySelector('.detail-heading').textContent"), /SKU SU-VALIDACION/);
        }
        await click(windows, ".connection");
        await click(windows, ".sync-overview button", "Sincronizar catálogo");
        await waitFor(() => windows.evaluate("document.querySelector('.sync-overview [role=alert]') !== null"),
            "respuesta de edición interrumpida");
        assert.equal(editResponseDropped, true);
        const committed = serverState();
        assert.deepEqual(committed.stock, before.stock);
        assert.deepEqual(committed.receipts, before.receipts);
        assert.deepEqual(committed.product, before.product);
        assert.equal(committed.edits.length, 1);
        assert.equal(committed.edits[0].revision, 1);

        if (phone) {
            await click(phone, ".connection");
            await refreshStock(phone);
            await openProduct(phone, editedName);
            assert.match(await phone.evaluate("document.querySelector('.detail-grid').textContent"), /Cajas reforzadas/);
            assert.match(await phone.evaluate("document.querySelector('.detail-grid').textContent"), /35[.,]50/);
            assert.equal(await phone.evaluate("document.querySelector('.detail-grid [data-stock=local]').textContent.trim()"), "9 unidades");
            assert.deepEqual(await history(phone, 2), phoneIds);
        }

        await click(windows, ".sync-overview button", "Sincronizar catálogo");
        await waitFor(() => windows.evaluate(`document.querySelector('#catalog-pending')?.textContent === '0' &&
            document.querySelector('.sync-overview [role=status]')?.textContent.toLowerCase().includes('saldos confirmados')`),
            "recibo de la edición recuperado");
        await openProduct(windows, editedName);
        assert.deepEqual(await history(windows, windowsHistoryCount), windowsIds);
        assert.deepEqual(serverState(), committed);
        const originalProduct = JSON.parse(before.product.payload).Product;
        const stale = await postToLab("/sync/catalog/edits", {
            id: randomUUID(), registrationId: before.product.id, expectedRevision: 0,
            product: { ...originalProduct, Name: "Versión de prueba anterior" }, actorId: "administrador-lab"
        }, "Administrator");
        assert.equal(stale.status, 200);
        assert.match((await stale.json()).reviewReason, /otro equipo/);
        assert.deepEqual(serverState(), committed);
        console.log(`OK ${phone ? "El Redmi recibió la ficha editada" : "La API conservó la ficha editada"}. Se mantuvieron el SKU, las 9 unidades y el historial. Una versión anterior quedó para revisión.`);
    }

    async function exerciseCatalogReview(windows) {
        const sharedSku = "SU-VALIDACION";
        const heldSku = "000941";
        const emptySku = "000942";
        const casesPath = "/sync/catalog/reviews";
        const casesPanel = "section[aria-labelledby=catalog-conflicts-title]";
        const caseRow = sku => `[data-catalog-sku="${sku}"]`;
        const goSync = view => click(view, ".connection, .summary-link[aria-label*=sincronización]");

        async function changeProduct(view, sku, name, create = false) {
            await click(view, ".nav-item", "Productos");
            if (create) {
                await click(view, ".new-button", "Nuevo producto");
                await setControl(view, 'form input[maxlength="45"]', "Empaque", "change");
                await click(view, "form input[type=checkbox]");
                await setControl(view, 'form input[maxlength="24"]', sku, "change");
                await setControl(view, "form input[inputmode=decimal]", "10", "change");
            } else {
                await setControl(view, "#catalog-search", sku);
                await click(view, ".catalog-item", sku);
                await click(view, ".actions button", "Editar producto");
            }
            await setControl(view, 'form input[maxlength="80"]', name, "change");
            await click(view, "form button[type=submit]", "Guardar producto");
            await waitFor(() => view.evaluate(`document.querySelector('.detail-heading')?.textContent.includes(${JSON.stringify(name)})`),
                `ficha ${name} guardada en el dispositivo`);
        }

        async function openCase(view, sku, status) {
            await waitFor(() => view.evaluate(`(() => {
                const row = document.querySelector('${caseRow(sku)}');
                const button = row?.querySelector(':scope > button');
                if (row?.dataset.catalogStatus !== '${status}' || !button || button.disabled) return false;
                if (button.getAttribute('aria-expanded') === 'true') return Boolean(row.querySelector('.detail-grid'));
                button.click();
                return false;
            })()`), `comparación visible para ${sku} (${status})`);
        }

        async function decide(view, label, reason) {
            await setControl(view, "#catalog-review-reason", reason);
            await click(view, casesPanel + " .actions button", label);
        }

        async function expectHistory(view, sku, expected) {
            await waitFor(() => view.evaluate(`document.querySelector('${caseRow(sku)} .catalog-review-history')?.textContent
                .includes(${JSON.stringify(expected)})`), expected);
        }

        function registry(directory = folder) {
            const db = new DatabaseSync(join(directory, "servidor.db"), { readOnly: true });
            try {
                return {
                    stock: db.prepare("SELECT * FROM sync_balance ORDER BY sku").all(),
                    receipts: db.prepare("SELECT * FROM sync_receipt ORDER BY sequence").all(),
                    products: db.prepare("SELECT * FROM sync_catalog ORDER BY sku").all(),
                    edits: db.prepare("SELECT * FROM sync_catalog_edit ORDER BY revision").all(),
                    cases: db.prepare("SELECT * FROM sync_catalog_conflict ORDER BY id").all(),
                    events: db.prepare("SELECT * FROM sync_catalog_review_event ORDER BY sequence").all()
                };
            } finally { db.close(); }
        }

        await importFixture(windows);
        await goSync(windows);
        await click(windows, ".sync-overview button", "Sincronizar catálogo");
        await counts(windows, "0,1,0");
        await goSync(phone);
        await refreshStock(phone);

        await unlink(portFile);
        await android(["reverse", "--remove", endpoint]);
        adbReverse = false;
        proxy.closeAllConnections();
        await Promise.all([
            (async () => {
                await changeProduct(windows, sharedSku, "Caja editada en PC");
                await changeProduct(windows, heldSku, "Caja oficial con SKU repetido", true);
                await changeProduct(windows, emptySku, "Ficha oficial sin inventario", true);
            })(),
            (async () => {
                await changeProduct(phone, sharedSku, "Caja editada en Redmi");
                await changeProduct(phone, heldSku, "Caja local con movimientos", true);
                await changeProduct(phone, emptySku, "Ficha competidora sin historial", true);
            })()
        ]);
        await recordOffline(phone, "Entrada", heldSku, "2", "Registrar entrada");

        await writeFile(portFile, String(proxy.address().port));
        await android(["reverse", "--no-rebind", endpoint, endpoint]);
        adbReverse = true;
        await click(windows, ".connection");
        for (const [view, device] of [[windows, "PC"], [phone, "Redmi"]]) {
            await click(view, ".sync-overview button", "Sincronizar catálogo");
            try {
                await waitFor(() => view.evaluate(`document.querySelector('#catalog-pending')?.textContent === '0' &&
                    document.querySelector('.sync-overview [role=status]')?.textContent.toLowerCase().includes('saldos confirmados')`),
                    `catálogo sincronizado en ${device}`);
            } catch (error) {
                throw new Error(`${device}: ${await view.evaluate("document.querySelector('.sync-overview')?.innerText")}`, { cause: error });
            }
        }
        await waitFor(() => phone.evaluate("document.querySelectorAll('[data-catalog-case]').length === 3"),
            "los tres casos aparecen en el Redmi");
        const before = registry();
        assert.equal(before.products.length, 3);
        assert.equal(before.cases.length, 3);
        assert.equal(before.receipts.length, 1, "Solo se aplicó la apertura original");
        assert.equal(before.edits.length, 1);

        await openCase(phone, sharedSku, "open");
        assert.equal(await phone.evaluate("document.querySelector('#catalog-review-reason')"), null);
        const cases = await (await callLab(casesPath, "Administrator")).json();
        const editCase = cases.find(item => item.proposed.sku === sharedSku);
        assert.ok(editCase);
        const command = { operationId: randomUUID(), expectedEvents: 0, expectedRevision: 1, action: 2, reason: "Prueba de permisos" };
        assert.equal((await postToLab(`${casesPath}/${editCase.id}`, command, "Approver")).status, 403);

        await click(windows, casesPanel + " .catalog-refresh");
        await openCase(windows, sharedSku, "open");
        assert.match(await windows.evaluate(`document.querySelector('${caseRow(sharedSku)}').textContent`),
            /Caja editada en Redmi[\s\S]*Caja editada en PC/);
        const newer = await postToLab("/sync/catalog/edits", {
            id: randomUUID(), registrationId: editCase.serverRegistrationId, expectedRevision: 1,
            product: { ...editCase.serverProduct, name: "Caja revisada en PC" }, actorId: "administrador-lab"
        }, "Administrator");
        assert.equal((await newer.json()).revision, 2);
        await decide(windows, "Aplicar ficha propuesta", "Comparación anterior");
        await waitFor(() => windows.evaluate(`document.querySelector('${casesPanel} [role=alert]')?.textContent.includes('ficha del servidor cambió')`),
            "la decisión sobre una versión anterior quedó bloqueada");

        await click(phone, ".session-exit", "Cerrar sesión");
        await signInDesktop(phone, "Reviewer");
        await goSync(phone);
        await click(phone, casesPanel + " .catalog-refresh");
        await waitFor(() => phone.evaluate(`document.querySelector('${casesPanel}')?.textContent.includes('Caja editada en Redmi')`),
            "casos disponibles para el revisor");
        await openCase(phone, sharedSku, "open");
        await waitFor(() => phone.evaluate(`document.querySelector('${caseRow(sharedSku)}')?.textContent.includes('Caja revisada en PC')`),
            "comparación con la versión central vigente");
        await decide(phone, "Aplicar ficha propuesta", "Ficha de Redmi contrastada");
        await waitFor(() => phone.evaluate(`document.querySelector('${casesPanel} [role=alert]')?.textContent.includes('sin confirmar')`),
            "respuesta de la decisión interrumpida");
        const accepted = registry();
        assert.equal(accepted.events.length, 1);
        assert.equal(accepted.edits.length, 3);
        await click(phone, casesPanel + " .actions button", "Reintentar decisión");
        await expectHistory(phone, sharedSku, "Ficha de Redmi contrastada");
        assert.equal(reviewAttempts.length, 2);
        assert.deepEqual(reviewAttempts[0], reviewAttempts[1]);
        assert.deepEqual(registry(), accepted);
        await expectStock(phone, sharedSku, "8 unidades", "8 unidades");

        await click(windows, casesPanel + " .catalog-refresh");
        await openCase(windows, heldSku, "open");
        assert.match(await windows.evaluate(`document.querySelector('${caseRow(heldSku)}').textContent`),
            /Caja local con movimientos[\s\S]*Caja oficial con SKU repetido/);
        await decide(windows, "Mantener abierto", "Hay movimientos locales pendientes de conciliar");
        await expectHistory(windows, heldSku, "Hay movimientos locales pendientes de conciliar");
        await openCase(windows, emptySku, "open");
        await decide(windows, "Conservar ficha del servidor", "La otra ficha se conserva como propuesta");
        await expectHistory(windows, emptySku, "La otra ficha se conserva como propuesta");
        await refreshStock(phone);
        await expectStock(phone, heldSku, "2 unidades", "Sin confirmar");
        await expectStock(phone, emptySku, "0 unidades", "0 unidades");
        await click(phone, ".nav-item", "Productos");
        await setControl(phone, "#catalog-search", emptySku);
        assert.match(await phone.evaluate("document.querySelector('.catalog-item')?.textContent"), /Ficha oficial sin inventario/);
        const resolved = registry();
        assert.deepEqual(resolved.products, before.products);
        assert.deepEqual(resolved.stock, before.stock);
        assert.deepEqual(resolved.receipts, before.receipts);
        assert.equal(resolved.events.length, 3);
        console.log("OK PC y Redmi conservaron las dos fichas en conflicto. Se bloqueó una revisión desactualizada y el reintento registró una sola decisión.");

        await unlink(portFile);
        await recordOffline(windows, "Entrada", "000126", "0,25", "Registrar entrada");
        await counts(windows, "1,1,0");
        const { recoveredWindows, recoveredDirectory } = await restorePair(windows);
        assert.deepEqual(registry(recoveredDirectory), resolved);
        await goSync(recoveredWindows);
        await counts(recoveredWindows, "1,1,0");
        await openCase(recoveredWindows, heldSku, "open");
        await expectHistory(recoveredWindows, heldSku, "Hay movimientos locales pendientes de conciliar");
        await goSync(phone);
        await openCase(phone, sharedSku, "closed");
        await expectHistory(phone, sharedSku, "Ficha de Redmi contrastada");
        await expectStock(phone, heldSku, "2 unidades", "Sin confirmar");
        await click(recoveredWindows, ".sync-overview button", "Enviar movimientos");
        await counts(recoveredWindows, "0,2,0");
        await refreshStock(recoveredWindows);
        const recovered = registry(recoveredDirectory);
        assert.deepEqual(recovered.edits, resolved.edits);
        assert.deepEqual(recovered.cases, resolved.cases);
        assert.deepEqual(recovered.events, resolved.events);
        assert.deepEqual(recovered.receipts.slice(0, resolved.receipts.length), resolved.receipts);
        assert.equal(recovered.receipts.length, resolved.receipts.length + 1);
        assert.equal(recovered.stock.find(row => row.sku === "000126").balance, 25);
        console.log("OK Respaldo cifrado restaurado en otra sesión de PC y Redmi. Se conservaron los casos abiertos, las decisiones, el historial y los pendientes; el pendiente autorizado se aplicó una sola vez.");
    }

    async function exercisePilot(windows) {
        const syncLink = ".connection, .summary-link[aria-label*=sincronización]";
        const syncNow = ".sync-overview button";
        const conflictPanel = "section[aria-labelledby=sync-review-title]";
        const requestReason = "Recuento ficticio de cierre de jornada";
        const approvalReason = "Recuento ficticio cotejado por otra cuenta";
        const goSync = view => click(view, syncLink);

        async function switchProfile(view, profile) {
            await click(view, ".session-exit", "Cerrar sesión");
            await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"),
                "sesión anterior cerrada");
            await signInDesktop(view, profile);
        }

        async function changeMovementPermission(view, allowed, version) {
            await click(view, ".nav-item", "Usuarios");
            await setControl(view, "#permissions-user", "revisor-lab", "change");
            await waitFor(() => view.evaluate(`document.querySelector('#permission-record')?.checked === ${!allowed} &&
                document.querySelector('#permissions-user')?.value === 'revisor-lab'`), "permiso anterior visible");
            await click(view, "#permission-record");
            await click(view, ".users-panel button", "Guardar permisos");
            await waitFor(() => view.evaluate(`[...document.querySelectorAll('.users-panel .users-version')].some(row =>
                row.textContent.trim() === 'Versión de permisos ${version}')`), "revocación o restitución confirmada");
        }

        await Promise.all([goSync(windows), goSync(phone)]);
        await Promise.all([refreshStock(windows), refreshStock(phone)]);
        const baseline = central();
        assert.deepEqual(baseline, { coffee: 5, rice: 0, receipts: [] });

        await unlink(portFile);
        await recordOffline(windows, "Entrada", "000126", "0,25", "Registrar entrada");
        await counts(windows, "1,0,0");
        await writeFile(portFile, String(proxy.address().port));
        await android(["reverse", "--remove", endpoint]);
        adbReverse = false;
        proxy.closeAllConnections();
        await changeMovementPermission(windows, false, 1);
        await recordOffline(phone, "Salida", "000125", "2", "Registrar salida");
        await counts(phone, "1,0,0");
        assert.deepEqual(central(), baseline);
        console.log("OK La PC guardó la entrada fraccionaria. El Redmi desconectado guardó la salida con el último permiso que conocía.");

        await unlink(portFile);
        windows = await reopenDevices(windows);
        await Promise.all([assertInventoryOpen(windows, "Windows"), assertInventoryOpen(phone, "Redmi")]);
        await Promise.all([goSync(windows), goSync(phone)]);
        await Promise.all([counts(windows, "1,0,0"), counts(phone, "1,0,0")]);
        await writeFile(portFile, String(proxy.address().port));
        await android(["reverse", "--no-rebind", endpoint, endpoint]);
        adbReverse = true;
        await Promise.all([click(windows, syncNow, "Enviar movimientos"), click(phone, syncNow, "Enviar movimientos")]);
        await Promise.all([counts(windows, "0,1,0"), counts(phone, "0,0,1")]);
        await waitFor(() => phone.evaluate(`document.querySelector('${conflictPanel}')?.textContent.includes('Cambió el permiso')`),
            "salida revocada visible para revisión");
        const resumed = central();
        assert.equal(resumed.rice, 25);
        assert.equal(resumed.coffee, 5);
        assert.deepEqual(resumed.receipts.map(row => row[1]).sort(), ["Applied", "PermissionChanged"]);
        console.log("OK Al volver a conectar, ambas colas sobrevivieron al cierre. La entrada se aplicó y la salida revocada quedó retenida.");

        await changeMovementPermission(windows, true, 2);
        await switchProfile(phone, "Reviewer");
        await goSync(phone);
        await click(phone, conflictPanel + " button.secondary", "Revisar conflicto");
        await setControl(phone, "#review-physical", "4");
        await setControl(phone, "#review-reason", requestReason);
        await click(phone, ".review-panel button", "Solicitar ajuste");
        await reviewStatus(phone, "Ajuste solicitado");
        assert.equal(central().coffee, 5);
        await click(phone, ".nav-item", "Ajustes");
        await registerState(phone, requestReason, "Pendiente");
        await openAdjustment(phone, requestReason);
        await waitFor(() => phone.evaluate("Boolean(document.querySelector('.adjustment-item[open] .register-decision button'))"),
            "controles del solicitante en el Redmi");
        assert.deepEqual(await phone.evaluate("[...document.querySelectorAll('.adjustment-item[open] .register-decision button')].map(b => b.textContent.trim())"),
            ["Cancelar solicitud"]);

        await switchProfile(windows, "Approver");
        await click(windows, ".nav-item", "Ajustes");
        await registerState(windows, requestReason, "Pendiente");
        await openAdjustment(windows, requestReason);
        await setControl(windows, ".register-decision textarea", approvalReason);
        await click(windows, ".register-decision button", "Aprobar y aplicar");
        await registerState(windows, requestReason, "Aprobada");

        await click(phone, ".nav-item", "Auditoría");
        await waitFor(() => phone.evaluate(`document.querySelector('.audit-events')?.textContent.includes(${JSON.stringify(approvalReason)})`),
            "aprobación visible en Auditoría del Redmi");
        await waitFor(() => phone.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), "auditoría sin desbordamiento de página");
        const history = await phone.evaluate("document.querySelector('.audit-events').textContent");
        assert.match(history, /Revisor autorizado de prueba/);
        assert.match(history, /Aprobador autorizado de prueba/);
        assert.equal(central().coffee, 4);
        assert.equal(central().rice, 25);
        const db = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
        try {
            const retained = resumed.receipts.find(row => row[1] === "PermissionChanged")[0];
            assert.equal(db.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 1);
            assert.deepEqual(db.prepare("SELECT payload FROM sync_receipt WHERE id = ?").all(retained)
                .map(row => JSON.parse(row.payload).Authorization.UserId), ["revisor-lab"]);
        } finally { db.close(); }
        console.log("OK El Redmi solicitó el ajuste, otra cuenta lo aprobó en la PC y el Redmi mostró ambas identidades en Auditoría. Se aplicó un solo ajuste.");
    }

    async function exercisePilotCatalog(windows) {
        const sku = "000125";
        const inventory = ".catalog-item";
        const readMetrics = `Object.fromEntries([...document.querySelectorAll('[data-overview-count]')]
            .map(node => [node.dataset.overviewCount, Number(node.textContent)]))`;
        await click(phone, ".summary-link[aria-label*=sincronización]");
        await refreshStock(phone);
        await click(phone, ".nav-item", "Inicio");
        await waitFor(() => phone.evaluate("Boolean(document.querySelector('[data-overview-count=low]'))"), "panel del Redmi");
        const baseline = await phone.evaluate(readMetrics);
        assert.ok(baseline.low >= 1);
        await android(["reverse", "--remove", endpoint]);
        adbReverse = false;
        proxy.closeAllConnections();

        await recordOffline(phone, "Entrada", sku, "1", "Registrar entrada");
        await expectStock(phone, sku, "6 bolsas", "5 bolsas");
        await click(phone, ".nav-item", "Inicio");
        await waitFor(() => phone.evaluate(`(() => {
            const counts = ${readMetrics};
            return counts.low === ${baseline.low - 1} && counts.entries === ${baseline.entries + 1};
        })()`), "reposición local reflejada en el panel del Redmi");
        await recordOffline(phone, "Salida", sku, "1", "Registrar salida");
        await expectStock(phone, sku, "5 bolsas", "5 bolsas");
        await click(phone, ".nav-item", "Inicio");
        await waitFor(() => phone.evaluate(`(() => {
            const counts = ${readMetrics};
            return counts.low === ${baseline.low} && counts.exits === ${baseline.exits + 1};
        })()`), "alerta al alcanzar el mínimo en el Redmi");
        await click(phone, ".nav-item", "Productos");
        await setControl(phone, "#catalog-search", "cafe");
        await setControl(phone, "#catalog-category", "Alimentos", "change");
        await setControl(phone, "#catalog-stock", "Low", "change");
        await waitFor(() => phone.evaluate(`document.querySelectorAll('${inventory}').length === 1 &&
            document.querySelector('${inventory}')?.textContent.includes('Café molido')`), "búsqueda sin tilde y filtros combinados en Android");
        await click(phone, inventory, "Café molido");
        await click(phone, ".actions button", "Ver historial");
        await waitFor(() => phone.evaluate("document.querySelectorAll('.movements .record').length >= 2"), "historial del producto en Android");

        await android(["reverse", "--no-rebind", endpoint, endpoint]);
        adbReverse = true;
        await click(phone, ".connection");
        await click(phone, ".sync-overview button", "Enviar movimientos");
        await counts(phone, "0,2,0");
        await click(windows, ".summary-link[aria-label*=sincronización]");
        await refreshStock(windows);
        await expectStock(windows, sku, "5 bolsas", "5 bolsas");
        const recorded = central();
        assert.equal(recorded.coffee, 5);
        assert.deepEqual(recorded.receipts.map(row => row[1]), ["Applied", "Applied"]);
        console.log("OK El Redmi reflejó la reposición y la salida en el panel, alertó al alcanzar el mínimo y combinó búsqueda y filtros sin API. La PC confirmó el mismo saldo tras sincronizar.");
    }

    async function exerciseInterface(windows) {
        const stage = process.env.STOCKUP_UI_BASELINE === "1" ? "antes" : "despues";
        const output = process.env.STOCKUP_UI_EVIDENCE;
        const snapshot = async (view, name) => {
            if (!output) return;
            if (view === phone) return capturePhone(output, `${stage}-${name}`);
            const shot = await view.command("Page.captureScreenshot", { format: "png" });
            await writeFile(join(output, `${stage}-${name}.png`), Buffer.from(shot.data, "base64"));
        };
        if (output) await mkdir(output, { recursive: true });
        if (stage === "despues") await snapshot(windows, "Windows-inicio");
        await snapshot(phone, "Redmi-inicio");
        const dimensions = await phone.evaluate(`(() => {
            const title = document.querySelector('.page-title').getBoundingClientRect();
            const actions = document.querySelector('.toolbar-actions').getBoundingClientRect();
            return { width: innerWidth, page: document.documentElement.scrollWidth, heading: title.width,
                toolbar: actions.width, overlap: actions.left < title.right && actions.top < title.bottom,
                inventoryTop: document.querySelector('.dashboard-stock').getBoundingClientRect().top, height: innerHeight,
                tabs: [...document.querySelectorAll('.rail .nav-item')].filter(button => button.getClientRects().length).length };
        })()`);
        console.log("Redmi", stage, dimensions);
        if (stage === "antes") return;
        await checkInterface(windows, phone, dimensions, snapshot);
    }

    async function capturePhone(directory, name) {
        if (!directory) return;
        const focus = (await android(["shell", "dumpsys", "window"])).split(/\r?\n/)
            .find(line => line.includes("mCurrentFocus"));
        if (!focus?.includes(androidPackage + "/")) return;
        const shot = await android(["exec-out", "screencap", "-p"], "", true);
        await writeFile(join(directory, `${name}.png`), shot);
    }

    async function exerciseWorkspaceReview(windows, result) {
        const output = process.env.STOCKUP_UI_EVIDENCE;
        if (output) await mkdir(output, { recursive: true });
        const conflict = "section[aria-labelledby=sync-review-title]";
        const conflictId = result.receipts.find(([, decision]) => decision === "InsufficientStock")[0];

        for (const view of [windows, phone]) {
            assert.equal(await view.evaluate("document.querySelector('.sync-help').open"), false);
            assert.equal(await view.evaluate("document.querySelector('[aria-labelledby=sync-applied-title]').open"), false);
            assert.equal(await view.evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
        }
        assert.ok(await phone.evaluate(`document.querySelector('${conflict} .sync-row-action button').getClientRects().length > 0`));
        assert.match(await phone.evaluate(`document.querySelector('${conflict}').innerText`), /diferir del inventario físico/);
        await click(phone, ".sync-help>summary");
        await waitFor(() => phone.evaluate("document.querySelector('.sync-help').open"), "consulta y recibos disponibles");
        assert.notEqual(await phone.evaluate("document.querySelector('#confirmed-stock-at').textContent.trim()"), "Sin consultar");
        await click(phone, ".sync-help>summary");
        await phone.evaluate("window.scrollTo(0, 0)");
        await capturePhone(output, "Redmi-sincronizacion");

        await click(phone, ".nav-item", "Historial");
        await waitFor(() => phone.evaluate("document.querySelector('.movements .movement-detail') !== null"), "historial local en el Redmi");
        assert.ok(await phone.evaluate("[...document.querySelectorAll('.movements .movement-detail')].every(row => !row.open)"));
        await click(phone, ".history-options>summary", "Filtros");
        await setControl(phone, "select[aria-label='Tipo de movimiento']", "Exit", "change");
        await waitFor(() => phone.evaluate(`document.querySelectorAll('.movements .record').length === 1 &&
            document.querySelector('.movement-detail>summary').innerText.includes('En conflicto')`), "filtro de salidas");
        const heading = await phone.evaluate("document.querySelector('.movement-detail>summary').innerText");
        assert.match(heading, /Café molido[\s\S]*Salida[\s\S]*3 bolsas/);
        assert.ok(!heading.includes(conflictId));
        await click(phone, ".movement-detail>summary", "Café molido");
        await waitFor(() => phone.evaluate(`document.querySelector('.movement-detail[open] .operation-id')?.textContent.includes(${JSON.stringify(conflictId)})`), "recibo original y datos técnicos accesibles");
        assert.match(await phone.evaluate("document.querySelector('.movement-detail[open]').innerText"), /excede el saldo/);
        await click(phone, ".movement-detail>summary", "Café molido");
        await click(phone, ".history-tools>button", "Limpiar filtros");
        await waitFor(() => phone.evaluate("document.querySelectorAll('.movements .record').length === 3"), "historial completo tras limpiar");
        await click(phone, ".history-options>summary", "Filtros");
        await phone.evaluate("window.scrollTo(0, 0)");
        await capturePhone(output, "Redmi-historial");

        await click(phone, ".nav-item", "Usuarios");
        await waitFor(() => phone.evaluate("document.querySelector('.users-panel fieldset')?.disabled"), "operador en modo consulta");
        assert.equal(await phone.evaluate("document.querySelector('.users-panel button.primary')"), null);
        await click(phone, ".session-exit", "Cerrar sesión");
        await signInDesktop(phone, "Administrator");
        await click(phone, ".nav-item", "Usuarios");
        await setControl(phone, "#permissions-user", "revisor-lab", "change");
        await waitFor(() => phone.evaluate(`document.querySelector('#permissions-user')?.value === 'revisor-lab' &&
            document.querySelector('.users-account-status').innerText.includes('Operador')`), "cuenta activa y rol a la vista");
        assert.equal(await phone.evaluate("document.querySelector('.users-account-details').open"), false);
        assert.ok(await phone.evaluate("document.querySelector('#permission-record').getClientRects().length > 0"));
        await openUserAccountDetails(phone);
        await click(phone, ".users-panel button", "Editar usuario");
        await waitFor(() => phone.evaluate("document.activeElement?.matches('.account-editor h3')"), "foco en el editor de cuenta");
        const name = "Operador de revisión ficticio";
        await setControl(phone, "#account-name", name);
        await click(phone, ".account-editor button", "Guardar usuario");
        await waitFor(() => phone.evaluate(`document.querySelector('#permissions-user option:checked')?.textContent.includes(${JSON.stringify(name)})`),
            "edición del usuario confirmada en el Redmi");
        await capturePhone(output, "Redmi-usuarios");

        await click(windows, ".nav-item", "Usuarios");
        await setControl(windows, "#permissions-user", "revisor-lab", "change");
        await waitFor(() => windows.evaluate(`document.querySelector('#permissions-user option:checked')?.textContent.includes(${JSON.stringify(name)})`),
            "edición verificada desde Windows");
        await click(windows, ".users-panel button", "Ver Auditoría");
        await waitFor(() => windows.evaluate(`document.querySelector('.audit-table tbody')?.textContent.includes(${JSON.stringify(name)})`),
            "cambio en Auditoría");
        assert.deepEqual(central(), result);
        console.log("OK Sincronización conserva el conflicto y los reintentos; Historial mantiene filtros y recibo; Usuarios distingue consulta de edición y registra el cambio en Auditoría.");
    }

    async function withoutPhoneNetwork(test) {
        const radios = [["wifi_on", "wifi"], ["mobile_data", "data"]];
        const previous = await Promise.all(radios.map(async ([setting, service]) => ({
            setting, service, state: await android(["shell", "settings", "get", "global", setting])
        })));
        assert.ok(previous.every(radio => /^[01]$/.test(radio.state)), "Estado inicial de las radios comprobado");
        const changed = [];
        try {
            for (const radio of previous.filter(radio => radio.state === "1")) {
                changed.push(radio);
                await android(["shell", "svc", radio.service, "disable"]);
            }
            await waitFor(() => phone.evaluate(`(() => {
                const icon = document.querySelector('.connection.network-unavailable');
                const slash = icon?.querySelector('.network-slash');
                return icon?.getAttribute('aria-label').includes('Sin conexión') && slash?.getBoundingClientRect().width > 0;
            })()`), "Wi-Fi tachado en el Redmi sin conexión");
            await test();
        } finally {
            for (const radio of changed.reverse())
                await android(["shell", "svc", radio.service, "enable"]);
            await waitFor(async () => {
                const current = await Promise.all(previous.map(radio => android(["shell", "settings", "get", "global", radio.setting])));
                return current.every((state, index) => state === previous[index].state);
            }, "Wi-Fi y datos móviles restaurados a sus valores originales");
        }
    }

    async function verifyPhoneNetworkIcon(output) {
        const online = () => phone.evaluate("Boolean(document.querySelector('.connection.network-online:not(:has(.network-slash))'))");
        await waitFor(online, "Wi-Fi verde con conexión");
        await withoutPhoneNetwork(async () => {
            await capturePhone(output, "Redmi-wifi-tachado");
            console.log("OK El Redmi perdió la conexión y StockUp mostró el Wi-Fi tachado.");
        });
        await waitFor(online, "Wi-Fi verde al reconectar");
        console.log("OK Se restauraron los ajustes originales de red y el icono volvió a mostrarse verde.");
    }

    async function exerciseCompactScreens(windows) {
        const output = process.env.STOCKUP_UI_EVIDENCE;
        if (output) await mkdir(output, { recursive: true });

        await click(phone, ".primary-nav .nav-item", "Productos");
        await waitFor(() => phone.evaluate("document.querySelector('.catalog-item [data-stock=local]') !== null"), "Productos en el Redmi");
        assert.equal(await phone.evaluate("document.querySelector('.catalog-filter-options').open"), false);
        await capturePhone(output, "Redmi-productos");
        await setControl(phone, "#catalog-search", "cafe");
        await click(phone, ".catalog-filter-options>summary", "Filtros");
        await setControl(phone, "#catalog-stock", "Low", "change");
        await waitFor(() => phone.evaluate(`document.querySelectorAll('.catalog-item').length === 1 &&
            document.querySelector('.catalog-item').textContent.includes('Café molido') &&
            document.querySelector('.catalog-item .state-pill').textContent.includes('Stock bajo')`), "búsqueda y estado combinados");
        await click(phone, ".catalog-filter-options>summary", "Filtros");
        await capturePhone(output, "Redmi-productos-filtrados");
        await click(phone, ".catalog-item", "Café molido");
        await waitFor(() => phone.evaluate("document.querySelector('.detail-grid')?.textContent.includes('Precio de venta')"), "precio disponible en la ficha");

        const reason = "Recuento ficticio de arroz";
        const decision = "Verifiqué el recuento ficticio";
        const rice = { symbol: "kg", version: 1, precision: 2 };
        const coffee = { symbol: "bolsa", version: 1, precision: 0 };
        const approved = await createConflict("000126", rice, 40);
        const requestId = await requestAdjustment(approved, 0, "1,25", 0, rice, reason);
        const pending = await createConflict("000125", coffee, 6);
        await requestAdjustment(pending, 0, "4", 5, coffee, "Verificar el recuento de café");

        await click(phone, ".nav-item", "Ajustes");
        await registerState(phone, reason, "Pendiente");
        await capturePhone(output, "Redmi-ajustes");
        await openAdjustment(phone, reason);
        assert.ok(!(await phone.evaluate(`document.querySelector('[data-request-id="${requestId}"]>summary').textContent`)).includes(reason));
        assert.equal(await phone.evaluate(`document.querySelector('[data-request-id="${requestId}"] .adjustment-reference').open`), false);
        assert.match(await phone.evaluate(`document.querySelector('[data-request-id="${requestId}"] .adjustment-preview').textContent`), /Saldo al solicitar[\s\S]*Recuento físico/);
        await setControl(phone, `[data-request-id="${requestId}"] .register-decision textarea`, decision);
        await click(phone, `[data-request-id="${requestId}"] .register-decision button`, "Aprobar y aplicar");
        await registerState(phone, reason, "Aprobada");
        await setControl(phone, "#adjustment-status", "Approved", "change");
        await waitFor(() => phone.evaluate("document.querySelectorAll('.adjustment-item').length === 1"), "filtro de aprobadas");
        const amountDetails = `[data-request-id="${requestId}"] .review-event-data`;
        assert.equal(await phone.evaluate(`document.querySelector('${amountDetails}').open`), false);
        await click(phone, amountDetails + ">summary", "Datos del movimiento");
        await waitFor(() => phone.evaluate(`document.querySelector('${amountDetails}').open`), "cantidades históricas desplegables");
        await click(phone, amountDetails + ">summary", "Datos del movimiento");
        await capturePhone(output, "Redmi-ajuste-detalle");

        await click(phone, ".nav-item", "Auditoría");
        await waitFor(() => phone.evaluate("document.querySelectorAll('.audit-events .audit-record').length === 3"), "eventos de auditoría en formato móvil");
        assert.equal(await phone.evaluate("document.querySelector('.audit-scroll').getClientRects().length"), 0);
        assert.equal(await phone.evaluate("document.documentElement.scrollWidth <= document.documentElement.clientWidth"), true);
        await click(phone, ".audit-filter-options>summary", "Filtros");
        await setControl(phone, "#audit-user", "id:administrador-lab", "change");
        await setControl(phone, "#audit-action", "ApproveAdjustment", "change");
        await waitFor(() => phone.evaluate("document.querySelectorAll('.audit-events .audit-record').length === 1"), "filtros de Auditoría combinados");
        await click(phone, ".audit-events summary", "Aprobación");
        await waitFor(() => phone.evaluate(`document.querySelector('.audit-events details[open] .audit-description')?.textContent === ${JSON.stringify(decision)}`),
            "motivo de aprobación desplegado");
        assert.match(await phone.evaluate("document.querySelector('.audit-events details[open] .audit-reference').textContent"), new RegExp(requestId));
        await click(phone, ".audit-filter-options>summary", "Filtros");
        await capturePhone(output, "Redmi-auditoria");

        await windows.command("Emulation.setDeviceMetricsOverride", { width: 1120, height: 800, deviceScaleFactor: 1, mobile: false });
        await click(windows, ".nav-item", "Auditoría");
        await waitFor(() => windows.evaluate("document.querySelectorAll('.audit-table tbody tr').length === 3"), "tabla de auditoría en Windows");
        assert.ok(await windows.evaluate("document.querySelector('.audit-table').getClientRects().length > 0"));
        const result = central();
        assert.equal(result.rice, 125);
        assert.equal(result.coffee, 5);
        console.log("OK Productos conservó el saldo y el estado. Ajustes aplicó una sola aprobación y Auditoría mantuvo el motivo y la referencia.");
    }

    async function checkInterface(windows, mobile, initialDimensions, snapshot) {
        const menu = "#stockup-menu";
        const trigger = ".workspace-menu-trigger";
        assert.ok(await mobile.evaluate("matchMedia('(max-width: 750px)').matches"), "Redmi en orientación vertical");
        assert.equal(initialDimensions.tabs, 3);
        assert.equal(initialDimensions.overlap, false);
        assert.equal(initialDimensions.page, initialDimensions.width);
        assert.ok(initialDimensions.inventoryTop < initialDimensions.height * 0.55, "El inventario queda en la primera mitad de Inicio");

        async function checkHeader(view) {
            const state = await view.evaluate(`(() => {
                const title = document.querySelector('.page-title').getBoundingClientRect();
                const actions = document.querySelector('.toolbar-actions').getBoundingClientRect();
                const network = document.querySelector('.connection');
                const rail = document.querySelector('.rail');
                const syncLabel = document.querySelector('.secondary-nav .nav-item span:last-child');
                const labelText = document.createRange();
                labelText.selectNodeContents(syncLabel);
                return {
                    overlap: actions.left < title.right && actions.top < title.bottom,
                    overflows: document.documentElement.scrollWidth > innerWidth,
                    railOverflows: rail.scrollWidth > rail.clientWidth,
                    syncLabelLines: labelText.getClientRects().length,
                    text: network.textContent.trim(), label: network.getAttribute('aria-label'),
                    connected: network.matches('.network-online'), crossed: Boolean(network.querySelector('.network-slash')),
                    signOutInHeader: Boolean(document.querySelector('.page-header .session-exit')),
                    font: getComputedStyle(document.body).fontFamily,
                    errorVisible: getComputedStyle(document.querySelector('#blazor-error-ui')).display !== 'none'
                };
            })()`);
            assert.equal(state.overlap, false);
            assert.equal(state.overflows, false);
            assert.equal(state.railOverflows, false);
            assert.ok(state.syncLabelLines <= 1, "Sincronización cabe en una línea en la barra lateral");
            assert.equal(state.text, "");
            assert.match(state.label, /Estado de red.+Ver sincronización/);
            assert.notEqual(state.connected, state.crossed);
            assert.equal(state.signOutInHeader, false);
            assert.equal(state.errorVisible, false);
            assert.match(state.font, /^Inter/);
            const font = await view.command("Runtime.evaluate", {
                expression: "document.fonts.load('600 15px Inter').then(fonts => fonts.length > 0 && fonts[0].status === 'loaded')",
                awaitPromise: true, returnByValue: true
            });
            assert.equal(font.result.value, true, "Inter empaquetada y cargada por el WebView");
        }

        async function openMenu(view) {
            await view.evaluate(`document.querySelector('${trigger}').focus()`);
            await click(view, trigger);
            await waitFor(() => view.evaluate(`document.querySelector('${menu}').matches(':modal') &&
                document.querySelector('${menu}').contains(document.activeElement)`), "foco dentro del menú modal");
        }

        await Promise.all([checkHeader(windows), checkHeader(mobile)]);
        assert.equal(await mobile.evaluate("Boolean(document.querySelector('.dashboard-activity[open]'))"), false);
        await click(mobile, ".dashboard-activity summary");
        await waitFor(() => mobile.evaluate("Boolean(document.querySelector('.dashboard-activity[open] .daily-counts'))"), "actividad desplegada");
        await click(mobile, ".dashboard-activity summary");
        await openMenu(mobile);
        assert.match(await mobile.evaluate(`document.querySelector('${menu}').textContent`), /Ajustes[\s\S]*Auditoría[\s\S]*Usuarios/);
        await snapshot(mobile, "Redmi-menu");
        await click(mobile, `${menu} .nav-item`, "Historial");
        await waitFor(() => mobile.evaluate(`document.querySelector('h1')?.textContent === 'Historial' &&
            !document.querySelector('${menu}').open`), "Historial abierto desde el menú");
        await click(mobile, ".history-options summary", "Filtrar historial");
        await waitFor(() => mobile.evaluate("Boolean(document.querySelector('.history-options[open]'))"), "filtros de historial accesibles");
        await click(mobile, ".primary-nav .nav-item", "Movimientos");
        await click(mobile, ".segments button", "Salida");
        await waitFor(() => mobile.evaluate("document.querySelector('h1')?.textContent === 'Registrar salida'"), "Registrar salida en el Redmi");
        await checkHeader(mobile);
        await snapshot(mobile, "Redmi-salida");

        await openMenu(windows);
        await click(windows, `${menu} .theme-toggle`, "Usar tema claro");
        await waitFor(() => windows.evaluate("!document.querySelector('.app-frame.appearance-night')"), "tema claro disponible desde el menú");
        await click(windows, `${menu} .theme-toggle`, "Usar tema oscuro");
        await waitFor(() => windows.evaluate("Boolean(document.querySelector('.app-frame.appearance-night'))"), "regreso al tema índigo y lima");
        await windows.command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
        await windows.command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
        await waitFor(() => windows.evaluate(`!document.querySelector('${menu}').open && document.activeElement.matches('${trigger}')`),
            "Escape cierra el menú y devuelve el foco");
        for (const width of [320, 390, 768]) {
            await windows.command("Emulation.setDeviceMetricsOverride", { width, height: 800, deviceScaleFactor: 1, mobile: false });
            await checkHeader(windows);
        }
        await windows.command("Emulation.clearDeviceMetricsOverride");

        await openMenu(mobile);
        await click(mobile, `${menu} .session-exit`, "Cerrar sesión");
        await waitFor(() => mobile.evaluate("Boolean(document.querySelector('.session-form'))"), "cierre de sesión desde el menú");
        console.log("OK Cabecera sin superposición a 320 y 390 px y en el Redmi; navegación, Wi‑Fi, tipografía local, filtros y cierre de sesión comprobados.");
    }

    async function stopPhone() {
        phone?.socket.close();
        phone = null;
        if (devtoolsPort) {
            await android(["forward", "--remove", `tcp:${devtoolsPort}`]);
            devtoolsPort = null;
        }
        await android(["shell", "am", "force-stop", androidPackage]);
    }

    async function reopenDevices(windows) {
        windows.socket.close();
        await Promise.all([stop(desktop), stopPhone()]);
        const [reopened] = await Promise.all([openDesktop(null), connectPhone(null)]);
        return reopened;
    }

    async function assertInventoryOpen(view, device) {
        assert.equal(await view.evaluate("Boolean(document.querySelector('.app-frame') && !document.querySelector('#session-login'))"),
            true, `${device} reabre el inventario sin pedir credenciales`);
    }

    async function restorePair(windows) {
        windows.socket.close();
        await stop(desktop);
        await stopPhone();
        await stop(api);

        const input = join(folder, "recovery-input");
        await mkdir(input);
        for (const [source, fileName] of [["servidor.db", "servidor.db"], ["dispositivo.db", "windows.db"]]) {
            await copyFile(join(folder, source), join(input, fileName));
            await copyFile(join(folder, source + "-wal"), join(input, fileName + "-wal"))
                .catch(error => { if (error.code !== "ENOENT") throw error; });
        }
        const sourcePhone = `files/StockUp-SyncLab-${session}/dispositivo.db`;
        await writeFile(join(input, "redmi.db"), await android(["exec-out", "run-as", androidPackage, "cat", sourcePhone], "", true));
        if ((await android(["shell", `run-as ${androidPackage} sh -c 'if [ -f ${sourcePhone}-wal ]; then echo present; fi'`])) === "present")
            await writeFile(join(input, "redmi.db-wal"), await android(["exec-out", "run-as", androidPackage, "cat", sourcePhone + "-wal"], "", true));

        const backupProcess = start("dotnet", [checksPath, "--restore-pair-fixture", session]);
        backupProcess.stdout.on("data", chunk => process.stdout.write(chunk));
        backupProcess.stderr.on("data", chunk => process.stderr.write(chunk));
        const [backupExit] = await once(backupProcess, "close");
        assert.equal(backupExit, 0, "Restauración del respaldo cifrado");

        const restored = join(folder, "recovery-output");
        return openRecoveredPair(restored, "windows.db", await readFile(join(restored, "redmi.db")));
    }

    async function openRecoveredPair(sourceDirectory, windowsFile, redmiBackup) {
        const restoredSession = randomUUID().replaceAll("-", "");
        const recoveredDirectory = join(tmpdir(), "StockUp-SyncLab-" + restoredSession);
        await mkdir(recoveredDirectory);
        for (const [source, fileName] of [["servidor.db", "servidor.db"], [windowsFile, "dispositivo.db"]]) {
            await copyFile(join(sourceDirectory, source), join(recoveredDirectory, fileName));
            await copyFile(join(sourceDirectory, source + "-wal"), join(recoveredDirectory, fileName + "-wal"))
                .catch(error => { if (error.code !== "ENOENT") throw error; });
        }
        await copyFile(join(folder, "identidades.json"), join(recoveredDirectory, "identidades.json"));
        if (redmiBackup) {
            const recoveredPhone = `files/StockUp-SyncLab-${restoredSession}`;
            const redmiDatabase = `${recoveredPhone}/dispositivo.db`;
            // Windows ADB can treat a Ctrl-Z byte in stdin as EOF. Send the database as text and verify the decoded copy.
            await android(["shell", "-T", `run-as ${androidPackage} sh -c 'mkdir -p ${recoveredPhone} && base64 -d > ${redmiDatabase}'`],
                redmiBackup.toString("base64"));
            const installedHash = (await android(["shell", "run-as", androidPackage, "sha256sum", redmiDatabase])).split(/\s/)[0];
            assert.equal(installedHash, createHash("sha256").update(redmiBackup).digest("hex"), "Integridad de la base restaurada en el Redmi");
        }
        await android(["shell", "-T", `run-as ${androidPackage} sh -c 'cat > files/sync-lab.txt'`],
            `${restoredSession}\n${proxy.address().port}\n`);
        await startApi(true, restoredSession);
        const recoveredPort = join(recoveredDirectory, "puerto.txt");
        upstream = Number(await readFile(recoveredPort, "utf8"));
        await writeFile(recoveredPort, String(proxy.address().port));
        const recoveredWindows = await openDesktop("Administrator", restoredSession);
        await connectPhone();
        return { recoveredWindows, recoveredDirectory, restoredSession };
    }

    async function exerciseDeviceLoss(windows, result) {
        await android(["reverse", "--remove", endpoint]);
        adbReverse = false;
        proxy.closeAllConnections();
        await recordOffline(phone, "Entrada", "000126", "0,5", "Registrar entrada");
        await counts(phone, "1,1,1");
        assert.deepEqual(central(), result);

        windows.socket.close();
        await Promise.all([stop(desktop), stopPhone()]);
        await stop(api);
        const originalPhone = `files/StockUp-SyncLab-${session}/dispositivo.db`;
        const originalHash = await android(["shell", "run-as", androidPackage, "sha256sum", originalPhone]);

        await android(["reverse", "--no-rebind", endpoint, endpoint]);
        adbReverse = true;
        const { recoveredWindows, recoveredDirectory } = await openRecoveredPair(folder, "dispositivo.db");
        await Promise.all([recoveredWindows, phone].map(async view => {
            await click(view, ".summary-link[aria-label*=sincronización]");
            await refreshStock(view);
        }));
        await counts(phone, "0,0,0");
        const confirmedRice = await phone.evaluate(`new Intl.NumberFormat('es-DO').format(${result.rice / 100}) + ' kg'`);
        await Promise.all([recoveredWindows, phone].map(view => expectStock(view, "000126", confirmedRice, confirmedRice)));
        assert.deepEqual(central(recoveredDirectory), result);
        assert.equal(await android(["shell", "run-as", androidPackage, "sha256sum", originalPhone]), originalHash);
        console.log("OK Pérdida simulada del Redmi: la sesión de reemplazo recuperó el saldo confirmado, no la entrada pendiente de 0,5 kg. La base ficticia original se conservó.");
    }

    async function restoreDevices(windows, result, deliveries) {
        // A local movement left without a server receipt must survive the same restore as the completed ones.
        await unlink(portFile);
        await recordOffline(windows, "Entrada", "000126", "0,25", "Registrar entrada");
        await counts(windows, "1,2,0");
        const { recoveredWindows, recoveredDirectory, restoredSession } = await restorePair(windows);
        assert.deepEqual(central(recoveredDirectory), result);

        await click(recoveredWindows, ".nav-item", "Productos");
        await setControl(recoveredWindows, "#catalog-search", "su-validacion");
        await click(recoveredWindows, ".catalog-item", "Caja ficticia");
        await click(recoveredWindows, ".actions button", "Ver historial");
        await waitFor(() => recoveredWindows.evaluate("document.querySelector('.movements')?.textContent.includes('Inventario inicial')"),
            "historial de la importación local restaurada");
        await click(recoveredWindows, ".connection");
        await counts(recoveredWindows, "1,2,0");
        await click(phone, ".summary-link[aria-label*=sincronización]");
        await counts(phone, "0,2,1");
        await click(phone, "section[aria-labelledby=sync-review-title] button.secondary", "Continuar conciliación");
        await waitFor(() => phone.evaluate("document.querySelector('.review-panel')?.textContent.includes('Recuento ficticio pendiente de comprobar.')"),
            "conflicto abierto e historial restaurado en el Redmi");

        const url = `http://127.0.0.1:${proxy.address().port}`;
        for (const profile of ["Administrator", "Reviewer"]) {
            const headers = { "Content-Type": "application/json", "X-StockUp-Lab": restoredSession };
            const login = await fetch(url + "/sync/auth/sign-in",
                { method: "POST", headers, body: JSON.stringify(await readLabProfile(profile)) });
            assert.equal(login.status, 200);
            headers.Authorization = "Bearer " + (await login.json()).accessToken;
            const device = profile === "Administrator" ? "windows-lab" : "android-lab";
            for (const item of deliveries.filter(item => item.operation.device === device)) {
                const replay = await fetch(url + "/sync/movements", { method: "POST", headers, body: JSON.stringify(item.operation) });
                assert.equal(replay.status, 200);
                assert.deepEqual(await replay.json(), item.response);
            }
        }
        assert.deepEqual(central(recoveredDirectory), result);
        await click(recoveredWindows, ".sync-overview button", "Enviar movimientos");
        await counts(recoveredWindows, "0,3,0");
        const completed = central(recoveredDirectory);
        assert.equal(completed.coffee, result.coffee);
        assert.equal(completed.rice, result.rice + 25);
        assert.deepEqual(completed.receipts.slice(0, result.receipts.length), result.receipts);
        assert.equal(completed.receipts.length, result.receipts.length + 1);
        console.log("OK PC y Redmi abrieron la sesión restaurada. Se conservó el conflicto, el inventario inicial local y el pendiente, que se sincronizó una sola vez.");
    }

    try {
        await writeFile(portFile, String(proxy.address().port));
        if (!windowsOnly) {
            await android(["shell", "am", "force-stop", androidPackage]);
            await android(["shell", `run-as ${androidPackage} sh -c 'mkdir -p files && cat > files/sync-lab.txt'`],
                `${session}\n${proxy.address().port}\n`);
            await android(["reverse", "--no-rebind", endpoint, endpoint]);
            adbReverse = true;
        }
        let windows = await openDesktop("Administrator");
        if (!windowsOnly) await connectPhone(withInterface || withCompactScreens ? "Administrator" : withCatalogReview ? "Approver" : "Reviewer");
        if (withCompactScreens) {
            await exerciseCompactScreens(windows);
            return;
        }
        if (withNetworkIcon) {
            const output = process.env.STOCKUP_UI_EVIDENCE;
            if (output) await mkdir(output, { recursive: true });
            await verifyPhoneNetworkIcon(output);
            return;
        }
        if (withInterface) {
            await exerciseInterface(windows);
            return;
        }
        if (withPilot) {
            await exercisePilot(windows);
            return;
        }
        if (withPilotCatalog) {
            await exercisePilotCatalog(windows);
            return;
        }
        if (withCatalogReview) {
            await exerciseCatalogReview(windows);
            return;
        }
        if (withCatalogEdits) {
            await exerciseCatalogEdits(windows);
            return;
        }
        if (withCatalogSync) {
            await exerciseCatalogSync(windows);
            return;
        }
        if (withOnlineExits) {
            await exerciseOnlineExits(windows);
            return;
        }
        if (withRecovery) {
            await importFixture(windows);
            await click(windows, ".connection");
            await click(windows, ".sync-overview button", "Sincronizar catálogo");
            await counts(windows, "0,1,0");
        }
        const baseline = central();
        if (withConfirmedStock) {
            await click(windows, ".summary-link[aria-label*=sincronización]");
            if (windowsOnly) {
                await refreshStock(windows);
                await unlink(portFile);
                await recordOffline(windows, "Salida", "000125", "2", "Registrar salida");
                await expectStock(windows, "000125", "3 bolsas", "5 bolsas");
                await writeFile(portFile, String(proxy.address().port));
                await click(windows, ".sync-overview button", "Enviar movimientos");
                await waitFor(() => windows.evaluate("document.querySelector('.sync-overview [role=alert]') !== null"),
                    "envío interrumpido con saldo anterior disponible");
                await counts(windows, "1,0,0");
                await click(windows, ".session-exit", "Cerrar sesión");
                await waitFor(() => windows.evaluate("document.querySelector('.session-form button')?.disabled === false"),
                    "formulario de una segunda cuenta");
                await signInDesktop(windows, "Observer");
                await click(windows, ".summary-link[aria-label*=sincronización]");
                await refreshStock(windows);
                await counts(windows, "0,1,0");
                await expectStock(windows, "000125", "3 bolsas", "3 bolsas");
                assert.equal([...attempts.values()][0].length, 1);
                replayStock = true;
                await click(windows, ".sync-overview button", "Actualizar saldos");
                await waitFor(() => windows.evaluate("document.querySelector('.sync-overview [role=alert]')?.textContent.includes('versión anterior')"),
                    "rechazo de una consulta anterior");
                await expectStock(windows, "000125", "3 bolsas", "3 bolsas");
                assert.equal(central().receipts.length, 1);
                console.log("OK Windows conserva el pendiente sin recibo. La consulta desde otra cuenta recupera el recibo sin reenviar ni descontar dos veces.");
                return;
            }
            await click(phone, ".summary-link[aria-label*=sincronización]");
            for (const view of [windows, phone]) {
                await refreshStock(view);
                await expectStock(view, "000125", "5 bolsas", "5 bolsas");
            }
            await expectStock(phone, "000126", "0 kg", "0 kg");
        }

        await unlink(portFile);
        await android(["reverse", "--remove", endpoint]);
        adbReverse = false;
        proxy.closeAllConnections();
        await recordOffline(windows, "Salida", "000125", "4", "Registrar salida");
        const windowsInitial = withRecovery ? 1 : 0;
        await counts(windows, `1,${windowsInitial},0`);
        await recordOffline(phone, "Salida", "000125", "3", "Registrar salida");
        await counts(phone, "1,0,0");
        await recordOffline(phone, "Entrada", "000126", "1,25", "Registrar entrada");
        await counts(phone, "2,0,0");
        assert.deepEqual(central(), baseline);
        console.log("OK Windows y Redmi guardaron sus movimientos con la API inaccesible. El servidor aún no recibió ninguno.");
        if (withOfflineReopen) {
            await withoutPhoneNetwork(async () => {
                windows = await reopenDevices(windows);
                await Promise.all([assertInventoryOpen(windows, "Windows"), assertInventoryOpen(phone, "Redmi")]);
                await Promise.all([click(windows, ".summary-link[aria-label*=sincronización]"), click(phone, ".summary-link[aria-label*=sincronización]")]);
                await Promise.all([counts(windows, "1,0,0"), counts(phone, "2,0,0")]);
                assert.deepEqual(central(), baseline);
                assert.equal(attempts.size, 0);
                console.log("OK Windows y Redmi reabrieron sin API y sin credenciales, con Wi-Fi y datos móviles apagados en el Redmi. La PC conservó 1 pendiente y el Redmi 2.");
            });
        }
        if (withConfirmedStock) {
            await expectStock(windows, "000125", "1 bolsa", "5 bolsas");
            await expectStock(phone, "000125", "2 bolsas", "5 bolsas");
            const pendingRice = await phone.evaluate("new Intl.NumberFormat('es-DO').format(1.25) + ' kg'");
            await expectStock(phone, "000126", pendingRice, "0 kg");
            await counts(windows, "1,0,0");
            await counts(phone, "2,0,0");
        }

        await writeFile(portFile, String(proxy.address().port));
        await android(["reverse", "--no-rebind", endpoint, endpoint]);
        adbReverse = true;
        for (const [view, before, after] of [
            [windows, `1,${windowsInitial},0`, `0,${windowsInitial + 1},0`],
            [phone, `2,${windowsInitial},0`, `0,${windowsInitial + 1},1`]
        ]) {
            await click(view, ".sync-overview button", "Enviar movimientos");
            await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=alert]') !== null"), "recibo interrumpido");
            await counts(view, before);
            await click(view, ".sync-overview button", "Reintentar envío");
            await counts(view, after);
        }

        const result = central();
        assert.equal(result.coffee, 1);
        assert.equal(result.rice, 125);
        assert.deepEqual(result.receipts.slice(windowsInitial).map(([, decision]) => decision), ["Applied", "InsufficientStock", "Applied"]);
        const retries = [...attempts.values()];
        assert.deepEqual(retries.map(sent => sent.length), [2, 2, 1]);
        for (const sent of retries.filter(rows => rows.length === 2)) assert.deepEqual(sent[0], sent[1]);
        const conflict = "section[aria-labelledby=sync-review-title]";
        await click(phone, `${conflict} button.secondary`, "Revisar conflicto");
        await waitFor(() => phone.evaluate("Boolean(document.querySelector('#review-reason'))"), "conciliación en el Redmi");
        await setControl(phone, "#review-reason", "Recuento ficticio pendiente de comprobar.");
        await click(phone, ".review-panel button", "Guardar y dejar abierto");
        await waitFor(() => phone.evaluate("document.querySelector('.review-panel')?.textContent.includes('Recuento ficticio pendiente de comprobar.')"),
            "historial de revisión");
        await counts(phone, `0,${windowsInitial + 1},1`);
        assert.deepEqual(central(), result);
        console.log("OK Se interrumpió un recibo por dispositivo. Los reintentos conservaron identificadores y recibos, sin duplicar stock. El Redmi dejó el conflicto abierto con historial.");
        if (withOfflineReopen) {
            await unlink(portFile);
            await android(["reverse", "--remove", endpoint]);
            adbReverse = false;
            proxy.closeAllConnections();
            await Promise.all([windows, phone].map(async view => {
                await click(view, ".session-exit", "Cerrar sesión");
                await waitFor(() => view.evaluate("document.querySelector('.session-card [role=status]')?.textContent.includes('no confirmó')"),
                    "cierre de sesión sin API");
            }));
            windows = await reopenDevices(windows);
            for (const view of [windows, phone])
                assert.equal(await view.evaluate("Boolean(document.querySelector('#session-login') && !document.querySelector('.app-frame'))"), true);
            console.log("OK Después de cerrar sesión sin conexión, ambos dispositivos solicitaron iniciar sesión al reabrir.");
        }
        if (withConfirmedStock) {
            await expectStock(windows, "000125", "1 bolsa", "1 bolsa");
            await expectStock(phone, "000125", "1 bolsa", "1 bolsa");
            const rice = await phone.evaluate("new Intl.NumberFormat('es-DO').format(1.25) + ' kg'");
            await expectStock(phone, "000126", rice, rice);
            await counts(phone, "0,1,1");
            await refreshStock(windows);
            await expectStock(windows, "000126", rice, rice);

            replayStock = true;
            await click(windows, ".sync-overview button", "Actualizar saldos");
            await waitFor(() => windows.evaluate("document.querySelector('.sync-overview [role=alert]')?.textContent.includes('versión anterior')"),
                "rechazo de una consulta anterior");
            await expectStock(windows, "000125", "1 bolsa", "1 bolsa");

            await stopPhone();
            await connectPhone();
            await expectStock(phone, "000125", "1 bolsa", "1 bolsa");
            await counts(phone, "0,1,1");
            assert.deepEqual(central(), result);
            await android(["reverse", "--remove", endpoint]);
            adbReverse = false;
            proxy.closeAllConnections();
            await recordOffline(phone, "Salida", "000125", "2", "Registrar salida", true);
            await expectStock(phone, "000125", "1 bolsa", "1 bolsa");
            await counts(phone, "1,1,1");
            assert.deepEqual(central(), result);
            console.log("OK PC y Redmi recalcularon el saldo local desde la confirmación. Tras reabrir, el Redmi conservó el conflicto y retuvo una nueva salida sin descontarla.");
        }
        if (withRecovery) await restoreDevices(windows, result, retries.map(sent => sent[0]));
        if (withWorkspaceReview) await exerciseWorkspaceReview(windows, result);
        if (withDeviceLoss) await exerciseDeviceLoss(windows, result);
    } finally {
        if (!windowsOnly) await stopPhone().catch(() => {});
        if (adbReverse) await android(["reverse", "--remove", endpoint]).catch(() => {});
        proxy.closeAllConnections();
        await new Promise(resolve => proxy.close(resolve));
    }
}

async function testOverviewTotals() {
    await startApi();
    const midnight = new Date();
    midnight.setHours(0, 0, 0, 0);
    const previousDay = new Date(midnight.getTime() - 1);
    const fixture = new DatabaseSync(join(folder, "dispositivo.db"));
    try {
        fixture.prepare(`UPDATE movement SET created_at = ? WHERE id NOT IN (
            SELECT operation_id FROM movement_note WHERE note = 'Saldo inicial de la prueba local')`).run(previousDay.toISOString());
        fixture.prepare(`INSERT INTO movement(id, sku, kind, quantity, held, created_at, unit_symbol, unit_version, unit_precision)
            VALUES (?, '000128', 'Entry', 2, 0, ?, 'unidad', 1, 0)`).run(randomUUID(), midnight.toISOString());
    } finally { fixture.close(); }
    const view = await openDesktop("Administrator");
    const metrics = `[...document.querySelectorAll("[data-overview-count]")].map(node => Number(node.textContent)).join(",")`;
    async function expectTotals(active, low, empty, entries, exits) {
        const expected = [active, low, empty, entries, exits].join(",");
        try {
            await waitFor(() => view.evaluate(`${metrics} === ${JSON.stringify(expected)}`), `resumen ${expected}`);
        } catch (error) {
            throw new Error(`Resumen observado: ${await view.evaluate(metrics)}`, { cause: error });
        }
    }

    // The seeded exit and entry from yesterday still affect balances. Only the entry at local midnight is a daily operation.
    await expectTotals(4, 3, 1, 1, 0);
    assert.match(await view.evaluate("document.querySelector('.dashboard-activity').textContent"), /Hora local del dispositivo/);

    const importedFile = join(folder, "apertura-ficticia-panel.csv");
    await writeFile(importedFile, "SKU;Nombre;Categoría;Precio DOP;Cantidad;Unidad;Mínimo\n" +
        "SU-DIARIO;Recipiente de prueba;Empaque;30;8;unidad;3");
    await click(view, ".nav-item", "Productos");
    await click(view, "button.secondary", "Importar inventario inicial");
    await waitFor(() => view.evaluate("Boolean(document.querySelector('#initial-inventory-file'))"), "selector CSV");
    const { root } = await view.command("DOM.getDocument");
    const { nodeId } = await view.command("DOM.querySelector", { nodeId: root.nodeId, selector: "#initial-inventory-file" });
    await view.command("DOM.setFileInputFiles", { nodeId, files: [importedFile] });
    await click(view, ".initial-inventory button.primary", "Confirmar importación");
    await waitFor(() => view.evaluate("document.querySelector('.initial-import-result')?.textContent.includes('guardados: 1')"), "inventario inicial registrado");
    await click(view, ".nav-item", "Inicio");
    await expectTotals(5, 3, 1, 1, 0);
    console.log("OK El resumen distingue inventario inicial, movimientos de ayer y el inicio del día local.");
    await stop(api);

    async function saveMovement(kind, quantity, action, result) {
        await click(view, ".nav-item", "Movimientos");
        await click(view, ".segments button", kind);
        await setControl(view, "#product", "000125", "change");
        await setControl(view, "#quantity", quantity);
        await click(view, "form button[type=submit]", action);
        await waitFor(() => view.evaluate(`document.querySelector(".feedback, #exit-receipt-result") &&
            [...document.querySelectorAll(".feedback, #exit-receipt-result")].some(node =>
                node.textContent.includes(${JSON.stringify(result)}))`), result);
        await click(view, ".nav-item", "Inicio");
    }

    await saveMovement("Entrada", "8", "Registrar entrada", "Movimiento guardado");
    await expectTotals(5, 2, 1, 2, 0);
    await saveMovement("Salida", "5", "Registrar salida", "Pendiente de sincronizar");
    await expectTotals(5, 3, 1, 2, 1);
    await saveMovement("Salida", "5", "Registrar salida", "Retenida para revisión");
    await expectTotals(5, 3, 1, 2, 1);
    await saveMovement("Salida", "4", "Registrar salida", "Pendiente de sincronizar");
    await expectTotals(5, 2, 2, 2, 2);
    console.log("OK Los movimientos guardados sin API actualizan los cinco indicadores; una salida retenida no se cuenta.");

    await startApi();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=status]')?.textContent.includes('Saldos confirmados actualizados')"),
        "respuesta de sincronización");
    await click(view, ".nav-item", "Inicio");
    await expectTotals(5, 2, 2, 2, 2);
    await click(view, ".nav-item", "Productos");
    await setControl(view, "#catalog-search", "SU-DIARIO");
    await waitFor(() => view.evaluate(`[...document.querySelectorAll(".catalog-item")].some(row =>
        row.textContent.includes("SU-DIARIO") && row.querySelector('[data-stock="confirmed"]')?.textContent === "8 unidades")`),
        "la importación conserva un solo saldo inicial al sincronizar");
    console.log("OK El panel cuenta los resultados conciliados una sola vez y excluye la entrada antigua sin autor del saldo del jabón.");
}

async function testStockAlerts() {
    await startApi();
    const view = await openDesktop("Administrator");
    const sku = "000126";
    const targetName = "Arroz a granel";
    const total = `[...document.querySelectorAll(".summary-alerts [data-overview-count]")]
        .map(node => Number(node.textContent)).reduce((sum, count) => sum + count, 0)`;
    const initialTotal = await view.evaluate(total);
    assert.ok(initialTotal > 0);
    await stop(api);

    async function saveMovement(kind, quantity, retained = false) {
        await click(view, ".nav-item", "Movimientos");
        await click(view, ".segments button", kind);
        await setControl(view, "#product", sku, "change");
        await setControl(view, "#quantity", quantity);
        await click(view, "form button[type=submit]", `Registrar ${kind.toLowerCase()}`);
        await waitFor(() => view.evaluate(kind === "Salida"
            ? "Boolean(document.querySelector('#exit-receipt-title'))"
            : "document.querySelector('.feedback')?.textContent.includes('Movimiento guardado')"), `${kind} de ${quantity}`);
    }

    async function expectNotice(pattern) {
        const actual = await view.evaluate("document.querySelector('.local-stock-alert')?.textContent.trim() ?? ''");
        if (pattern) assert.match(actual, pattern);
        else assert.equal(actual, "");
    }

    async function expectOverviewTotal(expected) {
        await click(view, ".nav-item", "Inicio");
        await waitFor(() => view.evaluate(`${total} === ${expected}`), `${expected} alertas activas`);
    }

    await saveMovement("Entrada", "1,00");
    await expectNotice(null);
    await expectOverviewTotal(initialTotal - 1);
    await saveMovement("Salida", "0,25");
    await expectNotice(/Stock bajo.*en el mínimo de 2 kg/s);
    await expectOverviewTotal(initialTotal);
    await setControl(view, ".dashboard-search input", "producto que no existe");
    await waitFor(() => view.evaluate("document.querySelectorAll('.overview-table tbody tr').length === 0"), "búsqueda vacía");
    await click(view, ".overview-alert-button", "Ver alertas");
    await waitFor(() => view.evaluate(`document.querySelector('.overview-alert-button')?.getAttribute('aria-pressed') === 'true' &&
        document.querySelector('.overview-table tbody')?.textContent.includes(${JSON.stringify(targetName)})`), "acceso a las alertas");
    await click(view, ".inventory-footer .text-button", "Ver catálogo");
    await waitFor(() => view.evaluate("document.querySelector('#catalog-stock')?.value === 'Attention'"), "catálogo de alertas");
    await click(view, ".catalog-item", targetName);
    await waitFor(() => view.evaluate("document.querySelector('.detail-grid') !== null"), "ficha desde alertas");
    await expectNotice(/Stock bajo.*en el mínimo de 2 kg/s);
    console.log("OK Una salida con la API detenida activa la alerta al alcanzar el mínimo de un producto fraccionario.");

    await saveMovement("Salida", "0,50");
    await expectNotice(/Stock bajo.*por debajo del mínimo de 2 kg/s);
    await saveMovement("Salida", "0,25");
    await expectNotice(/Stock bajo/);
    await saveMovement("Entrada", "0,25");
    await expectNotice(/Stock bajo/);
    await expectOverviewTotal(initialTotal);
    await saveMovement("Salida", "3", true);
    await expectNotice(/Stock bajo/);
    assert.match(await view.evaluate("document.querySelector('#exit-receipt-result').textContent"), /Retenida para revisión/);
    assert.match(await view.evaluate("document.querySelector('.exit-balances dd').textContent"), /1[.,]5 kg/);
    await saveMovement("Entrada", "1,00");
    await expectNotice(null);
    await expectOverviewTotal(initialTotal - 1);
    console.log("OK Movimientos consecutivos y reposición parcial conservan una alerta. La salida retenida no cambia el saldo local y reponer por encima retira la alerta.");

    await startApi();
    await click(view, ".nav-item", "Productos");
    await setControl(view, "#catalog-stock", "All", "change");
    await click(view, ".catalog-item", targetName);

    async function changeMinimum(value) {
        await click(view, "button.secondary", "Editar producto");
        const minimum = "form label:has(+ label.check) input[inputmode=decimal]";
        await setControl(view, minimum, value, "change");
        await click(view, "form button[type=submit]", "Guardar producto");
        await waitFor(() => view.evaluate("document.querySelector('.detail-grid') !== null"), "ficha con mínimo actualizado");
    }

    await changeMinimum("2,50");
    await expectNotice(/Stock bajo.*en el mínimo de 2[.,]5 kg/s);
    await changeMinimum("0");
    await expectNotice(null);
    await stop(api);
    await saveMovement("Salida", "2,50");
    await expectNotice(/Agotado.*saldo local es cero/s);
    await expectOverviewTotal(initialTotal);
    await click(view, ".overview-alert-button", "Ver alertas");
    await click(view, ".inventory-footer .text-button", "Ver catálogo");
    await setControl(view, "#catalog-stock", "Empty", "change");
    await waitFor(() => view.evaluate(`[...document.querySelectorAll(".catalog-item")].some(row =>
        row.textContent.includes(${JSON.stringify(targetName)}) && row.querySelector(".state-pill").textContent === "Agotado")`), "producto agotado");
    await setControl(view, "#catalog-stock", "Low", "change");
    await waitFor(() => view.evaluate(`[...document.querySelectorAll(".catalog-item")].every(row =>
        !row.textContent.includes(${JSON.stringify(targetName)}))`), "agotado separado de stock bajo");
    await saveMovement("Entrada", "0,01");
    await expectNotice(null);
    await expectOverviewTotal(initialTotal - 1);
    console.log("OK Cambiar el mínimo recalcula la alerta. Con mínimo cero, saldo cero es Agotado y se cuenta una sola vez.");
}

async function testCatalogFilters() {
    await startApi();
    const view = await openDesktop("Observer");
    const drinks = "Bebidas ficticias";
    const groceries = "Abarrotes ficticios";
    const fixtures = [
        ["000910", "Té frío de limón", drinks, 3, 3, 1],
        ["SU-VERDE", "Té verde", drinks, 8, 3, 1],
        ["000912", "Té helado", drinks, 0, 3, 1],
        ["000913", "Té negro", groceries, 2, 3, 1],
        ["000914", "Té descatalogado", drinks, 6, 3, 0],
        ["000915", "Limón en polvo", drinks, 1, 3, 1]
    ];
    const db = new DatabaseSync(join(folder, "dispositivo.db"));
    try {
        const product = db.prepare(`INSERT INTO product(sku, name, unit_symbol, unit_version, precision, price, minimum, category, active)
            VALUES (?, ?, 'unidad', 1, 0, '25', ?, ?, ?)`);
        const movement = db.prepare(`INSERT INTO movement(id, sku, kind, quantity, held, created_at, unit_symbol, unit_version, unit_precision)
            VALUES (?, ?, 'Entry', ?, 0, ?, 'unidad', 1, 0)`);
        for (const [sku, name, category, quantity, minimum, active] of fixtures) {
            product.run(sku, name, String(minimum), category, active);
            if (quantity > 0) movement.run(randomUUID(), sku, quantity, new Date().toISOString());
        }
    } finally { db.close(); }

    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"), "formulario tras salir");
    await signInDesktop(view, "Observer");
    await click(view, ".nav-item", "Productos");
    await waitFor(() => view.evaluate("document.querySelector('#catalog-search') !== null"), "búsqueda de Productos");
    await stop(api);

    const search = "#catalog-search";
    const category = "#catalog-category";
    const stock = "#catalog-stock";
    const readSkus = `[...document.querySelectorAll(".catalog-item .catalog-product small")]
        .map(row => row.textContent.trim().split(" · ")[0].slice(4)).sort()`;
    const activeCatalog = await view.evaluate(readSkus);
    assert.ok(activeCatalog.includes("000910"));
    assert.ok(!activeCatalog.includes("000914"));

    async function expectSkus(...skus) {
        const expected = JSON.stringify(skus.sort());
        await waitFor(() => view.evaluate(`JSON.stringify(${readSkus}) === ${JSON.stringify(expected)}`),
            `productos ${expected}`);
        assert.equal((await view.evaluate("document.querySelector('.catalog-result-count[role=status]').textContent")).trim(),
            `${skus.length} ${skus.length === 1 ? "producto" : "productos"}`);
    }

    await setControl(view, search, "  TE FRIO DE LIMON  ");
    await expectSkus("000910");
    await setControl(view, search, "FRÍO");
    await expectSkus("000910");
    await setControl(view, search, "000910");
    await expectSkus("000910");
    await setControl(view, search, "00091");
    await expectSkus("000910", "000912", "000913", "000915");
    await setControl(view, search, "su-ver");
    await expectSkus("SU-VERDE");

    await setControl(view, search, "te");
    await setControl(view, category, drinks, "change");
    await expectSkus("000910", "000912", "SU-VERDE");
    await setControl(view, stock, "Low", "change");
    await expectSkus("000910");
    assert.match(await view.evaluate("document.querySelector('.catalog-item .state-pill').textContent"), /Stock bajo/);
    await click(view, ".catalog-item", "Té frío de limón");
    await click(view, ".back", "Productos");
    await expectSkus("000910");
    assert.deepEqual(await view.evaluate(`[${[search, category, stock].map(selector =>
        `document.querySelector("${selector}").value`).join(",")}]`), ["te", drinks, "Low"]);

    await setControl(view, category, "", "change");
    await expectSkus("000910", "000913");
    await setControl(view, category, drinks, "change");
    await setControl(view, stock, "Available", "change");
    await expectSkus("SU-VERDE");
    await setControl(view, stock, "Empty", "change");
    await expectSkus("000912");
    await setControl(view, stock, "Attention", "change");
    await expectSkus("000910", "000912");
    await setControl(view, stock, "Inactive", "change");
    await expectSkus("000914");
    await setControl(view, search, "sin-coincidencias");
    await expectSkus();
    assert.match(await view.evaluate("document.querySelector('.list-frame.empty').textContent"), /No hay productos que coincidan/);
    await click(view, "#catalog-results-title .text-button, .section-title .text-button", "Limpiar filtros");
    await expectSkus(...activeCatalog);
    assert.equal(await view.evaluate("document.querySelector('#catalog-search').value"), "");
    assert.equal(await view.evaluate("document.querySelector('#catalog-category').value"), "");
    assert.equal(await view.evaluate("document.querySelector('#catalog-stock').value"), "All");
    console.log("OK Windows sin API: búsqueda por nombre sin tildes y SKU textual; filtros combinados, conteo, estado vacío y regreso desde detalle.");
}

async function testInitialInventoryImport() {
    await startApi();
    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Productos");
    await waitFor(() => view.evaluate("document.querySelector('h1')?.textContent === 'Productos'"), "catálogo de consulta");
    assert.equal(await view.evaluate("document.body.innerText.includes('Importar inventario inicial')"), false);
    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-form button')?.disabled === false"), "formulario tras salir");
    await signInDesktop(view, "Administrator");

    const header = "SKU;Nombre;Categoría;Precio DOP;Cantidad;Unidad;Mínimo";
    const packing = "000900;Bandeja de prueba;Empaque;40,00;10;unidad;2";
    const grain = '000901;"Grano; seleccionado";Alimentos;95,50;1,25;kg;0,50';
    const newRow = "000902;Paño ficticio;Limpieza;35;4;unidad;1";
    const firstFile = join(folder, "inventario-ficticio.csv");
    const repeatFile = join(folder, "inventario-renombrado.csv");
    const revisionFile = join(folder, "inventario-revision.csv");
    const invalidFile = join(folder, "inventario-invalido.csv");
    const existingFile = join(folder, "inventario-sku-existente.csv");
    const mixedFile = join(folder, "inventario-mixto.csv");
    await Promise.all([
        writeFile(firstFile, "\uFEFF" + [header, packing, grain].join("\r\n")),
        writeFile(repeatFile, [header.replaceAll(";", ","),
            '000901,"Grano; seleccionado",Alimentos,95.5,1.25,kg,0.5',
            "000900,Bandeja de prueba,Empaque,40,10,unidad,2"].join("\n")),
        writeFile(revisionFile, [header, packing.replace(";10;", ";11;"), newRow].join("\n")),
        writeFile(invalidFile, [header, newRow, newRow, grain.replace(";1,25;", ";-1,25;")].join("\n")),
        writeFile(existingFile, [header, packing.replace("000900", "000127")].join("\n")),
        writeFile(mixedFile, [header, packing, newRow].join("\n"))
    ]);

    async function openImport() {
        await click(view, ".nav-item", "Productos");
        await click(view, "button.secondary", "Importar inventario inicial");
    }

    async function chooseFile(path) {
        const selector = "#initial-inventory-file";
        await waitFor(() => view.evaluate(`document.querySelector('${selector}')?.disabled === false`), "selector CSV");
        const { root } = await view.command("DOM.getDocument");
        const { nodeId } = await view.command("DOM.querySelector", { nodeId: root.nodeId, selector });
        await view.command("DOM.setFileInputFiles", { nodeId, files: [path] });
    }

    async function statuses(expected) {
        await waitFor(() => view.evaluate(`[...document.querySelectorAll('[data-import-status]')]
            .map(row => row.dataset.importStatus).join(',') === ${JSON.stringify(expected)}`), expected);
    }

    const dbPath = join(folder, "dispositivo.db");
    function snapshot() {
        const db = new DatabaseSync(dbPath, { readOnly: true });
        try {
            return {
                batches: db.prepare("SELECT COUNT(*) AS total FROM initial_inventory_batch").get().total,
                products: db.prepare("SELECT sku FROM product WHERE sku BETWEEN '000900' AND '000902' ORDER BY sku").all().map(row => row.sku),
                movements: db.prepare(`SELECT kind, quantity, held, unit_version, unit_precision FROM movement
                    WHERE sku BETWEEN '000900' AND '000902' ORDER BY sku, sequence`).all()
                    .map(row => [row.kind, row.quantity, row.held, row.unit_version, row.unit_precision]),
                sources: db.prepare(`SELECT b.file_name, b.user_id, r.file_line FROM initial_inventory_row r
                    JOIN initial_inventory_batch b ON b.id = r.batch_id JOIN movement m ON m.id = r.movement_id AND m.sku = r.sku
                    ORDER BY r.file_line`).all().map(row => [row.file_name, row.user_id, row.file_line])
            };
        } finally { db.close(); }
    }

    await openImport();
    await chooseFile(firstFile);
    await statuses("New,New");
    const empty = { batches: 0, products: [], movements: [], sources: [] };
    assert.deepEqual(snapshot(), empty);

    const fault = new DatabaseSync(dbPath);
    try {
        fault.exec(`CREATE TRIGGER reject_test_initial_inventory BEFORE INSERT ON initial_inventory_row WHEN NEW.sku = '000901'
            BEGIN SELECT RAISE(ABORT, 'Fallo ficticio de importación'); END`);
        await click(view, ".initial-inventory button.primary", "Confirmar importación");
        await waitFor(() => view.evaluate("document.querySelector('.initial-inventory [role=alert]')?.textContent.includes('No se pudo completar')"), "error de escritura");
        assert.deepEqual(snapshot(), empty);
    } finally {
        fault.exec("DROP TRIGGER IF EXISTS reject_test_initial_inventory");
        fault.close();
    }

    await click(view, ".initial-inventory button.primary", "Confirmar importación");
    await waitFor(() => view.evaluate("document.querySelector('.initial-import-result')?.textContent.includes('guardados: 2')"), "dos movimientos iniciales");
    const imported = snapshot();
    assert.equal(imported.batches, 1);
    assert.deepEqual(imported.products, ["000900", "000901"]);
    assert.deepEqual(imported.movements, [["Entry", 10, 0, 1, 0], ["Entry", 125, 0, 1, 2]]);
    assert.deepEqual(imported.sources.map(([file, , line]) => [file, line]),
        [["inventario-ficticio.csv", 2], ["inventario-ficticio.csv", 3]]);
    assert.ok(imported.sources.every(([, user]) => user));
    await click(view, ".initial-inventory button.secondary", "Ver movimientos del lote");
    await waitFor(() => view.evaluate("document.querySelectorAll('.movements .record').length === 2"), "historial del lote");
    assert.ok(await view.evaluate("[...document.querySelectorAll('.movements .record')].every(row => row.innerText.includes('Inventario inicial') && row.innerText.includes('Registro local'))"));
    await click(view, ".movements .movement-detail>summary");
    assert.match(await view.evaluate("document.querySelector('.movements details[open] .initial-import-origin').textContent"), /inventario-ficticio\.csv.*Fila [23].*Importado por/);
    if (screenshotPath) await capture(view, screenshotPath);
    console.log("OK Vista previa sin efectos, lote indivisible e historial con archivo, fila y autoría.");

    await openImport();
    await chooseFile(firstFile);
    await statuses("AlreadyImported,AlreadyImported");
    assert.ok(await view.evaluate("document.querySelector('.initial-inventory button.primary').disabled"));
    await chooseFile(revisionFile);
    await statuses("Review,New");
    assert.ok(await view.evaluate("document.querySelector('.initial-inventory button.primary').disabled"));
    await chooseFile(existingFile);
    await statuses("Review");
    assert.match(await view.evaluate("document.querySelector('[data-import-status]').textContent"), /El SKU ya existe/);
    assert.ok(await view.evaluate("document.querySelector('.initial-inventory button.primary').disabled"));
    await chooseFile(invalidFile);
    await waitFor(() => view.evaluate(`document.querySelector('.initial-inventory ul[role=alert]')?.textContent.includes('se repite') &&
        document.querySelector('.initial-inventory ul[role=alert]')?.textContent.includes('cantidad inicial')`), "filas duplicadas e inválidas");
    assert.ok(await view.evaluate("document.querySelector('.initial-inventory button.primary').disabled"));
    assert.deepEqual(snapshot(), imported);

    socket.close();
    await stop(desktop);
    view = await openDesktop("Administrator");
    await openImport();
    await chooseFile(repeatFile);
    await statuses("AlreadyImported,AlreadyImported");
    assert.ok(await view.evaluate("document.querySelector('.initial-inventory button.primary').disabled"));
    assert.deepEqual(snapshot(), imported);
    console.log("OK Reimportar tras reabrir, renombrar, reordenar y cambiar formato equivalente deja exactamente dos movimientos. Un cambio de cantidad exige revisión.");

    await chooseFile(mixedFile);
    await statuses("AlreadyImported,New");
    await click(view, ".initial-inventory button.primary", "Confirmar importación");
    await waitFor(() => view.evaluate(`document.querySelector('.initial-import-result')?.textContent.includes('guardados: 1') &&
        document.querySelector('.initial-import-result')?.textContent.includes('omitidas: 1')`), "alta de una sola fila");
    const mixed = snapshot();
    assert.equal(mixed.batches, 2);
    assert.deepEqual(mixed.products, [...imported.products, "000902"]);
    assert.deepEqual(mixed.movements, [...imported.movements, ["Entry", 4, 0, 1, 0]]);
    console.log("OK Un CSV mixto agrega únicamente el SKU nuevo y conserva los movimientos iniciales anteriores.");
}

async function registerState(view, label, status) {
    await waitFor(() => view.evaluate(`[...document.querySelectorAll('.adjustment-item')].some(row =>
        row.querySelector('.review-history').textContent.includes(${JSON.stringify(label)}) &&
        row.querySelector('.state-pill').textContent === ${JSON.stringify(status)})`),
        `${label} · ${status}`);
}

async function openAdjustment(view, reason) {
    let requestId;
    await waitFor(async () => {
        requestId = await view.evaluate(`[...document.querySelectorAll('.adjustment-item')].find(row =>
            row.querySelector('.review-history').textContent.includes(${JSON.stringify(reason)}))?.dataset.requestId`);
        return /^[\da-f-]{36}$/i.test(requestId ?? "");
    }, reason);
    await click(view, `[data-request-id="${requestId}"]>summary`);
    await waitFor(() => view.evaluate(`document.querySelector('[data-request-id="${requestId}"]').open`), reason);
}

async function testAdjustmentActions() {
    await startApi();
    const coffee = { symbol: "bolsa", version: 1, precision: 0 };
    const rice = { symbol: "kg", version: 1, precision: 2 };
    const approveCase = await createConflict("000126", rice, 50);
    const rejectCase = await createConflict("000125", coffee, 4);
    const cancelCase = await createConflict("000125", coffee, 5);
    const approveLabel = "Recuento verificado de arroz";
    const rejectLabel = "Recuento dudoso de café";
    const cancelLabel = "Recuento preliminar de café";
    const approvedRequest = await requestAdjustment(approveCase, 0, "1,25", 0, rice, approveLabel);
    const rejectedRequest = await requestAdjustment(rejectCase, 0, "1", 2, coffee, rejectLabel);
    const cancelledRequest = await requestAdjustment(cancelCase, 0, "0", 2, coffee, cancelLabel);
    assert.equal((await postReview(approveCase, { id: randomUUID(), expectedVersion: 1, action: 0,
        reason: "Se adjuntó una revisión posterior a la solicitud.", physicalCount: null, expectedBalance: 0, expectedUnit: rice })).status, 200);

    let view = await openDesktop("Observer");
    await click(view, ".nav-item", "Ajustes");
    await registerState(view, approveLabel, "Pendiente");
    await openAdjustment(view, approveLabel);
    assert.equal(await view.evaluate("document.querySelectorAll('.adjustment-item[open] .register-decision button').length"), 0);
    console.log("OK El perfil de consulta abre el historial sin controles de decisión.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Reviewer");
    await click(view, ".nav-item", "Ajustes");
    await openAdjustment(view, cancelLabel);
    assert.deepEqual(await view.evaluate("[...document.querySelectorAll('.adjustment-item[open] .register-decision button')].map(b => b.textContent.trim())"),
        ["Cancelar solicitud"]);
    await click(view, ".register-decision button", "Cancelar solicitud");
    await waitFor(() => view.evaluate("document.querySelector('.register-decision [role=alert]')?.textContent.includes('motivo para cancelar')"),
        "motivo obligatorio en Ajustes");
    await setControl(view, ".register-decision textarea", "Cancelo para repetir el recuento de café.");
    await click(view, ".register-decision button", "Cancelar solicitud");
    await registerState(view, cancelLabel, "Cancelada");
    console.log("OK El solicitante cancela su solicitud desde Ajustes con un motivo y la fila pasa a Cancelada.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Approver");
    await click(view, ".nav-item", "Ajustes");
    await openAdjustment(view, rejectLabel);
    assert.deepEqual(await view.evaluate("[...document.querySelectorAll('.adjustment-item[open] .register-decision button')].map(b => b.textContent.trim())"),
        ["Aprobar y aplicar", "Rechazar ajuste"]);
    await click(view, ".register-decision button", "Rechazar ajuste");
    await waitFor(() => view.evaluate("document.querySelector('.register-decision [role=alert]')?.textContent.includes('motivo para rechazar')"),
        "motivo para rechazo");
    await setControl(view, ".register-decision textarea", "Rechazo porque el recuento no fue verificado.");
    await click(view, ".register-decision button", "Rechazar ajuste");
    await registerState(view, rejectLabel, "Rechazada");
    console.log("OK Otra persona autorizada rechaza desde Ajustes y la fila conserva su historial.");

    await openAdjustment(view, approveLabel);
    await click(view, ".register-decision button", "Aprobar y aplicar");
    await waitFor(() => view.evaluate("document.querySelector('.register-decision [role=alert]')?.textContent.includes('motivo para aprobar')"),
        "motivo para aprobación");
    await setControl(view, ".register-decision textarea", "Aprobé tras revisar el recuento de arroz.");
    await stop(api);
    await click(view, ".register-decision button", "Aprobar y aplicar");
    await waitFor(() => view.evaluate("document.querySelector('.register-decision [role=alert]')?.textContent.includes('No se pudo confirmar')"),
        "aprobación pendiente de confirmación");
    await registerState(view, approveLabel, "Pendiente");
    await startApi();
    await click(view, ".register-decision button", "Reintentar aprobación");
    await registerState(view, approveLabel, "Aprobada");
    await waitFor(() => view.evaluate("document.querySelector('.adjustment-list')?.textContent.includes('Aprobé tras revisar el recuento de arroz.')"),
        "motivo visible en la decisión");
    if (screenshotPath) await capture(view, screenshotPath);
    console.log("OK Ajustes reintenta la aprobación tras reconectar y muestra el ajuste aplicado y su historial.");

    const db = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    let approvalCommand;
    try {
        const balance = db.prepare("SELECT balance FROM sync_balance WHERE sku = ?");
        assert.equal(balance.get("000125").balance, 2);
        assert.equal(balance.get("000126").balance, 125);
        const adjustments = db.prepare("SELECT request_id FROM sync_adjustment").all();
        assert.deepEqual(adjustments.map(row => row.request_id), [approvedRequest]);
        const audit = db.prepare("SELECT request, event FROM sync_review_event WHERE operation_id = ? ORDER BY version");
        const approvals = audit.all(approveCase);
        assert.equal(approvals.length, 3);
        approvalCommand = JSON.parse(approvals[2].request);
        for (const [operation, request, actorId, action] of [
            [approveCase, approvedRequest, "aprobador-lab", 3],
            [rejectCase, rejectedRequest, "aprobador-lab", 4],
            [cancelCase, cancelledRequest, "revisor-lab", 5]
        ]) {
            const event = JSON.parse(audit.all(operation).at(-1).event);
            assert.equal(event.AdjustmentRequestId, request);
            assert.equal(event.ActorId, actorId);
            assert.equal(event.Action, action);
        }
    } finally { db.close(); }
    assert.equal((await postApproval(approveCase, approvalCommand, "Approver")).status, 200);
    assert.equal((await postApproval(rejectCase, { ...approvalCommand, id: randomUUID(), requestId: rejectedRequest }, "Approver")).status, 409);
    assert.equal((await postApproval(cancelCase, { ...approvalCommand, id: randomUUID(), requestId: cancelledRequest }, "Approver")).status, 409);
    const stock = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(stock.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 1);
        assert.equal(stock.prepare("SELECT balance FROM sync_balance WHERE sku = '000126'").get().balance, 125);
    } finally { stock.close(); }
    console.log("OK El registro conserva autoría y vínculos. Rechazar o cancelar mantiene café en 2 bolsas y reintentar la aprobación deja un solo ajuste de 1,25 kg.");
}

async function testCancellation() {
    await startApi();
    let view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "2,0,0");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,1,1");
    const conflict = "section[aria-labelledby=sync-review-title]";
    await click(view, `${conflict} button`, "Revisar conflicto");
    await setControl(view, "#review-physical", "1");
    const requestReason = "Solicité un ajuste tras un recuento preliminar.";
    await setControl(view, "#review-reason", requestReason);
    await click(view, ".review-panel button", "Solicitar ajuste");
    await reviewStatus(view, "Ajuste solicitado");

    const central = join(folder, "servidor.db");
    const stockSql = "SELECT s.balance, r.revision FROM sync_balance s JOIN sync_stock_revision r ON r.sku = s.sku WHERE s.sku = '000125'";
    const receiptSql = "SELECT payload, decision, balance_after FROM sync_receipt WHERE id = ?";
    const reviewSql = "SELECT id, operation_id, request, event FROM sync_review_event WHERE operation_id = ? ORDER BY version";
    const operationId = "88af99db-5156-4594-9e56-1ea352ae131e";
    const beforeDb = new DatabaseSync(central, { readOnly: true });
    let request, receipt, stock;
    try {
        request = beforeDb.prepare(reviewSql).get(operationId);
        receipt = beforeDb.prepare(receiptSql).get(operationId);
        stock = beforeDb.prepare(stockSql).get();
        assert.equal(stock.balance, 2);
        assert.equal(JSON.parse(request.event).Action, 2);
    } finally { beforeDb.close(); }

    const reason = "Cancelo la solicitud para verificar el recuento con el inventario físico.";
    const cancellation = { id: randomUUID(), requestId: request.id, expectedVersion: 1, reason };
    for (const profile of ["Approver", "Observer"]) {
        const denied = await postCancellation(operationId, cancellation, profile);
        assert.equal(denied.status, 403);
        assert.match(await denied.json(), /Solo el solicitante/);
    }
    const invalid = await postCancellation(operationId, { ...cancellation, reason: "  " }, "Reviewer");
    assert.equal(invalid.status, 400);
    assert.match(await invalid.json(), /motivo de la cancelación/);
    await click(view, ".review-panel button", "Cancelar solicitud");
    await reviewStatus(view, "Escribe el motivo para cancelar el ajuste", "[role=alert]");
    console.log("OK La API y StockUp exigen motivo. Ni el aprobador ni otro usuario pueden cancelar la solicitud.");

    await setControl(view, "#adjustment-decision-reason", reason);
    await stop(api);
    await click(view, ".review-panel button", "Cancelar solicitud");
    await reviewStatus(view, "No se pudo confirmar la cancelación", "[role=alert]");
    await counts(view, "0,1,1");
    await startApi();
    await click(view, ".review-panel button", "Reintentar cancelación");
    await reviewStatus(view, "Ajuste cancelado. El conflicto sigue abierto.");
    await counts(view, "0,1,1");
    const history = await view.evaluate("document.querySelector('.review-panel .review-history').textContent");
    assert.ok(history.includes(reason) && history.includes(requestReason) && history.includes(request.id));
    assert.match(history, /Revisor autorizado de prueba/);
    assert.equal(await view.evaluate("document.querySelector('#adjustment-decision-title') === null"), true);
    if (screenshotPath) {
        await view.evaluate("document.querySelector('.review-panel').scrollIntoView({block:'start'})");
        await capture(view, screenshotPath);
    }
    console.log("OK El solicitante cancela al reconectar. La interfaz conserva la solicitud original y el conflicto abierto.");

    const savedDb = new DatabaseSync(central, { readOnly: true });
    let saved;
    try {
        const entries = savedDb.prepare(reviewSql).all(operationId);
        assert.equal(entries.length, 2);
        assert.deepEqual(entries[0], request);
        const event = JSON.parse(entries[1].event);
        assert.equal(event.Action, 5);
        assert.equal(event.ActorId, JSON.parse(request.event).ActorId);
        assert.equal(event.AdjustmentRequestId, request.id);
        assert.equal(event.AdjustmentMovementId, null);
        saved = JSON.parse(entries[1].request);
    } finally { savedDb.close(); }

    for (const response of await Promise.all([postCancellation(operationId, saved, "Reviewer"),
        postCancellation(operationId, saved, "Reviewer")])) {
        assert.equal(response.status, 200);
        assert.equal((await response.json()).history.length, 2);
    }
    assert.equal((await postApproval(operationId, { ...saved, id: randomUUID(), expectedVersion: 2 }, "Approver")).status, 409);
    assert.equal((await postRejection(operationId, { ...saved, id: randomUUID(), expectedVersion: 2 }, "Approver")).status, 409);

    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,1,1");
    await click(view, `${conflict} summary`);
    assert.match(await view.evaluate(`document.querySelector('${conflict} details').textContent`), /Ajuste cancelado/);
    const afterDb = new DatabaseSync(central, { readOnly: true });
    try {
        assert.equal(afterDb.prepare(reviewSql).all(operationId).length, 2);
        assert.deepEqual(afterDb.prepare(receiptSql).get(operationId), receipt);
        assert.deepEqual(afterDb.prepare(stockSql).get(), stock);
        assert.equal(afterDb.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 0);
    } finally { afterDb.close(); }
    console.log("OK Reintentar no duplica la cancelación. Al reabrir se mantienen el historial, el saldo de 2 bolsas y el movimiento original.");
}

async function testSyncAndDecisions() {
    await startApi();
    let view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "2,0,0");
    console.log("OK Windows muestra los dos movimientos ficticios en cola.");

    await stop(api);
    await click(view, ".sync-overview button", "Enviar movimientos");
    await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=alert]')?.textContent.includes('siguen en cola')"),
        "mensaje de API detenida");
    await counts(view, "2,0,0");
    console.log("OK Con la API detenida, el aviso deja visibles ambos pendientes y permite reintentar.");

    await startApi();
    await click(view, ".sync-overview button", "Reintentar envío");
    await counts(view, "0,1,1");
    const conflict = "section[aria-labelledby=sync-review-title]";
    assert.match(await view.evaluate(`document.querySelector('${conflict}').textContent`), /salida excede el saldo del servidor/);
    await click(view, `${conflict} summary`);
    await waitFor(() => view.evaluate(`document.querySelector('${conflict} details')?.open`), "detalle abierto");
    const details = await view.evaluate(`document.querySelector('${conflict} details').textContent`);
    assert.match(details, /88af99db-5156-4594-9e56-1ea352ae131e/);
    assert.match(details, /Versión 1/);
    assert.match(details, /Saldo de la API al responder: 2 bolsas/);
    console.log("OK El envío muestra un aplicado y un conflicto con causa, ID, versión y saldo de la prueba.");

    if (screenshotPath) await capture(view, screenshotPath);

    await click(view, ".nav-item", "Movimientos");
    await waitFor(() => view.evaluate("document.querySelector('#product') !== null"), "selector de producto");
    await view.evaluate(`(() => {
        const product = document.querySelector("#product");
        product.value = "000126";
        product.dispatchEvent(new Event("change", { bubbles: true }));
    })()`);
    await waitFor(() => view.evaluate("document.querySelector('#quantity-hint')?.textContent.includes('2 decimales')"), "producto fraccionario");
    await view.evaluate(`(() => {
        const input = document.querySelector("#quantity");
        input.value = "0,25";
        input.dispatchEvent(new Event("input", { bubbles: true }));
    })()`);
    await click(view, "form button[type=submit]", "Registrar entrada");
    await waitFor(() => view.evaluate("document.querySelector('.feedback')?.textContent.includes('guardado en este equipo')"), "entrada guardada");
    await click(view, ".connection");
    await counts(view, "1,1,1");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,2,1");
    console.log("OK Una entrada nueva de 0,25 kg creada en la interfaz llega a la API.");

    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,2,1");
    assert.match(await view.evaluate("document.querySelector('.sync-overview button').textContent"), /Actualizar saldos/);
    const server = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(server.prepare("SELECT balance FROM sync_balance WHERE sku = '000126'").get().balance, 150);
        assert.equal(server.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
        assert.equal(server.prepare("SELECT COUNT(*) AS total FROM sync_receipt").get().total, 4);
    } finally { server.close(); }
    console.log("OK Tras reabrir Windows, permanecen los recibos y el conflicto. Los saldos de la API conservan un solo efecto por movimiento.");

    await click(view, `${conflict} button`, "Revisar conflicto");
    await setControl(view, "#review-reason", "Falta comprobar la entrega con el segundo dispositivo.");
    await click(view, ".review-panel button", "Guardar y dejar abierto");
    await reviewStatus(view, "El conflicto sigue abierto");
    await counts(view, "0,2,1");
    assert.match(await view.evaluate("document.querySelector('.review-panel .review-history').textContent"), /Revisor autorizado de prueba/);
    console.log("OK La revisión sin recuento conserva un hallazgo auditado y deja abierto el caso.");
    const originalId = "88af99db-5156-4594-9e56-1ea352ae131e";
    const stale = await postReview(originalId, { id: randomUUID(), expectedVersion: 0, action: 0,
        reason: "Revisión en una versión anterior del caso", physicalCount: null, expectedBalance: null, expectedUnit: null });
    assert.equal(stale.status, 409);
    assert.equal(await stale.json(), "El caso cambió. Actualiza su historial antes de continuar.");
    console.log("OK La API exige la versión vigente del caso antes de guardar otra revisión.");

    await setControl(view, "#review-physical", "1");
    await setControl(view, "#review-reason", "Se revisaron ambos movimientos y se hizo el recuento.");
    await click(view, ".review-panel button", "Conciliar sin ajuste");
    await reviewStatus(view, "Las existencias físicas difieren", "[role=alert]");
    await counts(view, "0,2,1");
    console.log("OK El servidor impide cerrar sin ajuste cuando el recuento difiere del saldo.");

    await setControl(view, "#review-physical", "2");
    await stop(api);
    await click(view, ".review-panel button", "Conciliar sin ajuste");
    await reviewStatus(view, "No se pudo confirmar la revisión", "[role=alert]");
    await counts(view, "0,2,1");
    await startApi();
    await click(view, ".review-panel button", "Reintentar registro");
    await reviewStatus(view, "Conflicto conciliado sin ajuste");
    await counts(view, "0,2,0");
    assert.match(await view.evaluate("document.querySelector('[aria-labelledby=sync-closed-title]').textContent"), /Conciliado/);
    console.log("OK La API es necesaria para cerrar. Al recuperarla, el recuento compatible cierra el caso sin afectar el saldo.");

    const audit = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    let savedClose;
    try {
        savedClose = JSON.parse(audit.prepare("SELECT request FROM sync_review_event WHERE operation_id = ? AND version = 2")
            .get(originalId).request);
    } finally { audit.close(); }
    assert.equal((await postReview(originalId, savedClose, false)).status, 403);
    const simultaneous = await Promise.all([postReview(originalId, savedClose), postReview(originalId, savedClose)]);
    for (const response of simultaneous) {
        assert.equal(response.status, 200);
        assert.equal((await response.json()).history.length, 2);
    }
    assert.equal((await postReview(originalId, { ...savedClose, id: randomUUID() })).status, 409);
    console.log("OK Un cliente ajeno a la sesión no puede conciliar. Los reintentos simultáneos no duplican el cierre.");

    await click(view, ".nav-item", "Movimientos");
    await click(view, ".segments button", "Salida");
    await setControl(view, "#product", "000125", "change");
    await waitFor(() => view.evaluate("document.querySelector('#quantity-hint')?.textContent.includes('cantidades enteras')"), "producto entero");
    await setControl(view, "#quantity", "3");
    await withApiUnavailable(async () => {
        await click(view, "form button[type=submit]", "Registrar salida");
        await waitFor(() => view.evaluate("document.querySelector('#exit-receipt-title') !== null"), "salida retenida guardada");
    });
    await click(view, ".connection");
    await counts(view, "1,2,0");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,2,1");

    await click(view, `${conflict} button`, "Revisar conflicto");
    await setControl(view, "#review-physical", "0");
    await setControl(view, "#review-reason", "El recuento ficticio de hoy fue cero. Requiere corrección aprobada.");
    await click(view, ".review-panel button", "Solicitar ajuste");
    await reviewStatus(view, "Ajuste solicitado");
    await counts(view, "0,2,1");
    assert.match(await view.evaluate("document.querySelector('.review-panel .review-history').textContent"), /Ajuste propuesto\s*[-−]2 bolsas/);
    assert.match(await view.evaluate("document.querySelector('.review-panel p.notice.warning').textContent"), /pendiente de aprobación/);
    if (reviewScreenshot) {
        await view.evaluate("document.querySelector('.review-panel').scrollIntoView({block:'start'})");
        await capture(view, reviewScreenshot);
    }
    console.log("OK Un recuento de cero permite solicitar un ajuste de -2, que queda pendiente sin afectar existencias.");

    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,2,1");
    await click(view, "[aria-labelledby=sync-closed-title]>summary");
    await click(view, "[aria-labelledby=sync-closed-title] .movement-detail>summary");
    assert.match(await view.evaluate("document.querySelector('[aria-labelledby=sync-closed-title]').textContent"),
        /Falta comprobar la entrega con el segundo dispositivo/);
    await click(view, `${conflict} summary`);
    assert.match(await view.evaluate(`document.querySelector('${conflict}').textContent`), /Ajuste solicitado/);
    const persisted = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(persisted.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
        assert.equal(persisted.prepare("SELECT COUNT(*) AS total FROM sync_receipt").get().total, 5);
        assert.equal(persisted.prepare("SELECT COUNT(*) AS total FROM sync_review_event").get().total, 3);
        assert.equal(persisted.prepare("SELECT decision FROM sync_receipt WHERE id = ?").get(originalId).decision, "InsufficientStock");
    } finally { persisted.close(); }
    console.log("OK Reabrir la app conserva notas, cierre, solicitud y recibos originales. Los saldos de prueba quedaron intactos.");

    const reviewDb = join(folder, "servidor.db");
    const pendingDb = new DatabaseSync(reviewDb, { readOnly: true });
    let pendingAdjustment;
    try {
        pendingAdjustment = pendingDb.prepare("SELECT id, operation_id, event FROM sync_review_event")
            .all().find(event => JSON.parse(event.event).Action === 2);
        assert.ok(pendingAdjustment);
        assert.equal(pendingDb.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 0);
    } finally { pendingDb.close(); }
    const operationId = pendingAdjustment.operation_id;
    const approval = { id: randomUUID(), requestId: pendingAdjustment.id, expectedVersion: 1, reason: "Validación independiente del recuento" };
    const self = await postApproval(operationId, approval, "Reviewer");
    assert.equal(self.status, 403);
    assert.match(await self.json(), /otra persona autorizada/);
    const observer = await postApproval(operationId, approval, "Observer");
    assert.equal(observer.status, 403);
    assert.match(await observer.json(), /no tiene permiso/);
    console.log("OK El servidor bloquea la autoaprobación y la aprobación por un usuario sin permiso.");

    const injectFailure = new DatabaseSync(reviewDb);
    try {
        injectFailure.exec("CREATE TRIGGER test_abort_approval BEFORE INSERT ON sync_review_event BEGIN SELECT RAISE(ABORT, 'Fallo ficticio de auditoría'); END");
        assert.equal((await postApproval(operationId, approval, "Approver")).status, 500);
        assert.equal(injectFailure.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 0);
        assert.equal(injectFailure.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 2);
    } finally {
        injectFailure.exec("DROP TRIGGER IF EXISTS test_abort_approval");
        injectFailure.close();
    }
    console.log("OK Un fallo al guardar la auditoría revierte el movimiento y el cambio de saldo.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Approver");
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,2,1");
    await click(view, `${conflict} button`, "Continuar conciliación");
    await setControl(view, "#adjustment-decision-reason", "Se comprobaron las existencias y se acepta el recuento físico.");
    await stop(api);
    await click(view, ".review-panel button", "Aprobar y aplicar");
    await reviewStatus(view, "No se pudo confirmar la aprobación", "[role=alert]");
    await counts(view, "0,2,1");
    await startApi();
    await click(view, ".review-panel button", "Reintentar aprobación");
    await reviewStatus(view, "Ajuste aprobado y aplicado");
    await counts(view, "0,2,0");
    const approvalHistory = await view.evaluate("document.querySelector('.review-panel .review-history').textContent");
    assert.match(approvalHistory, /Revisor autorizado de prueba/);
    assert.match(approvalHistory, /Aprobador autorizado de prueba/);
    assert.match(approvalHistory, /Saldo de la API después del ajuste\s*0 bolsas/);
    assert.match(approvalHistory, /Movimiento de ajuste [\da-f-]+/);
    if (approvalScreenshot) {
        await view.evaluate("document.querySelector('.review-panel').scrollIntoView({block:'start'})");
        await capture(view, approvalScreenshot);
    }
    console.log("OK La otra identidad aprueba desde Windows al reconectar; la API pasa de 2 bolsas a 0 y conserva ambos responsables.");

    const approvedDb = new DatabaseSync(reviewDb, { readOnly: true });
    let applied;
    try {
        const stored = approvedDb.prepare("SELECT request, event FROM sync_review_event WHERE operation_id = ? ORDER BY version DESC LIMIT 1")
            .get(operationId);
        applied = JSON.parse(stored.request);
        const auditEvent = JSON.parse(stored.event);
        const adjustment = approvedDb.prepare("SELECT id, request_id, delta, balance_before, balance_after FROM sync_adjustment").get();
        assert.equal(adjustment.id, auditEvent.AdjustmentMovementId);
        assert.equal(adjustment.request_id, pendingAdjustment.id);
        assert.equal(adjustment.delta, -2);
        assert.equal(adjustment.balance_before, 2);
        assert.equal(adjustment.balance_after, 0);
    } finally { approvedDb.close(); }
    const acks = await Promise.all([postApproval(operationId, applied, "Approver"), postApproval(operationId, applied, "Approver")]);
    for (const ack of acks) {
        assert.equal(ack.status, 200);
        assert.equal((await ack.json()).history.length, 2);
    }
    assert.equal((await postApproval(operationId, { ...applied, id: randomUUID() }, "Approver")).status, 409);
    console.log("OK Múltiples reenvíos devuelven la misma aprobación y otra orden de aprobación se bloquea.");

    const unit = { symbol: "bolsa", version: 1, precision: 0 };
    const makeMovement = async kind => {
        const movement = { id: randomUUID(), device: "windows-lab", sku: "000125", kind, quantity: 1,
            unit, recordedAt: new Date().toISOString(), note: "Movimiento ficticio para validar la referencia" };
        const response = await postToLab("/sync/movements", movement, "Reviewer");
        assert.equal(response.status, 200);
        return { id: movement.id, decision: (await response.json()).result.decision };
    };
    const staleCase = await makeMovement(1);
    assert.equal(staleCase.decision, 1);
    const staleRequest = { id: randomUUID(), expectedVersion: 0, action: 2, reason: "Apareció 1 bolsa tras verificar",
        physicalCount: "1", expectedBalance: 0, expectedUnit: unit };
    assert.equal((await postReview(staleCase.id, staleRequest)).status, 200);
    assert.equal((await makeMovement(0)).decision, 0);
    assert.equal((await makeMovement(1)).decision, 0);
    const obsolete = await postApproval(staleCase.id, { ...approval, id: randomUUID(), requestId: staleRequest.id }, "Approver");
    assert.equal(obsolete.status, 409);
    assert.match(await obsolete.json(), /existencias o la unidad cambiaron/);
    console.log("OK Dos movimientos que devuelven el saldo al mismo número invalidan la referencia anterior.");

    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,2,0");
    await waitFor(() => view.evaluate("document.querySelector('[aria-labelledby=sync-closed-title]')?.textContent.includes('Ajuste aprobado y aplicado')"),
        "aprobación en historial tras reabrir");
    const finalDb = new DatabaseSync(reviewDb, { readOnly: true });
    try {
        assert.equal(finalDb.prepare("SELECT COUNT(*) AS total FROM sync_adjustment").get().total, 1);
        assert.equal(finalDb.prepare("SELECT balance FROM sync_balance WHERE sku = '000125'").get().balance, 0);
        assert.equal(finalDb.prepare("SELECT decision FROM sync_receipt WHERE id = ?").get(operationId).decision, "InsufficientStock");
    } finally { finalDb.close(); }
    console.log("OK La reapertura conserva los originales, la solicitud y la aprobación con un solo movimiento de ajuste.");

    await click(view, ".nav-item", "Movimientos");
    await click(view, ".segments button", "Salida");
    await setControl(view, "#product", "000125", "change");
    await waitFor(() => view.evaluate("document.querySelector('#quantity-hint')?.textContent.includes('cantidades enteras')"), "producto entero");
    await setControl(view, "#quantity", "2");
    await withApiUnavailable(async () => {
        await click(view, "form button[type=submit]", "Registrar salida");
        await waitFor(() => view.evaluate("document.querySelector('#exit-receipt-title') !== null"), "salida del caso de rechazo");
    });
    await click(view, ".connection");
    await counts(view, "1,2,0");
    await click(view, ".sync-overview button", "Enviar movimientos");
    await counts(view, "0,2,1");
    await click(view, `${conflict} button`, "Revisar conflicto");
    await setControl(view, "#review-physical", "1");
    await setControl(view, "#review-reason", "Recuento preliminar de una bolsa pendiente de verificación.");
    await click(view, ".review-panel button", "Solicitar ajuste");
    await reviewStatus(view, "Ajuste solicitado");

    const beforeRejection = new DatabaseSync(reviewDb, { readOnly: true });
    let rejectionRequest, originalReceipt, stockBefore;
    try {
        rejectionRequest = beforeRejection.prepare("SELECT id, operation_id, event FROM sync_review_event ORDER BY rowid DESC LIMIT 1").get();
        originalReceipt = beforeRejection.prepare("SELECT payload, decision, balance_after FROM sync_receipt WHERE id = ?")
            .get(rejectionRequest.operation_id);
        stockBefore = beforeRejection.prepare(
            "SELECT s.balance, r.revision FROM sync_balance s JOIN sync_stock_revision r ON r.sku = s.sku WHERE s.sku = '000125'"
        ).get();
    } finally { beforeRejection.close(); }
    const rejectionCaseId = rejectionRequest.operation_id;
    const rejection = { id: randomUUID(), requestId: rejectionRequest.id, expectedVersion: 1,
        reason: "El recuento está incompleto y requiere otra verificación." };
    assert.equal((await postRejection(rejectionCaseId, rejection, "Reviewer")).status, 403);
    assert.equal((await postRejection(rejectionCaseId, rejection, "Observer")).status, 403);
    const blankReason = await postRejection(rejectionCaseId, { ...rejection, reason: "   " }, "Approver");
    assert.equal(blankReason.status, 400);
    assert.match(await blankReason.json(), /motivo del rechazo/);
    console.log("OK La API exige un motivo de rechazo y valida la separación y los permisos.");

    socket.close();
    await stop(desktop);
    view = await openDesktop("Approver");
    await click(view, ".summary-link[aria-label*=sincronización]");
    await click(view, `${conflict} button`, "Continuar conciliación");
    await click(view, ".review-panel button", "Rechazar ajuste");
    await reviewStatus(view, "Escribe el motivo para rechazar el ajuste", "[role=alert]");
    await setControl(view, "#adjustment-decision-reason", rejection.reason);
    await stop(api);
    await click(view, ".review-panel button", "Rechazar ajuste");
    await reviewStatus(view, "No se pudo confirmar el rechazo", "[role=alert]");
    await counts(view, "0,2,1");
    await startApi();
    await click(view, ".review-panel button", "Reintentar rechazo");
    await reviewStatus(view, "Ajuste rechazado. El conflicto sigue abierto.");
    await counts(view, "0,2,1");
    const rejectedHistory = await view.evaluate("document.querySelector('.review-panel .review-history').textContent");
    assert.match(rejectedHistory, /Recuento preliminar de una bolsa pendiente de verificación/);
    assert.match(rejectedHistory, /El recuento está incompleto y requiere otra verificación/);
    assert.match(rejectedHistory, /Aprobador autorizado de prueba/);
    assert.ok(rejectedHistory.includes(rejectionRequest.id));
    assert.equal(await view.evaluate("document.querySelector('#adjustment-decision-title') === null"), true);
    if (rejectionScreenshot) {
        await view.evaluate("document.querySelector('.review-panel').scrollIntoView({block:'start'})");
        await capture(view, rejectionScreenshot);
    }
    console.log("OK Windows registra el rechazo tras reconectar y conserva el conflicto abierto.");

    const rejectedDb = new DatabaseSync(reviewDb, { readOnly: true });
    let savedRejection;
    try {
        const last = rejectedDb.prepare("SELECT request, event FROM sync_review_event WHERE operation_id = ? ORDER BY version DESC LIMIT 1")
            .get(rejectionCaseId);
        savedRejection = JSON.parse(last.request);
        const event = JSON.parse(last.event);
        assert.equal(event.Action, 4);
        assert.equal(event.AdjustmentRequestId, rejectionRequest.id);
        assert.equal(event.AdjustmentMovementId, null);
    } finally { rejectedDb.close(); }
    const repeatRejection = await Promise.all([postRejection(rejectionCaseId, savedRejection, "Approver"),
        postRejection(rejectionCaseId, savedRejection, "Approver")]);
    for (const response of repeatRejection) {
        assert.equal(response.status, 200);
        assert.equal((await response.json()).history.length, 2);
    }
    assert.equal((await postApproval(rejectionCaseId, savedRejection, "Approver")).status, 409);
    assert.equal((await postApproval(rejectionCaseId, { ...savedRejection, id: randomUUID(), expectedVersion: 2 }, "Approver")).status, 409);

    socket.close();
    await stop(desktop);
    view = await openDesktop();
    await click(view, ".summary-link[aria-label*=sincronización]");
    await counts(view, "0,2,1");
    await click(view, `${conflict} summary`);
    assert.match(await view.evaluate(`document.querySelector('${conflict} details').textContent`), /Ajuste rechazado/);
    const afterRejection = new DatabaseSync(reviewDb, { readOnly: true });
    try {
        assert.deepEqual(afterRejection.prepare("SELECT payload, decision, balance_after FROM sync_receipt WHERE id = ?")
            .get(rejectionCaseId), originalReceipt);
        assert.deepEqual(afterRejection.prepare(
            "SELECT s.balance, r.revision FROM sync_balance s JOIN sync_stock_revision r ON r.sku = s.sku WHERE s.sku = '000125'"
        ).get(), stockBefore);
        assert.equal(afterRejection.prepare("SELECT COUNT(*) AS total FROM sync_adjustment WHERE request_id = ?")
            .get(rejectionRequest.id).total, 0);
    } finally { afterRejection.close(); }
    console.log("OK Reintentar no duplica el rechazo, la solicitud rechazada no se puede aprobar y la reapertura conserva el historial y el saldo.");
}

async function testDemoSession() {
    await startApi(true);
    const view = await openDesktop(null, session, true);
    assert.equal(await view.evaluate("Boolean(document.querySelector('.app-frame') && !document.querySelector('#session-login'))"), true);
    await click(view, ".nav-item", "Usuarios");
    await waitFor(() => view.evaluate("document.querySelector('.users-panel')?.textContent.includes('Nuevo usuario')"),
        "permisos del administrador ficticio");
    console.log("OK El arranque de la demo abre el inventario con una sesión validada de administrador.");

    await click(view, ".session-exit", "Cerrar sesión");
    await waitFor(() => view.evaluate("document.querySelector('.session-card [role=status]')?.textContent.includes('Sesión cerrada.')"),
        "cierre de sesión ficticia confirmado");
    const database = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(database.prepare("SELECT COUNT(*) AS total FROM lab_sessions WHERE user_id = 'administrador-lab'").get().total, 0);
    } finally { database.close(); }
    assert.equal(await view.evaluate("Boolean(document.querySelector('#session-login') && !document.querySelector('.app-frame'))"), true);

    const admin = await readLabProfile("Administrator");
    await signInDesktop(view, { ...admin, credential: JSON.stringify(admin.credential) });
    console.log("OK Cerrar sesión revoca el acceso. Se puede volver a entrar pegando la credencial actual, incluso con las comillas del JSON.");
}

async function testPortfolio() {
    assert.ok(screenshotPath, "Indica la carpeta que recibirá las capturas.");
    const csv = fileURLToPath(new URL("../../demo/inventario.csv", import.meta.url));
    await startApi(true);
    const view = await openDesktop("Administrator");
    await mkdir(screenshotPath, { recursive: true });

    await click(view, ".nav-item", "Productos");
    await click(view, "button.secondary", "Importar inventario inicial");
    await waitFor(() => view.evaluate("Boolean(document.querySelector('#initial-inventory-file'))"), "archivo de inventario");
    const { root } = await view.command("DOM.getDocument");
    const { nodeId } = await view.command("DOM.querySelector", { nodeId: root.nodeId, selector: "#initial-inventory-file" });
    await view.command("DOM.setFileInputFiles", { nodeId, files: [csv] });
    await click(view, ".initial-inventory button.primary", "Confirmar importación");
    await waitFor(() => view.evaluate("document.querySelector('.initial-import-result')?.textContent.includes('guardados: 3')"),
        "apertura de los tres productos ficticios");
    await click(view, ".connection");
    await click(view, ".sync-overview button", "Sincronizar catálogo");
    await counts(view, "0,3,0");

    await withApiUnavailable(async () => {
        await click(view, ".nav-item", "Movimientos");
        await click(view, ".segments button", "Entrada");
        await setControl(view, "#product", "000126", "change");
        await setControl(view, "#quantity", "1,25");
        await click(view, "form button[type=submit]", "Registrar entrada");
        await waitFor(() => view.evaluate("document.querySelector('.feedback')?.textContent.includes('Movimiento guardado')"),
            "entrada ficticia registrada");

        await click(view, ".segments button", "Salida");
        await setControl(view, "#product", "000125", "change");
        await setControl(view, "#quantity", "2");
        await waitFor(() => view.evaluate(`(() => {
            const form = document.querySelector('.exit-form, .movement-form') ?? document.querySelector('form');
            return form?.textContent.includes('Saldo local previsto') && form.textContent.includes('3 bolsas');
        })()`), "vista previa de la salida ficticia");
        await capture(view, join(screenshotPath, "02-registrar-salida-movil.png"), 420, 880);
        await click(view, "form button[type=submit]", "Registrar salida");
        await waitFor(() => view.evaluate("document.querySelector('#exit-receipt-result')?.textContent.includes('Pendiente de sincronizar')"),
            "salida ficticia guardada sin API");
        await click(view, ".connection");
        await counts(view, "2,3,0");
        await click(view, ".sync-overview button", "Enviar movimientos");
        await waitFor(() => view.evaluate("document.querySelector('.sync-overview [role=alert]')?.textContent.includes('siguen en cola')"),
            "aviso de envío sin conexión");
        await click(view, "#sync-pending-title");
        await capture(view, join(screenshotPath, "04-cola-pendiente.png"), 1360, 625);
    });

    await click(view, ".sync-overview button", "Reintentar envío");
    await counts(view, "0,5,0");
    const ledger = new DatabaseSync(join(folder, "servidor.db"), { readOnly: true });
    try {
        assert.equal(ledger.prepare("SELECT COUNT(*) AS total FROM sync_receipt").get().total, 5);
        const balance = ledger.prepare("SELECT balance FROM sync_balance WHERE sku = ?");
        assert.equal(balance.get("000125").balance, 3);
        assert.equal(balance.get("000126").balance, 125);
    } finally { ledger.close(); }
    await click(view, ".nav-item", "Inicio");
    await waitFor(() => view.evaluate("document.querySelector('[data-overview-count=active]')?.textContent === '7'"),
        "panel del catálogo ficticio");
    await click(view, ".dashboard-activity > summary", "Actividad");
    await capture(view, join(screenshotPath, "01-panel-windows.png"), 1360, 755);

    await click(view, ".nav-item", "Historial");
    await waitFor(() => view.evaluate(`document.querySelector('.movements')?.innerText.includes('Café molido') &&
        document.querySelector('.movements')?.innerText.includes('Arroz a granel')`),
        "historial con la entrada y la salida ficticias");
    await capture(view, join(screenshotPath, "03-historial-windows.png"), 1360, 700);
    console.log("OK Se importaron tres productos, se sincronizaron cinco movimientos sin duplicados y se guardaron las capturas.");
}

try {
    await (demoSessionOnly ? testDemoSession() : portfolioOnly ? testPortfolio() : syncPairOnly || integralPairOnly || offlineReopenOnly || deviceLossOnly || onlineExitsOnly || onlineExitsWindowsOnly ||
        confirmedStockOnly || confirmedStockWindowsOnly || catalogSyncOnly || catalogSyncWindowsOnly ||
        catalogEditsOnly || catalogEditsWindowsOnly || catalogReviewOnly || pilotPairOnly || pilotCatalogOnly ||
        interfacePairOnly || compactScreensOnly || wifiIconOnly || workspaceReviewOnly
        ? testSyncPair({ withRecovery: integralPairOnly, withOnlineExits: onlineExitsOnly || onlineExitsWindowsOnly,
            windowsOnly: onlineExitsWindowsOnly || confirmedStockWindowsOnly || catalogSyncWindowsOnly || catalogEditsWindowsOnly,
            withConfirmedStock: confirmedStockOnly || confirmedStockWindowsOnly, withCatalogSync: catalogSyncOnly || catalogSyncWindowsOnly,
            withCatalogEdits: catalogEditsOnly || catalogEditsWindowsOnly, withCatalogReview: catalogReviewOnly,
            withPilot: pilotPairOnly, withPilotCatalog: pilotCatalogOnly, withInterface: interfacePairOnly,
            withCompactScreens: compactScreensOnly, withNetworkIcon: wifiIconOnly, withWorkspaceReview: workspaceReviewOnly,
            withOfflineReopen: offlineReopenOnly, withDeviceLoss: deviceLossOnly })
        : overviewTotalsOnly ? testOverviewTotals() : stockAlertsOnly ? testStockAlerts() :
        catalogFiltersOnly ? testCatalogFilters() : initialImportOnly ? testInitialInventoryImport() : inventoryRolesOnly ? testInventoryRoles() : sessionOnly ? testSignInAndOut() : reactivateOnly ? testUserAccounts(true) : usersOnly ? testUserAccounts() : permissionsOnly ? testUserPermissions() :
        auditOnly ? testAdjustmentAudit() : adjustmentActionsOnly ? testAdjustmentActions() :
        adjustmentsOnly ? testAdjustmentRegister() : cancelOnly ? testCancellation() : testSyncAndDecisions());
} finally {
    socket?.close();
    await Promise.all([...children].map(stop));
}
