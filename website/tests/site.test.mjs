import assert from "node:assert/strict";
import { test } from "node:test";
import { readFile, readdir, stat } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { JSDOM } from "jsdom";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const site = path.join(root, "artifacts/site");
const walk = async directory => (await Promise.all((await readdir(directory, { withFileTypes: true })).map(entry => entry.isDirectory() ? walk(path.join(directory, entry.name)) : path.join(directory, entry.name)))).flat();
const pages = (await walk(site)).filter(file => file.endsWith(".html"));
const documents = new Map(await Promise.all(pages.map(async file => [file, new JSDOM(await readFile(file, "utf8")).window.document])));
const catalog = JSON.parse(await readFile(path.join(root, "website/content.json"), "utf8"));
const { orderReleaseFiles } = await import("../../scripts/release-versions.mjs");
const versions = (await readdir(path.join(root, "docs/releases"), { withFileTypes: true }))
    .filter(entry => entry.isFile() && entry.name.endsWith(".md") && entry.name !== "README.md")
    .map(entry => entry.name);

test("release ordering follows SemVer 2.0 prerelease precedence", () => {
    const fixtures = [
        "v1.0.0-rc.18.md", "v1.0.0-rc.2.md", "v1.0.0-beta.md", "v1.0.0-10.md",
        "v1.0.0-2.md", "v1.0.0.md", "v1.0.0-beta.foo-1+builder.1.md", "v1.0.0-rc.01.md", "README.md"
    ];
    assert.deepEqual(orderReleaseFiles(fixtures), [
        "v1.0.0.md", "v1.0.0-rc.18.md", "v1.0.0-rc.2.md",
        "v1.0.0-beta.foo-1+builder.1.md", "v1.0.0-beta.md", "v1.0.0-10.md", "v1.0.0-2.md"
    ]);
});

