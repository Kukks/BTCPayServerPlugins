import { mkdirSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { parseArgs } from "node:util";
import { type Advisory, type Dependency, SITE_URL, changedAt, httpsUrl, parseFeed } from "./feed.mts";

const TITLE = "BTCPay Security Advisories";
const STYLES = readFileSync(new URL("./page.css", import.meta.url), "utf8");
const SHORT_DATE = new Intl.DateTimeFormat("en-GB", { dateStyle: "medium", timeZone: "UTC" });
const DISCLOSURE_DATE = new Intl.DateTimeFormat("en-GB", {
    dateStyle: "medium", timeStyle: "medium", timeZone: "UTC",
});

export function escape(text: string): string {
    return text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;")
        .replaceAll('"', "&quot;").replaceAll("'", "&#39;");
}

function advisoryPath(entry: Advisory): string {
    return `${entry.id}/`;
}

function renderHtml(title: string, body: string, rssUrl: string, root = ""): string {
    return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${escape(title)}</title>
<link rel="alternate" type="application/rss+xml" title="${TITLE}" href="${escape(rssUrl)}">
<style>${STYLES}</style>
</head>
<body>
<header class="masthead">
    <div class="masthead-inner">
        <a class="site-name" href="${root || "./"}">BTCPay Server</a>
        <nav class="feeds" aria-label="Advisory feeds">
            <a href="${root}rss.xml">RSS feed</a>
            <a href="${root}advisories.json">JSON feed</a>
        </nav>
    </div>
</header>
<main>${body}</main>
</body>
</html>
`;
}

function severityBadge(severity: string): string {
    return `<span class="severity severity--${escape(severity)}">${escape(severity)}</span>`;
}

function timestamp(value: string, showTime = false): string {
    const display = (showTime ? DISCLOSURE_DATE : SHORT_DATE).format(new Date(value));
    return `<time datetime="${escape(value)}">${escape(display)}${showTime ? " UTC" : ""}</time>`;
}

function dependencyRow(dependency: Dependency): string {
    const identifier = escape(dependency.identifier);
    const condition = dependency.condition?.trim();
    const explanation = condition === "!" ? "must be absent"
        : !condition ? "must be installed, any version"
        : `<code>${escape(condition)}</code>`;
    return `<li><code>${identifier}</code><span class="dependency-condition">${explanation}</span></li>`;
}

function renderAdvisory(entry: Advisory, rssUrl: string): string {
    const summary = entry.summary ? `<p>${escape(entry.summary)}</p>` : "";
    const fix = entry.fixedVersion ? `<div class="fact fact--fix">
            <dt>Fixed version</dt><dd><code>${escape(entry.fixedVersion)}</code></dd>
        </div>` : `<div class="fact"><dt>Fixed version</dt><dd>None listed</dd></div>`;
    const dependencies = entry.dependencies ? `<section class="detail-section" aria-labelledby="conditions">
        <h2 class="section-heading" id="conditions">Dependency conditions</h2>
        <p class="dependency-note">Every condition must match.</p>
        <ul class="dependencies" role="list">${entry.dependencies.map(dependencyRow).join("\n")}</ul>
    </section>` : "";
    const updated = entry.updatedAt ? `<div><dt>Updated</dt><dd>${timestamp(entry.updatedAt, true)}</dd></div>` : "";
    const reference = entry.url ? `<p class="reference"><a href="${escape(entry.url)}">Source advisory</a></p>` : "";
    const body = `
<a class="back-link" href="../">All advisories</a>
<article>
    <header class="detail-header">
        <div class="detail-meta">${severityBadge(entry.severity)} <code>${escape(entry.id)}</code></div>
        <h1>${escape(entry.title)}</h1>${summary}
    </header>
    <section class="detail-section" aria-labelledby="affected">
        <h2 class="section-heading" id="affected">Affected software</h2>
        <dl class="facts">
            <div class="fact fact--wide"><dt>Component</dt><dd><code>${escape(entry.identifier)}</code></dd></div>
            <div class="fact"><dt>Affected versions</dt><dd><code>${escape(entry.affectedVersions)}</code></dd></div>
            ${fix}
        </dl>
    </section>
    ${dependencies}
    <dl class="timestamps">
        <div><dt>Published</dt><dd>${timestamp(entry.publishedAt, true)}</dd></div>
        ${updated}
    </dl>
    ${reference}
</article>`;
    return renderHtml(entry.title, body, rssUrl, "../");
}

function renderRss(baseUrl: string, entries: Advisory[]): string {
    const items = entries.map((entry) => {
        const url = escape(`${baseUrl}/${advisoryPath(entry)}`);
        return `    <item>
      <title>${escape(entry.title)}</title>
      <description>${escape(escape(entry.summary ?? entry.identifier))}</description>
      <link>${url}</link>
      <guid isPermaLink="true">${url}</guid>
      <pubDate>${new Date(changedAt(entry)).toUTCString()}</pubDate>
      <category>${entry.severity}</category>
    </item>
`;
    });
    return `<?xml version="1.0" encoding="UTF-8"?>
<rss version="2.0">
  <channel>
    <title>${TITLE}</title>
    <link>${escape(baseUrl)}/</link>
    <description>Public advisories for BTCPay Server and its plugins.</description>
${items.join("")}  </channel>
</rss>
`;
}

export function renderSite(raw: Buffer, baseUrl = SITE_URL) {
    const entries = parseFeed(raw);
    const url = httpsUrl(baseUrl);
    if (url.search || url.hash) throw new Error("The Pages base URL must have no query or fragment");
    baseUrl = baseUrl.replace(/\/+$/u, "");

    const rssUrl = `${baseUrl}/rss.xml`;
    const files = new Map<string, string | Buffer>();
    const links = entries.map((entry) => {
        files.set(`${advisoryPath(entry)}index.html`, renderAdvisory(entry, rssUrl));
        return `<li class="advisory-row">
    <div>
        <a class="advisory-title" href="${advisoryPath(entry)}">${escape(entry.title)}</a>
        <p class="component"><code>${escape(entry.identifier)}</code></p>
    </div>
    <div class="row-meta">
        ${severityBadge(entry.severity)}
        <span class="row-date">${entry.updatedAt ? "Updated" : "Published"} ${timestamp(changedAt(entry))}</span>
    </div>
</li>`;
    });
    const listing = links.length ? `<ul class="advisories" role="list">${links.join("\n")}</ul>`
        : `<p class="empty">No advisories published.</p>`;
    const body = `
<header class="intro">
    <h1>Security advisories</h1>
    <p>Public disclosures for BTCPay Server and its plugins.</p>
</header>
<section class="listing" aria-labelledby="published">
    <h2 class="section-heading" id="published">Published advisories</h2>
    ${listing}
</section>`;
    files.set("index.html", renderHtml(TITLE, body, rssUrl));
    files.set("rss.xml", renderRss(baseUrl, entries));
    files.set("advisories.json", raw);
    return { entries, files };
}

export function build(source: string, output: string, baseUrl = SITE_URL): number {
    const { entries, files } = renderSite(readFileSync(source), baseUrl);
    mkdirSync(output, { recursive: true });
    if (readdirSync(output).length) throw new Error(`Output directory must be empty: ${output}`);
    for (const [file, contents] of files) {
        const path = join(output, file);
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, contents);
    }
    return entries.length;
}

if (import.meta.main) {
    try {
        const { values } = parseArgs({
            options: {
                source: { type: "string", default: "advisories.json" },
                output: { type: "string", default: "_site" },
                "base-url": { type: "string", default: SITE_URL },
            },
        });
        const count = build(values.source, values.output, values["base-url"]);
        console.log(`Built ${count} advisories in ${values.output}`);
    } catch (error) {
        console.error(`Build failed: ${(error as Error).message}`);
        process.exitCode = 1;
    }
}
