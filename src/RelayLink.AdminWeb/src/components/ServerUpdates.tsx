import { useEffect, useState } from 'react';
import { api, ApiError, enc, fmt, time } from '../api';
import { Modal } from './Modal';
import type { Session } from '../types';

type Download = {
    state: string;
    jobId?: string | null;
    version?: string | null;
    assetName?: string | null;
    fileSize?: number | null;
    sha256?: string | null;
    bytesDownloaded: number;
    lastError?: string | null;
};

export type ServerUpdate = {
    enabled: boolean;
    currentVersion: string;
    isDevelopmentBuild: boolean;
    runtimeId: string;
    installKind: string;
    assetAvailableForPlatform: boolean;
    channel: string;
    agentTargetPolicy: string;
    latestVersion?: string | null;
    updateAvailable: boolean;
    targetAssetName?: string | null;
    releaseUrl?: string | null;
    downloadDiagnostic?: string | null;
    lastCheckedAtUtc?: string | null;
    rateLimitResetAtUtc?: string | null;
    checkState: string;
    checkErrorCode?: string | null;
    ownDownload: Download;
};

type AdminUpdate = ServerUpdate & {
    cacheDirectory: string;
    localFilePath?: string | null;
    assets: Download[];
    commands: { title: string; shell: string; command: string; notes?: string }[];
};

const publicUrl = '/api/v1/updates/status';
const adminUrl = '/api/v1/admin/updates';
const active = (state: string) => ['preparing', 'downloading', 'verifying'].includes(state);
const checkLabels: Record<string, string> = {
    disabled: '更新检查已关闭',
    idle: '等待检查',
    checking: '正在检查',
    ready: '已检查',
    error: '检查失败',
    rate_limited: '发行源限流',
};
const downloadLabels: Record<string, string> = {
    idle: '可下载',
    preparing: '准备中',
    downloading: '下载中',
    verifying: '校验中',
    ready: '已校验',
    unavailable: '发行资产不可用',
};

export function ServerUpdateBanner({ update, onDetails }: { update?: ServerUpdate; onDetails: () => void }) {
    if (!update?.enabled || (!update.updateAvailable && update.ownDownload.state === 'idle')) return null;
    const { ownDownload: download } = update;
    return (
        <section className="update-banner" aria-label="服务端更新">
            <div>
                <strong>服务端 {update.latestVersion ? `v${update.latestVersion}` : '更新'}</strong>
                <span>
                    {download.lastError ||
                        (download.state === 'idle' ? '已有可用版本' : downloadLabels[download.state])}
                </span>
            </div>
            {active(download.state) && download.fileSize && (
                <progress
                    aria-label="服务端下载进度"
                    value={download.bytesDownloaded}
                    max={download.fileSize}
                />
            )}
            <button className="ghost" onClick={onDetails}>
                查看升级详情
            </button>
        </section>
    );
}

function SaveAsset({ download }: { download: Download }) {
    if (download.state !== 'ready' || !download.version || !download.assetName) return null;
    return (
        <a
            href={`${adminUrl}/files/${enc(download.version)}/${enc(download.assetName)}`}
            download={download.assetName}
        >
            保存到本机
        </a>
    );
}

