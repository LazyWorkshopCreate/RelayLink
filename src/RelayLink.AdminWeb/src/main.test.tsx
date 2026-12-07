import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { App } from './main';

const ok = (body: unknown, status = 200) =>
    new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

function fakeApi(
    withMapping = false,
    mappingAccessUrl?: string,
    options?: {
        automationEnabled?: boolean;
        automationSessionLifetimeMinutes?: number;
        failAgentConfig?: boolean;
        problemDetail?: string;
        connectionEncryption?: boolean | null;
    },
) {
    let authenticated = false;
    const automationEnabled = options?.automationEnabled ?? false;
    const automationSessionLifetimeMinutes = options?.automationSessionLifetimeMinutes ?? 60;
    const clients: Record<string, unknown>[] = [
        {
            clientId: 'node-a',
            displayName: '测试节点',
            tags: ['生产', '上海'],
            enabled: true,
            online: true,
            e2eCertificateSha256: 'A'.repeat(64),
            maxConnections: 10,
            maxPendingConnections: 5,
        },
    ];
    const channelSets: Record<string, Record<string, unknown>[]> = {
        'node-a': [
            {
                channelId: 'echo',
                displayName: '回显',
                tags: ['数据库', '生产'],
                enabled: true,
                available: true,
                listenAddress: '127.0.0.1',
                listenPort: 19000,
                targetHost: '127.0.0.1',
                targetPort: 19001,
                maxConnections: 5,
                targetConnectTimeoutSeconds: 5,
                pendingConnections: 0,
                activeConnections: 0,
                bytesToTarget: 4096,
                bytesToCaller: 4100,
            },
        ],
        'node-b': [],
    };
    const mappingSets: Record<string, Record<string, unknown>[]> = { 'node-a': [], 'node-b': [] };
    const securityGroups: { id: string; name: string; entries: string[] }[] = [];
    const pairings = [
        {
            requestId: 'req-1',
            subject: 'claude-code',
            platform: 'windows',
            cliVersion: '1.0.0',
            scopes: ['channels.write', 'server.read'],
            deviceKeyThumbprint: 'thumb-1234',
            userCode: 'ABCD-1234',
            state: 'pending',
            createdAtUtc: '2026-11-25T10:00:00Z',
            expiresAtUtc: '2026-11-25T10:10:00Z',
        },
    ];
    const grants: Record<string, unknown>[] = [];
    const changeRequests = [
        {
            changeRequestId: 'chg-1',
            type: 'channel.create',
            targetKey: 'node-a/auto-ch',
            payload: '{"channelId":"auto-ch"}',
            reason: '需要开放自动创建测试通道',
            requestedBy: 'automation:claude-code',
            state: 'approved',
            createdAtUtc: '2026-11-25T10:00:00Z',
            expiresAtUtc: '2026-11-26T10:00:00Z',
        },
    ];
    if (options?.connectionEncryption !== undefined) {
        Object.assign(channelSets['node-a'][0], {
            authorizedClientsOnly: true,
            endToEndEncryptionEnabled: !options.connectionEncryption,
            available: false,
            peerState: 'ready',
        });
    }
    const connections = [
        {
            connectionId: '11111111-1111-1111-1111-111111111111',
            kind: options?.connectionEncryption === undefined ? 'proxy' : 'end-to-end',
            endToEndEncryptionEnabled: options?.connectionEncryption ?? undefined,
            state: 'relaying',
            source: '127.0.0.1:50000',
            startedAtUtc: '2026-09-16T10:00:00Z',
            bytesToTarget: 1024,
            bytesToCaller: 2048,
        },
    ];
    if (withMapping) {
        clients.push({
            clientId: 'node-b',
            displayName: '访问节点',
            tags: ['测试'],
            enabled: true,
            online: true,
            maxConnections: 10,
            maxPendingConnections: 5,
        });
        mappingSets['node-b'].push({
            mappingId: 'node-a-echo',
            enabled: true,
            localAddress: '127.0.0.1',
            localPort: 23456,
            available: true,
            accessUrl: mappingAccessUrl,
            targetClientId: 'node-a',
            targetChannelId: 'echo',
        });
    }
    const calls: { path: string; method: string; csrf: string | null; body?: unknown }[] = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const path = String(input);
        const method = init?.method || 'GET';
        const headers = new Headers(init?.headers);
        const body = init?.body ? JSON.parse(String(init.body)) : undefined;
        calls.push({ path, method, csrf: headers.get('X-RelayLink-CSRF'), body });
        if (path === '/api/v1/admin/session' && method === 'POST') {
            authenticated = true;
            return ok({
                authenticated: true,
                csrfToken: 'test-csrf',
                automationEnabled,
                automationSessionLifetimeMinutes,
            });
        }
        if (path === '/api/v1/admin/session' && method === 'DELETE') {
            authenticated = false;
            return new Response(null, { status: 204 });
        }
        if (path === '/api/v1/admin/session')
            return ok({
                authenticated,
                csrfToken: authenticated ? 'test-csrf' : undefined,
                automationEnabled,
                automationSessionLifetimeMinutes,
            });
        if (path === '/api/v1/admin/agent-defaults')
            return ok({ serverHost: 'tunnel.example.com', serverPort: 7443, useTls: true });
        if (path === '/api/v1/admin/clients/node-a/agent-config' && method === 'GET') {
            if (options?.failAgentConfig) {
                return ok({ detail: '未找到客户端 TLS 信任材料。' }, 400);
            }
            return new Response(JSON.stringify({ servers: [{ clientId: 'node-a' }] }), {
                status: 200,
                headers: {
                    'Content-Type': 'application/json',
                    'Content-Disposition': 'attachment; filename="relaylink-agent-node-a.json"',
                },
            });
        }
        if (path.startsWith('/api/v1/admin/audit?'))
            return authenticated
                ? ok({
                      total: 2,
                      events: [
                          {
                              eventId: 'e1',
                              occurredAtUtc: '2026-09-16T10:01:00Z',
                              eventType: 'admin_login_success',
                              outcome: 'success',
                              actor: 'admin',
                              bytesToTarget: 0,
                              bytesToCaller: 0,
                          },
                          {
                              eventId: 'e2',
                              occurredAtUtc: '2026-09-16T10:02:00Z',
                              eventType: 'automation_change_applied',
                              outcome: 'applied',
                              actor: 'admin:abc',
                              clientId: 'node-a',
                              channelId: 'auto-ch',
                              bytesToTarget: 0,
                              bytesToCaller: 0,
                          },
                      ],
                  })
                : ok({ error: 'Unauthorized' }, 401);
        if (path === '/api/v1/admin/automation/pairings?state=pending' && method === 'GET')
            return ok({ pairings });
        if (path === '/api/v1/admin/automation/pairings/req-1/approve' && method === 'POST') {
            pairings.splice(0);
            grants.push({
                grantId: 'grant-1',
                subject: 'claude-code',
                platform: 'windows',
                deviceKeyThumbprint: 'thumb-1234',
                scopes: (body as { approvedScopes: string[] }).approvedScopes,
                createdAtUtc: '2026-11-25T10:01:00Z',
                expiresAtUtc: '2026-11-25T10:31:00Z',
            });
            return new Response(null, { status: 204 });
        }
        if (path === '/api/v1/admin/automation/grants' && method === 'GET') return ok({ grants });
        if (path === '/api/v1/admin/automation/change-requests' && method === 'GET')
            return ok({ changeRequests });
        if (path === '/api/v1/admin/automation/change-requests/chg-1/execute' && method === 'POST') {
            changeRequests[0].state = 'applied';
            channelSets['node-a'].push({
                channelId: 'auto-ch',
                displayName: '自动化通道',
                tags: [],
                enabled: true,
                available: false,
                listenAddress: '0.0.0.0',
                listenPort: 19005,
                targetHost: '127.0.0.1',
                targetPort: 19006,
                maxConnections: 10,
                targetConnectTimeoutSeconds: 5,
                pendingConnections: 0,
                activeConnections: 0,
                bytesToTarget: 0,
                bytesToCaller: 0,
            });
            return ok({ state: 'applied' });
        }
        if (path === '/api/v1/admin/security-groups' && method === 'GET') return ok({ securityGroups });
        if (path === '/api/v1/admin/security-groups' && method === 'POST') {
            securityGroups.push(body as { id: string; name: string; entries: string[] });
            return ok(body, 201);
        }
        if (path.startsWith('/api/v1/admin/security-groups/') && method === 'PUT') {
            const group = securityGroups.find((item) => item.id === path.split('/')[5]);
            Object.assign(group!, body);
            return ok(group);
        }
        if (path.startsWith('/api/v1/admin/security-groups/') && method === 'DELETE') {
            securityGroups.splice(
                securityGroups.findIndex((item) => item.id === path.split('/')[5]),
                1,
            );
            return new Response(null, { status: 204 });
        }
        if (path.startsWith('/api/v1/admin/next-channel-port')) {
            if (options?.problemDetail) {
                return ok({ title: 'Service Unavailable', detail: options.problemDetail }, 503);
            }
            const used = new Set(
                Object.values(channelSets)
                    .flat()
                    .filter((channel) => !channel.authorizedClientsOnly)
                    .map((channel) => channel.listenPort),
            );
            let listenPort = 19000;
            while (used.has(listenPort)) listenPort++;
            return ok({ listenPort });
        }
        if (path.startsWith('/api/v1/dashboard/snapshot?'))
            return ok({
                snapshotTimeUtc: '2026-09-16T10:01:00Z',
                page: 1,
                pageSize: 100,
                total: clients.length,
                overview: {
                    statsSinceUtc: '2026-09-16T10:00:00Z',
                    snapshotTimeUtc: '2026-09-16T10:01:00Z',
                    clientsOnline: 1,
                    clientsTotal: clients.length,
                    channelsAvailable: channelSets['node-a'].length + channelSets['node-b'].length,
                    channelsTotal: channelSets['node-a'].length + channelSets['node-b'].length,
                    activeConnections: 0,
                    bytesToTarget: 4096,
                    bytesToCaller: 4100,
                    peerCiphertextToTarget: 0,
                    peerCiphertextToCaller: 0,
                },
                clients: clients.map((client) => ({
                    ...client,
                    channels: channelSets[String(client.clientId)] || [],
                    mappings: mappingSets[String(client.clientId)] || [],
                })),
            });
        if (path.endsWith('/channels') && method === 'GET') {
            const clientId = path.split('/')[4];
            return ok({ channels: channelSets[clientId] || [] });
        }
        if (path === '/api/v1/clients/node-a/channels/echo/connections' && method === 'GET')
            return ok({ connections });
        if (
            path ===
                '/api/v1/admin/clients/node-a/channels/echo/connections/11111111-1111-1111-1111-111111111111' &&
            method === 'DELETE'
        ) {
            connections.splice(0);
            return new Response(null, { status: 204 });
        }
        if (path.startsWith('/api/v1/clients/') && path.endsWith('/mappings') && method === 'GET')
            return ok({ mappings: mappingSets[path.split('/')[4]] || [] });
        if (path.startsWith('/api/v1/history'))
            return ok({
                samples: [
                    { timestampUtc: '2026-09-16T10:00:00Z', bytesToTarget: 100, bytesToCaller: 110 },
                    { timestampUtc: '2026-09-16T10:01:00Z', bytesToTarget: 4096, bytesToCaller: 4100 },
                ],
            });
        if (path === '/api/v1/admin/clients' && method === 'POST') {
            clients.push({ ...(body as object), online: false });
            return ok({ clientId: (body as { clientId: string }).clientId }, 201);
        }
        if (/^\/api\/v1\/admin\/clients\/[^/]+$/.test(path) && method === 'PUT') {
            const client = clients.find((c) => c.clientId === path.split('/')[5]);
            Object.assign(client!, body);
            return ok(client);
        }
        if (/^\/api\/v1\/admin\/clients\/[^/]+$/.test(path) && method === 'DELETE') {
            const clientId = path.split('/')[5];
            clients.splice(
                clients.findIndex((client) => client.clientId === clientId),
                1,
            );
            delete channelSets[clientId];
            delete mappingSets[clientId];
            return new Response(null, { status: 204 });
        }
        if (path.endsWith('/channels') && method === 'POST') {
            const clientId = path.split('/')[5];
            (channelSets[clientId] ||= []).push({
                ...(body as object),
                available: false,
                pendingConnections: 0,
                activeConnections: 0,
                bytesToTarget: 0,
                bytesToCaller: 0,
            });
            return ok({ message: '已下发', channel: body }, 201);
        }
        if (path.endsWith('/mappings') && method === 'POST') {
            const clientId = path.split('/')[5];
            const mapping = body as { targetClientId: string; targetChannelId: string };
            (mappingSets[clientId] ||= []).push({
                ...mapping,
                mappingId: `${mapping.targetClientId}-${mapping.targetChannelId}`,
                enabled: true,
                localAddress: '127.0.0.1',
                localPort: 23456,
                available: true,
            });
            return ok({ mapping: body }, 201);
        }
        if (/\/channels\/[^/]+$/.test(path) && method === 'PUT') {
            const channel = channelSets[path.split('/')[5]].find((c) => c.channelId === path.split('/')[7]);
            Object.assign(channel!, body);
            return ok({ message: '已下发', channel });
        }
        if (/\/channels\/[^/]+$/.test(path) && method === 'DELETE') {
            const set = channelSets[path.split('/')[5]];
            const index = set.findIndex((c) => c.channelId === path.split('/')[7]);
            set.splice(index, 1);
            return ok({ message: '已删除', pushedToAgent: true });
        }
        return ok({ error: `Unexpected ${method} ${path}` }, 500);
    });
    vi.stubGlobal('fetch', fetchMock);
    return calls;
}

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.clearAllMocks();
});

