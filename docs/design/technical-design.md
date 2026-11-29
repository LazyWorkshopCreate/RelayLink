# RelayLink 技术实现文档

文档 ID：DES-001\
状态：Draft（待评审）\
版本：v2.28.0 设计评审稿\
更新日期：2026-11-29\
调研日期：2026-09-15\
配套文档：[需求文档索引](../requirements/README.md)

## 1. 技术结论

采用 **.NET 10 / C# + Socket + 可选 SslStream + ASP.NET Core** 实现专用反向 TCP、单播 UDP 与 HTTP(S) 代理（面向 `v0.1.0-rc.18` 基线）。控制连接默认启用 TLS；普通数据连接为独立端口上的原始 TCP，安全取舍见 [ADR-0008](../adr/0008-separated-control-and-raw-data.md)。

- Linux 或 Windows 服务端分别提供控制端口（默认 `:7443`）与独立数据端口（默认 `:7444`）；只有已认证控制会话能授权建立数据连接。
- Windows/Linux/macOS Agent 已实现多服务端 `servers[]` 配置（[多服务端技术设计](multi-server-agent.md)），各服务端分别保持自己的控制会话、数据连接、独立 `state/<profileId>/` 状态目录与端到端身份文件。
- 通道及每客户端密钥保存在服务端每客户端一个 JSON 文件中；启动加载、认证后及管理保存后下发快照。
- Agent 注册时上报本机端到端证书指纹，服务端首次认证并确认配置后固定到对应客户端 JSON；授权通道不保存指纹，访问映射引用目标客户端固定身份。后续变化拒绝自动覆盖；旧通道级字段不兼容，加载时拒绝，见 [ADR-0011](../adr/0011-client-level-e2e-identity.md)。
- 普通代理在数据连接绑定、目标就绪后直接双向复制 TCP 字节；授权互访默认经服务端帧中继并启用内层端到端 TLS，也可按目标通道关闭（raw TCP/UDP）后在访问证明成功时直接复制，并分别保留半关闭语义。不实现多业务连接在同一 TCP 上的复用。
- **P2P 优先直连与同模式中继回退（DES-011 / ADR-0043）**：已实现面向授权 raw TCP 与单播 UDP 的可选 `preferDirect` 模式。默认策略保持 `relayOnly`；启用 `preferDirect` 时通过 v5 控制帧（`42..52`）协商 **QUIC 1.3**（加密）或双端绑定 **ICE-TCP**（明文）直连，配合服务端可选 STUN 监听、探测 CIDR/速率预算、挂起感知单调租约与 SQLite `direct_lease_occupancy` 重启恢复，并在不可达或对称 NAT/受限出口下自动回退同加密模式中继，详见 [DES-011](peer-direct-and-relay.md)。
- **单播 UDP（v4）**：使用来源会话与 4 字节大端长度封装，复用独立 TCP 隧道（或 P2P 直连流）；普通 TCP 原始复制保持不变。协议版本 4 的增量、超时、统计口径与兼容性见 [UDP 设计](udp-forwarding.md)。
- **HTTP/HTTPS 反向代理（v5）**：采用目标 Agent 的 YARP/Kestrel 虚拟入口，保留 raw TCP/UDP；公网浏览器 TLS 在目标 Agent 终止，HTTP 互访强制保留内层 TLS/访问证明及应用解帧，详见 [HTTP 设计](http-reverse-proxy.md)、[ADR-0026](../adr/0026-http-proxy-over-tcp-tunnels.md)、[运维](../operations/http-reverse-proxy.md) 和 [验证](../testing/http-reverse-proxy-verification.md)。
- **辅助版本提示与受控分发（DES-012 / ADR-0044）**：`v0.1.0-rc.17` 起提供 Server 端公开 Release 检查与 `SHA256SUMS` 缓存校验、控制面版本对齐状态推送、基于 `:7444` 30 秒原子租约与 FIFO 令牌桶限速的受控下载，以及平台精确匹配的外部升级命令生成，刻意不内置进程内自更新，详见 [DES-012](update-notification-and-distribution.md)。
- **AI 自动化与六语言 SDK（DES-010）**：可选 `automation` 段默认关闭、只绑 `127.0.0.1:18082` 且仅提供 TLS，提供一次性配对码与设备绑定 ECDSA 令牌、四级风险分级 API、`relaylink` CLI / `relaylink-admin` skill 及面向业务入口的六语言（C#/.NET、Python、TypeScript、Go、Java、Rust）数据面 SDK，不改动核心控制/数据入口、TLS、身份校验、资源限制与线协议，详见 [REQ-001P](../requirements/2026-11-05-ai-automation-and-sdk.md)、[DES-010](ai-automation-and-sdk.md)、[ADR-0035](../adr/0035-ai-automation-over-peer-channel.md) 与 [ADR-0036](../adr/0036-third-party-sdk-over-entries.md)。

这是本项目设计决策，不是声称存在一个原样满足所有要求的现成 .NET 产品。

## 2. 调研与方案比较

| 方案 | 已核实的能力 | 对本需求的适配判断 |
|---|---|---|
| frp TCP 代理 | 在服务端监听远端端口，将连接透明转发至客户端目标；提供多种隧道能力 | 可作为原理与对照实验参考。其官方 TCP 示例由客户端声明代理；直接采用仍需对本项目配置下发和 C# 技术要求作适配 |
| OpenSSH 反向转发 | `ssh -R` 可在远端监听并转发回客户端侧目标 | 可快速验证网络路径；还需自行补集中配置、Windows 服务管理和业务仪表盘，不作为本项目主体实现 |
| 自研 .NET 独立连接隧道 | Socket、SslStream 和后台服务提供所需基础组件 | 与配置、身份、部署及仪表盘要求一致；需承担协议、异常和压测验证工作，推荐首期采用 |
| 自研单连接多路复用 | 将多业务流编码进一条 TCP 隧道 | 可减少连接和握手，但需要流级窗口、公平调度、复用状态机；共享 TCP 丢包会影响多流，首期不采用 |

