import { execFileSync } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, rmdirSync, writeFileSync } from "node:fs";
import type { IncomingMessage, ServerResponse } from "node:http";
import { createServer } from "node:https";
import { tmpdir } from "node:os";
import { extname, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import { escape as escapeHtml, renderSite } from "./build.mts";
import { type Advisory, MAX_FEED_BYTES, parseFeed } from "./feed.mts";

const EMPTY_FEED = Buffer.from('{"advisories":[],"conditionalAdvisories":[]}\n');
const CONTENT_TYPES = new Map([
    [".html", "text/html; charset=utf-8"],
    [".json", "application/json; charset=utf-8"],
    [".xml", "application/rss+xml; charset=utf-8"],
]);
const STYLES = `
body { background:#f6f7f8; color:#192121; font:16px/1.5 system-ui,sans-serif; }
main { max-width:76rem; margin:2rem auto; padding:0 1rem; }
h1,h2 { line-height:1.2; } h1 { margin:.6em 0; }
.links { display:flex; flex-wrap:wrap; gap:.3rem 1rem; }
a { color:#176044; } label { display:block; font-weight:600; }
code { overflow-wrap:anywhere; } p { margin:.6rem 0 1rem; }
.columns { display:grid; grid-template-columns:repeat(auto-fit,minmax(min(100%,30rem),1fr)); gap:1rem; }
section { background:#fff; border:1px solid #dce1df; border-radius:.6rem; padding:1.2rem; }
textarea { display:block; box-sizing:border-box; width:100%; min-height:24em; margin:.6rem 0; font:14px/1.5 monospace; }
li { margin:.45rem 0; } ul { padding-left:1.4rem; }
button,select { font:inherit; }
button { cursor:pointer; padding:.25rem .65rem; }
.error { border-left:.25rem solid #a13224; padding:.6rem; background:#fff2ee; }
`;

interface Editor {
    originalId: string;
    conditional: boolean;
    text: string;
}

function devCertificate() {
    try {
        execFileSync("dotnet", ["dev-certs", "https", "--check", "--trust"], { stdio: "ignore" });
    } catch {
        throw new Error("A trusted ASP.NET localhost development certificate is required. Run dotnet dev-certs https --trust.");
    }

    const directory = mkdtempSync(join(tmpdir(), "secswitch-dev-cert-"));
    const file = join(directory, "localhost.pfx");
    const passphrase = randomBytes(24).toString("hex");
    try {
        execFileSync("dotnet", ["dev-certs", "https", "--export-path", file, "--password", passphrase], { stdio: "ignore" });
        return { pfx: readFileSync(file), passphrase };
    } catch {
        throw new Error("Could not export the ASP.NET localhost development certificate.");
    } finally {
        rmSync(file, { force: true });
        rmdirSync(directory);
    }
}

function preset(kind: string | null): Editor {
    const conditional = kind === "conditional";
    const core = !kind || kind === "core";
    const advisory: Advisory = {
        id: core ? "TEST-CORE" : conditional ? "TEST-CONDITIONAL" : "TEST-PLUGIN",
        identifier: core ? "BTCPayServer" : "BTCPayServer.Plugins.Example",
        affectedVersions: ">=0.0.0",
        severity: "critical",
        title: core ? "Test core advisory" : conditional ? "Test conditional plugin advisory" : "Test plugin advisory",
        summary: "Fictional advisory for the local SecSwitch instance.",
        publishedAt: new Date().toISOString().replace(/\.\d{3}Z$/u, "Z"),
    };
    if (conditional) advisory.dependencies = [{ identifier: "BTCPayServer", condition: ">=0.0.0" }];
    return { originalId: "", conditional, text: JSON.stringify(advisory, null, 2) };
}

function management(entries: Advisory[], editor: Editor, token: string, revision: string, error = "") {
    const hidden = `<input type="hidden" name="token" value="${token}">
        <input type="hidden" name="revision" value="${revision}">
        <input type="hidden" name="id" value="${escapeHtml(editor.originalId)}">`;
    const list = entries.map((advisory) => `<li><a href="?id=${encodeURIComponent(advisory.id)}">${escapeHtml(advisory.title)}</a>
        <br><code>${escapeHtml(advisory.identifier)} ${escapeHtml(advisory.affectedVersions)}</code></li>`).join("");
    const title = editor.originalId ? `Edit ${escapeHtml(editor.originalId)}` : "New test advisory";
    return `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>SecSwitch advisory management</title><style>${STYLES}</style></head>
<body><main>
<nav class="links" aria-label="Feed links"><a href="/">Advisory site</a> <a href="/advisories.json">JSON</a> <a href="/rss.xml">RSS</a></nav>
<h1>SecSwitch advisory management</h1>
<p>Publish fictional advisories for your local BTCPay Server. A matching advisory can trigger lockdown or disable a plugin.</p>
${error ? `<p class="error" role="alert">${escapeHtml(error)}</p>` : ""}
<div class="columns">
<section><h2>Published advisories</h2>${list ? `<ul>${list}</ul>` : "<p>The feed is empty.</p>"}
<nav class="links" aria-label="New test advisory"><a href="?new=core">New core advisory</a>
<a href="?new=plugin">New plugin advisory</a> <a href="?new=conditional">New conditional advisory</a></nav></section>
<section><h2>${title}</h2><form method="post" action="/manage/">
${hidden}
<label for="kind">Advisory type</label>
<select name="kind" id="kind"><option value="direct">Direct</option>
<option value="conditional"${editor.conditional ? " selected" : ""}>Conditional</option></select>
<label for="advisory">Advisory JSON</label>
<textarea required name="advisory" id="advisory" spellcheck="false">${escapeHtml(editor.text)}</textarea>
<button type="submit" name="action" value="publish">Publish</button>
${editor.originalId ? '<button type="submit" name="action" value="withdraw" formnovalidate>Withdraw</button>' : ""}
</form></section></div></main></body></html>`;
}

function send(response: ServerResponse, status: number, body: string | Buffer, contentType = "text/plain; charset=utf-8", head = false) {
    response.writeHead(status, {
        "Content-Type": contentType,
        "Content-Length": Buffer.byteLength(body),
        "Cache-Control": "no-store",
        "X-Content-Type-Options": "nosniff",
        "Content-Security-Policy": "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'",
    }).end(head ? undefined : body);
}

function snapshot(raw: Buffer, origin: string) {
    return { ...renderSite(raw, origin), revision: createHash("sha256").update(raw).digest("hex") };
}

function draft(editor: Editor): Advisory {
    const group = editor.conditional ? "conditionalAdvisories" : "advisories";
    const other = editor.conditional ? "advisories" : "conditionalAdvisories";
    const entries = parseFeed(Buffer.from(`{"${group}":[${editor.text}],"${other}":[]}`));
    if (entries.length !== 1) throw new Error("Enter a single advisory object.");
    return entries[0];
}

async function readForm(request: IncomingMessage) {
    const chunks: Buffer[] = [];
    let length = 0;
    for await (const chunk of request as AsyncIterable<Buffer>) {
        length += chunk.length;
        if (length > MAX_FEED_BYTES * 3) throw new Error("Form is too large.");
        chunks.push(chunk);
    }
    return new URLSearchParams(Buffer.concat(chunks).toString("utf8"));
}

function serve(port: number, directory: string) {
    const host = `localhost:${port}`;
    const origin = `https://${host}`;
    const path = join(directory, "local-feed.json");
    const token = randomBytes(32).toString("hex");
    const certificate = devCertificate();
    mkdirSync(directory, { recursive: true });
    let current = snapshot(existsSync(path) ? readFileSync(path) : EMPTY_FEED, origin);

    return createServer(certificate, async (request, response) => {
        if (request.headers.host !== host) return send(response, 421, `Open ${origin}/manage/.`);
        const url = URL.parse(request.url ?? "", origin);
        if (!url || url.origin !== origin) return send(response, 404, "Not found.");

        const head = request.method === "HEAD";
        if (request.method === "GET" || head) {
            if (url.pathname === "/manage/") {
                const id = url.searchParams.get("id");
                const entry = current.entries.find((advisory) => advisory.id === id);
                if (id && !entry) return send(response, 404, "Advisory was withdrawn or does not exist.", undefined, head);
                const editor = entry
                    ? { originalId: entry.id, conditional: !!entry.dependencies, text: JSON.stringify(entry, null, 2) }
                    : preset(url.searchParams.get("new"));
                return send(response, 200, management(current.entries, editor, token, current.revision), CONTENT_TYPES.get(".html"), head);
            }

            const name = url.pathname.endsWith("/") ? url.pathname.slice(1) + "index.html" : url.pathname.slice(1);
            const file = current.files.get(name);
            if (!file) return send(response, 404, "Not found.", undefined, head);
            return send(response, 200, file, CONTENT_TYPES.get(extname(name)), head);
        }

        if (request.method !== "POST" || url.pathname !== "/manage/") return send(response, 405, "Method not allowed.");
        if (request.headers.origin !== origin) return send(response, 403, "Use the local management page.");
        if (request.headers["content-type"]?.split(";")[0] !== "application/x-www-form-urlencoded") {
            return send(response, 415, "Expected a form submission.");
        }

        let form: URLSearchParams;
        try {
            form = await readForm(request);
        } catch {
            return send(response, 413, "Form is too large.");
        }
        if (form.get("token") !== token) return send(response, 403, "Reload the management page.");
        if (form.get("revision") !== current.revision) return send(response, 409, "The feed changed. Reload the management page before submitting.");

        const editor = {
            originalId: form.get("id") ?? "",
            conditional: form.get("kind") === "conditional",
            text: form.get("advisory") ?? "",
        };
        const action = form.get("action");
        let next: ReturnType<typeof snapshot>;
        let raw: Buffer;
        let nextId = "";
        try {
            const existing = current.entries.find((entry) => entry.id === editor.originalId);
            const entries = current.entries.filter((entry) => entry !== existing);
            if (action === "publish") {
                const entry = draft(editor);
                if (existing && entry.id !== existing.id) throw new Error("Keep the original ID when editing a published advisory.");
                entries.push(entry);
                nextId = entry.id;
            } else if (action !== "withdraw" || !existing) {
                throw new Error("Choose a published advisory to withdraw.");
            }
            raw = Buffer.from(JSON.stringify({
                advisories: entries.filter((entry) => !entry.dependencies),
                conditionalAdvisories: entries.filter((entry) => entry.dependencies),
            }, null, 2) + "\n");
            next = snapshot(raw, origin);
        } catch (error) {
            const page = management(current.entries, editor, token, current.revision, (error as Error).message);
            return send(response, 400, page, CONTENT_TYPES.get(".html"));
        }

        const pending = path + ".tmp";
        try {
            writeFileSync(pending, raw);
            renameSync(pending, path);
        } catch (error) {
            console.error(error);
            return send(response, 500, "Could not save the local feed.");
        }
        current = next;
        response.writeHead(303, { Location: nextId ? `/manage/?id=${encodeURIComponent(nextId)}` : "/manage/" }).end();
    }).listen(port, "127.0.0.1");
}

try {
    const { values } = parseArgs({
        options: {
            port: { type: "string", default: "8445" },
            state: { type: "string", default: join(import.meta.dirname, ".local") },
        },
    });
    const port = Number(values.port);
    if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error("Port must be between 1 and 65535.");
    serve(port, resolve(values.state))
        .once("listening", () => console.log(`Management: https://localhost:${port}/manage/ | Feed: https://localhost:${port}/advisories.json`))
        .once("error", (error) => {
            console.error(`Local advisory server failed: ${error.message}`);
            process.exitCode = 1;
        });
} catch (error) {
    console.error(`Local advisory server failed: ${(error as Error).message}`);
    process.exitCode = 1;
}
