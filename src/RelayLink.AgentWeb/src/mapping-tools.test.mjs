import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { after, before, test } from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";
import { mappingPresence, mappingTools } from "./mapping-tools.ts";

let vite;
let MappingAddress;
before(async () => {
    vite = await createServer({
        server: { middlewareMode: true, hmr: false, watch: null },
    });
    ({ MappingAddress } = await vite.ssrLoadModule("/src/MappingAddress.tsx"));
});
after(async () => vite?.close());

const raw = {
    enabled: true,
    applicationProtocol: "raw",
    transportProtocol: "tcp",
    localAddress: "127.0.0.1:13389",
};

test("counts bound raw entries and only usable HTTP entries on an online server", () => {
    const http = {
        ...raw,
        applicationProtocol: "http",
        httpState: "ready",
        accessUrl: "https://panel.example.test:13389/",
    };
    assert.equal(mappingPresence(raw, false), "offline");
    assert.equal(
        mappingPresence({ ...raw, transportProtocol: "udp" }, true),
        "online",
    );
    assert.equal(mappingPresence({ ...raw, enabled: false }, true), "disabled");
    assert.equal(
        mappingPresence({ ...raw, localAddress: null }, true),
        "offline",
    );
    assert.equal(mappingPresence(http, true), "online");
    for (const mapping of [
        { ...http, httpState: "restart_required" },
        { ...http, httpState: "resource_unavailable" },
        { ...http, accessUrl: null },
        { ...http, accessUrl: "https://panel.example.test:4321/" },
    ]) {
        assert.equal(mappingPresence(mapping, true), "offline");
    }
});

test("does not generate native SSH or RDP shortcuts for raw TCP entries", () => {
    assert.equal(mappingTools(raw), null);
});

test("preserves and normalizes the URL for a ready HTTP entry", () => {
    const mapping = {
        ...raw,
        applicationProtocol: "http",
        httpState: "ready",
        accessUrl: "https://panel.example.test:13389/dashboard?view=home",
    };
    assert.deepEqual(mappingTools(mapping), {
        kind: "web",
        url: mapping.accessUrl,
    });
    assert.deepEqual(
        mappingTools({
            ...mapping,
            localAddress: "127.0.0.1:443",
            accessUrl: "https://panel.example.test:443",
        }),
        { kind: "web", url: "https://panel.example.test/" },
    );
    assert.deepEqual(
        mappingTools({
            ...mapping,
            accessUrl: "http://127.0.0.1:13389",
        }),
        { kind: "web", url: "http://127.0.0.1:13389/" },
    );
});

test("rejects disabled, UDP and non-loopback mappings", () => {
    for (const input of [
        { ...raw, enabled: false },
        { ...raw, transportProtocol: "udp" },
        { ...raw, localAddress: null },
        { ...raw, localAddress: "192.168.1.42:3389" },
        { ...raw, localAddress: "127.0.0.1:0" },
        { ...raw, localAddress: "127.0.0.1:65536" },
        { ...raw, localAddress: "127.0.0.1:3389\n" },
        { ...raw, localAddress: "127.0.0.1:3389\r\nusername:s:another-user" },
    ]) {
        assert.equal(mappingTools(input), null);
    }
});

test("rejects unready HTTP, unsafe URLs, control chars, non-loopback IPs and mismatched ports", () => {
    const mapping = {
        ...raw,
        applicationProtocol: "http",
        httpState: "ready",
    };
    for (const input of [
        {
            ...mapping,
            httpState: "pending",
            accessUrl: "https://panel.example.test:13389",
        },
        { ...mapping, accessUrl: "javascript:alert(1)" },
        { ...mapping, accessUrl: "https://user@panel.example.test:13389" },
        { ...mapping, accessUrl: "https://@panel.example.test:13389" },
        { ...mapping, accessUrl: "https://panel.example.test:443" },
        { ...mapping, accessUrl: "//panel.example.test:13389" },
        { ...mapping, accessUrl: "http://panel.example.test:13389/\r\n" },
        { ...mapping, accessUrl: "http://panel.example.test:13389/\t" },
        { ...mapping, accessUrl: "http://192.168.1.10:13389" },
        { ...mapping, accessUrl: "http://[::1]:13389" },
        { ...mapping, accessUrl: "http://0x7f000001:13389" },
        { ...mapping, accessUrl: "http://2130706433:13389" },
        { ...mapping, accessUrl: "http://127.1:13389" },
        { ...mapping, accessUrl: "http://panel.example.test:013389" },
        { ...mapping, accessUrl: "http://panel.example.test:" },
    ]) {
        assert.equal(mappingTools(input), null);
    }
});

test("A120-A122 MappingAddress removes raw connection menu while keeping copy and web links", async () => {
    const rawHtml = renderToStaticMarkup(
        createElement(MappingAddress, { mapping: raw, serverOnline: true }),
    );
    assert.match(rawHtml, /TCP 127\.0\.0\.1:13389/);
    assert.match(rawHtml, /aria-label="复制 127\.0\.0\.1:13389"/);
    assert.doesNotMatch(
        rawHtml,
        /<details|连接方式|ssh:\/\/|复制 SSH 命令|下载 \.rdp|http:\/\/127\.0\.0\.1:13389|https:\/\/127\.0\.0\.1:13389/,
    );

    const udpHtml = renderToStaticMarkup(
        createElement(MappingAddress, {
            mapping: { ...raw, transportProtocol: "udp" },
            serverOnline: true,
        }),
    );
    assert.match(udpHtml, /UDP 127\.0\.0\.1:13389/);
    assert.match(udpHtml, /aria-label="复制 127\.0\.0\.1:13389"/);
    assert.match(udpHtml, /单播 UDP，请用 UDP 客户端连接/);
    assert.doesNotMatch(udpHtml, /<details|连接方式/);

    for (const url of [
        "http://panel.example.test:13389/app",
        "https://panel.example.test:13389/app",
    ]) {
        const webHtml = renderToStaticMarkup(
            createElement(MappingAddress, {
                mapping: {
                    ...raw,
                    applicationProtocol: "http",
                    httpState: "ready",
                    accessUrl: url,
                },
                serverOnline: true,
            }),
        );
        assert.match(webHtml, new RegExp(`<a[^>]*href="${url}"`));
        assert.match(webHtml, new RegExp(`aria-label="复制 ${url}"`));
    }

    const mainSource = await readFile(
        new URL("./main.tsx", import.meta.url),
        "utf8",
    );
    assert.doesNotMatch(
        mainSource,
        /supportsRdpLaunch|downloadRdpFile|连接方式|下载 \.rdp/,
    );
});
