import { useCallback, useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import {
    Activity,
    ArrowLeftRight,
    Check,
    CircleAlert,
    Cloud,
    LockKeyhole,
    Plus,
    Power,
    RefreshCw,
    Server,
    ShieldCheck,
    Settings2,
    Trash2,
    Upload,
    X,
} from "lucide-react";
import { mappingPresence } from "./mapping-tools";
import { MappingAddress } from "./MappingAddress";
import "./styles.css";
import { useAgentUpdates } from "./Updates";

type Channel = {
    channelId: string;
    displayName: string;
    enabled: boolean;
    authorizedClientsOnly: boolean;
    endToEndEncryptionEnabled: boolean;
    peerRoutingPolicy?: "relayOnly" | "preferDirect";
    targetHost: string;
    targetPort: number;
    applicationProtocol?: "raw" | "http";
    httpState?: string | null;
    entryScheme?: "http" | "https" | null;
    accessUrl?: string | null;
    transportProtocol?: "tcp" | "udp";
};
type Mapping = {
    activePaths?: {
        direct_quic: number;
        direct_tcp: number;
        relay: number;
    } | null;
    endToEndEncryptionEnabled?: boolean | null;
    peerRoutingPolicy?: "relayOnly" | "preferDirect";
    mappingId: string;
    enabled: boolean;
    targetClientId: string;
    targetChannelId: string;
    applicationProtocol?: "raw" | "http";
    httpState?: string | null;
    entryScheme?: "http" | "https" | null;
    accessUrl?: string | null;
    transportProtocol?: "tcp" | "udp";
    localAddress: string | null;
};
type AgentServer = {
    profileId: string;
    enabled: boolean;
    serverHost: string;
    useTls: boolean;
    clientId: string;
    online: boolean;
    updatedAtUtc: string | null;
    pendingConnections: number;
    activeConnections: number;
    capacityRejected: number;
    channels: Channel[];
    mappings: Mapping[];
};
type Profile = {
    profileId: string;
    enabled?: boolean;
    serverHost: string;
    serverPort: number;
    dataPort: number;
    clientId: string;
    secret: string;
    useTls: boolean;
    trustedCaPemBase64: string | null;
    maxConnections?: number;
    maxPendingConnections?: number;
    reconnect: {
        initialDelaySeconds: number;
        maxDelaySeconds: number;
        permanentErrorDelaySeconds: number;
    };
};
type Session = { csrfToken: string; version: string; expiresAtUtc?: string };

function mappingStatusLabel(
    mapping: Mapping,
    presence: "online" | "offline" | "disabled",
    serverOnline: boolean,
) {
    if (presence === "disabled") return "● 已禁用";
    if (presence === "online") return "● 在线";
    if (serverOnline && mapping.httpState === "restart_required")
        return "● 需重启生效";
    if (serverOnline && mapping.httpState === "resource_unavailable")
        return "● 资源不可用";
    if (serverOnline && mapping.applicationProtocol === "http")
        return "● 入口未就绪";
    return "● 离线";
}

const profileErrors: Record<string, string> = {
    "Protected state already exists for this profileId; confirm it belongs to the same server identity.":
        "本机已有该连接项的受保护状态。请核对服务端身份后勾选沿用旧状态。",
    "Unable to save Agent configuration.":
        "无法保存 Agent 配置，请检查配置目录写权限和可用空间。",
    "This profileId already exists.": "连接项 ID 已存在，请选择其他 ID。",
    "This profileId does not exist.": "连接项已不存在，请刷新页面。",
    "Invalid server profile request.":
        "服务端配置无效，请重新导入单服务端 JSON。",
    "Invalid server profile or process limits.":
        "服务端配置或进程配额无效，请核对导入文件。",
    "Invalid delete request.": "删除请求无效，请刷新后重试。",
    "Invalid profile state request.": "连接项状态请求无效，请刷新后重试。",
    "Imported configuration must keep the existing profileId and clientId.":
        "编辑时必须保留原连接项 ID 和客户端 ID。",
    "This profile is already in the requested state; refresh the page.":
        "连接项已处于所选状态，请刷新页面。",
    "Agent configuration changed; reload the page or restart after an external edit.":
        "Agent 配置已变更，请刷新页面。若从外部修改了文件，请重启 Agent。",
    "Local management session is required.": "请重新获取本机管理会话后重试。",
    "Connecting without TLS requires confirmInsecureTransport set to CONNECT_WITHOUT_TLS.":
        "请先输入 CONNECT_WITHOUT_TLS 确认明文控制连接。",
};

class HttpError extends Error {
    readonly status: number;

    constructor(status: number, message: string) {
        super(message);
        this.status = status;
    }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
    const response = await fetch(path, {
        cache: "no-store",
        credentials: "same-origin",
        ...init,
    });
    if (!response.ok) {
        const body = await response.json().catch(() => ({}));
        throw new HttpError(
            response.status,
            profileErrors[body.message || body.detail || body.error] ??
                (body.message ||
                    body.detail ||
                    body.error ||
                    `请求失败（HTTP ${response.status}）`),
        );
    }
    return response.status === 204
        ? (undefined as T)
        : (response.json() as Promise<T>);
}

function App() {
    const [servers, setServers] = useState<AgentServer[]>([]);
    const [session, setSession] = useState<Session | null>(null);
    const [lastRefresh, setLastRefresh] = useState<Date | null>(null);
    const [error, setError] = useState("");
    const [notice, setNotice] = useState("");
    const [editorId, setEditorId] = useState<string | null | undefined>(
        undefined,
    );
    const [removeId, setRemoveId] = useState<string | null>(null);
    const [disableId, setDisableId] = useState<string | null>(null);
    const [profile, setProfile] = useState<Profile | null>(null);
    const [fileName, setFileName] = useState("");
    const [confirmExistingState, setConfirmExistingState] = useState(false);
    const [insecureConfirmation, setInsecureConfirmation] = useState("");
    const [busy, setBusy] = useState(false);
    const refreshErrorRef = useRef(false);

    function writeHeaders(csrf: string): HeadersInit {
        return {
            "Content-Type": "application/json",
            "X-RelayLink-CSRF": csrf,
        };
    }

    const loadSession = useCallback(async (): Promise<Session | null> => {
        try {
            const nextSession = await request<Session>("/api/v2/admin/session");
            setSession(nextSession);
            return nextSession;
        } catch {
            refreshErrorRef.current = false;
            setError("无法取得本机管理会话。");
            return null;
        }
    }, []);

    const withFreshSessionRetry = useCallback(
        async <T,>(
            activeSession: Session,
            action: (targetSession: Session) => Promise<T>,
        ): Promise<T> => {
            try {
                return await action(activeSession);
            } catch (cause) {
                if (
                    cause instanceof HttpError &&
                    (cause.status === 401 || cause.status === 403)
                ) {
                    const renewed = await loadSession();
                    if (!renewed) {
                        throw new Error("本机管理会话已失效，请刷新页面。");
                    }
                    return await action(renewed);
                }
                throw cause;
            }
        },
        [loadSession],
    );

    const updates = useAgentUpdates(
        session?.csrfToken,
        async (path, method, body) => {
            const activeSession = session ?? (await loadSession());
            if (!activeSession) throw new Error("无法取得本机管理会话。");
            await withFreshSessionRetry(activeSession, (target) =>
                request(path, {
                    method,
                    headers: writeHeaders(target.csrfToken),
                    body: body ? JSON.stringify(body) : undefined,
                }),
            );
        },
    );

    const refresh = useCallback(async () => {
        try {
            const status = await request<{
                servers: AgentServer[];
            }>("/api/v2/status");
            setServers(status.servers);
            setLastRefresh(new Date());
            if (refreshErrorRef.current) {
                refreshErrorRef.current = false;
                setError("");
            }
        } catch (cause) {
            refreshErrorRef.current = true;
            setError(
                cause instanceof Error
                    ? cause.message
                    : "无法读取 Agent 状态。",
            );
        }
    }, []);

    useEffect(() => {
        void refresh();
        void loadSession();
        const timer = window.setInterval(() => void refresh(), 5000);
        return () => window.clearInterval(timer);
    }, [refresh, loadSession]);

    useEffect(() => {
        if (!session) return;
        const expiresMs = session.expiresAtUtc
            ? Date.parse(session.expiresAtUtc)
            : Number.NaN;
        const leadMs = Number.isFinite(expiresMs)
            ? expiresMs - Date.now() - 5 * 60_000
            : 15 * 60_000;
        const delayMs = Math.min(15 * 60_000, Math.max(60_000, leadMs));
        const timer = window.setTimeout(() => {
            void loadSession();
        }, delayMs);
        return () => window.clearTimeout(timer);
    }, [session, loadSession]);

    function openEditor(profileId: string | null) {
        setEditorId(profileId);
        setProfile(null);
        setFileName("");
        setConfirmExistingState(false);
        setInsecureConfirmation("");
        refreshErrorRef.current = false;
        setError("");
    }

    const closeEditor = useCallback(() => {
        setProfile(null);
        setFileName("");
        setEditorId(undefined);
    }, []);

    useEffect(() => {
        if (editorId === undefined && !removeId && !disableId) return;
        const onKeyDown = (event: KeyboardEvent) => {
            if (event.key !== "Escape" || busy) return;
            if (disableId) setDisableId(null);
            else if (removeId) setRemoveId(null);
            else if (editorId !== undefined) closeEditor();
        };
        window.addEventListener("keydown", onKeyDown);
        return () => window.removeEventListener("keydown", onKeyDown);
    }, [editorId, removeId, disableId, busy, closeEditor]);

    async function importJson(file?: File) {
        if (!file) return;
        try {
            const downloaded = JSON.parse(await file.text()) as {
                servers?: Profile[];
            };
            if (
                !Array.isArray(downloaded.servers) ||
                downloaded.servers.length !== 1
            )
                throw new Error("请选择只包含一个服务端的新版下载配置。");
            const server = downloaded.servers[0];
            if (
                !server ||
                typeof server !== "object" ||
                typeof server.clientId !== "string" ||
                typeof server.serverHost !== "string" ||
                typeof server.secret !== "string" ||
                !server.secret
            )
                throw new Error("配置文件缺少服务端连接信息。");
            let profileId: string;
            if (editorId === null) {
                const base = /^[a-z0-9][a-z0-9_-]{0,63}$/.test(server.profileId)
                    ? server.profileId
                    : "primary";
                profileId = base;
                for (
                    let suffix = 2;
                    servers.some((item) => item.profileId === profileId);
                    suffix++
                )
                    profileId = `${base.slice(0, 60)}-${suffix}`;
            } else {
                const existing = servers.find(
                    (item) => item.profileId === editorId,
                );
                if (!existing || existing.clientId !== server.clientId)
                    throw new Error(
                        "导入文件的客户端 ID 与所选服务端不同，不能复用原有身份。请在远端核对配置。",
                    );
                profileId = editorId!;
            }
            const existing = servers.find(
                (item) => item.profileId === editorId,
            );
            setProfile({
                ...server,
                profileId,
                enabled: existing?.enabled ?? true,
            });
            setFileName(file.name);
            setNotice("");
            refreshErrorRef.current = false;
            setError("");
        } catch (cause) {
            setProfile(null);
            setFileName("");
            refreshErrorRef.current = false;
            setError(
                cause instanceof Error ? cause.message : "配置文件无法读取。",
            );
        }
    }

    async function saveImport() {
        if (!session || !profile || editorId === undefined || busy) return;
        setBusy(true);
        refreshErrorRef.current = false;
        setError("");
        try {
            const updating = editorId !== null;
            const result = await withFreshSessionRetry(
                session,
                (activeSession) =>
                    request<{ version: string }>(
                        updating
                            ? `/api/v2/admin/servers/${encodeURIComponent(editorId)}`
                            : "/api/v2/admin/servers",
                        {
                            method: updating ? "PUT" : "POST",
                            headers: writeHeaders(activeSession.csrfToken),
                            body: JSON.stringify({
                                version: activeSession.version,
                                server: profile,
                                ...(updating ? {} : { confirmExistingState }),
                                ...(profile.useTls
                                    ? {}
                                    : {
                                          confirmInsecureTransport:
                                              insecureConfirmation.trim(),
                                      }),
                            }),
                        },
                    ),
            );
            setSession((current) =>
                current ? { ...current, version: result.version } : current,
            );
            closeEditor();
            setNotice(
                `${profile.profileId} 已${updating ? "更新" : "新增"}，Agent 将重新连接。`,
            );
            await refresh();
        } catch (cause) {
            refreshErrorRef.current = false;
            setError(cause instanceof Error ? cause.message : "保存失败。");
        } finally {
            setBusy(false);
        }
    }

    async function remove() {
        if (!session || !removeId || busy) return;
        setBusy(true);
        refreshErrorRef.current = false;
        setError("");
        try {
            const result = await withFreshSessionRetry(
                session,
                (activeSession) =>
                    request<{ version: string }>(
                        `/api/v2/admin/servers/${encodeURIComponent(removeId)}`,
                        {
                            method: "DELETE",
                            headers: writeHeaders(activeSession.csrfToken),
                            body: JSON.stringify({
                                version: activeSession.version,
                            }),
                        },
                    ),
            );
            setSession((current) =>
                current ? { ...current, version: result.version } : current,
            );
            setNotice(`${removeId} 已从本机移除。`);
            setRemoveId(null);
            await refresh();
        } catch (cause) {
            refreshErrorRef.current = false;
            setError(cause instanceof Error ? cause.message : "删除失败。");
        } finally {
            setBusy(false);
        }
    }

    async function setEnabled(profileId: string, enabled: boolean) {
        if (!session || busy) return;
        setBusy(true);
        refreshErrorRef.current = false;
        setError("");
        try {
            const result = await withFreshSessionRetry(
                session,
                (activeSession) =>
                    request<{ version: string }>(
                        `/api/v2/admin/servers/${encodeURIComponent(profileId)}/enabled`,
                        {
                            method: "PUT",
                            headers: writeHeaders(activeSession.csrfToken),
                            body: JSON.stringify({
                                version: activeSession.version,
                                enabled,
                            }),
                        },
                    ),
            );
            setSession((current) =>
                current ? { ...current, version: result.version } : current,
            );
            setDisableId(null);
            setNotice(
                `${profileId} 已${enabled ? "启用，正在重新连接" : "停用并断开连接"}。`,
            );
            await refresh();
        } catch (cause) {
            refreshErrorRef.current = false;
            setError(cause instanceof Error ? cause.message : "状态切换失败。");
        } finally {
            setBusy(false);
        }
    }

    const online = servers.filter((server) => server.online).length;
    const channels = servers.reduce(
        (total, server) => total + server.channels.length,
        0,
    );
    const mappings = servers.reduce(
        (total, server) =>
            total +
            server.mappings.filter(
                (mapping) =>
                    mappingPresence(
                        mapping,
                        server.enabled && server.online,
                    ) === "online",
            ).length,
        0,
    );
    const active = servers.reduce(
        (total, server) => total + server.activeConnections,
        0,
    );

    return (
        <div className="shell agent-shell">
            <header className="topbar">
                <div className="brand">
                    <img
                        className="brand-mark"
                        src="/relaylink-icon.svg"
                        alt=""
                    />
                    <span>
                        RelayLink<small>AGENT CONTROL CENTER</small>
                    </span>
                </div>
                <div className="top-actions">
                    {updates.entry}
                    <span className="live-label">
                        <span className={`live-dot${error ? " stale" : ""}`} />
                        本机监控
                    </span>
                    <span className="auth-status">
                        <ShieldCheck size={16} /> 仅 127.0.0.1
                    </span>
                </div>
            </header>
            {updates.banner}
            {updates.dialog}
            <main className="main">
                <section className="page-intro">
                    <div>
                        <div className="eyebrow">OVERVIEW / 总览</div>
                        <h1>Agent 连接概览</h1>
                        <p>查看各服务端的连接、通道和本机互访入口。</p>
                    </div>
                    <button
                        className="ghost refresh"
                        onClick={() => void refresh()}
                    >
                        <RefreshCw size={16} /> 刷新{" "}
                        <span>
                            {lastRefresh?.toLocaleTimeString("zh-CN") ?? "—"}
                        </span>
                    </button>
                </section>
                {error && (
                    <div className="agent-alert error" role="alert">
                        <CircleAlert size={17} />
                        <span>{error}</span>
                        <button
                            aria-label="关闭错误"
                            onClick={() => setError("")}
                        >
                            <X size={16} />
                        </button>
                    </div>
                )}
                {notice && (
                    <div className="agent-alert success" role="status">
                        <Check size={17} />
                        <span>{notice}</span>
                        <button
                            aria-label="关闭通知"
                            onClick={() => setNotice("")}
                        >
                            <X size={16} />
                        </button>
                    </div>
                )}
                <section className="agent-metrics" aria-label="Agent 概况">
                    <div className="metric">
                        <div className="metric-icon blue">
                            <Cloud size={20} />
                        </div>
                        <div>
                            <span>在线服务端</span>
                            <strong>
                                {online} / {servers.length}
                            </strong>
                            <small>已连接 / 已注册</small>
                        </div>
                    </div>
                    <div className="metric">
                        <div className="metric-icon violet">
                            <Server size={20} />
                        </div>
                        <div>
                            <span>被访问通道</span>
                            <strong>{channels}</strong>
                            <small>来自在线服务端</small>
                        </div>
                    </div>
                    <div className="metric">
                        <div className="metric-icon green">
                            <ArrowLeftRight size={20} />
                        </div>
                        <div>
                            <span>可用互访入口</span>
                            <strong>{mappings}</strong>
                            <small>已就绪的本机入口</small>
                        </div>
                    </div>
                    <div className="metric">
                        <div className="metric-icon orange">
                            <Activity size={20} />
                        </div>
                        <div>
                            <span>活动连接</span>
                            <strong>{active}</strong>
                            <small>所有服务端合计</small>
                        </div>
                    </div>
                </section>
                <section className="section-head agent-section-head">
                    <div>
                        <div className="eyebrow">
                            SERVERS & CHANNELS / 服务端与通道
                        </div>
                        <h2>
                            服务端列表 <span>{servers.length}</span>
                        </h2>
                    </div>
                    <button
                        className="primary"
                        onClick={() => openEditor(null)}
                        disabled={!session}
                    >
                        <Plus size={17} /> 新增服务端
                    </button>
                </section>
                {servers.length === 0 && (
                    <div className="agent-empty">
                        <Cloud size={34} />
                        <h3>尚未配置服务端</h3>
                        <p>导入服务端下载的单服务端 Agent 配置。</p>
                        <button
                            className="primary"
                            disabled={!session}
                            onClick={() => openEditor(null)}
                        >
                            <Plus size={16} /> 新增服务端
                        </button>
                    </div>
                )}
                <div className="agent-server-list">
                    {servers.map((server) => (
                        <article
                            className="agent-server"
                            key={server.profileId}
                        >
                            <div className="agent-server-header">
                                <div className="agent-server-title">
                                    <div className="metric-icon blue">
                                        <Server size={20} />
                                    </div>
                                    <div>
                                        <h3>{server.profileId}</h3>
                                        <p>
                                            {server.serverHost} ·{" "}
                                            {server.useTls ? (
                                                "控制 TLS"
                                            ) : (
                                                <span className="agent-plain-mode">
                                                    明文控制
                                                </span>
                                            )}{" "}
                                            · 客户端 ID {server.clientId}
                                        </p>
                                    </div>
                                </div>
                                <div className="agent-server-actions">
                                    <span
                                        className={`agent-badge ${!server.enabled ? "disabled" : server.online ? "online" : "offline"}`}
                                    >
                                        {!server.enabled
                                            ? "● 已停用"
                                            : server.online
                                              ? "● 在线"
                                              : "● 离线"}
                                    </span>
                                    <button
                                        className="ghost"
                                        disabled={!session || busy}
                                        onClick={() =>
                                            server.enabled
                                                ? setDisableId(server.profileId)
                                                : void setEnabled(
                                                      server.profileId,
                                                      true,
                                                  )
                                        }
                                    >
                                        <Power size={15} />{" "}
                                        {server.enabled ? "停用" : "启用"}
                                    </button>
                                    <button
                                        className="ghost"
                                        disabled={!session || busy}
                                        onClick={() =>
                                            openEditor(server.profileId)
                                        }
                                    >
                                        <Settings2 size={15} /> 导入修改
                                    </button>
                                    <button
                                        className="agent-delete"
                                        title={`删除 ${server.profileId}`}
                                        aria-label={`删除 ${server.profileId}`}
                                        disabled={!session || busy}
                                        onClick={() =>
                                            setRemoveId(server.profileId)
                                        }
                                    >
                                        <Trash2 size={16} />
                                    </button>
                                </div>
                            </div>
                            <div className="agent-server-stats">
                                <span>
                                    活动连接{" "}
                                    <strong>{server.activeConnections}</strong>
                                </span>
                                <span>
                                    待建立{" "}
                                    <strong>{server.pendingConnections}</strong>
                                </span>
                                <span>
                                    配额拒绝{" "}
                                    <strong>{server.capacityRejected}</strong>
                                </span>
                                <span>
                                    状态更新{" "}
                                    <strong>
                                        {server.updatedAtUtc
                                            ? new Date(
                                                  server.updatedAtUtc,
                                              ).toLocaleString("zh-CN")
                                            : "—"}
                                    </strong>
                                </span>
                            </div>
                            <div className="agent-panels">
                                <div className="agent-panel">
                                    <h4>
                                        被访问通道{" "}
                                        <span>{server.channels.length}</span>
                                    </h4>
                                    {server.channels.length ? (
                                        <div className="agent-table-scroll">
                                            <table>
                                                <colgroup>
                                                    <col />
                                                    <col />
                                                    <col />
                                                    <col />
                                                </colgroup>
                                                <thead>
                                                    <tr>
                                                        <th>通道</th>
                                                        <th>访问模式</th>
                                                        <th>目标</th>
                                                        <th>状态</th>
                                                    </tr>
                                                </thead>
                                                <tbody>
                                                    {server.channels.map(
                                                        (channel) => (
                                                            <tr
                                                                key={
                                                                    channel.channelId
                                                                }
                                                            >
                                                                <td data-label="通道">
                                                                    <b>
                                                                        {
                                                                            channel.displayName
                                                                        }
                                                                    </b>
                                                                    <small>
                                                                        {
                                                                            channel.channelId
                                                                        }
                                                                    </small>
                                                                </td>
                                                                <td data-label="访问模式">
                                                                    {channel.authorizedClientsOnly
                                                                        ? `${
                                                                              channel.endToEndEncryptionEnabled
                                                                                  ? "授权互访 · 端到端加密"
                                                                                  : "授权互访 · 明文"
                                                                          }${
                                                                              channel.peerRoutingPolicy ===
                                                                              "preferDirect"
                                                                                  ? " · 优先直连"
                                                                                  : ""
                                                                          }`
                                                                        : "普通代理"}
                                                                    <small>
                                                                        {channel.applicationProtocol ===
                                                                        "http"
                                                                            ? `${(channel.entryScheme ?? "http").toUpperCase()} 入口`
                                                                            : channel.transportProtocol ===
                                                                                "udp"
                                                                              ? "单播 UDP"
                                                                              : "TCP"}
                                                                    </small>
                                                                </td>
                                                                <td data-label="目标地址">
                                                                    <code>
                                                                        {
                                                                            channel.targetHost
                                                                        }
                                                                        :
                                                                        {
                                                                            channel.targetPort
                                                                        }
                                                                    </code>
                                                                </td>
                                                                <td data-label="状态">
                                                                    {channel.enabled
                                                                        ? "启用"
                                                                        : "禁用"}
                                                                    {channel.applicationProtocol ===
                                                                        "http" && (
                                                                        <small>
                                                                            {channel.httpState ===
                                                                            "ready"
                                                                                ? "代理入口就绪"
                                                                                : channel.httpState ===
                                                                                    "restart_required"
                                                                                  ? "需要重启"
                                                                                  : "资源不可用"}
                                                                        </small>
                                                                    )}
                                                                </td>
                                                            </tr>
                                                        ),
                                                    )}
                                                </tbody>
                                            </table>
                                        </div>
                                    ) : (
                                        <p className="agent-panel-empty">
                                            {!server.enabled
                                                ? "服务端已停用"
                                                : !server.online
                                                  ? "服务端未连接，上线后同步通道"
                                                  : "此服务端尚无通道"}
                                        </p>
                                    )}
                                </div>
                                <div className="agent-panel">
                                    <h4>
                                        本机互访入口{" "}
                                        <span>{server.mappings.length}</span>
                                    </h4>
                                    {server.mappings.length ? (
                                        <div className="agent-table-scroll">
                                            <table>
                                                <colgroup>
                                                    <col />
                                                    <col />
                                                    <col />
                                                    <col />
                                                </colgroup>
                                                <thead>
                                                    <tr>
                                                        <th>入口</th>
                                                        <th>访问目标</th>
                                                        <th>本机地址</th>
                                                        <th>状态</th>
                                                    </tr>
                                                </thead>
                                                <tbody>
                                                    {server.mappings.map(
                                                        (mapping) => {
                                                            const serverOnline =
                                                                server.enabled &&
                                                                server.online;
                                                            const presence =
                                                                mappingPresence(
                                                                    mapping,
                                                                    serverOnline,
                                                                );
                                                            const encrypted =
                                                                mapping.endToEndEncryptionEnabled ??
                                                                (mapping.applicationProtocol ===
                                                                "http"
                                                                    ? true
                                                                    : null);
                                                            return (
                                                                <tr
                                                                    key={
                                                                        mapping.mappingId
                                                                    }
                                                                >
                                                                    <td data-label="入口">
                                                                        <b>
                                                                            {
                                                                                mapping.mappingId
                                                                            }
                                                                        </b>
                                                                        <small
                                                                            className={
                                                                                encrypted ===
                                                                                false
                                                                                    ? "agent-plain-mode"
                                                                                    : ""
                                                                            }
                                                                        >
                                                                            {encrypted ===
                                                                            true
                                                                                ? "端到端加密"
                                                                                : encrypted ===
                                                                                    false
                                                                                  ? "明文"
                                                                                  : "加密状态未知"}
                                                                            {mapping.peerRoutingPolicy ===
                                                                                "preferDirect" &&
                                                                                " · 优先直连"}
                                                                        </small>
                                                                        {mapping.activePaths &&
                                                                            Object.values(
                                                                                mapping.activePaths,
                                                                            ).some(
                                                                                (
                                                                                    count,
                                                                                ) =>
                                                                                    count >
                                                                                    0,
                                                                            ) && (
                                                                                <small>
                                                                                    QUIC
                                                                                    直连{" "}
                                                                                    {
                                                                                        mapping
                                                                                            .activePaths
                                                                                            .direct_quic
                                                                                    }{" "}
                                                                                    ·
                                                                                    TCP
                                                                                    直连{" "}
                                                                                    {
                                                                                        mapping
                                                                                            .activePaths
                                                                                            .direct_tcp
                                                                                    }{" "}
                                                                                    ·
                                                                                    中继{" "}
                                                                                    {
                                                                                        mapping
                                                                                            .activePaths
                                                                                            .relay
                                                                                    }
                                                                                </small>
                                                                            )}
                                                                    </td>
                                                                    <td data-label="访问目标">
                                                                        {
                                                                            mapping.targetClientId
                                                                        }{" "}
                                                                        /{" "}
                                                                        {
                                                                            mapping.targetChannelId
                                                                        }
                                                                    </td>
                                                                    <td data-label="本机地址">
                                                                        <MappingAddress
                                                                            mapping={
                                                                                mapping
                                                                            }
                                                                            serverOnline={
                                                                                serverOnline
                                                                            }
                                                                        />
                                                                    </td>
                                                                    <td data-label="状态">
                                                                        <span
                                                                            className={`agent-badge compact ${presence}`}
                                                                        >
                                                                            {mappingStatusLabel(
                                                                                mapping,
                                                                                presence,
                                                                                serverOnline,
                                                                            )}
                                                                        </span>
                                                                        {serverOnline &&
                                                                            mapping.enabled &&
                                                                            mapping.httpState ===
                                                                                "restart_required" && (
                                                                                <small>
                                                                                    重启
                                                                                    Agent
                                                                                    或停用后重新启用此连接项
                                                                                </small>
                                                                            )}
                                                                    </td>
                                                                </tr>
                                                            );
                                                        },
                                                    )}
                                                </tbody>
                                            </table>
                                        </div>
                                    ) : (
                                        <p className="agent-panel-empty">
                                            {!server.enabled
                                                ? "服务端已停用"
                                                : !server.online
                                                  ? "服务端未连接，上线后同步本机入口"
                                                  : "此服务端尚无互访入口"}
                                        </p>
                                    )}
                                </div>
                            </div>
                        </article>
                    ))}
                </div>
                <p className="agent-footer">
                    <LockKeyhole size={14} />{" "}
                    本机页面不显示已保存的注册密钥。停用保留本机配置和身份；删除本机服务端不会撤销远端身份。
                </p>
            </main>
            {editorId !== undefined && (
                <div
                    className="agent-overlay"
                    onMouseDown={(event) => {
                        if (event.target === event.currentTarget && !busy)
                            closeEditor();
                    }}
                >
                    <div
                        className="agent-dialog"
                        role="dialog"
                        aria-modal="true"
                        aria-labelledby="import-title"
                    >
                        <div className="agent-dialog-head">
                            <div>
                                <h2 id="import-title">
                                    {editorId === null
                                        ? "新增服务端"
                                        : `修改 ${editorId}`}
                                </h2>
                                <p>
                                    仅支持导入服务端下载的单服务端 Agent JSON
                                    配置。
                                </p>
                            </div>
                            <button
                                className="agent-close"
                                aria-label="关闭"
                                onClick={closeEditor}
                                disabled={busy}
                            >
                                <X size={18} />
                            </button>
                        </div>
                        {error && (
                            <div className="agent-alert error" role="alert">
                                <CircleAlert size={17} />
                                <span>{error}</span>
                            </div>
                        )}
                        <label className="agent-import">
                            <Upload size={17} />{" "}
                            {profile ? "重新选择 JSON" : "选择 Agent 配置 JSON"}
                            <input
                                type="file"
                                accept=".json,application/json"
                                onChange={(event) => {
                                    void importJson(event.target.files?.[0]);
                                    event.target.value = "";
                                }}
                            />
                        </label>
                        {profile && (
                            <div className="agent-import-summary">
                                <div className="agent-import-file">
                                    <Check size={16} /> {fileName}
                                </div>
                                <dl>
                                    <div>
                                        <dt>本机 profileId</dt>
                                        <dd>{profile.profileId}</dd>
                                    </div>
                                    <div>
                                        <dt>客户端 ID</dt>
                                        <dd>{profile.clientId}</dd>
                                    </div>
                                    <div>
                                        <dt>服务端</dt>
                                        <dd>
                                            {profile.serverHost}:
                                            {profile.serverPort}
                                        </dd>
                                    </div>
                                    <div>
                                        <dt>数据端口</dt>
                                        <dd>{profile.dataPort}</dd>
                                    </div>
                                    <div>
                                        <dt>控制连接</dt>
                                        <dd>
                                            {profile.useTls ? "TLS" : "明文"}
                                        </dd>
                                    </div>
                                    <div>
                                        <dt>连接配额</dt>
                                        <dd>
                                            {profile.maxConnections ?? "默认"} /
                                            待建立{" "}
                                            {profile.maxPendingConnections ??
                                                "默认"}
                                        </dd>
                                    </div>
                                </dl>
                                <p>注册密钥与 CA 内容不会在页面中回显。</p>
                            </div>
                        )}
                        {profile && !profile.useTls && (
                            <label className="agent-token agent-confirm-phrase transport-warning">
                                <strong>明文控制会暴露注册密钥</strong>
                                连接 {profile.serverHost}{" "}
                                时，注册密钥将以明文发送，授权互访也无法使用。仅在受信隔离网络使用，输入
                                CONNECT_WITHOUT_TLS 确认。
                                <input
                                    value={insecureConfirmation}
                                    autoComplete="off"
                                    spellCheck={false}
                                    onChange={(event) =>
                                        setInsecureConfirmation(
                                            event.target.value,
                                        )
                                    }
                                />
                            </label>
                        )}
                        {editorId === null && profile && (
                            <label className="agent-checkbox agent-state-confirm">
                                <input
                                    type="checkbox"
                                    checked={confirmExistingState}
                                    onChange={(event) =>
                                        setConfirmExistingState(
                                            event.target.checked,
                                        )
                                    }
                                />{" "}
                                确认沿用同名连接项的旧状态。仅当旧证书身份和端口记录确实属于此服务端时勾选。
                            </label>
                        )}
                        {editorId !== null && (
                            <p className="agent-edit-hint">
                                {servers.find(
                                    (item) => item.profileId === editorId,
                                )?.enabled
                                    ? "修改会重连此服务端并中断其现有连接；"
                                    : "修改后仍保持停用；"}
                                其他服务端继续运行。导入文件的客户端 ID
                                必须与当前身份一致。
                            </p>
                        )}
                        <div className="agent-dialog-actions">
                            <button
                                className="ghost"
                                onClick={closeEditor}
                                disabled={busy}
                            >
                                取消
                            </button>
                            <button
                                className="primary"
                                onClick={() => void saveImport()}
                                disabled={
                                    busy ||
                                    !session ||
                                    !profile ||
                                    (!profile.useTls &&
                                        insecureConfirmation.trim() !==
                                            "CONNECT_WITHOUT_TLS")
                                }
                            >
                                {busy
                                    ? "正在保存…"
                                    : editorId === null
                                      ? "导入并连接"
                                      : "导入并修改"}
                            </button>
                        </div>
                    </div>
                </div>
            )}
            {removeId && (
                <div
                    className="agent-overlay"
                    onMouseDown={(event) => {
                        if (event.target === event.currentTarget && !busy)
                            setRemoveId(null);
                    }}
                >
                    <div
                        className="agent-dialog agent-confirm"
                        role="alertdialog"
                        aria-modal="true"
                        aria-labelledby="remove-title"
                    >
                        <div className="agent-dialog-head">
                            <div>
                                <h2 id="remove-title">删除 {removeId}？</h2>
                                <p>
                                    本机连接和互访入口将立即中断。远端客户端记录与注册密钥仍需由远端管理员另行禁用或删除。
                                </p>
                            </div>
                        </div>
                        {error && (
                            <div className="agent-alert error" role="alert">
                                <CircleAlert size={17} />
                                <span>{error}</span>
                            </div>
                        )}
                        <div className="agent-dialog-actions">
                            <button
                                className="ghost"
                                onClick={() => setRemoveId(null)}
                                disabled={busy}
                            >
                                取消
                            </button>
                            <button
                                className="agent-danger"
                                onClick={() => void remove()}
                                disabled={busy}
                            >
                                {busy ? "正在删除…" : "确认删除"}
                            </button>
                        </div>
                    </div>
                </div>
            )}
            {disableId && (
                <div
                    className="agent-overlay"
                    onMouseDown={(event) => {
                        if (event.target === event.currentTarget && !busy)
                            setDisableId(null);
                    }}
                >
                    <div
                        className="agent-dialog agent-confirm"
                        role="alertdialog"
                        aria-modal="true"
                        aria-labelledby="disable-title"
                    >
                        <div className="agent-dialog-head">
                            <div>
                                <h2 id="disable-title">停用 {disableId}？</h2>
                                <p>
                                    将断开该服务端的控制连接、业务连接及本机互访入口，并停止重连。配置和身份保留，可随时重新启用。
                                </p>
                            </div>
                        </div>
                        {error && (
                            <div className="agent-alert error" role="alert">
                                <CircleAlert size={17} />
                                <span>{error}</span>
                            </div>
                        )}
                        <div className="agent-dialog-actions">
                            <button
                                className="ghost"
                                onClick={() => setDisableId(null)}
                                disabled={busy}
                            >
                                取消
                            </button>
                            <button
                                className="primary"
                                onClick={() =>
                                    void setEnabled(disableId, false)
                                }
                                disabled={busy}
                            >
                                {busy ? "正在停用…" : "确认停用"}
                            </button>
                        </div>
                    </div>
                </div>
            )}
        </div>
    );
}

createRoot(document.getElementById("root")!).render(<App />);
