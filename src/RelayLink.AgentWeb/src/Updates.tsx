import { useEffect, useRef, useState, type ReactNode } from "react";

const statusUrl = "/api/v2/updates";
const adminUrl = "/api/v2/admin/updates";
const confirmation = "CONNECT_WITHOUT_TLS";

type Source = {
    profileId: string;
    useTls: boolean;
    serverVersion?: string | null;
    agentCheckState: string;
    recommendedVersion?: string | null;
    latestGitHubVersion?: string | null;
    serverUpdatePending: boolean;
    requiresServerUpgradeFirst: boolean;
    releaseUrl?: string | null;
};
type Download = {
    state: string;
    version?: string | null;
    assetName?: string | null;
    sha256?: string | null;
    bytesDownloaded: number;
    totalBytes?: number | null;
    localFilePath?: string | null;
    lastError?: string | null;
};
export type AgentUpdate = {
    enabled: boolean;
    currentVersion: string;
    isDevelopmentBuild: boolean;
    platform: {
        runtimeId: string;
        deploymentMode: string;
        installKind: string;
        assetAvailableForPlatform: boolean;
    };
    updateAvailable: boolean;
    crossServerCompatibilityWarning: boolean;
    laggingProfileIds: string[];
    insecureSourceOnly: boolean;
    storageError?: string | null;
    downloadDiagnostic?: string | null;
    selectedSource?: Source | null;
    sources: Source[];
    download: Download;
    commands: {
        title: string;
        shell: string;
        command: string;
        notes?: string;
    }[];
};

const labels: Record<string, string> = {
    untrusted_update_repository: "明文来源的发行仓与本机配置不符",
    update_directory_inside_install: "请配置安装目录外的更新目录",
    update_directory_unavailable: "请配置权限受保护的独立更新目录",
    idle: "等待检查",
    checking: "正在检查",
    ready: "已检查",
    error: "检查失败",
    rate_limited: "发行源限流",
    asset_unavailable: "当前平台无可用资产",
    server_release_missing: "发行源缺少服务端当前版本",
    server_dev_build_unmatched: "服务端开发构建无对应发行包",
    server_update_disabled: "服务端已关闭更新",
    server_unsupported: "服务端不支持更新",
    preparing: "正在准备安装包",
    downloading: "正在下载",
    verifying: "正在校验",
    asset_hash_mismatch: "安装包 SHA-256 不符",
    download_interrupted_or_timed_out: "下载中断或超时",
    download_in_progress: "正在处理下载任务",
    no_update_source_or_cooldown: "当前无可用更新来源，或检查仍在冷却期。",
};
const active = (state: string) =>
    ["preparing", "downloading", "verifying"].includes(state);

export function agentVersionDiagnostic(update?: AgentUpdate) {
    if (!update || update.updateAvailable) return "";
    if (!update.enabled) return "已关闭";
    if (update.storageError) return "目录不可用";
    if (
        update.crossServerCompatibilityWarning ||
        update.sources.some((source) => source.requiresServerUpgradeFirst)
    )
        return "兼容提示";
    if (
        update.sources.some(
            (source) => source.agentCheckState === "rate_limited",
        )
    )
        return "已限流";
    if (update.sources.some((source) => source.agentCheckState === "error"))
        return "检查失败";
    if (update.selectedSource?.useTls === false) return "明文源";
    return update.platform.runtimeId;
}

export function ReleaseAddress({
    url,
    onCopy,
}: {
    url: string;
    onCopy: (url: string) => void;
}) {
    return (
        <div className="mono">
            发行页 {url}{" "}
            <button className="ghost" onClick={() => onCopy(url)}>
                复制发行页地址
            </button>
        </div>
    );
}

function SaveFile({ download }: { download: Download }) {
    if (download.state !== "ready" || !download.version || !download.assetName)
        return null;
    return (
        <a
            href={`${statusUrl}/files/${encodeURIComponent(download.version)}/${encodeURIComponent(download.assetName)}`}
            download={download.assetName}
        >
            保存安装包
        </a>
    );
}

