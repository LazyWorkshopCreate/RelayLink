import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { after, before, test } from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { createServer } from "vite";

let vite;
let AgentUpdateBanner;
let agentVersionDiagnostic;
let ReleaseAddress;
before(async () => {
    vite = await createServer({
        server: { middlewareMode: true, hmr: false, watch: null },
    });
    ({ AgentUpdateBanner, agentVersionDiagnostic, ReleaseAddress } =
        await vite.ssrLoadModule("/src/Updates.tsx"));
});
after(async () => vite?.close());

const update = {
    enabled: true,
    currentVersion: "1.0.0",
    updateAvailable: true,
    commands: [],
    download: { state: "idle", bytesDownloaded: 0 },
    selectedSource: { recommendedVersion: "1.1.0" },
};
const render = (status) =>
    renderToStaticMarkup(
        createElement(AgentUpdateBanner, {
            update: status,
            canWrite: true,
            onDownload() {},
            onCancel() {},
            onDetails() {},
            onCopy() {},
        }),
    );

test("A130 Agent banner follows own update, shows progress and has no dismissal", async () => {
    const ready = render({
        ...update,
        download: {
            state: "ready",
            version: "1.1.0",
            assetName: "agent.zip",
            bytesDownloaded: 1,
        },
    });
    assert.match(ready, /aria-label="Agent 更新"/);
    assert.match(ready, /download="agent.zip"/);
    assert.doesNotMatch(ready, /关闭|跳过|忽略/);
    assert.match(
        render({
            ...update,
            updateAvailable: false,
            download: {
                state: "downloading",
                totalBytes: 2,
                bytesDownloaded: 1,
            },
        }),
        /<progress/,
    );
    assert.match(
        render({
            ...update,
            download: { state: "idle", lastError: "asset_hash_mismatch" },
        }),
        /SHA-256 不符/,
    );
    assert.equal(
        render({
            ...update,
            currentVersion: "1.1.0",
            updateAvailable: false,
            download: { state: "idle", lastError: "asset_hash_mismatch" },
        }),
        "",
    );
    const main = await readFile(new URL("./main.tsx", import.meta.url), "utf8");
    const updates = await readFile(
        new URL("./Updates.tsx", import.meta.url),
        "utf8",
    );
    assert.match(main, /<\/header>\s*\{updates\.banner\}/);
    assert.doesNotMatch(
        updates,
        /localStorage|sessionStorage|document\.cookie/,
    );
});

test("A130 source-only diagnostics do not produce a banner", () => {
    for (const state of [
        "server_unsupported",
        "server_update_disabled",
        "server_dev_build_unmatched",
        "error",
        "rate_limited",
    ]) {
        assert.equal(
            render({
                ...update,
                updateAvailable: false,
                selectedSource: {
                    agentCheckState: state,
                    requiresServerUpgradeFirst: true,
                },
            }),
            "",
        );
    }
});

test("compatibility diagnostics and copyable release addresses stay local", () => {
    assert.equal(
        agentVersionDiagnostic({
            ...update,
            updateAvailable: false,
            crossServerCompatibilityWarning: true,
        }),
        "兼容提示",
    );
    assert.equal(
        agentVersionDiagnostic({
            ...update,
            updateAvailable: false,
            enabled: false,
        }),
        "已关闭",
    );
    const url =
        "https://github.com/LazyWorkshopCreate/RelayLink/releases/tag/v1.1.0";
    let copied;
    const markup = renderToStaticMarkup(
        createElement(ReleaseAddress, { url, onCopy() {} }),
    );
    assert.match(markup, /复制发行页地址/);
    assert.doesNotMatch(markup, /<a\b/);
    const element = ReleaseAddress({
        url,
        onCopy: (text) => {
            copied = text;
        },
    });
    element.props.children
        .find((child) => child?.type === "button")
        .props.onClick();
    assert.equal(copied, url);
});