test("every generated page has content, social metadata, and a reciprocal language route", async () => {
    const ogImage = await stat(path.join(site, "assets/og-image.png"));
    assert.ok(ogImage.size > 0, "assets/og-image.png missing or empty");
    const cname = await readFile(path.join(site, "CNAME"), "utf8");
    assert.equal(cname, "relaylink.lazyworkshop.site\n");
    assert.equal(pages.length, 2 * (5 + catalog.length + versions.length));
    for (const [file, document] of documents) {
        assert.equal(document.querySelectorAll("h1").length, 1, file);
        assert.ok(document.querySelector("main")?.textContent.trim(), file);
        assert.ok(document.title, file);
        assert.ok(document.querySelector('meta[name="description"]').content, file);
        assert.ok(document.querySelector('meta[property="og:title"]')?.content, file);
        assert.ok(document.querySelector('meta[property="og:description"]')?.content, file);
        assert.equal(
            document.querySelector('meta[property="og:image"]')?.content,
            "https://relaylink.lazyworkshop.site/assets/og-image.png",
            file,
        );
        assert.equal(document.querySelector('meta[name="twitter:card"]')?.content, "summary_large_image", file);
        assert.ok(document.querySelector('.main-nav [aria-current="page"]'), file);
        const value = document.querySelector(".language-link").getAttribute("href");
        const counterpart = path.resolve(path.dirname(file), value, "index.html");
        const other = documents.get(counterpart);
        assert.ok(other, `${file}: ${value}`);
        assert.equal(path.resolve(path.dirname(counterpart), other.querySelector(".language-link").getAttribute("href"), "index.html"), file);
        assert.ok(!document.documentElement.innerHTML.includes("{{"), file);
        const source = document.querySelector(".repository-source");
        if (source) assert.match(source.getAttribute("href"), /^https:\/\/github\.com\/LazyWorkshopCreate\/RelayLink\/blob\/main\//, file);
        for (const anchor of document.querySelectorAll('a[target="_blank"]')) {
            const rel = new Set((anchor.getAttribute("rel") ?? "").split(/\s+/).filter(Boolean));
            assert.ok(rel.has("noopener") && rel.has("noreferrer"), `${file}: target=_blank missing noopener noreferrer`);
        }
    }
});

test("all local navigation, anchors, images, and scripts resolve under a project subpath", async () => {
    const errors = [];
    for (const [file, document] of documents) {
        const current = "https://example.invalid/RelayLink/" + path.relative(site, file).split(path.sep).join("/").replace(/index.html$/, "");
        for (const element of document.querySelectorAll("a[href], link[href], script[src], img[src]")) {
            const value = element.getAttribute("href") ?? element.getAttribute("src");
            if (/^(?:[a-z]+:|\/\/)/i.test(value)) continue;
            const url = new URL(value, current);
            if (!url.pathname.startsWith("/RelayLink/")) { errors.push(`${file}: escaped site base ${value}`); continue; }
            let target = path.join(site, decodeURIComponent(url.pathname.slice("/RelayLink/".length)));
            try {
                if ((await stat(target)).isDirectory()) target = path.join(target, "index.html");
                await stat(target);
                if (url.hash && documents.has(target)) assert.ok(documents.get(target).getElementById(decodeURIComponent(url.hash.slice(1))));
            } catch { errors.push(`${path.relative(site, file)}: missing ${value}`); }
        }
    }
    assert.deepEqual(errors, []);
});

test("home stays concise, English home has no untranslated Chinese, and release details stay complete", async () => {
    for (const prefix of ["", "en/"]) {
        const home = documents.get(path.join(site, prefix, "index.html"));
        assert.equal(home.querySelector(".steps, .release-feed, .prose"), null);
        assert.equal(home.querySelectorAll(".content-card").length, 3);
        const list = documents.get(path.join(site, prefix, "releases/index.html"));
        assert.equal(list.querySelectorAll(".content-card").length, versions.length);
        for (const version of versions) {
            const source = await readFile(path.join(root, "docs/releases", version), "utf8");
            const detail = documents.get(path.join(site, prefix, `releases/${version.replace(/\.md$/, "")}/index.html`));
            assert.equal(detail.querySelectorAll(".prose h2").length, [...source.matchAll(/^## /gm)].length);
            assert.equal(detail.querySelectorAll(".prose li").length, [...source.matchAll(/^- /gm)].length);
            assert.equal(detail.querySelector(".prose script, .prose iframe, .prose [onclick]"), null);
        }
    }

    const enHomeClone = documents.get(path.join(site, "en/index.html")).body.cloneNode(true);
    enHomeClone.querySelector(".language-link")?.remove();
    assert.doesNotMatch(enHomeClone.textContent, /[\u4e00-\u9fff]/, "English home page contains untranslated Chinese");

    const enOverview = documents.get(path.join(site, "en/docs/overview/index.html"));
    assert.equal(enOverview.querySelector(".prose")?.getAttribute("lang"), "en");
    assert.equal(enOverview.querySelector(".source-note"), null);

    const zhOverview = documents.get(path.join(site, "docs/overview/index.html"));
    assert.equal(zhOverview.querySelector(".prose")?.getAttribute("lang"), "zh-CN");

    for (const file of ["install.md", "install.zh-CN.md"]) {
        const md = await stat(path.join(site, file));
        assert.ok(md.size > 0, `${file} missing or empty`);
    }
    for (const prefix of ["", "en/"]) {
        const quickstart = documents.get(path.join(site, prefix, "guides/quickstart/index.html"));
        assert.ok(quickstart.getElementById("agent-install"), `${prefix}quickstart missing #agent-install`);
        assert.ok(quickstart.querySelector('[data-copy-target="agent-prompt-text"]'), `${prefix}quickstart missing prompt copy button`);
        assert.ok(quickstart.getElementById("guide"), `${prefix}quickstart missing #guide`);
    }
    const enQuickstartClone = documents.get(path.join(site, "en/guides/quickstart/index.html")).body.cloneNode(true);
    enQuickstartClone.querySelector(".language-link")?.remove();
    assert.doesNotMatch(enQuickstartClone.textContent, /[\u4e00-\u9fff]/, "English quickstart page contains untranslated Chinese");
});

test("legacy bookmarks redirect, quick-start steps toggle, and topology tabs switch modes", async () => {
    const script = await readFile(path.join(site, "assets/app.js"), "utf8");
    assert.match(script, /'#guide': 'guides\/'/);
    assert.match(script, /'#docs': 'docs\/'/);
    assert.match(script, /'#updates': 'releases\/'/);

    const quickstartDom = new JSDOM(await readFile(path.join(site, "guides/quickstart/index.html"), "utf8"), { runScripts: "outside-only" });
    assert.equal(quickstartDom.window.document.querySelectorAll(".step-panel[hidden]").length, 0);
    quickstartDom.window.eval(script);
    const button = quickstartDom.window.document.querySelector('[aria-controls="step-2-panel"]');
    button.click();
    assert.equal(button.getAttribute("aria-expanded"), "true");
    assert.equal(quickstartDom.window.document.getElementById("step-2-panel").hidden, false);
    assert.equal(quickstartDom.window.document.getElementById("step-1-panel").hidden, true);
    quickstartDom.window.close();

    const homeDom = new JSDOM(await readFile(path.join(site, "index.html"), "utf8"), { runScripts: "outside-only" });
    homeDom.window.eval(script);
    const peerTab = homeDom.window.document.querySelector('[data-topo-tab="peer"]');
    assert.ok(peerTab, "missing topology peer tab");
    peerTab.click();
    assert.equal(peerTab.getAttribute("aria-selected"), "true");
    assert.equal(homeDom.window.document.querySelector('[data-topo-panel="peer"]').hidden, false);
    assert.equal(homeDom.window.document.querySelector('[data-topo-panel="cloud"]').hidden, true);
    homeDom.window.close();
});

test("UDP pages expose usage, limits, draft status, and release compatibility", () => {
    for (const prefix of ["", "en/"]) {
        const home = documents.get(path.join(site, prefix, "index.html"));
        assert.match(home.querySelector(".hero-facts").textContent, /UDP/);
        assert.doesNotMatch(home.querySelector("main").textContent, /不提供 UDP、|TCP only for now|首期仅 TCP/);
        const guideLink = home.querySelector('.hero-udp-note a');
        assert.equal(guideLink.getAttribute("href"), "guides/udp-forwarding/");
        assert.match(home.querySelector(".hero-udp-note").textContent, /rc\.9/);
        assert.match(home.querySelector(".hero-udp-note").textContent, /v3/);
        const guide = documents.get(path.join(site, prefix, "guides/udp-forwarding/index.html"));
        const localizedUdpTerms = prefix === "" ? ["广播", "组播"] : ["broadcast", "multicast"];
        for (const term of ["v3/v4", "rc.9", "60", "65507", "32", ...localizedUdpTerms, "SQL Browser", "rc.8"]) assert.ok(guide.querySelector(".prose").textContent.includes(term), term);
        for (const [slug, status] of [["udp-forwarding", "Draft"], ["udp-requirements", "Draft"], ["udp-tunnels", "Proposed"]]) {
            const article = documents.get(path.join(site, prefix, `docs/${slug}/index.html`));
            assert.ok(article.querySelector(".prose").textContent.includes(status), slug);
        }
    }
});

test("HTTP reverse proxy, AI automation, and six-language SDK pages exist in both locales", () => {
    for (const prefix of ["", "en/"]) {
        const httpGuide = documents.get(path.join(site, prefix, "guides/http-reverse-proxy/index.html"));
        assert.ok(httpGuide, `${prefix}guides/http-reverse-proxy missing`);
        assert.ok(httpGuide.querySelector(".prose")?.textContent.includes("upstreamAuthority"));

        const httpDesign = documents.get(path.join(site, prefix, "docs/http-reverse-proxy/index.html"));
        assert.ok(httpDesign, `${prefix}docs/http-reverse-proxy missing`);

        const autoDoc = documents.get(path.join(site, prefix, "docs/ai-automation-and-sdk/index.html"));
        assert.ok(autoDoc, `${prefix}docs/ai-automation-and-sdk missing`);

        const sdkDoc = documents.get(path.join(site, prefix, "docs/sdk/index.html"));
        assert.ok(sdkDoc, `${prefix}docs/sdk missing`);
        assert.ok(sdkDoc.querySelector(".prose")?.textContent.includes("Rust"));
    }
});

test("all English pages are natively translated without CJK characters or source notes", () => {
    for (const [file, document] of documents) {
        const rel = path.relative(site, file).split(path.sep).join("/");
        if (!rel.startsWith("en/")) continue;
        assert.equal(document.querySelector(".source-note"), null, `${rel} unexpectedly shows .source-note`);
        const prose = document.querySelector(".prose");
        if (prose) assert.equal(prose.getAttribute("lang"), "en", `${rel} .prose lang is not en`);
        const clone = document.body.cloneNode(true);
        clone.querySelector(".language-link")?.remove();
        if (rel === "en/docs/overview/index.html") {
            for (const anchor of clone.querySelectorAll("a")) {
                if (anchor.textContent.trim() === "简体中文") anchor.remove();
            }
        }
        assert.doesNotMatch(clone.textContent, /[\u4e00-\u9fff]/, `${rel} contains untranslated Chinese characters`);
    }
});
