import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { App } from '../main';
import { AuditModal } from './AuditModal';
import { ServerUpdateBanner, type ServerUpdate } from './ServerUpdates';

const update: ServerUpdate = {
    enabled: true,
    currentVersion: '1.0.0',
    isDevelopmentBuild: false,
    runtimeId: 'linux-x64',
    installKind: 'linux-systemd',
    assetAvailableForPlatform: true,
    channel: 'auto',
    agentTargetPolicy: 'matchServer',
    latestVersion: '1.1.0',
    updateAvailable: true,
    targetAssetName: 'RelayLink-Server-linux-x64-1.1.0.tar.gz',
    checkState: 'ready',
    ownDownload: { state: 'idle', bytesDownloaded: 0 },
};

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

describe('A130 服务端更新横幅', () => {
    it('显示自身任务与错误，更新后根据服务端 idle 状态消退', () => {
        const props = { onDetails: vi.fn() };
        const view = render(<ServerUpdateBanner {...props} update={update} />);
        const banner = screen.getByRole('region', { name: '服务端更新' });
        expect(
            within(banner)
                .getAllByRole('button')
                .map((button) => button.textContent),
        ).toEqual(['查看升级详情']);
        view.rerender(
            <ServerUpdateBanner
                {...props}
                update={{
                    ...update,
                    updateAvailable: false,
                    ownDownload: { state: 'downloading', bytesDownloaded: 10, fileSize: 20 },
                }}
            />,
        );
        expect(screen.getByRole('progressbar')).not.toBeNull();
        view.rerender(
            <ServerUpdateBanner
                {...props}
                update={{
                    ...update,
                    updateAvailable: false,
                    ownDownload: { state: 'idle', bytesDownloaded: 0, lastError: 'asset_hash_mismatch' },
                }}
            />,
        );
        expect(screen.queryByRole('region', { name: '服务端更新' })).toBeNull();
        view.rerender(
            <ServerUpdateBanner
                {...props}
                update={{
                    ...update,
                    ownDownload: { state: 'idle', bytesDownloaded: 0, lastError: 'asset_hash_mismatch' },
                }}
            />,
        );
        expect(screen.getByText('asset_hash_mismatch')).not.toBeNull();
        view.rerender(
            <ServerUpdateBanner
                {...props}
                update={{
                    ...update,
                    currentVersion: '1.1.0',
                    updateAvailable: false,
                    checkState: 'rate_limited',
                }}
            />,
        );
        expect(screen.queryByRole('region', { name: '服务端更新' })).toBeNull();
        expect(localStorage.length).toBe(0);
        expect(sessionStorage.length).toBe(0);
    });

    it('横幅紧邻顶栏，弹窗独立轮询并在 401 后删除管理员路径', async () => {
        let adminCalls = 0;
        const json = (body: unknown) => Response.json(body);
        vi.stubGlobal(
            'fetch',
            vi.fn(async (input: string) => {
                if (input === '/api/v1/admin/session')
                    return json({ authenticated: true, csrfToken: 'fixture' });
                if (input.startsWith('/api/v1/dashboard/snapshot'))
                    return json({ clients: [], total: 0, pageSize: 100, update });
                if (input === '/api/v1/admin/updates/status') {
                    adminCalls++;
                    if (adminCalls > 1) return new Response(null, { status: 401 });
                    return json({
                        ...update,
                        assets: [
                            {
                                state: 'ready',
                                assetName: 'RelayLink-Agent-linux-x64-1.1.0.tar.gz',
                                version: '1.1.0',
                                bytesDownloaded: 1,
                            },
                        ],
                        cacheDirectory: '/protected/cache-fixture',
                        commands: [],
                    });
                }
                if (input === '/api/v1/updates/status') return json(update);
                throw new Error(input);
            }),
        );

        render(<App />);
        const banner = await screen.findByRole('region', { name: '服务端更新' });
        expect(banner.previousElementSibling?.classList.contains('topbar')).toBe(true);
        fireEvent.click(within(banner).getByRole('button', { name: '查看升级详情' }));
        expect(await screen.findByText('/protected/cache-fixture')).not.toBeNull();
        const anchor = screen.getByRole('link', { name: '保存到本机' });
        expect(anchor.getAttribute('download')).toBe('RelayLink-Agent-linux-x64-1.1.0.tar.gz');
        await waitFor(() => expect(screen.queryByText('/protected/cache-fixture')).toBeNull(), {
            timeout: 3000,
        });
        expect(adminCalls).toBe(2);
        expect(screen.queryByRole('link', { name: '保存到本机' })).toBeNull();
    });

    it('顶栏诊断可见且不锁定横幅', async () => {
        const status = { ...update, checkState: 'rate_limited', updateAvailable: false };
        vi.stubGlobal(
            'fetch',
            vi.fn(async (path: string) => {
                if (path === '/api/v1/admin/session') return Response.json({ authenticated: false });
                if (path.startsWith('/api/v1/dashboard/snapshot'))
                    return Response.json({ clients: [], total: 0, pageSize: 100, update: status });
                throw new Error(path);
            }),
        );
        render(<App />);
        expect(await screen.findByRole('button', { name: /版本状态.*已限流/ })).not.toBeNull();
        expect(screen.queryByRole('region', { name: '服务端更新' })).toBeNull();
    });

    it('审计弹窗可筛选四类更新事件并展示受理和关闭结果', () => {
        const eventTypes = [
            'update_check_triggered',
            'update_asset_cached',
            'update_agent_download_granted',
            'update_agent_download_sent',
        ];
        const choose = vi.fn();
        render(
            <AuditModal
                open
                onClose={vi.fn()}
                busy={false}
                pageNumber={1}
                hours={24}
                eventType=""
                clientId=""
                onHoursChange={vi.fn()}
                onEventTypeChange={choose}
                onClientIdChange={vi.fn()}
                onLoad={async () => {}}
                page={{
                    total: 2,
                    events: eventTypes.slice(0, 2).map((eventType, index) => ({
                        eventId: String(index),
                        eventType,
                        outcome: index === 0 ? 'accepted' : 'closed',
                        occurredAtUtc: '2026-11-28T00:00:00Z',
                        bytesToTarget: 0,
                        bytesToCaller: 0,
                    })),
                }}
            />,
        );
        const filter = screen.getByLabelText('事件') as HTMLSelectElement;
        const options = within(filter).getAllByRole('option') as HTMLOptionElement[];
        for (const eventType of eventTypes) {
            const option = options.find((candidate) => candidate.value === eventType);
            expect(option).toBeDefined();
            expect(option?.textContent).not.toBe(eventType);
        }
        fireEvent.change(filter, { target: { value: eventTypes[3] } });
        expect(choose).toHaveBeenCalledWith(eventTypes[3]);
        expect(screen.getByRole('cell', { name: '已受理' })).not.toBeNull();
        expect(screen.getByRole('cell', { name: '已关闭' })).not.toBeNull();
    });
});