export function AgentUpdateBanner({
    update,
    canWrite,
    onDownload,
    onCancel,
    onDetails,
    onCopy,
}: {
    update?: AgentUpdate;
    canWrite: boolean;
    onDownload: () => void;
    onCancel: () => void;
    onDetails: () => void;
    onCopy: (command: string) => void;
}) {
    if (
        !update?.enabled ||
        (!update.updateAvailable && update.download.state === "idle")
    )
        return null;
    const { download } = update;
    const version =
        download.version ?? update.selectedSource?.recommendedVersion;
    return (
        <section className="update-banner" aria-label="Agent 更新">
            <div>
                <strong>Agent {version ? `v${version}` : "更新"}</strong>
                <span>
                    {download.lastError
                        ? (labels[download.lastError] ?? download.lastError)
                        : download.state === "ready"
                          ? "已校验，可安装"
                          : download.state === "idle"
                            ? "已有可用版本"
                            : labels[download.state]}
                </span>
            </div>
            {active(download.state) && download.totalBytes && (
                <progress
                    aria-label="Agent 下载进度"
                    value={download.bytesDownloaded}
                    max={download.totalBytes}
                />
            )}
            <div className="update-actions">
                {download.state === "idle" && update.updateAvailable && (
                    <button
                        className="ghost"
                        disabled={!canWrite}
                        onClick={onDownload}
                    >
                        {download.lastError ? "重试" : "下载并校验"}
                    </button>
                )}
                {active(download.state) && (
                    <button
                        className="ghost"
                        disabled={!canWrite}
                        onClick={onCancel}
                    >
                        取消下载
                    </button>
                )}
                {download.state === "ready" && update.commands[0] && (
                    <button
                        className="ghost"
                        onClick={() => onCopy(update.commands[0]!.command)}
                    >
                        复制升级命令
                    </button>
                )}
                <SaveFile download={download} />
                <button className="ghost" onClick={onDetails}>
                    查看升级详情
                </button>
            </div>
        </section>
    );
}

function UpdateDialog({
    title,
    onClose,
    children,
}: {
    title: string;
    onClose: () => void;
    children: ReactNode;
}) {
    const dialog = useRef<HTMLDialogElement>(null);
    useEffect(() => {
        dialog.current?.showModal();
    }, []);
    return (
        <dialog
            ref={dialog}
            className="update-dialog"
            aria-label={title}
            onClose={onClose}
        >
            <header>
                <h2>{title}</h2>
                <button className="ghost" onClick={onClose}>
                    关闭详情
                </button>
            </header>
            {children}
        </dialog>
    );
}

