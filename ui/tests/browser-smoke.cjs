const { chromium } = require(process.env.TIA_ASSIST_PLAYWRIGHT || "playwright");
const { spawn } = require("node:child_process");
const { DatabaseSync } = require("node:sqlite");
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const http = require("node:http");
const assert = require("node:assert/strict");

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "tia-assist-browser-"));
const projectPath = path.join(profile, "Fixture.ap20");
fs.writeFileSync(projectPath, "");
const db = new DatabaseSync(path.join(profile, "chats.sqlite3"));
db.exec("CREATE TABLE workspace (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
db.prepare("INSERT INTO workspace VALUES (1, ?)").run(JSON.stringify({
  projects: [{ id: "883478eb-5fe2-414d-9898-7fcfc378f566", path: projectPath }],
  chats: [], turns: {}, summaries: {}
}));
db.close();

const port = process.env.TIA_ASSIST_TEST_PORT || "15349";
const base = "http://127.0.0.1:" + port;
const projectQuestion = "Are Subcycle blocks called in every station?";
const executable = path.join(__dirname, "..", "bin", process.env.TIA_ASSIST_TEST_CONFIGURATION || "Debug", "net10.0-windows", "TiaAssist.exe");
const app = spawn(executable, [], {
  env: { ...process.env, TIA_ASSIST_PROFILE: profile, TIA_ASSIST_PORT: port },
  stdio: "ignore",
  windowsHide: true
});
const model = http.createServer((request, response) => {
  if (request.headers.authorization === "Bearer expired-fixture-key") {
    response.writeHead(401);
    response.end(JSON.stringify({ error: { code: "invalid_api_key", message: "Incorrect key: expired-...-key" } }));
    return;
  }
  if (request.headers.authorization !== "Bearer local-ui-test-token") {
    response.writeHead(401);
    response.end();
    return;
  }
  if (request.method === "GET" && request.url === "/v1/models") {
    response.end(JSON.stringify({ data: [{ id: "gpt-6.2-sol" }, { id: "browser-fixture" }] }));
    return;
  }
  const responses = request.url === "/v1/responses";
  if (!responses && request.url !== "/v1/chat/completions") {
    response.writeHead(404);
    response.end();
    return;
  }
  let body = "";
  request.on("data", chunk => body += chunk);
  request.on("end", () => {
    const data = JSON.parse(body);
    if (responses) {
      if (data.model !== "gpt-6.2-sol" || data.reasoning?.effort !== "medium" || data.store !== false)
        return response.writeHead(400).end(JSON.stringify({ error: "Unexpected Responses settings." }));
      if (data.input.at(-1)?.content === projectQuestion) {
        assert.ok(data.tools?.some(tool => tool.name === "WaitForProjectConnection"));
        const knowledge = data.input.find(item => item.content?.startsWith("Selected knowledge for this task:"));
        assert.ok(knowledge?.content.includes("PIA-Custom/capabilities/CheckLibraryUsage.md"));
        assert.ok(!knowledge?.content.includes("PIA-Custom/capabilities/ExportExcel.md"));
        const answer = { status: "completed", output: [{
          type: "function_call", call_id: "call_wait_for_connection", name: "WaitForProjectConnection", arguments: "{}"
        }] };
        response.writeHead(200, { "Content-Type": "text/event-stream" });
        response.end("data: " + JSON.stringify({ type: "response.completed", response: answer }) + "\n\n");
        return;
      }
      const markdown = [
        "Antwort aus dem Testmodell.", "", "### Prüfung", "", "**Ergebnis:** " + String.fromCharCode(96) + "PLC_1" + String.fromCharCode(96),
        "", "- Schritt eins", "  - Unterschritt", "", "| Name | Status |", "| --- | --- |", "| Motor | Bereit |", "",
        "~~~scl", "    #Motor := TRUE;", "~~~", "",
        "LongPath_" + "station".repeat(90), "",
        "~~~scl", "    #LongSignal := " + "Feature_".repeat(95) + ";", "~~~", "",
        "| " + Array.from({ length: 18 }, (_, index) => "Column" + index).join(" | ") + " |",
        "| " + Array(18).fill("---").join(" | ") + " |",
        "| " + Array(18).fill("value").join(" | ") + " |", "",
        "<script>window.markdownExecuted = true</script>", "", "[Unsicher](javascript:alert)"
      ].join("\n");
      const answer = {
        status: "completed",
        output: [{ type: "message", content: [{ type: "output_text", text: markdown }] }],
        usage: { input_tokens: 1250, input_tokens_details: { cached_tokens: 256 } }
      };
      if (!data.stream) return response.end(JSON.stringify(answer));
      response.writeHead(200, { "Content-Type": "text/event-stream" });
      response.end("data: " + JSON.stringify({ type: "response.completed", response: answer }) + "\n\n");
      return;
    }
    if (!data.stream) return response.end(JSON.stringify({ choices: [{ message: { role: "assistant", content: "OK" } }] }));
    response.writeHead(200, { "Content-Type": "text/event-stream" });
    const chunk = { choices: [{ delta: { content: "Antwort aus dem Testmodell." }, finish_reason: "stop" }] };
    response.end("data: " + JSON.stringify(chunk) + "\n\ndata: [DONE]\n\n");
  });
});

async function run() {
  let browser;
  try {
    await new Promise(resolve => model.listen(0, "127.0.0.1", resolve));
    for (let i = 0; i < 50; i++) {
      if (app.exitCode !== null) throw new Error("TIA Assist exited during startup.");
      try { if ((await fetch(base + "/api/about")).ok) break; } catch {}
      await new Promise(resolve => setTimeout(resolve, 200));
    }

    assert.equal((await fetch(base + "/api/settings/test", { method: "POST" })).status, 403);
    browser = await chromium.launch({ channel: "msedge", headless: true });
    const page = await browser.newPage({ viewport: { width: 1366, height: 900 } });
    page.setDefaultTimeout(12000);
    const errors = [];
    let sentMessages = 0;
    page.on("request", request => {
      if (request.method() === "POST" && request.url().endsWith("/send")) sentMessages += 1;
    });
    page.on("pageerror", error => errors.push(error.message));
    const button = name => page.getByRole("button", { name, exact: true });
    const text = value => page.getByText(value, { exact: true });
    const clickNav = name => page.getByRole("navigation").getByRole("button", { name }).click();

    await page.goto(base);
    await text("Fixture.ap20").first().waitFor();
    await button("Projekt hinzufügen").waitFor();
    await page.getByAltText("PIA Automation").evaluate(image => image.decode());
    await page.getByRole("textbox", { name: "Nachricht" }).waitFor();
    assert.ok(await page.getByRole("textbox", { name: "Nachricht" }).isEnabled());
    const starterGroup = page.getByRole("group", { name: "IAS-Beispielfragen" });
    await starterGroup.waitFor();
    assert.equal(await starterGroup.getByRole("button").count(), 4);
    const starterComposer = page.getByRole("textbox", { name: "Nachricht" });
    for (const [title, prompt] of [
      ["IAS-Funktionen im Projekt", "Welche IAS Funktionen sind im Projekt verwendet?"],
      ["Subcycle-Aufrufe prüfen", "Sind überall Subcycle Bausteine aufgerufen?"],
      ["Sensorwert bei Änderung senden", 'Sende bei Wertänderung von Variable "MyVariable" den aktuellen Wert als Sensordaten'],
      ["Fehlende IAS-Aufrufe finden", "Fehlen in einer Station IAS Aufrufe?"]
    ]) {
      await starterGroup.getByRole("button", { name: title, exact: true }).click();
      assert.equal(await starterComposer.inputValue(), prompt);
      assert.equal(await starterComposer.evaluate(input => input === document.activeElement), true);
    }
    assert.equal(sentMessages, 0);
    await starterComposer.clear();
    await page.setViewportSize({ width: 400, height: 800 });
    assert.equal(await starterGroup.evaluate(group => group.scrollWidth <= group.clientWidth), true);
    await page.setViewportSize({ width: 1366, height: 900 });
    await button("Verbinden").click();
    await text("Aktion erforderlich").waitFor();

    await clickNav("Einstellungen");
    await page.getByLabel("API-Basis-URL", { exact: true }).fill("http://127.0.0.1:" + model.address().port + "/v1");
    const roundLimit = page.getByRole("spinbutton", { name: "Werkzeugrundenlimit pro Nachricht" });
    assert.equal(await roundLimit.inputValue(), "0");
    await roundLimit.fill("12");
    const tokenField = page.getByLabel("API-Token", { exact: true });
    await tokenField.fill("expired-fixture-key");
    await button("Speichern").click();
    await page.getByText("Der API-Anbieter hat den Schlüssel abgelehnt.", { exact: false }).waitFor();
    assert.equal(await page.getByText("expired-...-key", { exact: false }).count(), 0);
    await button("English").click();
    await page.getByRole("heading", { name: "LLM connection", exact: true }).waitFor();
    await page.getByText("The API provider rejected the key.", { exact: false }).waitFor();
    assert.equal(await page.locator("html").getAttribute("lang"), "en");
    await button("Deutsch").click();
    await page.getByLabel("API-Token", { exact: true }).fill("local-ui-test-token");
    await button("Speichern").click();
    await text("Einstellungen gespeichert.").waitFor();
    const models = page.getByRole("combobox", { name: "Modell", exact: true });
    await models.selectOption("browser-fixture");
    const saved = page.waitForResponse(response => response.url().endsWith("/api/settings") && response.request().method() === "POST");
    await button("Speichern").click();
    await saved;
    const config = fs.readFileSync(path.join(profile, "settings.json"), "utf8");
    assert.equal(JSON.parse(config).model, "browser-fixture");
    assert.equal(config.includes("local-ui-test-token"), false);
    await button("Gespeicherte Verbindung testen").click();
    await text("Das gespeicherte Modell hat geantwortet.").waitFor();
    await button("Speicherort").click();
    await page.waitForFunction(() => document.querySelector("input[readonly]")?.value.includes("tia-assist-browser-"));
    await button("LLM-Verbindung").click();
    await models.waitFor();
    assert.equal(await models.inputValue(), "browser-fixture");
    assert.equal(await roundLimit.inputValue(), "12");
    assert.equal(await page.getByLabel("API-Token", { exact: true }).inputValue(), "");
    await page.getByPlaceholder("Token hinterlegt").waitFor();
    await models.selectOption("gpt-6.2-sol");
    await page.getByRole("combobox", { name: "API-Schnittstelle", exact: true }).selectOption("responses");
    await page.getByRole("combobox", { name: "Reasoning-Aufwand", exact: true }).selectOption("medium");
    const savedResponses = page.waitForResponse(response => response.url().endsWith("/api/settings") && response.request().method() === "POST");
    await button("Speichern").click();
    await savedResponses;
    await button("Gespeicherte Verbindung testen").click();
    await text("Das gespeicherte Modell hat geantwortet.").waitFor();
    assert.equal(JSON.parse(fs.readFileSync(path.join(profile, "settings.json"), "utf8")).apiMode, "responses");
    await button("Softwareinfo").click();
    await text("0.1.0").waitFor();
    await button("PIA-Fähigkeiten").click();
    await text("Compile PLC software").click();
    await page.locator("details.capability[open]").getByText("CompilePlcSoftware", { exact: true }).waitFor();
    await button("Standard-MCP-Befehle").click();
    await text("GetState").waitFor();

    await clickNav("Projekte");
    const composer = page.getByRole("textbox", { name: "Nachricht" });
    await composer.fill("Testfrage an den Assistenten");
    await composer.press("Enter");
    await text("Ausführungsverlauf · 2 Schritte").click();
    assert.equal(await starterGroup.count(), 0);
    await page.locator(".trace details summary").filter({ hasText: "Rules" }).click();
    await text("Geladene Markdown-Dateien").waitFor();
    await text("Keine Markdown-Dateien geladen.").waitFor();
    await page.locator(".trace details summary").filter({ hasText: "LLM" }).click();
    await text("Gesendet").waitFor();
    await text("1.250 Eingabe-Tokens · 256 aus dem Cache").waitFor();
    await text("Antwort aus dem Testmodell.").waitFor();
    await page.getByRole("heading", { name: "Prüfung", exact: true }).waitFor();
    await page.locator(".answer strong").getByText("Ergebnis:", { exact: true }).waitFor();
    await page.getByRole("cell", { name: "Bereit", exact: true }).waitFor();
    assert.equal(await page.locator(".answer pre code").first().textContent(), "    #Motor := TRUE;");
    assert.equal(await page.locator(".answer ul ul li").count(), 1);
    assert.equal(await page.locator(".answer script, .answer a").count(), 0);
    assert.equal(await page.evaluate(() => window.markdownExecuted), undefined);
    assert.equal(await page.evaluate(() => {
      const main = document.querySelector("main").getBoundingClientRect();
      const chat = document.querySelector(".chat-body").getBoundingClientRect();
      return Math.abs(main.width - chat.width) < 1;
    }), true);
    await page.locator(".chat-list button").first().click();
    await page.getByRole("heading", { name: "Neuer Chat", exact: true }).waitFor();
    await starterGroup.waitFor();
    assert.equal(await composer.evaluate(input => input === document.activeElement), true);
    await button("Testfrage an den Assistenten").click();
    await text("Antwort aus dem Testmodell.").waitFor();
    await page.reload();
    await button("Testfrage an den Assistenten").click();
    await text("Antwort aus dem Testmodell.").waitFor();
    await button("English").click();
    await text("Execution log · 2 steps").waitFor();
    await page.getByRole("textbox", { name: "Message" }).waitFor();
    const modelPicker = page.getByRole("button", { name: "Change model · GPT-6.2 Sol Medium", exact: true });
    await modelPicker.click();
    const effort = page.getByRole("combobox", { name: "Reasoning effort", exact: true });
    await effort.selectOption("high");
    await page.getByRole("button", { name: "Change model · GPT-6.2 Sol High", exact: true }).waitFor();
    await effort.selectOption("medium");
    await modelPicker.waitFor();
    await page.getByRole("combobox", { name: "Model", exact: true }).selectOption("browser-fixture");
    await page.getByRole("button", { name: "Change model · browser-fixture", exact: true }).waitFor();
    const modelSettings = JSON.parse(fs.readFileSync(path.join(profile, "settings.json"), "utf8"));
    assert.equal(modelSettings.model, "browser-fixture");
    assert.equal(modelSettings.reasoningEffort, "");
    assert.equal(modelSettings.apiMode, "responses");
    assert.equal(modelSettings.uiLanguage, "en");
    await page.getByRole("combobox", { name: "Model", exact: true }).selectOption("gpt-6.2-sol");
    await modelPicker.waitFor();
    await effort.press("Escape");
    await page.reload();
    await clickNav("Projects");
    await page.getByRole("textbox", { name: "Message" }).waitFor();
    assert.equal(JSON.parse(fs.readFileSync(path.join(profile, "settings.json"), "utf8")).uiLanguage, "en");
    const workspace = await (await page.request.get(base + "/api/workspace")).json();
    const completedChat = workspace.projects[0].chats.find(chat => chat.title === "Testfrage an den Assistenten");
    await button("Chat menu · Testfrage an den Assistenten").click();
    await button("Move to trash").click();
    await button("Testfrage an den Assistenten").waitFor({ state: "detached" });
    assert.equal((await page.request.get(base + "/api/chats/" + completedChat.id)).status(), 404);
    await page.reload();
    await page.getByRole("button", { name: /^Trash/ }).click();
    await page.getByRole("heading", { name: "Trash", exact: true }).waitFor();
    await page.locator(".trash-row").getByText("Testfrage an den Assistenten", { exact: true }).waitFor();
    assert.equal(await page.locator(".chat-list").getByText("Testfrage an den Assistenten", { exact: true }).count(), 0);
    await page.locator(".trash-project").getByRole("heading", { name: "Fixture.ap20", exact: true }).waitFor();
    await button("Restore").click();
    await text("The chat trash is empty.").waitFor();
    await button("Testfrage an den Assistenten").click();
    await text("Antwort aus dem Testmodell.").waitFor();
    await text("Execution log · 2 steps").waitFor();
    for (const [width, height, inset] of [[1366, 900, 24], [400, 800, 18]]) {
      await page.setViewportSize({ width, height });
      const spacing = await page.evaluate(() => {
        const chat = document.querySelector(".chat-body");
        const composer = document.querySelector(".composer");
        const form = composer.querySelector("form").getBoundingClientRect();
        const question = chat.querySelector(".question").getBoundingClientRect();
        const answer = chat.querySelector(".answer").getBoundingClientRect();
        return {
          answerInset: answer.left - chat.getBoundingClientRect().left,
          questionInset: chat.getBoundingClientRect().left + chat.clientWidth - question.right,
          composerLeftInset: form.left - composer.getBoundingClientRect().left,
          composerRightInset: composer.getBoundingClientRect().right - form.right,
          messageGap: answer.top - question.bottom
        };
      });
      assert.deepEqual(spacing, {
        answerInset: inset, questionInset: inset, composerLeftInset: inset,
        composerRightInset: inset, messageGap: 18
      });
    }
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);
    const scrollLayout = await page.evaluate(() => {
      const body = document.querySelector(".chat-body");
      const prose = Array.from(body.querySelectorAll(".answer p")).find(paragraph => paragraph.textContent.startsWith("LongPath_"));
      const wideCode = body.querySelectorAll(".answer pre")[1];
      const wideTable = body.querySelectorAll(".markdown-table")[1];
      const style = getComputedStyle(body);
      return {
        chatFits: body.scrollWidth === body.clientWidth,
        proseWraps: prose.scrollWidth === prose.clientWidth && prose.clientHeight > parseFloat(getComputedStyle(prose).lineHeight),
        codeScrolls: wideCode.scrollWidth > wideCode.clientWidth,
        tableScrolls: wideTable.scrollWidth > wideTable.clientWidth,
        hasThinVerticalScroll: style.scrollbarWidth === "thin" && body.scrollHeight > body.clientHeight
      };
    });
    assert.deepEqual(scrollLayout, {
      chatFits: true, proseWraps: true, codeScrolls: true, tableScrolls: true, hasThinVerticalScroll: true
    });

    await page.setViewportSize({ width: 1366, height: 900 });
    await page.locator(".chat-list button").first().click();
    await page.getByRole("heading", { name: "New chat", exact: true }).waitFor();
    const englishComposer = page.getByRole("textbox", { name: "Message" });
    await englishComposer.fill(projectQuestion);
    await button("Send").click();
    const waiting = page.getByText("The TIA Portal project is disconnected.", { exact: false });
    await waiting.waitFor();
    await text("Execution log · 2 steps").click();
    await page.locator(".trace details summary").filter({ hasText: "Rules" }).click();
    await page.locator(".trace pre").filter({ hasText: "PIA-Custom/capabilities/CheckLibraryUsage.md" }).first().waitFor();
    const pausedWorkspace = await (await page.request.get(base + "/api/workspace")).json();
    const interruptedChat = pausedWorkspace.projects[0].chats[0];
    const chatUrl = `${base}/api/chats/${interruptedChat.id}`;
    const [interrupted] = await (await page.request.get(chatUrl)).json();
    assert.equal(interrupted.waitingForConnection, true);
    const rejected = await page.request.post(chatUrl + "/send", {
      headers: { "X-Tia-Assist": "1" }, data: { resumeTurnId: interrupted.id }
    });
    assert.equal(rejected.status(), 400);
    assert.match((await rejected.json()).error, /Connect the selected project/);

    await page.reload();
    await waiting.waitFor();
    const countBeforeConnect = sentMessages;
    await button("Connect").click();
    await text("Action required").waitFor();
    assert.equal(sentMessages, countBeforeConnect);
    assert.equal(await waiting.isVisible(), true);

    const resumedAnswer = "Found the PLC in the test project.";
    await page.route("**/api/projects/*/connect", route => route.fulfill({ json: { status: "connected", detail: "" } }));
    await page.route(chatUrl + "/send", async route => {
      assert.deepEqual(route.request().postDataJSON(), { resumeTurnId: interrupted.id });
      await page.route(chatUrl, history => history.fulfill({ json: [{ ...interrupted, answer: resumedAnswer, waitingForConnection: false }] }));
      await route.fulfill({ contentType: "application/x-ndjson", body: '{"type":"done"}\n' });
    });
    await englishComposer.fill("Unsent draft");
    await button("Connect").click();
    await text(resumedAnswer).waitFor();
    assert.equal(await page.locator(".turn .question").getByText(projectQuestion, { exact: true }).count(), 1);
    assert.equal(await waiting.count(), 0);
    assert.equal(await englishComposer.inputValue(), "Unsent draft");
    assert.equal(sentMessages, countBeforeConnect + 1);

    await page.clock.install();
    await page.evaluate(endpoint => {
      const originalFetch = window.fetch;
      window.fetch = (input, options) => {
        if (input !== endpoint || options?.method !== "POST") return originalFetch(input, options);
        const encoder = new TextEncoder();
        const stream = new ReadableStream({ start(controller) {
          window.pushProgressEvent = (type, text) => {
            controller.enqueue(encoder.encode(JSON.stringify({ type, text }) + "\n"));
            if (type === "done") controller.close();
          };
        } });
        return Promise.resolve(new Response(stream, { headers: { "Content-Type": "application/x-ndjson" } }));
      };
    }, new URL(chatUrl).pathname + "/send");
    await button("Deutsch").click();
    await button("Senden").click();
    await page.waitForFunction(() => window.pushProgressEvent);
    await page.evaluate(() => window.pushProgressEvent("status", "GetProjectStructure"));
    await text("Führe Aufgabe aus: Einlesen der Projektstruktur").waitFor();
    const timer = page.getByRole("timer");
    assert.equal(await timer.textContent(), "(0s)");
    await page.clock.runFor(3100);
    assert.equal(await timer.textContent(), "(3s)");
    await page.evaluate(() => window.pushProgressEvent("status", "GetCrossReferences"));
    await text("Führe Aufgabe aus: Einlesen der Querverweise").waitFor();
    assert.equal(await timer.textContent(), "(0s)");
    await page.evaluate(() => window.pushProgressEvent("delta", "Beginning the reply."));
    await text("Führe Aufgabe aus: Erstellen der Antwort").waitFor();
    await page.clock.runFor(1300);
    await page.evaluate(() => window.pushProgressEvent("delta", "Beginning the reply. Continued."));
    await text("Beginning the reply. Continued.").waitFor();
    assert.equal(await timer.textContent(), "(1s)");
    await page.evaluate(() => window.pushProgressEvent("done"));
    await timer.waitFor({ state: "detached" });
    assert.deepEqual(errors, []);
    console.log("Passed: Edge startup, LLM settings, selected knowledge and token usage, Markdown, live activity timing, chat restoration, and resuming after connecting.");
  } finally {
    if (browser) await browser.close();
    model.close();
    if (app.exitCode === null) {
      app.kill();
      await new Promise(resolve => app.once("exit", resolve));
    }
    const resolved = path.resolve(profile);
    if (path.dirname(resolved) === path.resolve(os.tmpdir()) && path.basename(resolved).startsWith("tia-assist-browser-"))
      fs.rmSync(resolved, { recursive: true, force: true });
  }
}

run().catch(error => { console.error(error); process.exitCode = 1; });