export function useServerUpdates(
    summary: ServerUpdate | undefined,
    session: Session,
    onUnauthorized: () => void,
) {
    const [open, setOpen] = useState(false);
    const [publicStatus, setPublicStatus] = useState<ServerUpdate>();
    const [admin, setAdmin] = useState<{ csrf: string | undefined; details: AdminUpdate }>();
    const [error, setError] = useState('');
    const [busy, setBusy] = useState(false);
    const [refresh, setRefresh] = useState(0);
    const details = session.authenticated && admin?.csrf === session.csrfToken ? admin?.details : undefined;
    const update = publicStatus ?? summary;
    const polling =
        open ||
        busy ||
        active(update?.ownDownload.state ?? '') ||
        Boolean(details?.assets.some((asset) => active(asset.state)));

    useEffect(() => {
        setPublicStatus(summary);
    }, [summary]);

    useEffect(() => {
        if (!session.authenticated) setAdmin(undefined);
    }, [session.authenticated]);

    useEffect(() => {
        if (!polling) return;
        const abort = new AbortController();
        let inFlight = false;
        const load = async () => {
            if (inFlight) return;
            inFlight = true;
            try {
                if (session.authenticated) {
                    const dto = await api<AdminUpdate>(`${adminUrl}/status`, { signal: abort.signal });
                    if (abort.signal.aborted) return;
                    const { cacheDirectory, localFilePath, assets, commands, ...publicView } = dto;
                    setAdmin({
                        csrf: session.csrfToken,
                        details: { ...publicView, cacheDirectory, localFilePath, assets, commands },
                    });
                    setPublicStatus(publicView);
                } else {
                    const status = await api<ServerUpdate>(publicUrl, { signal: abort.signal });
                    if (!abort.signal.aborted) setPublicStatus(status);
                }
            } catch (cause) {
                if (abort.signal.aborted) return;
                if (cause instanceof ApiError && cause.status === 401) {
                    setAdmin(undefined);
                    onUnauthorized();
                }
            } finally {
                inFlight = false;
            }
        };
        void load();
        const timer = window.setInterval(() => void load(), 1000);
        return () => {
            abort.abort();
            window.clearInterval(timer);
        };
    }, [polling, session.authenticated, session.csrfToken, refresh, onUnauthorized]);

    async function write(path: string, method: string, body?: unknown) {
        setError('');
        setBusy(true);
        try {
            await api(`${adminUrl}${path}`, {
                method,
                headers: { 'X-RelayLink-CSRF': session.csrfToken ?? '', 'Content-Type': 'application/json' },
                body: body ? JSON.stringify(body) : undefined,
            });
        } catch (cause) {
            if (cause instanceof ApiError && cause.status === 401) {
                setAdmin(undefined);
                onUnauthorized();
            }
            setError((cause as Error).message);
        } finally {
            setBusy(false);
            setRefresh((value) => value + 1);
        }
    }

    function download(scope: 'server' | 'asset', version?: string | null, assetName?: string | null) {
        return write('/download', 'POST', { scope, version, assetName });
    }

    function assetActions(asset: Download, scope: 'server' | 'asset') {
        return (
            <div className="update-actions">
                {asset.state === 'idle' && (
                    <button
                        className="ghost"
                        disabled={busy}
                        onClick={() => void download(scope, asset.version, asset.assetName)}
                    >
                        {asset.lastError ? '重试' : '下载并校验'}
                    </button>
                )}
                {asset.jobId && active(asset.state) && (
                    <button
                        className="ghost"
                        disabled={busy}
                        onClick={() => void write(`/downloads/${enc(asset.jobId!)}`, 'DELETE')}
                    >
                        取消下载
                    </button>
                )}
                <SaveAsset download={asset} />
            </div>
        );
    }

    const show = () => {
        setError('');
        setOpen(true);
    };
    const current = update ? (update.isDevelopmentBuild ? '开发构建' : `v${update.currentVersion}`) : '';
    const publicDownload = details?.ownDownload ?? update?.ownDownload;
    const diagnostic =
        !update || update.updateAvailable
            ? ''
            : (({ error: '检查失败', rate_limited: '已限流', disabled: '已关闭' } as Record<string, string>)[
                  update.checkState
              ] ?? '');

    return {
        entry: (
            <button className="ghost" onClick={show}>
                版本状态 {current}
                {diagnostic && ` · ${diagnostic}`}
            </button>
        ),
        banner: <ServerUpdateBanner update={update} onDetails={show} />,
        dialog: (
            <Modal title="发行资产与升级工具" open={open} onClose={() => setOpen(false)} error={error} wide>
                {update && (
                    <div className="update-details">
                        <p>
                            当前 {current} · {update.runtimeId} · {update.installKind}
                        </p>
                        <p>
                            {checkLabels[update.checkState] ?? update.checkState}{' '}
                            {update.checkErrorCode && ` · ${update.checkErrorCode}`} ·{' '}
                            {time(update.lastCheckedAtUtc)}
                        </p>
                        {update.rateLimitResetAtUtc && <p>限流截至 {time(update.rateLimitResetAtUtc)}</p>}
                        {update.latestVersion && (
                            <p>
                                上游版本 v{update.latestVersion}{' '}
                                {update.releaseUrl && /^https:\/\/github\.com\//.test(update.releaseUrl) && (
                                    <a href={update.releaseUrl} target="_blank" rel="noopener noreferrer">
                                        发行说明
                                    </a>
                                )}
                            </p>
                        )}
                        {(!update.assetAvailableForPlatform ||
                            (update.latestVersion &&
                                !update.targetAssetName &&
                                update.installKind !== 'docker')) && <p>当前平台无可下载的发行包。</p>}
                        {update.downloadDiagnostic && <p>上次下载结果 · {update.downloadDiagnostic}</p>}
                        <p>
                            通道 {update.channel} · Agent 策略 {update.agentTargetPolicy}
                        </p>
                        {!session.authenticated && <p>登录后可检查版本、缓存安装包和查看升级命令。</p>}
                        {session.authenticated && (
                            <button
                                className="ghost"
                                disabled={!update.enabled || busy || update.checkState === 'checking'}
                                onClick={() => void write('/check', 'POST')}
                            >
                                检查更新
                            </button>
                        )}
                    </div>
                )}
                {details && (
                    <div className="update-details">
                        <h3>服务端自身更新</h3>
                        {update?.installKind === 'docker' && (
                            <p>请在宿主机保留现有挂载和数据目录后重建容器。</p>
                        )}
                        {update?.updateAvailable &&
                            update.targetAssetName &&
                            update.installKind !== 'docker' &&
                            publicDownload && (
                                <>
                                    <p>
                                        {publicDownload.lastError || downloadLabels[publicDownload.state]} ·{' '}
                                        {update.targetAssetName}
                                    </p>
                                    {assetActions(
                                        {
                                            ...publicDownload,
                                            assetName: update.targetAssetName,
                                            version: update.latestVersion,
                                        },
                                        'server',
                                    )}
                                </>
                            )}
                        {details.localFilePath && <p className="mono">{details.localFilePath}</p>}
                        {details.commands.map((command) => (
                            <div key={command.title}>
                                <h4>{command.title}</h4>
                                {command.notes && <p>{command.notes}</p>}
                                <pre>{command.command}</pre>
                                <button
                                    className="ghost"
                                    onClick={() =>
                                        void navigator.clipboard
                                            .writeText(command.command)
                                            .catch(() => setError('无法复制升级命令。'))
                                    }
                                >
                                    复制命令
                                </button>
                            </div>
                        ))}
                        <h3>发行资产</h3>
                        <p className="mono">{details.cacheDirectory}</p>
                        <ul className="update-assets">
                            {details.assets.map((asset) => (
                                <li key={asset.assetName}>
                                    <strong>{asset.assetName}</strong>
                                    <span>
                                        {asset.lastError || downloadLabels[asset.state]}{' '}
                                        {asset.fileSize
                                            ? ` · ${fmt(asset.bytesDownloaded)} / ${fmt(asset.fileSize)}`
                                            : ''}
                                    </span>
                                    {asset.sha256 && <span className="mono">SHA-256 {asset.sha256}</span>}
                                    {assetActions(asset, 'asset')}
                                </li>
                            ))}
                        </ul>
                    </div>
                )}
            </Modal>
        ),
    };
}