export function useAgentUpdates(
    csrf: string | undefined,
    write: (path: string, method: string, body?: object) => Promise<void>,
) {
    const [update, setUpdate] = useState<AgentUpdate>();
    const [open, setOpen] = useState(false);
    const [confirm, setConfirm] = useState(false);
    const [confirmationText, setConfirmationText] = useState("");
    const [error, setError] = useState("");
    const [copied, setCopied] = useState("");
    const [busy, setBusy] = useState(false);
    const [refresh, setRefresh] = useState(0);
    const fast = open || busy || active(update?.download.state ?? "");

    useEffect(() => {
        const abort = new AbortController();
        let pending = false;
        async function load() {
            if (pending) return;
            pending = true;
            try {
                const response = await fetch(`${statusUrl}/status`, {
                    cache: "no-store",
                    signal: abort.signal,
                });
                if (!response.ok) return;
                const result = (await response.json()) as AgentUpdate;
                if (!abort.signal.aborted) setUpdate(result);
            } catch {
                // Keep the most recent status until the local dashboard responds again.
            } finally {
                pending = false;
            }
        }
        void load();
        const timer = window.setInterval(() => void load(), fast ? 1000 : 5000);
        return () => {
            abort.abort();
            window.clearInterval(timer);
        };
    }, [fast, refresh]);

    async function run(endpoint: string, method: string, body?: object) {
        setError("");
        setBusy(true);
        try {
            await write(adminUrl + endpoint, method, body);
        } catch (cause) {
            const message = (cause as Error).message;
            setError(labels[message] ?? message);
            setOpen(true);
        } finally {
            setBusy(false);
            setRefresh((value) => value + 1);
        }
    }

    function startDownload() {
        if (update?.selectedSource?.useTls === false) {
            setConfirmationText("");
            setConfirm(true);
        } else void run("/download", "POST", {});
    }

    async function copy(text: string, label = "升级命令") {
        try {
            await navigator.clipboard.writeText(text);
            setCopied(`已复制${label}。`);
        } catch {
            setError(`无法复制${label}。`);
            setOpen(true);
        }
    }

    const canWrite = Boolean(csrf) && !busy;
    const current = update?.isDevelopmentBuild
        ? "开发构建"
        : update
          ? `v${update.currentVersion}`
          : "";
    const diagnostic = agentVersionDiagnostic(update);
    return {
        entry: (
            <button
                className="ghost"
                onClick={() => {
                    setError("");
                    setOpen(true);
                }}
            >
                版本状态 {current}
                {diagnostic && ` · ${diagnostic}`}
            </button>
        ),
        banner: (
            <AgentUpdateBanner
                update={update}
                canWrite={canWrite}
                onDetails={() => setOpen(true)}
                onDownload={startDownload}
                onCancel={() => void run("/download", "DELETE")}
                onCopy={(command) => void copy(command)}
            />
        ),
        dialog: confirm ? (
            <UpdateDialog
                key="confirm"
                title="确认明文下载"
                onClose={() => setConfirm(false)}
            >
                <p>
                    当前来源使用明文控制连接。输入 {confirmation}
                    ，并在安装前从官方发行页独立核对 SHA-256。
                </p>
                <form
                    onSubmit={(event) => {
                        event.preventDefault();
                        if (confirmationText !== confirmation || !canWrite)
                            return;
                        setConfirm(false);
                        void run("/download", "POST", {
                            confirmInsecureTransport: confirmationText,
                        });
                    }}
                >
                    <label>
                        确认短语{" "}
                        <input
                            value={confirmationText}
                            onChange={(event) =>
                                setConfirmationText(event.target.value)
                            }
                            autoComplete="off"
                        />
                    </label>
                    <button
                        className="ghost"
                        disabled={
                            confirmationText !== confirmation || !canWrite
                        }
                    >
                        确认下载
                    </button>
                </form>
            </UpdateDialog>
        ) : open ? (
            <UpdateDialog
                key="details"
                title="Agent 版本状态"
                onClose={() => {
                    setOpen(false);
                    setCopied("");
                }}
            >
                {error && <p role="alert">{error}</p>}
                {update && (
                    <>
                        <p>
                            {current} · {update.platform.runtimeId} ·{" "}
                            {update.platform.installKind} ·{" "}
                            {update.platform.deploymentMode}
                        </p>
                        {!update.enabled && <p>本机已关闭更新。</p>}
                        {update.storageError && (
                            <p>
                                {labels[update.storageError] ??
                                    update.storageError}
                            </p>
                        )}
                        {update.downloadDiagnostic && (
                            <p>
                                上次下载结果 ·{" "}
                                {labels[update.downloadDiagnostic] ??
                                    update.downloadDiagnostic}
                            </p>
                        )}
                        {!update.platform.assetAvailableForPlatform && (
                            <p>当前平台无官方预编译发行包。</p>
                        )}
                        {update.crossServerCompatibilityWarning && (
                            <p role="status">
                                服务端版本兼容性警示。请先确认落后连接项{" "}
                                {update.laggingProfileIds.join("、")}。
                            </p>
                        )}
                        {update.selectedSource?.useTls === false && (
                            <p>所选来源使用明文控制连接。</p>
                        )}
                        <button
                            className="ghost"
                            disabled={!canWrite || !update.enabled}
                            onClick={() => void run("/check", "POST")}
                        >
                            检查更新
                        </button>
                        <ul>
                            {update.sources.map((source) => (
                                <li key={source.profileId}>
                                    <strong>{source.profileId}</strong> ·{" "}
                                    {source.useTls ? "TLS" : "明文"} · v
                                    {source.serverVersion ?? "未知"} ·{" "}
                                    {labels[source.agentCheckState] ??
                                        source.agentCheckState}
                                    {source.recommendedVersion &&
                                        ` · 推荐 v${source.recommendedVersion}`}
                                    {source.serverUpdatePending &&
                                        ` · 上游 v${source.latestGitHubVersion}，服务端待更新`}
                                    {source.requiresServerUpgradeFirst &&
                                        " · 请先升级服务端"}
                                    {source.releaseUrl && (
                                        <ReleaseAddress
                                            url={source.releaseUrl}
                                            onCopy={(url) =>
                                                void copy(url, "发行页地址")
                                            }
                                        />
                                    )}
                                </li>
                            ))}
                        </ul>
                        {update.download.localFilePath && (
                            <p className="mono">
                                {update.download.localFilePath}
                            </p>
                        )}
                        {update.download.sha256 && (
                            <p className="mono">
                                SHA-256 {update.download.sha256}
                            </p>
                        )}
                        <SaveFile download={update.download} />
                        {update.commands.map((command) => (
                            <section key={command.title}>
                                <h3>{command.title}</h3>
                                {command.notes && <p>{command.notes}</p>}
                                <pre>{command.command}</pre>
                                <button
                                    className="ghost"
                                    onClick={() => void copy(command.command)}
                                >
                                    复制命令
                                </button>
                            </section>
                        ))}
                        {copied && <p role="status">{copied}</p>}
                    </>
                )}
            </UpdateDialog>
        ) : null,
    };
}