describe('管理控制台', () => {
    it('可创建 UDP 通道并保留协议与空闲超时', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '添加通道' }));
        await user.type(screen.getByRole('textbox', { name: '通道 ID' }), 'udp-test');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), 'UDP 测试');
        await user.selectOptions(screen.getByRole('combobox', { name: '传输协议' }), 'udp');
        const timeout = screen.getByRole('spinbutton', { name: 'UDP 会话空闲超时（秒）' });
        expect(timeout).toHaveProperty('value', '60');
        await user.clear(timeout);
        await user.type(timeout, '15');
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await screen.findByText('UDP 测试');
        const saved = calls.find((c) => c.method === 'POST' && c.path.endsWith('/channels'));
        expect(saved?.body).toHaveProperty('transportProtocol', 'udp');
        expect(saved?.body).toHaveProperty('udpIdleTimeoutSeconds', 15);
        expect(calls.some((c) => c.path.includes('next-channel-port?transportProtocol=udp'))).toBe(true);
        await user.click(
            within(screen.getByText('UDP 测试').closest('tr')!).getByRole('button', { name: '编辑' }),
        );
        expect(screen.getByRole('combobox', { name: '传输协议' })).toHaveProperty('value', 'udp');
        expect(screen.getByRole('spinbutton', { name: 'UDP 会话空闲超时（秒）' })).toHaveProperty(
            'value',
            '15',
        );
    });

    it('支持按一个或多个客户端和通道 tag 筛选', async () => {
        fakeApi(true);
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        expect(screen.getAllByText('生产')).toHaveLength(2);
        expect(screen.getByText('数据库')).toBeTruthy();

        await user.type(screen.getByRole('textbox', { name: '客户端 tag 筛选' }), '生产, 上海');
        expect(screen.getByText('测试节点')).toBeTruthy();
        expect(screen.queryByText('访问节点')).toBeNull();
        await user.clear(screen.getByRole('textbox', { name: '客户端 tag 筛选' }));
        await user.type(screen.getByRole('textbox', { name: '通道 tag 筛选' }), '数据库, 生产');
        expect(screen.getByText('回显')).toBeTruthy();
        expect(screen.queryByText('访问节点')).toBeNull();
        await user.clear(screen.getByRole('textbox', { name: '通道 tag 筛选' }));
        await user.type(screen.getByRole('textbox', { name: '通道 tag 筛选' }), '不存在');
        expect(screen.getByText('没有匹配的客户端')).toBeTruthy();
    });

    it('管理员可编辑 tag 并删除客户端', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));

        await user.click(await screen.findByRole('button', { name: '编辑客户端' }));
        await user.clear(screen.getByRole('textbox', { name: '客户端 Tags' }));
        await user.type(screen.getByRole('textbox', { name: '客户端 Tags' }), '生产, 上海, 生产');
        await user.click(screen.getByRole('button', { name: '保存客户端' }));
        expect(
            calls.find((call) => call.path.endsWith('/clients/node-a') && call.method === 'PUT')?.body,
        ).toHaveProperty('tags', ['生产', '上海']);

        await user.click(await screen.findByRole('button', { name: '删除客户端' }));
        await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: '删除客户端' }));
        await waitFor(() => expect(screen.queryByText('测试节点')).toBeNull());
        expect(
            calls.find((call) => call.path.endsWith('/clients/node-a') && call.method === 'DELETE')?.csrf,
        ).toBe('test-csrf');
    });

    it('审计日志仅登录后可查看并支持筛选查询', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        expect(screen.queryByRole('button', { name: '审计日志' })).toBeNull();
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '审计日志' }));
        expect(await screen.findByRole('cell', { name: '管理员登录成功' })).toBeTruthy();
        await user.selectOptions(screen.getByRole('combobox', { name: '时间范围' }), '168');
        await user.type(screen.getByRole('textbox', { name: '客户端 ID' }), 'node-a');
        await user.click(screen.getByRole('button', { name: '查询' }));
        expect(
            calls.some(
                (call) =>
                    call.path.includes('/api/v1/admin/audit?hours=168') &&
                    call.path.includes('clientId=node-a'),
            ),
        ).toBe(true);
    });

    it.each([
        [false, '明文中继'],
        [true, '加密中继'],
        [null, '加密状态未知'],
    ] as const)('当前连接显示建立时的业务加密设置（%s）', async (encrypted, mode) => {
        fakeApi(false, undefined, { connectionEncryption: encrypted });
        const user = userEvent.setup();
        render(<App />);
        await user.click(await screen.findByTitle('查看此通道当前连接'));
        const dialog = screen.getByRole('dialog');
        expect(await within(dialog).findByText(`转发中 · 授权互访（${mode}）`)).toBeTruthy();
        expect(within(dialog).getByTitle(`服务端转发的互访字节（${mode}）`)).toBeTruthy();
    });

    it('匿名可查看当前连接，登录后可带 CSRF 断开指定连接', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: '0 / 0' }));
        expect(await screen.findByText('127.0.0.1:50000')).toBeTruthy();
        expect(screen.queryByRole('button', { name: '断开' })).toBeNull();
        await user.click(screen.getByRole('button', { name: '关闭' }));
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(screen.getByRole('button', { name: '0 / 0' }));
        await screen.findByText('127.0.0.1:50000');
        await user.click(screen.getByRole('button', { name: '断开' }));
        await user.click(screen.getByRole('button', { name: '确认断开' }));
        await screen.findByText('当前没有连接');
        expect(
            calls.find((call) => call.method === 'DELETE' && call.path.includes('/connections/'))?.csrf,
        ).toBe('test-csrf');
    });

    it('匿名只读并可查看按通道聚合的历史图表', async () => {
        const calls = fakeApi(true);
        const user = userEvent.setup();
        render(<App />);
        expect(await screen.findByText('测试节点')).toBeTruthy();
        expect(screen.getByRole('button', { name: /未登录/ })).toBeTruthy();
        expect(screen.queryByRole('button', { name: '添加客户端' })).toBeNull();
        expect(screen.queryByRole('button', { name: '安全组' })).toBeNull();
        const mappingTable = within(screen.getByText('访问节点').closest('article')!).getByRole('region', {
            name: '授权互访入口',
        });
        expect(within(mappingTable).getByRole('columnheader', { name: '入口 ID' })).toBeTruthy();
        expect(within(mappingTable).getByText('node-a-echo')).toBeTruthy();
        expect(within(mappingTable).getByText('TCP 127.0.0.1:23456')).toBeTruthy();
        expect(within(mappingTable).getByText('在线')).toBeTruthy();
        const writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', {
            configurable: true,
            value: { writeText },
        });
        await user.click(within(mappingTable).getByRole('button', { name: '复制 127.0.0.1:23456' }));
        await waitFor(() => expect(writeText).toHaveBeenCalledWith('127.0.0.1:23456'));
        expect(within(mappingTable).queryByRole('button', { name: '删除' })).toBeNull();
        expect(calls.filter((call) => call.path.startsWith('/api/v1/dashboard/snapshot?'))).toHaveLength(1);
        expect(calls.some((call) => call.path === '/api/v1/overview')).toBe(false);
        expect(calls.some((call) => call.path === '/api/v1/clients/node-b/channels')).toBe(false);
        expect(calls.some((call) => call.path === '/api/v1/clients/node-b/mappings')).toBe(false);
        expect(calls.some((call) => call.path.includes('/admin/clients/node-b/mappings'))).toBe(false);
        await user.click(screen.getByRole('button', { name: /4\.0 KiB \/ 4\.0 KiB/ }));
        expect(await screen.findByRole('img', { name: '目标和访问方每分钟流量折线图' })).toBeTruthy();
        expect(screen.getByText('最近 24 小时')).toBeTruthy();
    });

    it('授权互访通道的历史图表说明包含中继与直连字节', async () => {
        fakeApi(false, undefined, { connectionEncryption: true });
        const user = userEvent.setup();
        render(<App />);
        await user.click(await screen.findByTitle('查看此通道中继与直连历史流量'));
        expect(await screen.findByText(/历史汇总服务端中继字节与 Agent 上报的直连字节/)).toBeTruthy();
    });

    it('HTTP 映射显示并复制完整入口地址', async () => {
        const address = 'http://relaylink-peer.test:23456';
        fakeApi(true, address);
        const user = userEvent.setup();
        render(<App />);
        const caller = await screen.findByText('访问节点');
        const mappingTable = within(caller.closest('article')!).getByRole('region', {
            name: '授权互访入口',
        });
        expect(within(mappingTable).getByText(address)).toBeTruthy();
        const writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', {
            configurable: true,
            value: { writeText },
        });
        await user.click(within(mappingTable).getByRole('button', { name: `复制 ${address}` }));
        await waitFor(() => expect(writeText).toHaveBeenCalledWith(address));
    });

    it('安全组仅登录可管理，普通通道可选择并提交安全组', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '安全组' }));
        await user.click(screen.getByRole('button', { name: '添加安全组' }));
        await user.type(screen.getByRole('textbox', { name: '安全组 ID' }), 'office');
        await user.type(screen.getByRole('textbox', { name: '名称' }), '办公室');
        await user.type(
            screen.getByRole('textbox', { name: /允许的 IP 或 CIDR/ }),
            '192.0.2.10\n198.51.100.0/24',
        );
        await user.click(screen.getByRole('button', { name: '保存安全组' }));
        await screen.findByText('办公室');
        expect(
            calls.find((call) => call.path === '/api/v1/admin/security-groups' && call.method === 'POST')
                ?.body,
        ).toMatchObject({ id: 'office', entries: ['192.0.2.10', '198.51.100.0/24'] });
        expect(
            calls.find((call) => call.path === '/api/v1/admin/security-groups' && call.method === 'POST')
                ?.csrf,
        ).toBe('test-csrf');
        await user.click(screen.getByRole('button', { name: '关闭' }));
        await user.click(screen.getByRole('button', { name: '添加通道' }));
        await user.selectOptions(screen.getByRole('combobox', { name: '安全组' }), 'office');
        await user.type(screen.getByRole('textbox', { name: '通道 ID' }), 'new');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '新通道');
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        expect(
            calls.find((call) => call.path.endsWith('/channels') && call.method === 'POST')?.body,
        ).toHaveProperty('securityGroupId', 'office');
    });

    it('登录后创建客户端和通道时携带 CSRF，保存后刷新列表', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '添加客户端' }));
        expect(screen.getByTitle('输入大写字母会自动转为小写。').className).toBe('field-help');
        expect(screen.queryByText('输入大写字母会自动转为小写。')).toBeNull();
        expect(screen.getByRole('textbox', { name: /Agent 连接的服务端主机/ })).toHaveProperty(
            'value',
            'tunnel.example.com',
        );
        expect(screen.queryByRole('textbox', { name: /受信 CA 路径/ })).toBeNull();
        await user.type(screen.getByRole('textbox', { name: '客户端 ID' }), 'Node-B');
        expect(screen.getByRole('textbox', { name: '客户端 ID' })).toHaveProperty('value', 'node-b');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '新节点');
        await user.click(screen.getByRole('button', { name: '保存客户端' }));
        await screen.findByText('新节点');
        expect(calls.find((c) => c.path === '/api/v1/admin/clients' && c.method === 'POST')?.csrf).toBe(
            'test-csrf',
        );
        expect(
            (
                calls.find((c) => c.path === '/api/v1/admin/clients' && c.method === 'POST')?.body as {
                    agentServerHost: string;
                }
            ).agentServerHost,
        ).toBe('tunnel.example.com');
        expect(
            calls.find((c) => c.path === '/api/v1/admin/clients' && c.method === 'POST')?.body,
        ).not.toHaveProperty('trustedCaPemPath');

        await user.click(screen.getAllByRole('button', { name: '添加通道' })[0]);
        expect(screen.getByRole('textbox', { name: '云端监听地址' })).toHaveProperty('value', '0.0.0.0');
        expect(screen.getByRole('spinbutton', { name: '云端监听端口' })).toHaveProperty('value', '19001');
        await user.type(screen.getByRole('textbox', { name: '通道 ID' }), 'new-channel');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '新通道');
        await user.type(screen.getByRole('textbox', { name: '通道 Tags' }), '数据库, 生产');
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await screen.findByText('新通道');
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.csrf).toBe(
            'test-csrf',
        );
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body).toHaveProperty(
            'listenAddress',
            '0.0.0.0',
        );
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body).toHaveProperty(
            'listenPort',
            19001,
        );
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body).toHaveProperty(
            'tags',
            ['数据库', '生产'],
        );
        await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

        await user.click(screen.getAllByRole('button', { name: '添加通道' })[0]);
        expect(screen.getByRole('spinbutton', { name: '云端监听端口' })).toHaveProperty('value', '19002');
        await user.click(screen.getByRole('button', { name: '取消' }));

        const row = screen.getByText('新通道').closest('tr')!;
        await user.click(within(row).getByRole('button', { name: '编辑' }));
        await user.click(screen.getByRole('checkbox', { name: '启用通道' }));
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
        expect(calls.find((c) => c.path.endsWith('/channels/new-channel') && c.method === 'PUT')?.csrf).toBe(
            'test-csrf',
        );
        expect(within(screen.getByText('新通道').closest('tr')!).getByText('已禁用')).toBeTruthy();

        await user.click(
            within(screen.getByText('新通道').closest('tr')!).getByRole('button', { name: '删除' }),
        );
        await user.click(screen.getByRole('button', { name: '删除通道' }));
        await waitFor(() => expect(screen.queryByText('新通道')).toBeNull());
        expect(
            calls.find((c) => c.path.endsWith('/channels/new-channel') && c.method === 'DELETE')?.csrf,
        ).toBe('test-csrf');
    });

    it('授权通道和授权互访入口由管理员配置并下发', async () => {
        const calls = fakeApi();
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '添加客户端' }));
        await user.type(screen.getByRole('textbox', { name: '客户端 ID' }), 'node-b');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '新节点');
        await user.click(screen.getByRole('button', { name: '保存客户端' }));
        await screen.findByText('新节点');

        const targetCard = screen.getByText('测试节点').closest('article')!;
        await user.click(within(targetCard).getByRole('button', { name: '编辑客户端' }));
        expect(screen.getByRole('textbox', { name: /端到端证书 SHA-256 指纹/ })).toHaveProperty(
            'value',
            'A'.repeat(64),
        );
        expect(screen.getByRole('textbox', { name: /端到端证书 SHA-256 指纹/ })).toHaveProperty(
            'readOnly',
            true,
        );
        await user.click(screen.getByRole('button', { name: '取消' }));
        expect(within(targetCard).getByRole('button', { name: '添加通道' }).className).toBe(
            within(targetCard).getByRole('button', { name: '添加互访入口' }).className,
        );
        await user.click(within(targetCard).getByRole('button', { name: '添加通道' }));
        await user.type(screen.getByRole('textbox', { name: '通道 ID' }), 'private');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '私有通道');
        expect(screen.getByRole('textbox', { name: '云端监听地址' })).toHaveProperty('value', '0.0.0.0');
        expect(screen.getByRole('spinbutton', { name: '云端监听端口' })).toHaveProperty('value', '19001');
        await user.click(screen.getByRole('checkbox', { name: /仅允许授权客户端互访/ }));
        expect(screen.queryByRole('textbox', { name: '云端监听地址' })).toBeNull();
        expect(screen.queryByRole('spinbutton', { name: '云端监听端口' })).toBeNull();
        expect(screen.getByRole('checkbox', { name: /启用 Agent 间端到端加密/ })).toHaveProperty(
            'checked',
            true,
        );
        await user.click(screen.getByRole('checkbox', { name: /仅允许授权客户端互访/ }));
        expect(screen.getByRole('textbox', { name: '云端监听地址' })).toHaveProperty('value', '0.0.0.0');
        expect(screen.getByRole('spinbutton', { name: '云端监听端口' })).toHaveProperty('value', '19001');
        await user.click(screen.getByRole('checkbox', { name: /仅允许授权客户端互访/ }));
        expect(screen.queryByRole('textbox', { name: /端到端证书 SHA-256 指纹/ })).toBeNull();
        await user.click(screen.getByRole('checkbox', { name: /启用 Agent 间端到端加密/ }));
        expect(within(screen.getByRole('alert')).getByText('业务将以明文中继')).toBeTruthy();
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await screen.findByText('私有通道');
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.csrf).toBe(
            'test-csrf',
        );
        expect(
            calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body,
        ).not.toHaveProperty('e2eCertificateSha256');
        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body).toHaveProperty(
            'endToEndEncryptionEnabled',
            false,
        );
        expect(within(screen.getByText('私有通道').closest('tr')!).getByText(/明文/)).toBeTruthy();

        const callerCard = screen.getByText('新节点').closest('article')!;
        await user.click(within(callerCard).getByRole('button', { name: '添加互访入口' }));
        expect(screen.getByText(/自动选择并保存端口，端口冲突时自动轮换/)).toBeTruthy();
        await user.selectOptions(screen.getByRole('combobox', { name: '目标客户端' }), 'node-a');
        await user.selectOptions(screen.getByRole('combobox', { name: '目标授权通道' }), 'private');
        expect(screen.getByRole('alert').textContent).toContain('明文经服务端中继');
        expect(screen.getByRole('textbox', { name: '入口 ID（自动生成）' })).toHaveProperty(
            'value',
            'node-a-private',
        );
        expect(screen.getByRole('textbox', { name: '入口 ID（自动生成）' })).toHaveProperty('readOnly', true);
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await screen.findByText('node-a-private');
        expect(within(callerCard).queryByRole('button', { name: '编辑' })).toBeNull();
        expect(calls.find((c) => c.path.endsWith('/mappings') && c.method === 'POST')?.csrf).toBe(
            'test-csrf',
        );
        expect(calls.find((c) => c.path.endsWith('/mappings') && c.method === 'POST')?.body).toEqual({
            targetClientId: 'node-a',
            targetChannelId: 'private',
        });
    });

    it('automationEnabled=false 时隐藏自动化授权；开启后支持缩权批准、执行刷新、Problem 错误与退出携带 CSRF', async () => {
        fakeApi(false, undefined, { automationEnabled: false });
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await screen.findByRole('button', { name: '安全组' });
        expect(screen.queryByRole('button', { name: '自动化授权' })).toBeNull();
        cleanup();

        const calls = fakeApi(false, undefined, {
            automationEnabled: true,
            automationSessionLifetimeMinutes: 60,
        });
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));
        await user.click(await screen.findByRole('button', { name: '自动化授权' }));
        await screen.findByText('ABCD-1234');
        expect(screen.getByText('需要开放自动创建测试通道')).toBeTruthy();

        const dialog = screen.getByRole('dialog');
        await user.click(within(dialog).getByRole('checkbox', { name: 'channels.write' }));
        await user.click(within(dialog).getByRole('checkbox', { name: 'channels.read' }));
        const lifetimeInput = within(dialog).getByRole('spinbutton', { name: /有效期/ });
        await user.clear(lifetimeInput);
        await user.type(lifetimeInput, '30');
        await user.click(within(dialog).getByRole('button', { name: '批准' }));

        const approveCall = calls.find((c) => c.path.includes('/pairings/req-1/approve'));
        expect(approveCall?.body).toEqual({
            approvedScopes: ['server.read', 'channels.read'],
            lifetimeMinutes: 30,
        });
        expect(approveCall?.csrf).toBe('test-csrf');

        await user.click(within(dialog).getByRole('button', { name: '执行' }));
        await waitFor(() => expect(screen.getByText('自动化通道')).toBeTruthy());

        await user.click(within(dialog).getByRole('button', { name: '关闭' }));
        await user.click(screen.getByRole('button', { name: '审计日志' }));
        expect(await screen.findByRole('cell', { name: '自动化变更已生效' })).toBeTruthy();
        await user.click(screen.getByRole('button', { name: '关闭' }));

        await user.click(screen.getByRole('button', { name: /退出/ }));
        const logoutCall = calls.find((c) => c.path === '/api/v1/admin/session' && c.method === 'DELETE');
        expect(logoutCall?.csrf).toBe('test-csrf');
        await screen.findByRole('button', { name: /未登录/ });
    });

    it('显示 Problem detail 错误且下载配置失败时不离开页面', async () => {
        fakeApi(false, undefined, {
            problemDetail: 'No available cloud listener port.',
            failAgentConfig: true,
        });
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));

        await user.click(await screen.findByRole('button', { name: '添加通道' }));
        await screen.findByText('No available cloud listener port.');

        await user.click(screen.getByRole('button', { name: '下载配置' }));
        await screen.findByText('未找到客户端 TLS 信任材料。');
    });

    it('支持设置互访通道优先直连、锁定 HTTP 仅中继并展示实时直连路径', async () => {
        const calls = fakeApi(false);
        const user = userEvent.setup();
        render(<App />);
        await screen.findByText('测试节点');
        await user.click(screen.getByRole('button', { name: /未登录/ }));
        await user.type(screen.getByRole('textbox', { name: '用户名' }), 'admin');
        await user.type(screen.getByLabelText('密码'), 'test-password');
        await user.click(screen.getByRole('button', { name: '登录' }));

        const card = screen.getByText('测试节点').closest('article')!;
        await user.click(within(card).getByRole('button', { name: '添加通道' }));
        await user.type(screen.getByRole('textbox', { name: '通道 ID' }), 'direct-db');
        await user.type(screen.getByRole('textbox', { name: '显示名称' }), '直连通道');
        await user.click(screen.getByRole('checkbox', { name: /仅允许授权客户端互访/ }));
        const policySelect = screen.getByRole('combobox', { name: '互访路由策略' });
        expect(policySelect).toHaveProperty('value', 'relayOnly');
        await user.selectOptions(policySelect, 'preferDirect');
        await user.click(screen.getByRole('button', { name: '保存并下发' }));
        await screen.findByText('直连通道');

        expect(calls.find((c) => c.path.endsWith('/channels') && c.method === 'POST')?.body).toHaveProperty(
            'peerRoutingPolicy',
            'preferDirect',
        );
        expect(within(screen.getByText('直连通道').closest('tr')!).getByText(/优先直连/)).toBeTruthy();

        cleanup();
        vi.stubGlobal(
            'fetch',
            vi.fn(async (input: string | URL | Request) => {
                const url =
                    typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
                const path = new URL(url, 'http://localhost').pathname;
                if (path === '/api/v1/admin/session')
                    return new Response(JSON.stringify({ authenticated: false }));
                if (path === '/api/v1/dashboard/snapshot')
                    return new Response(
                        JSON.stringify({
                            snapshotTimeUtc: '2026-04-01T00:00:00Z',
                            page: 1,
                            pageSize: 100,
                            total: 1,
                            overview: {
                                statsSinceUtc: '2026-04-01T00:00:00Z',
                                snapshotTimeUtc: '2026-04-01T00:00:00Z',
                                clientsOnline: 1,
                                clientsTotal: 1,
                                channelsAvailable: 1,
                                channelsTotal: 1,
                                activeConnections: 1,
                                bytesToTarget: 0,
                                bytesToCaller: 0,
                                peerCiphertextToTarget: 0,
                                peerCiphertextToCaller: 0,
                            },
                            clients: [
                                {
                                    clientId: 'node-a',
                                    displayName: '节点 A',
                                    tags: [],
                                    enabled: true,
                                    online: true,
                                    maxConnections: 100,
                                    maxPendingConnections: 20,
                                    channels: [
                                        {
                                            channelId: 'ch-direct',
                                            displayName: '直连服务',
                                            tags: [],
                                            enabled: true,
                                            authorizedClientsOnly: true,
                                            endToEndEncryptionEnabled: true,
                                            peerRoutingPolicy: 'preferDirect',
                                            available: false,
                                            listenAddress: '0.0.0.0',
                                            listenPort: 19000,
                                            targetHost: '127.0.0.1',
                                            targetPort: 19001,
                                            maxConnections: 100,
                                            targetConnectTimeoutSeconds: 10,
                                            pendingConnections: 0,
                                            activeConnections: 1,
                                            bytesToTarget: 0,
                                            bytesToCaller: 0,
                                            peerCiphertextToTarget: 0,
                                            peerCiphertextToCaller: 0,
                                        },
                                    ],
                                    mappings: [],
                                },
                            ],
                        }),
                    );
                if (path === '/api/v1/clients/node-a/channels/ch-direct/connections')
                    return new Response(
                        JSON.stringify({
                            connections: [
                                {
                                    connectionId: '11111111-1111-1111-1111-111111111111',
                                    kind: 'end-to-end',
                                    state: 'direct',
                                    transportPath: 'direct_quic',
                                    endToEndEncryptionEnabled: true,
                                    source: 'caller-a',
                                    startedAtUtc: '2026-04-01T00:00:00Z',
                                    bytesToTarget: 512,
                                    bytesToCaller: 1024,
                                },
                            ],
                        }),
                    );
                return new Response(JSON.stringify({}));
            }),
        );
        render(<App />);
        await screen.findByText('直连服务');
        await user.click(screen.getByTitle('查看此通道当前连接'));
        await screen.findByText(/直连中 · 直连 QUIC/);
    });
});
