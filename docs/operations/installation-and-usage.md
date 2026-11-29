# 安装与使用指南

文档 ID：OPS-001\
状态：Active\
版本：v3.0.0\
更新日期：2026-11-29

RelayLink 转发 TCP 字节流、单播 UDP 报文与 HTTP/HTTPS 应用流量，不替代目标服务自身的账号、权限、TLS 和网络访问控制。当前源码支持线协议 `v3–v5`：TCP 通道兼容 `v3` 及以上 Agent，单播 UDP 需要相关 Agent 支持 `v4` 及以上版本，HTTP/HTTPS 反向代理与 P2P 优先直连（`preferDirect`）需要 `v5`。

## 1. 选择部署方式

| 组件 | 推荐方式 | 适用环境 | 详细说明 |
|---|---|---|---|
| Server | Docker Compose | Linux Docker Engine | [Docker Compose 部署](../../deploy/docker/README.md) |
| Server | systemd | Linux 主机原生部署 | [Linux 部署](../../deploy/linux/README.md#server) |
| Server | Windows Service | Windows 主机原生部署 | [Windows 部署](../../deploy/windows/README.md#server) |
| Agent | 安装包 | Windows Server 2012 R2 及以上 | [Windows Agent 安装](../../deploy/windows/README.md#agent) |
| Agent | systemd | Linux x64 | [Linux Agent 部署](../../deploy/linux/README.md#agent) |
| Agent | launchd | macOS Intel / Apple Silicon | [macOS Agent 部署](../../deploy/macos/README.md) |

## 2. 用 Docker Compose 启动 Server

### 2.1 前置条件

- Linux Docker Engine。
- Docker Compose v2。
- PowerShell 7，用于首次生成配置和安全的管理员密码哈希。
- Agent 能访问 Docker 主机的控制端口和数据端口。

### 2.2 启动

在仓库根目录执行：

```powershell
pwsh ./scripts/start-server-compose.ps1 -AgentServerHost tunnel.example.com
```

把 `tunnel.example.com` 换成 Agent 实际能够访问的 DNS 名称或 IP。脚本会提示输入管理密码，然后完成以下操作：

- 在 `.local/docker-server` 创建配置、客户端和数据库目录。
- 生成只含密码哈希的 `server.json`。
- 构建 Server 和管理前端镜像。
- 在临时容器中完成配置预检，再后台启动 `relaylink-server` 容器。

默认端点：

| 用途 | 地址或端口 |
|---|---|
| 管理页面 | `http://127.0.0.1:18080/` |
| Agent 控制连接 | `7443/tcp` |
| Agent 数据连接 | `7444/tcp` |

生成的入门配置关闭了隧道 TLS（`tlsEnabled: false`），只用于受控环境验证普通代理。生产使用、HTTP/HTTPS 代理或 Agent 授权互访前，请按照 [Docker TLS 配置](../../deploy/docker/README.md#启用-tls)挂载证书并启用 TLS。

### 2.3 查看与停止

```powershell
docker compose -f deploy/docker/compose.yaml ps
docker compose -f deploy/docker/compose.yaml logs -f --tail 200
pwsh ./scripts/stop-server-compose.ps1
```

停止脚本不会删除 `.local/docker-server` 中的配置和数据库。

## 3. 原生部署 Server

构建机需要 .NET 10 SDK、Node.js、pnpm 和 PowerShell。也可直接从 GitHub Releases 下载对应平台的自包含 Server 压缩包，并核对随附的 `SHA256SUMS`。

```powershell
# Linux Server
./scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Component Server

# Windows Server
./scripts/publish.ps1 -RuntimeIdentifier win-x64 -Component Server
```

发布后按目标平台安装服务：

- Linux：程序放在 `/opt/relaylink/server`，配置放在 `/etc/relaylink`。
- Windows：使用 `deploy/windows/install-server-service.ps1` 注册服务。

启动前必须检查配置：

```text
RelayLink.Server --config <server.json> --check-config
```

## 4. Server 配置清单

参考 [Linux 示例](../../config/examples/server.example.json) 或 [Windows 示例](../../config/examples/server.windows.example.json)。不要把真实配置、密钥、证书私钥或密码哈希提交到仓库。

### 4.1 必填设置

| 配置 | 作用 | 建议 |
|---|---|---|
| `tunnel.agentServerHost` | 下载的 Agent 配置所使用的服务端地址 | 填 Agent 可达的 DNS 或 IP，不能填 `0.0.0.0` |
| `tunnel.port` | 控制连接端口 | 默认示例为 `7443` |
| `tunnel.dataPort` | 数据连接端口 | 默认示例为 `7444`；不能与控制端口相同 |
| `dashboard.listenAddress` | 管理页面绑定地址 | 默认且推荐 `127.0.0.1`；示例与 Docker 入门配置均只绑定 loopback |
| `dashboard.admin.passwordHash` | 管理员密码哈希 | 使用 `scripts/new-admin-password-hash.ps1` 生成 |
| `clientsDirectory` | 客户端配置目录 | 服务账号必须可读写 |

### 4.2 TLS 与网络边界

- 控制端口（`7443/tcp`）和数据端口（`7444/tcp`）只向 Agent 来源开放。若启用 Server 托管的 STUN 服务以配合 P2P 直连，仅对 Agent 开放 `peerDirect.stunListenPort` 对应的 UDP 端口。
- 管理端口（`dashboard`）不提供 HTTPS。它只应绑定 `127.0.0.1`（或 `::1`）。推荐在 Server 本机安装 Agent，用授权互访的端到端加密通道访问管理页，步骤见[第 8 节](#8-通过互访访问-server-管理页)。Docker Compose 使用 host 网络，容器内的 `127.0.0.1` 就是 Docker 主机的 loopback，因此 `http://127.0.0.1:18080/` 仍在主机本机打开，同机 Agent 也能把目标指到该地址。
- 若 `dashboard.listenAddress` 不是 loopback，进程会在错误日志和标准错误写一条 `SECURITY` 告警后继续启动。这只提醒暴露范围，不给管理端口加 TLS。不要把管理端口发布到公网或桥接网络的宿主机端口。
- 管理员会话 Cookie 为 `HttpOnly`、`SameSite=Strict`、`Path=/`。管理监听是明文 HTTP，浏览器经本机或互访入口访问的也是 `http://127.0.0.1`，因此在请求本身不是 HTTPS 时不设置 `Secure`；否则浏览器不会保存该 Cookie。登录审计写入成功后，这次登录会作废该进程内已有管理员会话；审计存储失败时登录失败，原会话保持有效。登录口令最长 1024 字节。失败按直连来源地址和用户名分别计数，不信任转发头；同一对连续失败会暂时拒绝，同一地址还有更宽松的总量限制。状态表占满时新地址得到 503，未过期的失败记录不会被删掉。
- Agent 互访、HTTP/HTTPS 代理及 P2P 直连均要求启用控制 TLS（`tunnel.tlsEnabled = true`）；`trustedCaPemPath` 只能包含 CA 公钥证书。
- 普通代理数据（raw TCP 与普通单播 UDP）当前是明文传输。敏感业务应使用业务自身 TLS、受信隔离链路或默认开启内层 TLS 的授权互访。
- 应用层安全组限制来源地址，但不提供链路加密。

### 4.3 连接空闲与半关闭

`limits.tcpIdleTimeoutSeconds` 控制已经建立的普通 TCP 代理和授权互访连接（包括直连与中继）。双向都没有新数据达到该秒数后，连接被取消并释放名额。缺省为 900 秒；设为 `0` 则关闭应用层空闲超时。升级后，旧配置文件里没有该字段时也按 900 秒生效。控制连接以及普通代理、授权互访数据隧道的 TCP 套接字另开启操作系统层 KeepAlive（空闲 30 秒后每 10 秒探测 1 次、最多重试 3 次），用于 NAT/防火墙保活及对端失联后的补充探测；OS KeepAlive 报文不会重置应用层空闲超时计时，因此像 RDP、SSH 这类可能长时间无界面或键盘输出的长连接，如不希望在静置 15 分钟后断开，可将 `limits.tcpIdleTimeoutSeconds` 设为 `0`（仅依赖 TCP KeepAlive 探测死链）或调大后重启 Server。

`limits.halfCloseDrainTimeoutSeconds` 仍是半关闭后等待另一方向结束的秒数，默认 300。服务端在注册接受消息里把排空秒数和 TCP 空闲秒数交给 Agent，两端使用同一排空窗口。修改这两项需要重启 Server，Agent 在下次注册时取得新值。管理页总览显示当前 TCP 空闲秒数。

客户端的 `maxConnections` 和 `maxPendingConnections` 保存后立即约束新的连接，并下发给在线 Agent。已经占用的连接保留到结束，但不会按保存前的更大上限再接受新连接。

### 4.4 SQLite 数据

流量历史、审计日志与直连租约占用状态默认可共用一个 SQLite 数据库，建议保留 90 天。

- 数据库目录必须允许服务账号写入，否则服务可能无法启动，登录或建连也可能被拒绝。进程新建的数据库目录从创建起就是仅所有者可访问（Unix `0700`，Windows 为当前身份且子文件继承的专用 DACL），因此随后的 WAL/SHM 不会继承宽松权限。已经存在的临时目录、`/tmp`、同组可写（Unix `GroupWrite`）或其他用户可写目录会被拒绝，权限保持原样，并写 `SECURITY` 说明要求改到 RelayLink 专用目录。进程不修改这些共享目录。路径中的符号链接会先解析；若数据库文件本身是符号链接，或解析后落在文件系统根上，启动同样拒绝打开。无法收紧进程创建的数据库文件时，启动失败并释放已打开的连接。
- WAL 模式会产生 `-wal` 和 `-shm` 文件。运行中备份时不能只复制主 `.db` 文件。
- 旧 `.jsonl` 历史路径会在首次启动时迁移到同名 `.db`；确认迁移结果前不要删除旧文件。

## 5. 创建并安装 Agent

### 5.1 下载专属配置

1. 打开管理页面并登录。
2. 创建客户端。
3. 下载该客户端的单服务端 Agent JSON 配置。
4. 每台 Agent 使用独立客户端 ID 和密钥，不得共用配置。

客户端 ID 使用 1–64 位小写字母、数字、下划线或连字符，首位必须是字母或数字。页面会自动把大写字母转换为小写。

### 5.2 安装

| 平台 | 操作 | 注意事项 |
|---|---|---|
| Windows | 运行自包含或框架依赖 Agent 安装包并选择下载的 JSON | 两种包均需要 x64 和 VC++ 2015–2022 x64；框架依赖包另需机器级的 .NET 10 Runtime x64 和 ASP.NET Core Runtime x64，安装器会在停止已有服务前检查 .NET 宿主和这两个共享框架。安装包当前未签名，安装前核对 `SHA256SUMS` |
| Linux | 发布或解压 `linux-x64`，按 systemd 文档安装 | 程序目录只读，状态目录仅服务账号可写；若对授权互访启用加密 QUIC 直连，本机须安装 `libmsquic` |
| macOS Intel | 使用 `osx-x64` 包 | 按 launchd 文档创建服务账号和状态目录（当前未签名/未公证，核对 `SHA256SUMS`） |
| macOS Apple Silicon | 使用 `osx-arm64` 包 | 不要混用 Intel 包 |

Windows 已有安装时：

- “仅更新”保留配置、身份、端口状态和日志。
- 对旧单服务端安装，“仅更新”会在启动新 Agent 前运行独立转换器；原配置和状态留作受保护的回退材料。
- “重新配置”要求新的 JSON，并清除 Agent 管理的旧状态。
- 安装器会授予 Agent 服务账号对 `C:\ProgramData\RelayLink\Agent\agent.json` 的修改权限，供本机页面增删、停用和更新服务端配置；“仅更新”也会修复旧安装的只读权限。
- 服务注册失败会中止安装并显示底层原因，不会静默成功。

### 5.3 多服务端导入与确认在线

一台 Agent 可通过本机状态页导入多个独立服务端配置（参考 [agent.example.json](../../config/examples/agent.example.json)），每个 `profileId` 拥有独立的工作线程、E2E 身份与状态目录。

- 管理页面中客户端应显示“在线”。
- Agent 本机状态页默认为 `http://127.0.0.1:18081/`。状态接口匿名只读。新增、修改、删除和启停连接项不需要管理密码或本机令牌文件，页面会取得短期写会话；写请求由 Agent 校验同源来源、`Sec-Fetch-*`、会话 Cookie 与 CSRF 令牌。
- 在多用户主机上不要用 LocalSystem 或 root 运行 Agent。能使用专用低权限账号时就使用它，并只把配置目录授给该账号和管理员。自 [ADR-0034](../adr/0034-agent-local-write-session.md) 起，任何能打开本机页面的本机用户都可以改写 Agent 的出站连接，因此这种情况只适用于单用户主机或由管理员操作的主机。
- 导入 `useTls=false` 的服务端时，页面要求输入 `CONNECT_WITHOUT_TLS`。明文控制连接会把客户端注册密钥发给该主机，且无法使用授权互访或 P2P 直连。
- `dashboardPort` 设为 `0` 时，状态页和本机 API 均关闭。

本机只读 API：

| 路径 | 返回内容 |
|---|---|
| `/api/v1/status` | 完整状态快照 |
| `/api/v1/channels` | 被访问通道 |
| `/api/v1/mappings` | Agent 互访入口及实际本机端口 |
| `/api/v2/status` | 按 `profileId` 分组的状态 |
| `/api/v2/channels` | 按 `profileId` 分组的通道 |
| `/api/v2/mappings` | 按 `profileId` 分组的互访入口 |

这些接口仅监听 `127.0.0.1`，不返回密钥或证书指纹。多于一个服务端配置项时，旧 `/api/v1/*` 和 `/api/status` 返回 409，应使用 v2 接口。不要把它们转发到 LAN 或公网。

## 6. 创建普通代理通道

1. 在管理页面选择已在线的目标客户端。
2. 新增通道，填写固定目标主机和目标端口。
3. 保持“仅允许授权客户端互访”（`authorizedClientsOnly`）关闭。
4. 选择通道协议：
   - **TCP（`transportProtocol: "tcp"`）**：原始字节流透传，兼容 `v3–v5` Agent。
   - **单播 UDP（`transportProtocol: "udp"`）**：按来源隔离的单播报文转发（默认空闲超时 `60` 秒），需要目标 Agent 为 `v4` 及以上。Server 业务入口须放行对应 UDP 端口（Docker 自定义 bridge 网络需发布如 `19000:19000/udp`；host 网络无需额外映射）。详细限制与排障见 [UDP 转发使用指南](udp-forwarding.md)。
   - **HTTP/HTTPS（`applicationProtocol: "http"`）**：在目标 Agent 内运行 YARP/Kestrel 虚拟入口，需要 `v5` 与控制 TLS。集中配置、证书与 Host/Origin 策略见 [HTTP/HTTPS 反向代理指南](http-reverse-proxy.md)。
5. 选择服务端监听地址和端口，按需绑定应用层安全组并保存。
6. 等待通道显示可接入，再从调用方连接服务端地址。

默认监听地址 `0.0.0.0` 表示全部 IPv4 网卡，不是调用方使用的连接地址。调用方应连接服务端真实 IP 或域名。管理页会从 `19000` 起建议可用端口；若保存前端口已被占用，重新打开新增表单获取建议值。

目标服务必须能从 Agent 主机访问，并继续使用目标服务自己的认证凭据。

## 7. 创建 Agent 互访入口与 P2P 优先直连

1. 确认 Server 已启用控制 TLS（`tunnel.tlsEnabled = true`）。
2. 在被访问方新增通道并启用“仅允许授权客户端互访”（`authorizedClientsOnly = true`）。
3. 保持“启用 Agent 间端到端加密”（`endToEndEncryptionEnabled = true`）开启；HTTP/HTTPS 互访强制加密。
4. 按需选择选路策略（`peerRoutingPolicy`）：
   - **`relayOnly`（默认）**：全部互访流量经 Server 中继转发。HTTP/HTTPS 代理及指向自动化管理端口的通道始终强制 `relayOnly`。
   - **`preferDirect`（可选，仅支持 `authorizedClientsOnly=true` 且 `applicationProtocol="raw"` 的 TCP 与单播 UDP 通道）**：两端先通过 Server 控制面交换候选并尝试直连；直连不可达时自动回退至**同加密模式中继**（不会在加密通道上降级为明文）。
     - **加密直连（`endToEndEncryptionEnabled=true`）**：采用复用到同一 UDP 套接字的 **QUIC 1.3** + 目标证书指纹固定 + HMAC-SHA256 访问证明。Linux 上启用 QUIC 直连须在本机安装 **`libmsquic`**；缺少 `libmsquic` 时 Agent 会自动将 `peerDirectQuicReady` 降级为 `false`，但仍可继续走加密中继（或明文 ICE-TCP）。
     - **明文直连（`endToEndEncryptionEnabled=false`）**：采用双端会话绑定认证 + 通道访问证明的 **ICE-TCP** 直连。
     - **候选、STUN 与私网许可**：Server 可通过 `peerDirect` 配置节开启内置 UDP STUN（`stunListenAddress` / `stunListenPort`）并下发探测超时、租期与并发/速率预算；私网/局域网地址默认禁止探测，须在 `server.json` 或 Agent 本机配置 `peerDirect.allowedCidrs` 中显式放行。对于两端均无锥形映射的对称型 NAT、受限代理出口或未开放直连候选的场景，系统会在探测预算内自动回退同模式中继。详情见 [P2P 直连与中继回退设计](../design/peer-direct-and-relay.md) 与 [ADR-0043](../adr/0043-peer-direct-with-relay-fallback.md)。
5. 等待目标 Agent 首次上线并自动登记证书指纹，并将管理页指纹与目标机命令输出带外核对：

   ```text
   RelayLink.Agent --config <agent.json> --show-e2e-fingerprint
   ```

6. 在访问方客户端中选择“添加互访入口”，选择已登记证书的目标客户端和授权通道。核对通道是加密还是明文以及选路策略，再保存。
7. 从访问方状态页或 `/api/v2/mappings`（单服务端时可用 `/api/v1/mappings`）读取实际 `127.0.0.1:<端口>`。

互访通道不会开放云端业务代理端口。只有链路已受信隔离，或业务协议自身提供端到端加密和认证时，才考虑对 raw TCP/UDP 关闭 Agent 间加密；关闭后明文中继经过的 Server 及链路观察者可以读取或篡改业务内容。

证书重装或轮换不会自动覆盖已固定的身份。入口 ID 由目标客户端 ID 和通道 ID 生成，不可修改；需要调整时删除并重建。升级旧配置前应移除 `channels[].e2eCertificateSha256`，客户端级身份规则详见[安全互访设计](../design/agent-to-agent.md)。

### 7.1 从 Agent 本机页连接互访入口

在 Agent 本机页找到在线、已启用且已有本机地址的互访入口，按目标服务类型连接。自 `v0.1.0-rc.17` 起，本机页已精简掉普通 TCP 入口的协议链接与 `.rdp` 生成菜单，自 `v0.1.0-rc.18` 起并展示 `优先直连` 徽标与活跃直连路径（`直连 QUIC` / `直连 TCP` / `中继`）：

- HTTP/HTTPS 反向代理入口显示已就绪的完整 URL，可直接点击打开或点击复制；HTTPS 继续遵循[证书和名称要求](http-reverse-proxy.md)。
- 普通 TCP 与单播 UDP 入口显示并可复制本机 `127.0.0.1:<端口>` 访问地址，在对应的客户端工具或 [RelayLink SDK](../../sdk/README.md) 中使用。

登录和证书确认由操作系统或所选客户端工具处理。

## 8. 通过互访访问 Server 管理页

管理端口不面向公网，也不在管理监听上终止 TLS。推荐把管理页绑定到 `127.0.0.1:18080`，再在 Server 同机部署一个 Agent，由授权互访把浏览器流量送到该本机端口：

1. 为同机 Agent 创建目标为 `127.0.0.1:18080` 的授权互访通道（保持 `endToEndEncryptionEnabled = true`、`peerRoutingPolicy = "relayOnly"`）。
2. 只给指定访问方创建入口。
3. 在访问方浏览器打开其本机 `127.0.0.1:<入口端口>`。

该方案复用标准 Agent 互访，不需要把管理端口暴露到公网。完整步骤见 [Linux 部署说明](../../deploy/linux/README.md#通过互访通道访问服务端管理页)。

## 9. 日志与故障定位

| 位置 | 查看方式 |
|---|---|
| Docker Server 运行日志 | 宿主 `.local/docker-server/data/logs/server-*.jsonl`、`server-error-*.jsonl`，容器内 `/var/lib/relaylink/logs/` |
| Linux Server 运行日志 | systemd 模板指定 `/var/lib/relaylink/logs/server-*.jsonl`、`server-error-*.jsonl` |
| Windows Server 运行日志 | 配置目录的 `logs/`；配置为 `C:\ProgramData\RelayLink\server.json` 时，目录为 `C:\ProgramData\RelayLink\logs` |
| Linux Agent 运行日志 | `/var/lib/relaylink-agent/logs/agent-*.jsonl`、`error-*.jsonl` |
| Windows Agent 运行日志 | `C:\ProgramData\RelayLink\Agent\logs\agent-*.jsonl`、`error-*.jsonl` |
| macOS Agent 运行日志 | `/Library/Application Support/RelayLink/Agent/logs/agent-*.jsonl`、`error-*.jsonl` |
| Windows Agent 业务连接诊断 | `C:\ProgramData\RelayLink\Agent\state\<profileId>\relaylink-diagnostics.jsonl` |

服务端与 Agent 通过 `RelayLink.Logging` 使用相同的 Serilog 文件策略。服务端默认写入配置目录的 `logs/`，可用 `RelayLink.Server --config <server.json> --log-directory <目录>` 指定独立目录；相对路径按启动工作目录解析。服务账号必须可写该目录。Docker 与 systemd 模板使用 `/var/lib/relaylink/logs/`，升级与重启时保留数据目录；原有 systemd 安装须应用新版模板，或在现有启动参数中增加日志目录。

服务端日志按连接 ID 记录打开、数据绑定、直连选路/回退、目标就绪、转发进度、EOF、取消和最终结果；管理台连接/审计记录还会展示 `transportPath`（如 `relay`、`direct_quic`、`direct_tcp`）。Agent 运行日志继续写入配置目录的 `logs/`。两端运行日志不再使用控制台或 Windows Event Log 提供器；控制台保留配置预检及日志库自身写入失败的错误，因此 `docker compose logs` 与 `journalctl` 主要用于这些启动诊断。文件为 UTF-8 JSONL，包含时间、级别、消息、异常及可用的 `profileId`、`clientId`、会话或连接标识；不记录配置正文、密钥、令牌、ICE 凭据或业务载荷。本机页面后端与 Agent 共用同一日志管道，配置保存失败记为 Error，并保留底层文件系统异常，页面仍只返回通用错误。服务端 SQLite 审计及其成功前持久化门槛保持原样，不由运行日志替代。

- `agent-YYYYMMDD[_NNN].jsonl`：Info/Warning，按天或单文件达到 10 MiB 时轮转，保留 14 天；过期文件在后续打开或轮转时清理，停机期间不执行清理。默认不启用 Debug/Trace，Microsoft 框架默认 Warning，宿主生命周期保留 Info。
- `error-YYYYMMDD[_NNN].jsonl`：Error/Critical，采用相同轮转规则，但不按数量或时间自动删除。永久保留指程序不自动清理；升级、重新配置及卸载也保留此目录。
- 服务端对应文件名为 `server-YYYYMMDD[_NNN].jsonl` 与 `server-error-YYYYMMDD[_NNN].jsonl`，分别采用相同的普通与错误保留策略；请备份错误日志，避免手工清理数据目录。
- 控制连接 TCP、TLS、认证失败与自动重连沿用 Warning，写入普通日志并保留 14 天；配置校验失败、配置保存失败及宿主意外退出写入错误日志。`--check-config` 与 `--show-e2e-fingerprint` 工具模式仍使用控制台，不创建运行日志。
- 现有逐业务连接诊断文件仍位于 `state/<profileId>/`，超过 4 MiB 后轮换到 `.1`，用于字节计数与阶段分析。

文件日志默认每条写入刷新，正常退出时关闭并刷新文件。日志目录继承父目录的 Windows ACL，应放在受保护的数据目录；Unix 日志目录为 `0700`。文件系统拒绝写入或磁盘已满时，日志库的内部错误输出到标准错误，不保证持久化；Error 文件需由运维备份并监控磁盘空间。Server 的 `--check-config` 同样不创建日志目录。

### 9.1 注册被拒绝

Agent 告警包含 `ErrorCode`、`RejectionReason`，异常消息包含注册/配置确认/控制会话阶段及固定说明；服务端记录相同原因和客户端 ID、来源 IP。常见原因如下：

| RejectionReason | 排查方向 |
|---|---|
| AuthenticationFailed | 未认证注册被拒绝。控制连接上的“客户端不存在 / 已禁用 / 密钥错误”使用同一原因，避免枚举客户端 ID。到服务端审计查看 `client_not_found`、`client_disabled` 或 `authentication_failed` 后再按对应项处理 |
| ClientNotFound | 仅出现在服务端审计和运行日志。配置连接到了错误服务端，或客户端 ID 已被删除；核对并重新下载正确配置 |
| ClientDisabled | 仅出现在服务端审计和运行日志。在服务端明确重新启用该客户端 |
| InvalidSecret | 仅出现在服务端审计和运行日志。重新下载当前客户端配置，通过 Agent 导入修改；不要在日志中粘贴密钥 |
| IdentityInvalid / IdentityMismatch | 本机身份无效或不匹配服务端固定身份；核对身份迁移或轮换，另一台 PC 使用独立客户端 ID |
| DuplicateSession | 另一实例使用了同一客户端 ID；核对运行实例与服务状态 |
| ConfigurationMismatch / ClientConfigurationChanged | 核对服务端配置与两端版本，重新获取当前配置后重试 |

新字段兼容旧 v3 错误帧。只有新版服务端与新版 Agent 均生效时，Agent 才能显示精确原因；旧服务端仅返回错误码，新 Agent 会提示到服务端拒绝审计查看详细原因。拒绝仍为 Warning、保留 14 天；日志不包含提交或期望的密钥、身份指纹。TLS 未建立、协议帧头无效或认证前配额饱和时可能直接断开，客户端应查看本地网络/TLS 异常并结合服务端日志定位。

排查步骤：

1. 记录故障发生时间和服务端连接 ID。
2. 对照 Server 与 Agent 日志中的同一连接 ID，并查看审计中的 `transportPath` 与结束原因。
3. 检查 `to agent` / `to caller` 与 `toTargetBytes` / `toServerBytes`（直连时查看去重直连审计字节）是否增长。
4. 找出哪个方向先出现 EOF、取消、直连撤权或超时。
5. 再结合业务服务日志判断认证、协议或应用层故障。

RDP 初始协商成功或双向已有字节，不代表图形会话已经正常，仍需实际登录验证。

## 10. 升级与备份

- 升级 Server 或 Agent 会断开现有连接，安排维护窗口。
- 升级顺序建议先升级 Server，再依次升级各端 Agent。新版 Server 同时兼容 `v3–v5` 线协议：旧 `v3` Agent 的 TCP 连接继续工作，`v4` 支持单播 UDP，`v5` 支持 HTTP/HTTPS 与 P2P 优先直连；新 Agent 连接旧 Server 未提供自动降级。若仍从历史发行版升级 `v4` UDP 节点，`v0.1.0-rc.9` 须使用重传包含兼容修复的构建并核对最新 `SHA256SUMS`。
- Docker 升级前备份 `.local/docker-server/config` 和完整 SQLite 数据目录。
- 原生部署升级前备份服务端配置、客户端目录、证书及完整 SQLite 数据目录。
- Agent 升级只替换程序，保留配置、身份和端口状态目录。
- 不要在服务运行时只复制 SQLite 主文件作为备份。

### 10.1 从版本状态检查和下载

Server 和 Agent 顶栏的「版本状态」展示当前运行版本（由构建链统一注入 SemVer 2.0.0；本地未指定版本的开发构建标记为 `0.0.0-dev`）。确认本机有新版或正在处理本机更新包时，顶栏下方会显示不可关闭的更新横幅。服务端预缓存其他平台的发行资产时，查看「发行资产与升级工具」中的独立状态。

Server 默认检查公开仓库 `LazyWorkshopCreate/RelayLink`。在 `server.json` 的 `update` 段可切换 `repository`、`channel` 和 `agentTargetPolicy`，或设置 `"enabled": false` 停止外联。默认 `auto` 让正式版跟踪稳定发行，预发布与开发构建跟踪包含预发布的发行。默认 `matchServer` 推荐与当前 Server 对齐的 Agent 版本。多服部署先升级落后的 Server，再统一升级 Agent。Server 缓存默认位于审计数据库同级的 `updates/`，管理员可下载或取消当前订阅，已缓存资产可另存到浏览器下载目录。

Agent 通过已配置的控制端口（`7443/tcp`）接收版本状态，并通过对应数据端口（`7444/tcp`）在 30 秒原子租约和限速保护下下载。Agent 的 `update.enabled` 默认开启，`downloadDirectory` 默认是配置目录下的 `updates/`。明文控制来源需要输入 `CONNECT_WITHOUT_TLS`，且声明的仓库须匹配 `agent.json` 的 `update.trustedRepository`（默认 `LazyWorkshopCreate/RelayLink`）。使用该包前，按本机设置的发行页独立核对 `SHA256SUMS`。Unix 更新目录权限为 `0700`，Windows 更新目录允许服务账号、SYSTEM 和 Administrators 访问。两端 `--check-config` 只检查更新目录与祖先权限，已有目录权限保持原值。未显式指定更新目录而默认路径与安装树重叠时，原业务继续启动，版本状态显示存储诊断。

校验完成后，把仪表盘生成的平台匹配外部命令交给管理员在维护窗口执行（RelayLink 故意不内置进程内静默自更新）。原生部署先在管理员独占目录暂存文件，再对暂存副本复核 SHA-256。备份配置和状态，Server 停服后备份完整 SQLite（含存在的 `-wal` / `-shm` 文件）。根据安装形态替换文件或运行安装器，完成配置检查后启动服务并确认版本、在线状态和业务链路。Docker 在宿主机保留挂载、UID/GID 与原 Compose 参数后重建。使用 `-Upgrade` 强制校验现有配置，沿用 `RELAYLINK_DOCKER_ROOT`，并按原部署附加 `-ComposeFiles`、`-ProjectName`、`-EnvFile`。Windows 与 macOS 的签名限制见各平台部署说明。

无头查询可对本机 `GET /api/v2/updates/status` 取状态。写入前从同一回环地址 `GET /api/v2/admin/session` 获取 Cookie 和 `csrfToken`。随后携带 Cookie、`X-RelayLink-CSRF` 和 `Origin: http://127.0.0.1:<port>`，向 `/api/v2/admin/updates/check` 或 `/api/v2/admin/updates/download` 发送 POST。下载请求体可用 `{}`，明文源须提交 `{"confirmInsecureTransport":"CONNECT_WITHOUT_TLS"}`。对下载路径发送 DELETE 可取消。已校验的本机文件可通过 `/api/v2/updates/files/{version}/{assetName}` 流式读取。详情见 [更新接口设计](../design/update-notification-and-distribution.md#7-http-api-与无头调用契约)。