依据：[frp TCP 文档](https://gofrp.org/en/docs/features/tcp-udp/)、[frp 功能概览](https://gofrp.org/en/docs/overview/)、[OpenSSH 官方手册](https://man.openbsd.org/ssh#R)。适配判断为本次设计分析，不代表这些产品无法通过扩展达到要求。

### 2.1 运行时选择

截至调研日，微软支持表列出 .NET 10 为 LTS，支持结束日期为 2028-11-14；.NET 8 的支持在 2026-11-10 结束。新项目选择 `net10.0`，发布时使用受支持的最新 10.0 补丁并锁定构建依赖。[微软支持策略](https://dotnet.microsoft.com/en-us/platform/support/policy)

不要将“Windows PC”理解为支持所有历史 Windows。实施时以[官方 .NET 10 OS 支持矩阵](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)核对设备；不满足条件的老系统先升级或单独立项适配。

## 3. 网络架构

```mermaid
flowchart LR
    App[云端内网业务服务] -->|TCP/UDP/HTTPS 代理端口| Proxy[服务端代理监听]
    Browser[内网浏览器] -->|HTTP 18080| Web[AdminWeb 仪表盘]
    Agent[各地 Windows/Linux/macOS Agent] -->|控制 TLS 7443| Control[控制入口]
    Agent -->|独立数据 TCP 7444| Data[数据入口]
    Agent -.->|可选 UDP STUN| Stun[STUN 应答]
    Agent <-.->|可选 P2P QUIC / ICE-TCP| PeerAgent[对端 Agent]
    Control --> State[内存快照与 SQLite]
    Proxy <-->|关联业务连接| Data
    Agent -->|TCP/UDP/HTTP| SQL[内网业务目标]
    Web --> State
    Data --> State
```

图中连接箭头表示拨号方向，数据传输均可双向。

| 端点示例 | 绑定地址 | 用途 | 可达范围 |
|---|---|---|---|
| TCP 7443 | `0.0.0.0` | 控制连接，默认 TLS | 仅 Agent 可达 |
| TCP 7444 | `0.0.0.0` | 独立数据连接（普通代理明文、互访帧中继、受控更新下载） | 仅 Agent 可达，须用受信隔离链路或内层/网络层加密保护 |
| UDP（可选，如 13478） | `0.0.0.0` / `peerDirect.stunListenAddress` | RFC 8489 STUN Binding 应答（仅 `stunListenPort > 0` 时监听） | Agent 可达 |
| TCP 21433、21434… | `0.0.0.0` 或 VPC IP | 业务 TCP / UDP / HTTPS 监听 | 仅 VPC/局域网，安全组控制 |
| TCP 18080 | `127.0.0.1` | 服务端仪表盘和只读/管理 API，明文 HTTP | 仅本机 loopback；远程访问走同机 Agent 的授权互访 |
| TCP 18082（可选） | `127.0.0.1` | AI 自动化 HTTPS 管理面（默认关闭） | 仅本机 loopback；远程经内层 TLS 互访通道到达 |
| TCP 18081 | `127.0.0.1` | Agent 本机监控页与 v2 读写 API，明文 HTTP | 仅 Agent 本机 loopback |

公网 IP 若为云平台 NAT 映射地址，不要求它出现在服务器网卡上。接入端口绑定本机地址，由云平台映射。管理端新增普通通道默认以 `0.0.0.0` 监听全部 IPv4 网卡，避免误用 `127.0.0.1` 导致其他主机无法连接；需要仅监听 VPC 网卡时可显式填具体内网 IPv4 地址。新增表单从受保护的 `GET /api/v1/admin/next-channel-port` 获取建议端口：从 19000 递增，跳过控制、数据、仪表盘端口以及所有已配置的普通通道端口（包括禁用通道），并在服务端尝试独占绑定 `0.0.0.0:端口`。仅授权客户端的通道没有云端业务监听，不占用建议端口。接口只给出瞬时建议、不预留；管理员可修改，保存时仍按现有配置冲突及 OS 绑定流程复验。`0.0.0.0` 只是绑定地址，不是调用方连接地址；业务端口仍须由云安全组或防火墙限制在受信任网络，应用层安全组仅作为普通通道的补充来源限制。目标主机名可由 Agent 解析，但必须在连接总超时内完成。

管理端口保持明文 HTTP，不为它增加证书或强制 HTTPS。示例和 Docker 入门配置把 `dashboard.listenAddress` 设为 `127.0.0.1`。Compose 的 host 网络使该 loopback 与 Docker 主机相同，主机上的浏览器和同机 Agent 仍可访问 `127.0.0.1:18080`。远程管理员应在 Server 本机运行 Agent，并用授权互访的端到端加密通道打开管理页。绑定到非 loopback 地址时，启动写一条 `SECURITY:` 错误日志，同时输出到标准错误。会话 Cookie 为 `HttpOnly`、`SameSite=Strict`；仅当本次请求已经是 HTTPS 时才加 `Secure`，以免浏览器拒绝保存在 `http://127.0.0.1` 上的会话。登录口令超过 1024 字节时直接拒绝且不做 PBKDF2。连续失败按（直连来源地址, 用户名）计数，同一对达到 5 次后暂时锁定；同一地址跨用户名的失败另有 20 次的宽松总量，避免一个用户耗尽共享出口上其他人的额度，也避免只靠轮换用户名绕过。锁定键使用连接的 `RemoteIpAddress`，不读取转发头。未过期失败记录占满 1 万个地址时不淘汰这些记录，新地址收到 503 和 `Retry-After`。新的管理员会话只在登录审计写入成功后替换进程内已有会话；审计存储失败时登录失败，原会话保持有效。管理响应带 `Content-Security-Policy`（含 `frame-ancestors 'none'`）、`X-Content-Type-Options: nosniff` 和 `X-Frame-Options: DENY`。

控制和数据连接访问不同服务端端口。控制入口运行可选 TLS 上的自定义协议；数据入口先完成短时绑定帧握手，再转为普通代理原始字节流、互访加密/明文帧中继，或受控更新包字节流。普通代理的目标就绪和开始转发信号始终在控制连接上交换。两者均不能放在仅支持 HTTP 的七层代理后面；如需负载入口须使用四层 TCP 透传，首期直接访问 VM。

## 4. 工程结构与职责

```text
RelayLink.slnx
  src/RelayLink.Protocol/              帧编解码（v3–v5）、DTO、错误码、SemVer、平台探测与更新命令辅助
  src/RelayLink.Transport/             TLS、帧读写、UDP 封装、双向转发与 P2P 直连传输原语
  src/RelayLink.Logging/               Serilog 文件日志、级别分流与保留策略
  src/RelayLink.AdminWeb/              React/TypeScript/Vite 服务端管理端源码
  src/RelayLink.AgentWeb/              React/TypeScript/Vite Agent 本机页面源码
  src/RelayLink.Server/                ASP.NET Core Host、控制/数据/STUN 监听、仪表盘、SQLite、更新缓存与自动化面
  src/RelayLink.Agent/                 Generic Host、Windows Service/systemd/launchd、多服务端上下文、YARP HTTP 与 P2P 协同
  src/RelayLink.Agent.ConfigMigrator/  Agent 启动前配置转换器
  src/RelayLink.AutomationClient/      CLI 共用的自动化 HTTP/ECDSA 证明客户端
  src/RelayLink.Cli/                   AI 自动化命令行工具（relaylink）
  src/RelayLink.Sdk/                   C#/.NET 多目标（netstandard2.0/net8.0/net10.0）数据面 SDK
  sdk/                                 Python、TypeScript、Go、Java、Rust 数据面 SDK
  contract/                            OpenAPI、错误码/退出码与跨语言一致性契约
  skills/relaylink-admin/              随 CLI 提供的运维 agent skill
  tests/RelayLink.UnitTests/           状态机、配置、直连策略、令牌、更新、帧边界与 SDK 测试
  tests/RelayLink.IntegrationTests/    真实 TCP/TLS、P2P 直连、HTTP、CLI、故障及 SQL 集成测试
```

| 服务端组件 | 职责 |
|---|---|
| `ConfigurationLoader` | 读取全部配置，验证、建立不可变快照和索引 |
| `TunnelAcceptorService` | 接收控制 TCP、可选 TLS 握手、注册认证、版本/直连能力协商和预认证连接限制 |
| `DataAcceptorService` | 独立数据监听、一次性令牌绑定（普通代理 / 互访中继 / 更新下载）与预绑定连接限制 |
| `AuthenticationService` | 校验客户端 ID、启用状态、密钥及固定端到端指纹 |
| `SessionRegistry` | 每 ID 单会话、心跳、会话代次及清理 |
| `ProxyListenerService` | 每个启用通道的 TCP/UDP 监听器和业务接入门控（含应用层安全组） |
| `PendingConnectionRegistry` | 等待关联的业务连接、令牌、期限和容量租约 |
| `PeerRelayRegistry` / `PeerDirectSession` | 授权互访中继配对与 P2P 直连状态机、首租/续租、撤销与同模式回退 |
| `DirectLeaseStore` | SQLite `direct_lease_occupancy` 持久化与 Server 重启后保守租约结清恢复 |
| `StunServerService` | 可选轻量 RFC 8489 STUN Binding 应答与每来源 IP 限速 |
| `MetricsRegistry` / `TrafficHistoryService` / `AuditService` | 客户端/通道聚合、SQLite 分钟流量历史与起始审计门控 |
| `UpdateCheckService` / `UpdateCacheStore` / `UpdateDownloadRegistry` | GitHub Release ETag 检查、`SHA256SUMS` 缓存验证、Single-Flight 与 `:7444` 租约限速分发 |
| `Automation/*` / `AutomationEndpoints` | 回环 HTTPS 自动化面、一次性配对、ECDSA 设备令牌与风险分级操作 |
| `AdminWeb` / Minimal API | 静态管理页、只读/管理 API、实时连接断开与健康检查 |

Agent 由 `AgentProcessRuntime`（按 `profileId` 维护独立上下文）、`ControlSessionWorker`、`SessionConfiguration`、`PeerSessionCoordinator`、`PeerDirectAgentAttempt`、`HttpProxyRuntime`、`AgentPortAllocator`、`AgentUpdateCoordinator` 与 `AgentLocalDashboard`（托管 `RelayLink.AgentWeb`）组成。控制消息读取循环不能等待目标拨号或更新资产拉取完成；`Open`、直连探测与下载请求均交给受限异步任务执行，避免阻塞心跳。

Agent 使用 Generic Host；Windows 通过 `Microsoft.Extensions.Hosting.WindowsServices` 托管，Linux 通过 `Microsoft.Extensions.Hosting.Systemd` 托管，macOS 由 launchd 启动同一前台程序并通过 SIGTERM 停止，同一程序也支持控制台调试。[微软 Windows Service 文档](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service)

## 5. 配置模型

### 5.1 服务端基础配置：server.json

完整脱敏示例见 [服务端配置示例](../../config/examples/server.example.json)，核心结构如下：

```json
{
  "schemaVersion": 1,
  "tunnel": {
    "listenAddress": "0.0.0.0",
    "agentServerHost": "tunnel.example.com",
    "trustedCaPemPath": "/etc/relaylink/tls/root-ca.pem",
    "port": 7443,
    "dataPort": 7444,
    "tlsEnabled": true,
    "certificatePemPath": "/etc/relaylink/tls/fullchain.pem",
    "privateKeyPemPath": "/etc/relaylink/tls/privkey.pem",
    "handshakeTimeoutSeconds": 10,
    "heartbeatIntervalSeconds": 15,
    "heartbeatTimeoutSeconds": 45
  },
  "dashboard": {
    "listenAddress": "127.0.0.1",
    "port": 18080,
    "refreshSeconds": 5,
    "admin": {
      "username": "admin",
      "passwordHash": "PBKDF2-SHA256$210000$<saltBase64>$<hashBase64>",
      "sessionLifetimeMinutes": 60
    }
  },
  "clientsDirectory": "/etc/relaylink/clients",
  "limits": {
    "maxConnections": 2000,
    "maxPendingConnections": 200,
    "maxUnauthenticatedConnections": 100,
    "maxChannelsPerClient": 100,
    "openTimeoutSeconds": 20,
    "blockedWriteTimeoutSeconds": 120,
    "halfCloseDrainTimeoutSeconds": 300,
    "tcpIdleTimeoutSeconds": 900
  }
}
```

`server.json` 另支持可选顶层配置段：`securityGroups`（应用层来源 IP/CIDR 安全组）、`history`（SQLite 分钟流量历史）、`audit`（SQLite 审计库与保留天数）、`update`（公开仓库检查、`channel` 与 `agentTargetPolicy`）、`peerDirect`（P2P 开关、可选 `stunListenAddress`/`stunListenPort`、探测预算、`allowedCidrs` 与租期），以及 `automation`（回环 HTTPS 自动化面，默认 `enabled: false`）。

### 5.2 每客户端文件：clients/shanghai-01.json

```json
{
  "schemaVersion": 1,
  "clientId": "shanghai-01",
  "displayName": "上海节点 01",
  "tags": ["生产", "上海"],
  "enabled": true,
  "secret": "REPLACE_WITH_UNIQUE_32_RANDOM_BYTES_BASE64",
  "maxConnections": 100,
  "maxPendingConnections": 20,
  "channels": [
    {
      "channelId": "erp-sql",
      "displayName": "ERP SQL Server",
      "tags": ["数据库", "ERP"],
      "enabled": true,
      "listenAddress": "0.0.0.0",
      "listenPort": 21433,
      "targetHost": "192.168.10.20",
      "targetPort": 1433,
      "maxConnections": 50,
      "targetConnectTimeoutSeconds": 5
    }
  ]
}
```

密钥字段满足“每客户端一个密钥、服务端配置维护”。示例占位值不可用于运行：检查命令拒绝占位值及解码后不足 32 字节的密钥，并拒绝不同客户端复用同一密钥。使用密码学随机数生成至少 32 字节后 Base64 编码；不是人工口令。客户端与服务端仅比较解码后的固定长度字节，使用 `CryptographicOperations.FixedTimeEquals`。文件权限限制为服务账户及管理员可读；不把实际配置提交到代码仓库。

客户端和通道的 `tags` 可省略，管理端将手工输入的逗号分隔值规范化为数组；每层最多 32 个不区分大小写的唯一 tag，每个 1～64 字符。tag 仅进入匿名管理查询和页面筛选，不进入 Agent 下发快照、配置摘要、认证、授权或转发判断；仅修改 tag 不撤销连接，也不向 Agent 发送配置更新。

通道可配置 `transportProtocol`（`tcp`/`udp`）、`applicationProtocol`（`raw`/`http`）、`authorizedClientsOnly`、`endToEndEncryptionEnabled` 与 `peerRoutingPolicy`（`relayOnly` 默认，或仅对授权 raw TCP/UDP 启用 `preferDirect`）。服务端 `tunnel.agentServerHost` 是 Agent 实际连接的 DNS 名称或 IP，不是隧道监听地址或管理页地址。管理端创建客户端时从此字段预填 `agentServerHost`，允许按客户端覆盖；若未配置且 `listenAddress` 为具体地址，则以监听地址预填。监听 `0.0.0.0` 或 `::` 时无法自动推断公网地址，必须显式配置或在创建时填写，不能从浏览器地址推断（管理页可能经 SSH 转发）。服务端创建接口在客户端未提交该值时同样使用上述默认值。TLS 启用时，所用地址必须匹配服务端证书 SAN。服务端 `tunnel.trustedCaPemPath` 指向仅含 CA 公钥证书的 PEM 文件，管理端不要求填写 Agent 本机 CA 路径；下载 Agent 配置时读取该文件并以 `trustedCaPemBase64` 内嵌。服务端不允许将私钥放入此字段。完整脱敏示例以 [客户端配置示例](../../config/examples/client.example.json) 为准。下载接口输出只含该服务端一个 `servers[]` 项的新格式，见[多服务端技术设计](multi-server-agent.md)。

### 5.3 Agent 本地配置：agent.json

Agent 主程序仅接受包含 `servers[]` 的新格式；配置示例见[Agent 配置示例](../../config/examples/agent.example.json)。顶层包含 `dashboardPort`（默认 `18081`）、`outboundPortRangeStart`（`20000`）、`outboundPortRangeEnd`（`59999`）、全局 `maxConnections`（`2000`），以及可选的 `update` 与 `peerDirect`。每个 `profileId` 独立持有连接、控制 TLS 信任、端到端身份（`state/<profileId>/identity.pfx`）、端口状态（`ports.json`）及业务诊断（`relaylink-diagnostics.jsonl`）。旧单服务端格式由独立转换器 `RelayLink.Agent.ConfigMigrator` 在启动前迁移；Agent 本机页面已实现基于短期 `HttpOnly` 会话 Cookie 与 CSRF 令牌的分组增删改及独立启停切换（[ADR-0022](../adr/0022-import-only-agent-profile-changes.md)、[ADR-0023](../adr/0023-persistent-agent-profile-disable.md)、[ADR-0034](../adr/0034-agent-local-write-session.md)）。完整字段与迁移设计见[多服务端技术设计](multi-server-agent.md)及 [ADR-0018](../adr/0018-agent-multi-server-isolation.md)。

每个 `servers[]` 项的 `serverHost` 同时用于控制与数据连接，控制 TLS 还用它校验服务端名称。`serverPort` 指控制入口，`dataPort` 指独立数据入口；旧配置缺少 `dataPort` 时由转换器补为 `serverPort + 1`。若直接使用 IP，控制证书必须含匹配 IP SAN。TLS 信任材料使用本项的 `trustedCaPemBase64`，即 CA 证书 PEM 文本的 UTF-8 字节经 Base64 编码；不读取操作系统根证书库，仍校验证书链、CA 属性和名称。旧配置的 `trustedCaPemPath` 只由转换器读取，新格式不接受该字段。私有 CA 未提供 CRL/OCSP 时无法进行在线吊销检查。本地配置没有 `channels`、目标或代理端口字段，出现这些字段会报错。

### 5.4 下发快照

只下发该客户端的 ID、展示名、限制、通道信息、`OutboundMappings` 以及 `configVersion`；`RegisterAccepted` 同时携带服务端能力与可选的 `peerDirectPolicy` 快照。显式 DTO 白名单序列化；绝不将原始配置对象直接作为响应。密钥、证书路径、其他客户端配置均不下发。

`configVersion` 是固定字段顺序、按 `channelId` 排序后 UTF-8 JSON 的 SHA-256 十六进制摘要；不包含注册密钥、证书私钥或机器路径；授权通道/映射访问密钥及 `peerRoutingPolicy` 是受 TLS 保护的快照字段并参与摘要，不在日志中输出。双方使用共享序列化规则校验摘要。支持的通道（包括禁用通道）可以在快照中出现；v3 快照排除 UDP 通道、映射及 HTTP/直连字段；v4 排除 HTTP 通道、映射及新增字段；v5 保留完整能力。Agent 只接受已启用通道的 `Open` 请求。配置更新按下发顺序维护最多 32 项待确认版本，逐项处理 `ConfigAck`，不因下一次更新覆盖前一次待确认值；乱序、重复或未下发版本的确认仍拒绝。队列满时拒绝继续下发并保留控制会话。帧写入已经开始后若失败，则关闭控制会话，因为字节流可能已经错位。两种情况下已落盘的配置都不回滚，管理 API 返回已保存但未下发。Agent 重连后取得最新完整快照，避免无界积压。

### 5.5 加载与生效

1. 启动显式读取 `server.json` 及目录中全部 `*.json`，禁止自动 reload。
2. 严格解析：拒绝重复 JSON 属性、未知字段、无效 schema、重复 ID、无效限额；客户端和通道 ID 匹配 `[a-z0-9][a-z0-9_-]{0,63}`，`channelId` 在客户端内唯一。端到端访问入口 ID 由两个最长 64 字符的目标 ID 和连接符组成，最多 129 字符；旧入口 ID 仍可加载。
3. 文件名须等于 `clientId.json`；认证只查询已加载字典，不拼接客户端输入读取路径。
4. 校验启用端点全局唯一，排除与接入/仪表盘的绑定冲突；校验完整快照不超过 256 KiB。
5. 创建所有启用通道监听器。任一绑定失败，撤销已创建监听器并使启动失败；静态检查不能保证 OS 端口实际可绑定。
6. 所有必要监听成功后，服务进入 ready；客户端是否在线不影响进程 ready。
7. 通道监听器在 Agent 离线时继续占用端口，但 accept 后立即关闭业务连接，并记录离线拒绝。

`--check-config` 只做解析与静态校验，不监听网络也不创建运行日志或更新缓存目录；正常启动才检查实际端口占用。主配置、客户端文件或客户端目录无法读取时（含 `UnauthorizedAccessException` 与 `SecurityException`）同样转为配置错误，进程以退出码 2 和可读原因结束。仪表盘保存先校验完整配置，再原子写入客户端 JSON，成功后才切换监听和运行时快照。监听绑定失败时恢复旧监听，并把磁盘上的客户端 JSON 写回保存前的内容，不撤销旧连接。按客户端及通道/访问映射比较更新前后的记录，仅真实变化时撤销受影响的待建立与已建立连接（包括活跃 P2P 直连），然后向在线 Agent 下发快照。下发队列满或会话在写入前已经关闭时，磁盘和监听保持新配置，接口仍返回成功，并带 `pushedToAgent=false` 与 `pushFailureReason`，控制会话保持可用。帧头或载荷已经开始写出后若超时或 I/O 失败，帧流可能错位，这时关闭控制会话，已落盘配置仍不回滚。只修改客户端连接上限时同样下发快照，服务端立刻按新的上限接受或拒绝新的普通代理；已经占用的名额保留到连接结束，不会超过新上限继续放行。相同内容保存仍沿用持久化和下发流程，但不撤销连接；其他通道连接不受影响。若旧、新监听地址在同一端口重叠（例如 `127.0.0.1` 改为 `0.0.0.0`），须先短暂停止旧监听再绑定新监听。该切换可能短暂影响新连接的接入。详情见 [ADR-0009](../adr/0009-revoke-connections-on-channel-change.md)。直接改文件、密钥或基础服务端配置仍须在维护窗口重启。

`limits.tcpIdleTimeoutSeconds` 默认 900。普通 TCP 代理和授权互访在双向都没有新数据达到该秒数后取消连接并释放名额；`0` 关闭这项应用层空闲超时。已建立的 TCP 套接字同时打开 keepalive。半关闭排空仍使用 `halfCloseDrainTimeoutSeconds`，并在注册接受消息中带给 Agent，Agent 的普通代理和互访复制使用同一排空时间。未写 `tcpIdleTimeoutSeconds` 的旧文件按 900 秒生效；要保持升级前不因空闲断开的行为，显式设为 `0`。这两项属于服务端基础配置，修改后需重启进程，Agent 在下次注册时取得排空和空闲秒数。管理页总览展示当前 TCP 空闲秒数。

删除客户端时先确认没有其他客户端的端到端访问入口引用它，再停止监听、删除该客户端配置文件、切换运行时快照，并撤销该客户端作为访问方或目标方的连接及控制会话。仍有引用时返回明确错误，管理员须先删除相应入口；流量历史和审计记录作为历史证据保留。

客户端禁用是独立于单条通道变更的安全操作：被其他客户端端到端入口引用不妨碍保存，因为入口元数据及授权材料保持不变；运行时目标是否启用仍在每次建立连接时检查。配置原子写入并切换后，停止该客户端的云端监听，撤销其普通连接与以其为访问方或目标方的端到端连接（含直连），关闭控制会话；新认证、业务接入及入口请求均拒绝。重新启用只恢复原配置，不复活旧连接。

管理端创建端到端访问入口时只提交目标客户端 ID 与目标通道 ID；服务端生成 `<目标客户端 ID>-<目标通道 ID>` 作为入口 ID，默认启用，重复 ID 返回错误。入口无 PUT 修改路由；管理端只提供创建和删除。删除后重建会触发旧连接撤销和新配置下发，旧配置中的自定义入口 ID 保持可读、可删。

应用层安全组保存在 `server.json` 的 `securityGroups` 数组（ID、名称、非空 `entries`）；普通通道可设置 `securityGroupId`，缺省或 `null` 表示任意来源。条目仅为 IPv4/IPv6 单地址或 CIDR，按服务端 TCP/UDP socket 的 `RemoteEndPoint` 判断，不信任 HTTP 转发头；IPv4-mapped IPv6 来源归一化为 IPv4。解析失败、组不存在或地址族不匹配均拒绝，不把错误策略解释为全开放。安全组写操作与客户端/通道配置写操作共用序列化锁，先验证引用及格式，再原子替换 `server.json` 和运行时快照；更新组规则时撤销不再匹配的存量连接。被任一通道引用时拒绝删除安全组；端到端专用通道不得绑定安全组。该功能不改变 Agent 快照和内层端到端转发。架构取舍见 [ADR-0012](../adr/0012-application-security-groups.md)。

## 6. TLS 与认证

控制端口接受 TCP 后在启用 TLS 时先完成 TLS，再解析注册协议。服务端加载带私钥的证书和完整链，Agent 验证信任链、有效期、服务端名称，禁止无条件通过证书校验。数据端口当前不使用外层 TLS；普通代理内容及绑定元数据在该链路上不保密。互访业务默认由两端 Agent 的内层 TLS（或 QUIC TLS 1.3）保护；raw TCP/UDP 通道显式关闭 `endToEndEncryptionEnabled` 后，访问证明与直连绑定挑战仍保留，但业务内容在该链路上同样不保密。

采用 OS 的 TLS 协议/密码套件策略，部署基线要求至少 TLS 1.2，支持时使用 TLS 1.3；不为旧设备开启过期协议。服务端复用 `SslStreamCertificateContext`，避免每连接重复构建证书上下文。[SslStream 最佳实践](https://learn.microsoft.com/en-us/dotnet/core/extensions/sslstream-best-practices)

首期使用 TLS 内的 `clientId + secret` 认证，不引入额外自定义挑战签名或 mTLS。密钥不直接用于每条业务隧道；后者使用绑定会话的一次性随机令牌。

预认证 TLS 并发上限和握手期限属于资源保护，不是网络 ACL。身份错误对外统一返回 `AUTH_FAILED`，服务端日志按内部原因区分，且不记录提交的密钥。

## 7. 协议帧格式（当前版本 5）

### 7.1 通用帧格式

控制连接中的所有消息及数据连接的短时绑定握手采用相同帧头，不依赖 TCP 分包边界。普通代理在控制连接收到 `Start` 后转为原始 TCP 字节流，更新下载在收到 `UpdateDownloadAccepted` 后输出指定字节流，均不再解析数据连接上的帧。

| 偏移 | 长度 | 字段 |
|---|---|---|
| 0 | 4 字节 | ASCII magic：`NTP1` |
| 4 | 1 字节 | `version`，支持 `3` / `4` / `5`；首帧锁定版本，v3 保留 TCP，v4 增加 UDP，v5 增加 HTTP、新中继握手、辅助更新与 P2P 直连；未知版本或连接内切换被拒绝 |
| 5 | 1 字节 | `type` |
| 6 | 2 字节 | `flags`，当前版本必须为 `0`，大端 |
| 8 | 4 字节 | `payloadLength`，无符号大端，不含头 |
| 12 | N 字节 | `payload` |

约束：控制 JSON 最多 256 KiB，首帧最多 8 KiB，DATA 载荷 1～32 KiB，FIN 载荷为 0，RESET JSON 最多 1 KiB。读完头先验证长度再申请缓冲。保留类型、非法 flags、无效状态下的帧、截断帧均视为协议错误。连接关闭前不足一帧不能当作正常 FIN。

### 7.2 消息与必要字段

| type | 名称 | 方向与关键字段 |
|---|---|---|
| 1 | `Register` | Agent→Server；`clientId`、`secret`、`agentVersion`、`e2eCertificateSha256`、`relayControlReady`、`mappingEncryptionStatus`、`updateCapability`、`platform`、`peerDirectQuicReady`、`peerDirectPlainTcpReady` |
| 2 | `RegisterAccepted` | Server→Agent；`sessionId`、`configVersion`、`config`、`heartbeatIntervalSeconds`、`heartbeatTimeoutSeconds`、`halfCloseDrainTimeoutSeconds`、`tcpIdleTimeoutSeconds`、`relayControlReady`、`updateCapability`、`serverVersion`、`updateServiceState`、`peerDirectQuicReady`、`peerDirectPlainTcpReady`、`peerDirectPolicy` |
| 3 | `ConfigAck` | Agent→Server；`sessionId`、`configVersion` |
| 4 | `Ready` | Server→Agent；`sessionId` |
| 5 | `Ping` | Server→Agent；`sequence` |
| 6 | `Pong` | Agent→Server；相同 `sequence` |
| 7 | `Open` | Server→Agent；`sessionId`、`connectionId`、`channelId`、`configVersion`、`token`、`remainingOpenTimeoutMs`；v5 HTTP 增加 `httpIngress` |
| 8 | `OpenFailed` | Agent→Server；`sessionId`、`connectionId`、`errorCode` |
| 9 | `CancelOpen` | Server→Agent；`sessionId`、`connectionId`、`reason` |
| 10 | `BindData` | Agent→Server（`:7444` 首帧）；`sessionId`、`connectionId`、`channelId`、`token` |
| 11 | `BindAccepted` | Server→Agent；`connectionId` |
| 12 | `TargetReady` | Agent→Server（控制连接）；`connectionId`、`targetConnectDurationMs` |
| 13 | `Start` | Server→Agent（控制连接）；`connectionId` |
| 14 | `Error` | 任一端→对端；`code`、可选的控制拒绝原因 `reason`（1–10），不含异常堆栈或秘密 |
| 15 | `ConfigUpdate` | Server→Agent；`sessionId`、`configVersion`、`config`；Agent 验证哈希后以 `ConfigAck` 确认 |
| 16 | `PeerOpenRequest` | 访问方 Agent→Server；`requestId`、`mappingId`（不含明文访问密钥或载荷） |
| 17 | `PeerOpenGranted` | Server→访问方 Agent；`requestId`、`connectionId`、`sessionId`、`token`、`endToEndEncryptionEnabled`、`transportProtocol`、`httpIngress`、`setupTimeoutMilliseconds`、`relayBinding` |
| 18 | `PeerOpen` | Server→目标 Agent；`connectionId`、`sessionId`、`callerClientId`、`channelId`、`token`、`endToEndEncryptionEnabled`、`transportProtocol`、`httpIngress`、`setupTimeoutMilliseconds`、`relayBinding` |
| 19 | `PeerBindData` | 两端 Agent→Server（`:7444` 首帧）；`connectionId`、`sessionId`、`token`、`role` |
| 20 | `PeerBindAccepted` | Server→两端 Agent；`connectionId` |
| 21 | `PeerOpenRejected` | Server→访问方 Agent；`requestId`、`errorCode` |
| 22 | `PeerMappingStatus` | 访问方 Agent→Server；`sessionId`、`configVersion`、`addresses`（`mappingId`、`localAddress`、`localPort`） |
| 23 | `HttpStatus` | v5 Agent→Server（控制连接）；`sessionId`、`configVersion`、`channels`（`channelId`、`policyHash`、`state`）；不能代替 `ConfigAck` |
| 24 | `HttpIngressReady` | v5 Agent→Server（控制连接）；`connectionId`；HTTP 宿主就绪，不代表上游连通，之后仍需 `Start` |
| 25 | `PeerRelayAuthenticated` | v5 双端→Server（TLS 控制连接）；`binding`、`handshakeId` |
| 26 | `PeerRelayPrepare` | v5 Server→目标 Agent（TLS 控制连接）；`binding`、`handshakeId`、一次性 `preparationId` |
| 27 | `PeerRelayTargetReady` | v5 目标→Server→访问方（TLS 控制连接）；`binding`、`handshakeId`、`preparationId` |
| 28 | `PeerRelayAborted` | v5 参与端↔Server（TLS 控制连接）；终止或取消本次中继尝试 |
| 29 | `UpdateStatusPush` | v5 Server→Agent；仓库、Server 版本、目标策略、检查状态、推荐版本、`AssetName`/`FileSize`/`Sha256` 等对齐状态 |
| 30 | `UpdateCheckRequest` | v5 Agent→Server；`requestId` |
| 31 | `UpdateCheckResponse` | v5 Server→Agent；`requestId`、`status` |
| 32 | `Data` | 互访数据中继；按通道模式承载内层 TLS 记录或明文业务块（1–32 KiB） |
| 33 | `Fin` | 互访数据中继；该发送方向结束（0 字节） |
| 34 | `Reset` | 互访数据中继；异常终止 |
| 35 | `UpdateDownloadRequest` | v5 Agent→Server；`requestId`、`targetVersion`、`assetName`、`expectedSha256` |
| 36 | `UpdateDownloadPreparing` | v5 Server→Agent；`requestId`（异步拉取或命中缓存期间先回送，不阻塞控制循环） |
| 37 | `UpdateDownloadGranted` | v5 Server→Agent；`requestId`、`downloadToken`、`version`、`assetName`、`fileSize`、`sha256`、`expiresAtUtc` |
| 38 | `UpdateDownloadRejected` | v5 Server→Agent；`requestId`、`errorCode`、`message`、`retryable` |
| 39 | `BindUpdateDownload` | v5 Agent→Server（`:7444` 首帧）；`sessionId`、`requestId`、`downloadToken` |
| 40 | `UpdateDownloadAccepted` | v5 Server→Agent（`:7444`）；`requestId`、`fileSize`，随后按共享令牌桶限速发送资产字节流 |
| 41 | `UpdateDownloadCancel` | v5 Agent→Server；`requestId` |
| 42 | `PeerDirectStart` | v5 Server→双端（TLS 控制连接）；`binding`、`attemptSeq`、`directMode`、`serverChallenge`、`probeTimeoutMs`、租期参数、短期绑定密钥或固定指纹 |
| 43 | `PeerDirectCandidates` | v5 双端↔Server（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`candidates` |
| 44 | `PeerDirectReady` | v5 双端→Server（TLS 控制连接）；`binding`、`attemptSeq`、`handshakeId`、`directPath` |
| 45 | `PeerDirectLeaseGrant` | v5 Server→双端（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`leaseId`、`leaseDurationMs`、`serverNonce`、`isRenewal` |
| 46 | `PeerDirectPrepare` | v5 Server→目标（TLS 控制连接）；`binding`、`attemptSeq`、`handshakeId`、`preparationId` |
| 47 | `PeerDirectTargetReady` | v5 目标→Server→访问方（TLS 控制连接）；`binding`、`attemptSeq`、`handshakeId`、`preparationId` |
| 48 | `PeerDirectCancel` | v5 双端↔Server（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`reasonCode`、`authFailed` |
| 49 | `PeerDirectCancelAck` | v5 双端→Server（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`targetDialed` |
| 50 | `PeerDirectLeaseRenew` | v5 双端→Server（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`leaseId`、`bytesToTarget`、`bytesToCaller`、`reportSeq` |
| 51 | `PeerDirectRevoke` | v5 Server→双端（TLS 控制连接）；`connectionId`、`attemptId`、`reasonCode` |
| 52 | `PeerDirectClosed` | v5 双端→Server（TLS 控制连接）；`connectionId`、`attemptId`、`attemptSeq`、`reasonCode`、`bytesToTarget`、`bytesToCaller`、`reportSeq` |

除 `Data` / `Fin` 外使用 UTF-8 JSON。`sessionId`、`connectionId`、`attemptId`、`requestId`、`leaseId`、`preparationId` 使用随机 UUID，`clientId`、`channelId` 与 `mappingId` 使用配置中的稳定标识；绑定和更新下载令牌使用密码学随机数编码。所有注册、确认、绑定、租约、准备和启动消息单次出现，重复消息不得重复建立连接或重复计数。控制入口仅允许 `Register` 及后续控制消息；数据入口（`:7444`）仅允许 `BindData`（10）、`PeerBindData`（19）或 `BindUpdateDownload`（39）首帧。普通数据连接只在绑定时使用帧；`BindAccepted` 后静待控制连接上的 `Start`，其后任何字节都视为原始业务数据。

控制拒绝在 `Error` 帧的既有 `code` 之外增加可选数值 `reason`，协议兼容 v3；既有错误码不重编号。固定原因表、Agent 安全回退、两端日志及不能返回错误帧的边界以[日志与诊断技术设计](logging-and-diagnostics.md#4-控制拒绝协议与诊断)为准。

### 7.3 控制会话流程

```mermaid
sequenceDiagram
    participant A as Agent
    participant S as Server
    A->>S: TCP 到 7443，TLS 证书验证
    A->>S: Register(clientId, secret, agentVersion, capability flags)
    S->>S: 认证及原子占用 clientId
    S->>A: RegisterAccepted(sessionId, 配置快照, 能力与直连策略)
    A->>A: 校验版本、配置及摘要，保存内存
    A->>S: ConfigAck
    S->>A: Ready
    loop 心跳
      S->>A: Ping(sequence)
      A->>S: Pong(sequence)
    end
```

服务端先按顺序写出 `Ready`，再允许该会话接收 `Open` 或异步推送 `UpdateStatusPush`；Agent 收到 `Ready` 才进入 `Online`。注册到 Ack 最长 10 秒，超时释放占用。并发注册由按 ID 的原子操作决定唯一赢家。旧会话清理必须比较 `sessionId`，只能删除自身，不能删除已重连的新会话。

RTT 用服务端单调时钟计算，不依赖两地时钟同步；只有匹配已发 `sequence` 的 `Pong` 更新心跳。Agent 同样在 45 秒没有服务端 `Ping` 时退出会话。其他消息不无限延长心跳寿命。

### 7.4 一条业务连接的建立

```mermaid
sequenceDiagram
    participant B as 内网访问方
    participant S as Server
    participant A as Agent
    participant D as SQL Server
    B->>S: TCP connect 到代理端口
    S->>S: 预留容量，创建 Pending 与令牌
    S->>A: Open（控制连接）
    A->>S: 新 TCP 到独立数据端口 7444
    A->>S: BindData（数据连接）
    S->>S: 原子消费一次性令牌
    S->>A: BindAccepted
    A->>D: TCP connect 到快照内目标
    A->>S: TargetReady（控制连接）
    S->>S: 确认未超时、会话仍有效
    S->>A: Start（控制连接）
    B<<->>D: 通过两端原始 TCP 复制搬运业务字节
```

访问方的 TCP 握手可能在隧道就绪前已经成功；不等于 SQL 连接成功。服务端就绪前不循环读取业务数据，只使用 OS 有界接收缓冲；客户端可能已写入的 SQL prelogin 字节会在 `Start` 后转发。

`Open` 仅含 `channelId`，不接受动态目标地址。Agent 从已确认快照解析目标，检查 `sessionId`、`configVersion` 和通道启用状态，禁止将接入端变成任意目标代理。

期限从服务端 accept 开始计 20 秒，是绑定、目标拨号、`Start` 的总预算，不是各步累加。Agent 按收到的剩余预算计算自己的截止时间；服务端期限始终权威。目标拨号还受 5 秒子期限约束，DNS 与所有 IP 尝试共享该期限。授权互访中继与 P2P 直连/回退的状态机见 [DES-002](agent-to-agent.md) 与 [DES-011](peer-direct-and-relay.md)。

### 7.5 数据令牌与竞争处理

Pending 项绑定 `{sessionId, connectionId, channelId, tokenHash, deadline, state, businessSocket, capacityLease}`。仅属于当前在线会话且未超时的 Pending 可绑定；通过 CAS 从 `AwaitingBind` 变为 `Bound` 并清除令牌哈希。令牌只能成功消费一次，不在失败后恢复可用。

- Bind 与超时、取消竞争时，只允许一个终态胜出；迟到数据连接立即关闭。
- 超时任务覆盖 `Bound`/等待目标阶段，不能仅在未绑定时生效。
- 目标连接失败：Agent 发送 `OpenFailed` 并关闭数据连接；即使消息丢失，服务端也从 EOF 或总期限清理。
- 接收 `TargetReady` 后，如果业务端已明确异常或会话过期，不发送 `Start`，释放目标连接。
- 访问方等待期间发送 FIN 可能表示合法半关闭，不能仅因零字节可读就当作取消；`Start` 后按 FIN 流程处理。RST/异常和总超时才终止。
- `CancelOpen` 最好努力通知；Agent 的总期限兜底清理。完成、异常、取消均通过一次性终结入口释放配额和 socket。

## 8. 数据平面与半关闭

### 8.1 两个方向

对每条连接，两端均运行两个异步循环：

1. 本地 TCP `ReceiveAsync` → 数据传输 `SendAsync`。
2. 数据传输 `ReceiveAsync` → 本地 TCP `SendAsync`。

普通代理在 `Start` 后只复制字节，不对业务数据加帧或叠加 TLS。每个方向只保留一个有界缓冲，写完已读内容才继续读；发送异常时取消另一个方向并关闭两端 socket。互访复用帧化适配器或 P2P 直连流（加密 QUIC 双向流或明文 ICE-TCP 流），加密模式在内层 TLS 保护下转发，明文模式在访问证明后直接复制，HTTP 模式在证明后交由目标 `PeerApplicationStream` 与 Kestrel/YARP 虚拟宿主处理，详细半关闭规则见[安全互访设计](agent-to-agent.md)与[直连设计](peer-direct-and-relay.md)。

数据绑定握手使用 `ReadExactlyAsync` 读取帧；目标就绪与 `Start` 在控制连接上传递，进入业务阶段后数据连接不再调用帧读取器。`SendAsync` 循环处理部分发送；不能假定一次调用写完。参见 [Socket.Shutdown API](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.shutdown?view=net-10.0)。

### 8.2 半关闭语义

普通代理某方向读到 EOF 后，已读字节先全部发送完成，再对相对端 socket 执行 `Shutdown(Send)`，另一方向继续接收反向尾包。

双方都 EOF 且已读字节全部发送完成后才正常释放连接。异常、RST 或会话取消会终止两个方向；不会恢复原连接或重放业务数据。互访加密模式以内层应用 EOF 标记实现半关闭，不能把普通代理的 socket 半关闭规则直接套用于内层 `SslStream`；单播 UDP 没有半关闭。

半关闭后剩余方向允许继续传输，默认最多等待 300 秒结束。此期限是有意的资源保护限制，可按实际协议提高；正常 SQL 空闲或长查询没有发送 Fin，不受此期限影响。

### 8.3 背压与超时

每个方向最多持有一个约 32 KiB 缓冲，写入完成后才读取下一块。慢目标使读取自然暂停，通过 TCP 窗口反馈背压。每条普通连接在 Server 和 Agent 各使用约 64 KiB 应用缓冲；不含内核 socket 缓冲、对象和运行时内存。

代理入口、Agent 数据隧道和目标 TCP 连接启用 `TCP_NODELAY`，避免小帧交互在多段 TCP 链路上叠加 Nagle 等待；这会增加小包数量，需以交互延迟和吞吐实测评估取舍。控制连接也启用该选项，以降低通道建立消息的往返延迟。

业务正常 Read 默认无限等待，用会话取消和 TCP keepalive 发现断开，不设置短 SQL 空闲超时。单次阻塞写默认 120 秒超时；超时代表连接已经不可按预期推进，直接终止，不能重试可能已部分发送的字节。绑定握手受短期限约束，进入原始流后不存在逐块帧读取期限。

开启 socket TCP keepalive，建议闲置 60 秒后探测、间隔 15 秒、失败次数 3，具体跨平台选项和实测识别时间在集成测试中验证。控制连接活着不证明每条闲置数据 TCP 仍畅通；最坏情况下依赖数据 keepalive 或下一次业务读写发现故障。

## 9. 状态与故障恢复

### 9.1 状态模型

```text
Agent：Disconnected → Connecting → Authenticating → Configuring → Online
        ↑                                                        |
        └──────────────── Backoff ←──────────────────────────────┘

业务连接：Accepted → AwaitingBind → Bound → TargetConnecting
          → Relaying → HalfClosed → Closed
          任一非终态 → Failed/Cancelled（统一释放）
```

客户端展示 `Offline`/`Connecting`/`Online`/`Disabled`。由于服务端无法观测到尚未到达的拨号，服务端 UI 的 `Connecting` 仅表示已认证且正在配置确认的阶段。

通道分别维护 `ConfigEnabled`、`ListenerState`、`SessionAvailable`、`TargetLastResult`；可接入状态由前三项派生，避免把一组不同性质的信息压成一个绿色灯。概览 `channelsAvailable`、仪表盘、通道列表和映射状态使用同一规则：普通通道须启用、不是仅互访，且客户端在线；UDP 还要求该 Agent 协议至少为 v4；HTTP 还要求入口就绪。映射在已上报本机地址之外，UDP 目标还要求访问方和目标方协议都至少为 v4。

### 9.2 控制连接丢失

选择一致且易运维的策略：控制连接 EOF、错误或心跳超时后，服务端原子失效该会话，拒绝新业务，取消 Pending，关闭该会话全部中继并停止为所属 P2P 直连续租。Agent 同样关闭本会话的目标连接、数据隧道与直连传输，清空内存配置，然后重连；静默分区下的 P2P 直连最迟在剩余租约届满时自行停止。

此设计会在“只有控制连接异常、数据连接本可存活”时也中断业务，是明确的安全取舍。避免旧会话继续工作、令牌或租约失去生命周期管理或密钥撤销后存量连接悬挂。

### 9.3 重连和错误策略

普通网络失败等待 `random(0, min(30s, 1s × 2^attempt))`；持续在线 60 秒后清零退避次数。认证拒绝、协议不兼容和重复会话等待 `60s + random(0,15s)` 并记录清晰原因。本地配置错误退出非零，交由运维修改，不不断尝试同一错误配置。

| 场景 | 处理 |
|---|---|
| 单条数据隧道失败 | 关闭对应业务和目标，控制连接及其他数据流继续 |
| 目标失败 | 当前建立计失败，下一次业务请求重新尝试，不做目标全局熔断 |
| 达到容量上限 | accept 后尽快关闭，标记 `LIMIT_EXCEEDED`，不无限排队 |
| 心跳黑洞 | 45 秒失效会话；重新认证获取新 `sessionId` |
| 服务端重启 | 全量断连、统计重置，Agent 退避重连；未结清直连按 `direct_lease_occupancy` 保守等待完整最大租期后结清回收 |
| 密钥轮换 | 修改文件并重启服务端；旧会话全部失效，新认证按新快照 |
| 管理端禁用客户端 | 完整配置持久化；停止监听、撤销相关普通及端到端连接（含直连）、关闭控制会话，直到重新启用前拒绝新认证和业务接入 |
| SQL 执行中断 | 返回连接错误，由业务判断事务结果；代理绝不重放 |

## 10. 统计与仪表盘实现

### 10.1 统一口径

以服务端为唯一累计统计源（直连连接则以经受控租约/关闭消息校验且按 `reportSeq` 去重后的访问方上报为准），Agent 不再另行上报后随意叠加。

- `bytesToTarget`：服务端成功写入数据隧道的 DATA 载荷字节，访问方→目标方向。
- `bytesToCaller`：服务端成功写入访问方 TCP 的 DATA 载荷字节，目标→访问方方向。
- 两者不含帧头、TLS/TCP 开销；成功写入代表转交给传输层，不证明 SQL 已消费或提交。
- 写入异常时可能有部分字节已发送，累计为成功完成操作的载荷下界，不用于计费。
- `acceptedTotal`：通道 accept 成功次数，含离线/容量拒绝。
- `openedTotal`：服务端发出 `Start`（或直连首租放行）并进入转发的次数，不代表 SQL 登录成功。
- `openFailedTotal`：进入转发前终结的连接数，按错误原因分类。
- `activeConnections`：处于 Relay/HalfClosed/DirectActive 的连接数；`pendingConnections` 为已接收但未进入转发的数量。
- `normalClosedTotal` / `abortedTotal`：建立后的正常/异常终结数，分别记录，不混入建立失败。

快照一致时满足：`acceptedTotal = pendingConnections + openedTotal + openFailedTotal`，`openedTotal = activeConnections + normalClosedTotal + abortedTotal`。使用每通道短临界区完成生命周期计数变更，快照统一读取；字节用 Interlocked 64 位计数，允许与生命周期快照相差一个采样周期。

每秒取一次计数，速率使用最近 5 秒差值/单调时间差；不足 5 秒使用实际窗口。响应携带 `serverInstanceId`、`statsSinceUtc`、`snapshotTimeUtc`，防止进程重启后算出负速率。客户端重连不清空服务端累计，但目标当前状态重置 `Unknown`。`history.enabled` 时，服务端最多每 5 秒从累计计数求差，按 UTC 分钟以 SQLite UPSERT 保存通道级增量；普通代理业务字节、端到端中继字节与直连字节分别归档，默认保留 90 天。旧 `.jsonl` 配置派生同名 `.db` 并一次性导入，旧文件保留。分钟归属按采样时刻，不能作为计费依据；详见 [ADR-0010](../adr/0010-sqlite-minute-traffic-history.md) 与 [审计与流量设计](audit-and-traffic.md)。

### 10.2 页面布局

```text
内网 TCP/UDP/HTTP 代理    统计自：...    数据更新：...    [名称/ID 搜索] [状态]
在线客户端  80/100 | 可接入通道 400/500 | 活动连接 650 | →目标 / →访问方速率

▼ 上海节点 01  [Online]  RTT 48ms  最近心跳 ...  Agent 版本 ...
  通道       云端端点              目标                  接入       最近目标结果
  ERP SQL    10.20.0.10:21433     192.168.10.20:1433   可接入     TCP成功（时间）
             活动 12 / 等待 1 / 建立失败 3 / →目标 1.2 MiB/s / →访问方 4 MiB/s
▶ 成都节点 02  [Offline] 最近断线 ...
```

采用 ASP.NET Core Minimal API + `src/RelayLink.AdminWeb` 独立 React/TypeScript/Vite 项目。构建输出复制到 Server 的 `wwwroot/` 由同源静态文件中间件托管，不依赖外部 CDN；生产发布物不依赖 Node.js。React 默认转义配置展示名称，目标地址属于内网运维信息，不向公网提供。页面不设左侧侧栏；匿名只读，客户端卡片下的端到端访问入口以表格展示入口 ID、路由策略（`仅中继` / `优先直连`）、当前 Agent 上报的本机地址、目标和在线状态，地址旁可复制地址与端口；仅登录后显示删除与管理操作。登录入口点击后以弹窗呈现；管理表单打开时暂停轮询。常规轮询使用分页的管理台聚合快照，一页同时返回客户端、通道、入口和总览，避免按客户端分别请求通道与入口形成 N+1 请求；后续分页按顺序读取，且同一浏览器页面只允许一个刷新任务在途，避免慢请求与定时器叠加形成请求风暴。架构决定见 [ADR-0004](../adr/0004-standalone-admin-web.md)。Agent 本机监控页（`src/RelayLink.AgentWeb`）运行在 `127.0.0.1:18081`，按 `profileId` 分组展示通道/入口、直连状态与不可关闭的更新提示横幅。

点击通道的“建连中 / 转发中”数字打开实时连接弹窗；普通代理、互访中继与 P2P 直连分别从运行时连接注册表读取，使用同一连接 ID 关联协议和管理操作。列表含来源（普通代理为远端 IP:端口，端到端为访问方客户端 ID）、传输路径（`relay` / `direct_quic` / `direct_tcp`）、阶段、建立时间与两个方向的已转发字节；端到端中继字节为服务端可见的载荷字节，不表示加密业务明文。弹窗每 5 秒刷新，也可手动刷新；匿名可读，已登录管理员可在二次确认后断开单条连接。断开通过取消连接生命周期令牌释放数据通道、直连租约与配额，不删除通道配置；ID 必须同时匹配目标客户端及通道，已结束连接返回 404。运行时快照与汇总计数由不同并发结构读取，瞬时竞争下可能短暂不一致。

### 10.3 HTTP API

| 方法与路径 | 响应 |
|---|---|
| GET `/api/v1/overview` | 总览计数、实例与采样时间 |
| GET `/api/v1/dashboard/snapshot` | 匿名只读；分页返回管理台总览及每个客户端的摘要、tag、通道状态和入口状态，pageSize ≤ 100，不含客户端密钥或通道访问密钥 |
| GET `/api/v1/clients` | 客户端列表及 tag，支持 query/status/page/pageSize，pageSize ≤ 100 |
| GET `/api/v1/clients/{id}/channels` | 所属通道状态、tag、配置和计数，响应封装采样时间 |
| GET `/api/v1/clients/{id}/channels/{channelId}/connections` | 匿名只读；当前普通/互访/直连连接的 ID、来源、传输路径、阶段、建立时间及方向字节，不含令牌或业务载荷 |
| GET `/api/v1/clients/{id}/mappings` | 匿名只读；入口 ID、启用及上报状态、本机地址、路由策略、目标客户端/通道，不含访问密钥和目标证书指纹 |
| GET `/api/v1/history` | 历史通道分钟增量，支持 clientId、channelId 与 hours（最长 365 天）；查询超过 24 小时按 15 分钟或小时聚合 |
| GET `/api/v1/updates/status` | 匿名只读；当前 Server 版本、更新检查状态、最新可推荐版本与平台外部升级命令模板 |
| POST `/api/v1/admin/session` | 管理员登录，创建 HttpOnly 会话 Cookie，返回 CSRF 令牌 |
| GET `/api/v1/admin/session` | 返回当前会话认证状态；已登录时返回 CSRF 令牌 |
| GET `/api/v1/admin/audit` | 需管理员会话；按 hours（1–2160）、eventType、clientId、transportPath、page、pageSize（≤100）查询 SQLite 审计事件，不返回凭据或业务载荷 |
| DELETE `/api/v1/admin/session` | 注销当前管理会话 |
| POST `/api/v1/admin/clients` | 需会话与 CSRF 令牌；创建独立密钥客户端配置 |
| PUT `/api/v1/admin/clients/{id}` | 需会话与 CSRF 令牌；编辑显示名、tag、启用状态与连接上限；禁用时立即撤销该客户端相关连接并停止监听 |
| DELETE `/api/v1/admin/clients/{id}` | 需会话与 CSRF 令牌；无其他入口引用时删除客户端文件，停止监听并撤销相关连接与会话 |
| GET `/api/v1/admin/clients/{id}/agent-config` | 需会话；下载包含独立密钥的单项 `servers[]` 新格式 Agent JSON，响应不得缓存或写日志，见 [DES-004](multi-server-agent.md) |
| GET/POST `/api/v1/admin/security-groups` | 需管理员会话；写入另需 CSRF；列出或新增安全组 |
| PUT/DELETE `/api/v1/admin/security-groups/{id}` | 需管理员会话及 CSRF；修改或删除安全组；被通道引用时不可删除 |
| POST `/api/v1/admin/clients/{id}/channels` | 需会话与 CSRF 令牌；新增通道并立即更新监听、下发快照 |
| PUT `/api/v1/admin/clients/{id}/channels/{channelId}` | 需会话与 CSRF 令牌；修改或禁用通道，立即更新监听、下发快照 |
| DELETE `/api/v1/admin/clients/{id}/channels/{channelId}` | 需会话与 CSRF 令牌；停止监听、删除通道并下发快照 |
| DELETE `/api/v1/admin/clients/{id}/channels/{channelId}/connections/{connectionId}` | 需会话与 CSRF 令牌；仅断开与客户端、通道和 ID 全部匹配的存量连接，成功返回 204，不匹配返回 404 |
| POST `/api/v1/admin/updates/check` / `cache` | 需会话与 CSRF 令牌；按需刷新 Release 元数据或触发 Server 更新包拉取与 `SHA256SUMS` 校验 |
| `/api/v1/admin/automation/*` | 需会话（写入需 CSRF）；审批/撤销配对码与设备授权（另配回环 HTTPS `/api/v1/automation/*` 供 CLI 使用，见 [DES-010](ai-automation-and-sdk.md)） |
| GET `/health/live` | 进程存活，200 |
| GET `/health/ready` | 配置与必要监听完成为 200，否则 503。代理监听在服务未停止时异常退出后降为 503，并记录客户端与通道。之后的配置应用若成功重建这些监听，就绪恢复为 200 |

未找到客户端返回 404；非法分页 400。除受会话和 CSRF 保护的管理接口外，不提供其他业务写接口或 HTTP 重启接口。`Cache-Control: no-store`，不启用跨域访问，敏感字段使用独立响应 DTO 排除。仪表盘默认每 5 秒拉取一次聚合快照；编辑弹窗打开时暂停自动刷新，上一轮尚未完成时不启动重叠刷新，数据超过两个刷新周期未更新时提示过期。原有客户端、通道和入口只读接口继续保留给细粒度查询，不用于管理台全量轮询。

审计默认与流量历史共用 SQLite 数据库（含 `audit_event`、`traffic_minute` 与 `direct_lease_occupancy`），也可配置 `audit.filePath`；无历史配置时默认在服务端配置文件目录创建 `audit.db`。起始审计落库后才允许成功登录、Agent Ready 或业务数据/直连首租开始转发；存储不可写时拒绝新连接。默认保留 90 天，管理员可从管理页顶部的审计弹窗查询。故障取舍与运维边界见[审计与流量设计](audit-and-traffic.md)及 [ADR-0013](../adr/0013-sqlite-audit-gate.md)。

Agent 本机监控页（`127.0.0.1:18081`）提供匿名 `GET /api/v2/status`、`GET /api/v2/channels`、`GET /api/v2/mappings`、`GET /api/v2/updates/status`，以及基于本机短期 `HttpOnly` Cookie 与 `X-RelayLink-CSRF` 保护的 `GET/DELETE /api/v2/admin/session`、`POST/PUT/DELETE /api/v2/admin/servers*`、`PUT /api/v2/admin/servers/{profileId}/enabled` 与 `POST /api/v2/admin/updates/download`（详情见 [DES-004](multi-server-agent.md) 与 [DES-012](update-notification-and-distribution.md)）。

## 11. 资源限制与运行参数

| 参数 | 默认 | 说明 |
|---|---|---|
| 全局连接额度 | 2,000 | Pending + Active + 活跃直连占用共用，先获取再分配工作资源 |
| 全局 Pending 上限 | 200 | 已包含在总额度内，不是额外 200 条 |
| 每客户端总额度 | 100 | 配置可调 |
| 每客户端 Pending 上限 | 20 | 与其总额度同时满足 |
| 每通道总额度 | 50 | 配置可调 |
| 每入口预认证连接上限 | 100 | 控制 TLS/首帧与数据绑定首帧分别限制 |
| TLS/首帧阶段总期限 | 10 秒 | 每条接入连接从 accept 开始 |
| 控制配置确认期限 | 10 秒 | 认证成功后计时 |
| 业务总建立期限 | 20 秒 | 从业务 accept 起，覆盖所有步骤 |
| 控制心跳 | 15 / 45 秒 | 发送间隔 / 无响应期限 |
| 普通代理复制缓冲 | 每方向 32 KiB | 不对业务数据分帧；互访 DATA 帧仍有 32 KiB 上限。写入端在写出任何字节前拒绝空 DATA、超过 32 KiB 的 DATA 和非空 FIN |
| 控制发送队列 | 256 帧 | 有界，溢出使会话失败并清理 |
| 阻塞写期限 | 120 秒 | 失败直接关闭，不重放；数据绑定首帧另受握手期限约束 |
| 半关闭尾部等待 | 300 秒 | 可调整；不等于普通业务空闲超时 |

全局、客户端、通道配额以固定顺序获取，不满足立即回滚已经获得的额度，不等待锁链。关闭用一次性 lease Dispose，避免取消竞争造成额度泄露。Agent 按下发上限独立限制目标拨号任务，并受 `peerDirect` 跨连接探测速率与并发预算约束。

服务端连接句柄估算为 `2×活动连接 + 待建立连接的1～2倍 + 控制连接数 + 通道监听数 + 其他开销`。Linux 按峰值加余量设置 systemd `LimitNOFILE`（初始可设 16,384）；Windows 同样须在目标环境按句柄、临时端口及安全软件限制验证。全国站点同一 NAT 下的数据连接大量并发会消耗临时端口和 NAT 表项，必须纳入压测。首期不预建空闲数据连接池，主要依赖业务 SQL 连接池摊薄握手成本。

## 12. SQL Server 专项说明

### 12.1 固定端点

SQL Server 配置固定 TCP 端口，云端驱动连接代理内网端点。可显式配置 UDP 1434 转发，但不会改写 SQL Browser 的发现响应或映射它返回的动态端口；不承诺命名实例自动发现。[SQL Server 连接排障](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/connect/network-related-or-instance-specific-error-occurred-while-establishing-connection)

### 12.2 TLS、认证和连接字符串

Microsoft.Data.SqlClient 5.0+ 支持显式设置证书期望主机名；该选项在 Mandatory/Strict 加密模式下适用。[HostNameInCertificate 官方文档](https://learn.microsoft.com/en-us/dotnet/api/microsoft.data.sqlclient.sqlconnectionstringbuilder.hostnameincertificate?view=sqlclient-dotnet-core-6.1)

```text
Server=tcp:10.20.0.10,21433;
Database=ERP;
User ID=app_user;
Password=<由业务凭据系统提供>;
Encrypt=Mandatory;
TrustServerCertificate=False;
HostNameInCertificate=sql-shanghai.example.internal;
Connect Timeout=30;
```

示例须按实际驱动版本、数据库证书和 CA 信任配置验证，不是可直接复制的凭据。SQL 的证书期望名称与 Agent 用来校验公网隧道证书的名称不同。不要把 `TrustServerCertificate=True` 设为默认修复手段。

外层 TLS 仅覆盖 Agent↔服务端；SQL 原生 TLS 由业务驱动和数据库端到端协商，原样穿透，可覆盖两端局域网路段。SQL Server 看到的 TCP 来源是 Agent，不是云端访问方原始 IP。代理不改写 TDS，也不代理数据库身份。

### 12.3 业务限制

SQL 驱动可能通过协议获得其他主机/端口并重新连接，例如某些高可用或只读路由场景。本服务不改写这些地址；首期只保证固定实例端点路径，额外端点需单独设计和验证。Windows 集成认证依赖域与 SPN 等外部条件，不能因 TCP 可通就承诺可用。

断线可能发生在数据库已经提交、客户端尚未收到响应之间。代理不判断事务结果、不重放语句；业务的重试必须遵循自身幂等和事务规则。

## 13. 部署与运维

### 13.1 服务端：Linux 或 Windows

服务端可部署到 Linux 或 Windows VM；Linux 还支持 Docker Compose。内网仪表盘由 Kestrel 直接监听，不要求 Nginx 或 IIS 反向代理。原生 Linux 由 systemd 管理，Windows 由 Windows Service 管理，使用与 Agent 相同的 Generic Host 服务生命周期支持。[Linux 托管文档](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/linux-nginx?view=aspnetcore-10.0) [Windows Service 文档](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service)

目录建议：`/opt/relaylink/server` 程序；`/etc/relaylink/server.json`；`/etc/relaylink/clients/*.json`；`/etc/relaylink/tls`。使用专用非 root 用户，配置和密钥文件只读，所有示例端口均大于 1024。

```ini
[Unit]
Description=RelayLink TCP Tunnel Server
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=relaylink
Group=relaylink
WorkingDirectory=/opt/relaylink/server
ExecStart=/opt/relaylink/server/RelayLink.Server --config /etc/relaylink/server.json
Restart=on-failure
RestartSec=5
TimeoutStopSec=40
LimitNOFILE=16384

[Install]
WantedBy=multi-user.target
```

Docker Compose 方案见 [deploy/docker/README.md](../../deploy/docker/README.md)。由于普通通道端口由运行配置动态创建，Linux 容器使用 host 网络，不维护固定端口映射；配置、客户端文件和 SQLite 数据通过宿主目录持久化，容器根文件系统只读，运行文件日志写入数据卷，由程序按级别轮转和保留；Docker 另行轮换标准错误。Linux 原生部署对应 systemd 模板见 [deploy/linux/relaylink-server.service](../../deploy/linux/relaylink-server.service)，步骤见 [deploy/linux/README.md](../../deploy/linux/README.md)。Windows 发布及 Service 安装见 [deploy/windows/README.md](../../deploy/windows/README.md) 和 [deploy/windows/install-server-service.ps1](../../deploy/windows/install-server-service.ps1)。Windows 服务账号需要对程序、配置、客户端目录及证书私钥有最小读取权限，并能够绑定配置端口。服务端重启依旧不提供无损迁移。证书续期在外部完成后安排重启加载；如使用 ACME DNS 验证，无须为签发额外开放 HTTP 入站端口。升级时应先升级 Server，再根据状态提示和平台外部命令升级各端 Agent。

### 13.2 Windows Agent

同时发布 win-x64 自包含与框架依赖程序及安装包，双模式决定见 [ADR-0019](../adr/0019-dual-windows-agent-distribution.md)，安装根目录布局见 [ADR-0020](../adr/0020-flat-windows-agent-installation.md)。两种包均检查 VC++ x64；框架依赖包还要求预装 .NET 10 ASP.NET Core Runtime x64，自包含包随包携带运行时。使用 [Windows Agent 安装包](../../deploy/windows/README.md) 检查依赖、选择并校验配置；首次安装及重新配置无 JSON 不得继续。程序直接位于 `C:\Program Files\RelayLink\Agent`；仅更新时停服并清理已知旧程序文件和运行时文件，再写入完整的新构建，保留 Inno 卸载记录与安装脚本。旧 `program` 子目录会清理，服务路径改回安装根目录。配置写入受限的 ProgramData 目录，TLS 信任 CA 内嵌于配置，Agent 身份及端口状态存于该目录的 `state/<profileId>/`。服务以 LocalService 运行，开机自动启动并配置失败恢复；安装成功后按 `dashboardPort` 在公共桌面创建指向本机状态页的 Internet Shortcut，由系统默认浏览器打开，状态页关闭时不创建。安装和卸载需要本机管理员权限。已有安装须显式选择仅更新或重新配置，且校验服务确属当前安装：仅更新清理旧程序、运行独立转换器后重启，保留旧材料；重新配置在校验新格式 JSON 后清理 ProgramData 中 Agent 管理的配置、身份、端口状态和诊断日志，写入新配置再重启，并更新快捷方式。不清理未知文件、Windows 事件日志或其他应用目录。卸载移除安装程序生成的快捷方式，但保留敏感配置与身份文件供管理员处理。实际架构不同则另行构建；生产连接和 Windows Service 生命周期仍需目标机验收。多服务端升级已在“仅更新”清理旧程序后、重启服务前运行独立配置转换器；新装和重新配置只校验并写入新格式，详见[多服务端技术设计](multi-server-agent.md)。

### 13.3 Linux Agent

发布 `linux-x64` 自包含包，并使用 [Linux systemd 模板](../../deploy/linux/relaylink-agent.service) 以独立无登录账号托管。程序安装在 root 管理的 `/opt/relaylink/agent`；配置、端到端身份、端口状态和诊断日志放在仅服务账号可读写的 `/var/lib/relaylink-agent`。该目录与 Server 的 `/var/lib/relaylink` 分离，避免父目录权限阻止 Agent 遍历。Linux 与 Windows Agent 使用相同的配置和协议，不维护平台专用通道。服务升级仅替换程序目录，保留状态目录并在 `ExecStartPre` 运行转换器校验配置。若需在 Linux 上使用加密 QUIC 直连（`preferDirect`），需安装本机 `libmsquic` 运行库；缺少 `libmsquic` 时 Agent 自动将 `peerDirectQuicReady` 降级为 `false` 并继续支持 ICE-TCP 与加密中继。

服务端同机 Linux Agent 访问 `127.0.0.1:18080` 时仍使用标准授权互访：管理页只绑定 loopback；同机 Agent 的目标通道指向该地址并启用 `authorizedClientsOnly`；指定访问方持有服务端下发的映射，在其本机 loopback 端口访问。该管理通道应保留默认的 `endToEndEncryptionEnabled=true`，使远程段由 Agent 间内层 TLS 保护；目标段限制为同机 loopback，不增加管理页专用协议或绕过既有授权。具体步骤见 [Linux 部署说明](../../deploy/linux/README.md#通过互访通道访问服务端管理页)，决定见 [ADR-0014](../adr/0014-linux-agent.md)。

### 13.4 macOS Agent

发布 `osx-x64`（Intel）和 `osx-arm64`（Apple Silicon）两个自包含包，使用 [launchd 模板](../../deploy/macos/relaylink-agent.plist)以系统 daemon 方式托管。程序安装到 root 管理的 `/Library/RelayLink/Agent`；配置、端到端身份、端口状态和诊断日志放在仅 `_relaylink-agent` 服务账号可读写的 `/Library/Application Support/RelayLink/Agent`。macOS 与其他 Agent 使用相同配置、协议和通道，不维护平台专用路径；升级只替换程序目录并保留状态。完整部署步骤见 [macOS Agent 部署](../../deploy/macos/README.md)，决定见 [ADR-0015](../adr/0015-macos-agent.md)。

两个架构包独立发布，不合并 Universal 2。初始包未签名、未公证；生产分发需补齐 Developer ID 签名、公证和 stapling。交叉发布成功不能替代对应架构 macOS 上的 launchd、Gatekeeper、权限、睡眠/唤醒与真实转发验收。

### 13.5 运维步骤

1. 分配唯一 `clientId`、独立随机密钥及未占用代理端口。
2. 写入对应 JSON，运行 `--check-config`；确认安全组允许规定路径。
3. 服务端启动或维护窗口重启；检查 `/health/ready` 和监听端口。
4. 下载单项新格式配置并导入 Agent（或通过安装器/转换器完成部署）；启动服务。
5. 在仪表盘确认 Online 和通道可接入，再由云端或本机业务实际验证连通性。
6. 从仪表盘更新通道时，确认保存结果显示监听更新和配置下发；直接修改配置文件或密钥时仍安排维护窗口重启，并保留上一版文件用于回滚。
7. 密钥轮换需同步更新 Agent 和服务端并重启相应进程；首期不支持双密钥重叠窗口，维护期间存在短暂中断。

管理密码使用 `scripts/new-admin-password-hash.ps1` 生成 PBKDF2-SHA256 哈希后填入配置；不得提交明文密码或真实哈希。管理登录依赖内网访问控制，生产环境应通过授权加密互访通道或受信任的内网 TLS 终结保护登录请求。结构化日志字段：`timestamp`、`level`、`eventId`、`profileId`、`clientId`、`channelId`、`sessionId`、`connectionId`、`attemptId`、`durationMs`、`errorCode`。记录连接建立和关闭摘要，不逐 `Data` 帧打日志。Server 与 Agent 共用 `RelayLink.Logging` 的 Serilog 文件策略：普通日志保留 14 天，Error/Fatal 永久保留，两类均按天和 10 MiB 轮转。Server 默认写入配置目录的 `logs/`，可通过 `--log-directory` 指定；Docker/systemd 模板使用 `/var/lib/relaylink/logs/`，日志目录须受服务账号权限保护。运行日志不替代 SQLite 审计，详细路径与拒绝诊断见[安装指南](../operations/installation-and-usage.md#9-日志与故障定位)。

## 14. 测试与实施顺序

### 14.1 必测边界

- 帧头任意拆分、粘连、最大长度、恶意超长、截断 JSON、错误类型和 FIN 后 DATA。
- 双向并发随机字节流与哈希验证，慢读写背压、部分发送和半关闭尾部响应。
- 同 ID 并发注册、旧会话清理与新会话创建竞争。
- Bind、TargetReady、超时、Cancel 和断线同刻发生，令牌恰好消费一次、配额恰好释放一次。
- 一个目标黑洞时心跳继续；控制会话失效时其全部资源回收。
- 数据连接独立黑洞但控制正常，验证 keepalive/阻塞写期限。
- 长时间 SQL 查询、连接池闲置复用、SQL TLS 名称校验、事务中断和大结果集。
- 服务端重启、Agent 强杀、端口占用、错误配置，仪表盘显示和计数不失真。
- 授权互访中继与 `preferDirect`（QUIC / ICE-TCP）8 组合矩阵、对称 NAT/受限出口回退、防休眠单调租约与服务端重启 `direct_lease_occupancy` 结清恢复。

### 14.2 实施阶段和退出条件

| 阶段 | 内容 | 完成条件 |
|---|---|---|
| P0 协议原型 | TLS、注册配置、单连接 DATA/FIN、SQL 固定端口 | Linux↔Windows 实机双向字节和半关闭正确 |
| P1 核心服务 | 多客户端/通道、配额、一次性令牌、超时重连 | 并发与故障竞争测试通过 |
| P2 可运维交付 | 匿名只读/登录管理仪表盘、配置检查、systemd/Windows Service/launchd | 操作流程和需求验收逐项通过 |
| P3 稳定性与扩展 | WAN 模拟、SQL 场景、24 小时压测、UDP/HTTP/多服务端/更新分发/P2P 直连 | 提交基线报告、缺陷修复和部署参数 |

性能测试记录运行时补丁、CPU、内存、NIC、真实链路 RTT/丢包、SQL 版本与驱动、测试块大小和连接模型。先在无 WAN 限制下确认 CPU/资源瓶颈，再加入 20/80/150 ms RTT 与丢包注入。需求文档中的规模为拟定测试目标，当前验证结果见[验证状态](../testing/verification-status.md)。

Agent↔Agent 授权互访见 [DES-002](agent-to-agent.md) 与 [ADR-0005](../adr/0005-agent-to-agent-tls.md)，可选直连扩展见 [DES-011](peer-direct-and-relay.md) 与 [ADR-0043](../adr/0043-peer-direct-with-relay-fallback.md)。原云端代理的帧和端口语义仍适用于非授权通道；启用互访与直连时控制链路必须使用 TLS。

## 15. 后续演进触发条件

- 新建连接时延成为主要瓶颈：先评估业务连接池，再评估预建数据连接池；不要直接增加复用协议复杂度。
- 单 VM 达到带宽、FD 或 CPU 边界：可先按客户端静态分片到多个服务端，每片仍保持独立端口和配置。
- 需要高可用：重新设计会话归属、端点路由和配置分发；存量 TCP 无损迁移不作为自然获得的能力。
- 需要跨实例或复杂历史报表：评估时序系统；现有 SQLite 分钟聚合历史不作为业务计费依据。

## 16. 调研依据与结论性质

文内链接均为官方文档或项目一手资料，基础调研日期为 2026-09-15，后续增量特性（UDP、HTTP、多服务端、AI 自动化/SDK、辅助更新、P2P 直连）分别记录在各自设计与验证文档中。平台支持、产品能力和 API 行为由所引来源支持；端口、协议字段、状态策略、容量阈值及工程结构的设计及实测范围以[验证状态](../testing/verification-status.md)为准。
