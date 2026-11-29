# HTTP/HTTPS 反向代理技术设计与 YARP 评估

文档 ID：DES-008\
状态：Draft\
版本：v1.5.0\
更新日期：2026-10-15\
调研日期：2026-10-12\
关联：[需求 REQ-001N](../requirements/2026-10-12-http-reverse-proxy.md)、[ADR-0026](../adr/0026-http-proxy-over-tcp-tunnels.md)、[P2P 直连与中继回退 DES-011](peer-direct-and-relay.md)

> **实现状态**：协议 v5 的 HTTP/HTTPS 反向代理已经在主线运行，包含目标 Agent 的 Kestrel/YARP 虚拟入口、Host/Origin 策略、公网浏览器 TLS 透传与加密互访的内层 TLS。本文状态保持 `Draft`，因为第 2 节的方案比较、PoC 门槛和未在目标环境测量的容量结论仍属设计记录，不能视为已验收事实。可执行部署步骤见 [HTTP 使用指南](../operations/http-reverse-proxy.md)，当前验证结果见 [验证记录](../testing/http-reverse-proxy-verification.md)。

## 1. 结论与现状

HTTP 解析、入口 TLS 终止、Host/Origin 策略与 Web 上游连接统一放在目标 `RelayLink.Agent`。`RelayLink.Server` 继续负责通道配置、鉴权、授权映射、ACL、隧道配对、限额与审计，不解析 HTTP；访问方 Agent 保留本机 TCP 接入与加密互访，不引入 YARP。既有 raw TCP/UDP 逻辑保持不变。

目标 Agent 使用专用 Kestrel + YARP `IHttpForwarder`，将已授权隧道流接入无 OS 监听端口的 Kestrel 虚拟传输：

- **公网 HTTPS**：由浏览器直接与目标 Agent 的入口证书握手，Server 仅中继密文。
- **加密互访 HTTP/HTTPS**：保留既有内层 TLS 与访问证明，之后再把浏览器字节交给该虚拟 HTTP 入口；HTTP 通道强制 `endToEndEncryptionEnabled=true` 且强制 `peerRoutingPolicy=relayOnly`（不启用 P2P 直连，详见 [DES-011](peer-direct-and-relay.md)）。

已实现四种入口的真实 Server/Agent 接入，可重复证据见 [HTTP 验证](../testing/http-reverse-proxy-verification.md)。虚拟入口专项覆盖了 TLS、WebSocket、流式响应、来源校验、限额与失败无重放，但这些本机测试结果不代表生产容量或任意目标应用的浏览器兼容性。

在既有连接路径上，`ControlSessionWorker` 的普通 raw 路径连接目标 socket，`PeerSessionCoordinator` 的目标路径在内层 TLS/访问证明成功后连接目标并转发；HTTP 模式则改为接入目标 Agent 内部虚拟 HTTP 入口，不直接连接 Web 上游。Server 协议支持 v3/v4/v5：v5 增加 HTTP 配置、可信上下文与就绪状态，向旧端下发快照时自动剥离 HTTP 增量，旧端继续按各自版本处理 raw。

## 2. YARP 与宿主评估

| 选项 | 评估 | 结论 |
|---|---|---|
| 目标 Agent Kestrel + `IHttpForwarder` | 两种访问模式共享策略；解密发生在目标端；固定目标不需集群路由 | **采用** |
| Server 端运行 YARP | 无法在保留互访密文中继时统一改写 HTTP，且入口私钥会留在 Server | 不采用 |
| 两侧 Agent 都使用 YARP | 重复策略、增加访问方负担并引入两次 HTTP 转换 | 不采用 |
| 目标 Agent 在 loopback 开普通 HTTP 代理端口 | 宿主简单，但本机进程可能绕过映射授权，且上下文易串线 | 不作为默认；仅作隔离 PoC 对照，不交付裸入口 |
| Kestrel 自定义连接监听器 / 虚拟 `EndPoint` | 直接接收授权 `Stream` / `IDuplexPipe` 与可信连接特征，无本机旁路端口 | **已实现并通过虚拟入口测试** |
| 自写 HTTP 解析或完整 YARP 集群管线 | 前者协议与安全成本高，后者重复 RelayLink 配置与路由 | 不采用 |

本轮采用并固定 `Yarp.ReverseProxy` 2.3.0；官方发布页说明支持 .NET 8 及以后并保留 MIT 许可，Agent 项目已引用该版本（[YARP 发布](https://github.com/dotnet/yarp/releases/tag/v2.3.0)）。

- `IHttpForwarder` 可使用自有 `HttpMessageInvoker` 与请求转换器，支持流式响应和 WebSocket；路由由固定通道决定，目标 Agent 的客户端只连接本机或内网 Web 上游，不再由 Server `ConnectCallback` 打开隧道（[直接转发](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/direct-forwarding?view=aspnetcore-10.0)）。
- `IConnectionListenerFactory` 可绑定自定义 `EndPoint`；`ConnectionContext` 提供 `IDuplexPipe Transport`、Features、连接取消与释放接口。虚拟传输使用 `ConnectionContext` 自行管理的取消源，避免 `DefaultConnectionContext` 的异步 Abort 与 Dispose 竞争；`Stream`→`Pipe`、嵌套 TLS 与关闭语义另见项目测试证据，不能仅凭 API 文档声称组合正确（[连接监听器](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.connections.iconnectionlistenerfactory?view=aspnetcore-10.0)、[ConnectionContext](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.connections.connectioncontext?view=aspnetcore-10.0)）。

## 3. 两条数据路径

### 3.1 公网访问

```mermaid
flowchart LR
    B[浏览器 HTTP / HTTPS] --> S[Server 通道 TCP 入口 / ACL]
    S -->|绑定后的业务字节流| A[目标 Agent 授权流接入]
    A --> K[Kestrel HTTP / 浏览器 TLS 终止]
    K --> Y[YARP / 原始来源校验 / Host 与 Origin 转换]
    Y --> T[固定 HTTP / HTTPS Web 上游]
```

Server 独立端口绑定固定 `clientId`/`channelId`，执行来源 IP 安全组、在线/能力/readiness 校验、连接与 pending 配额及审计检查；不凭 Host 选择目标，不终止浏览器 TLS。控制消息先确定 HTTP 模式、入口 scheme、策略版本与来源上下文，绑定令牌仍只用一次。

目标 Agent 确认通道 active 版本、资源可用及连接租约后报告 `HttpIngressReady`（`type=24`）；该信号只表示代理入口准备好，不表示 Web 上游可达。Server 审计成功后发 `Start`，Agent 将原始业务流交给 Kestrel。HTTPS 握手在目标 Agent 执行；HTTP 上游连接在请求校验后由 YARP 发起。不得把普通 `TargetReady` 的目标 socket 就绪语义用于 HTTP。

### 3.2 加密互访

```mermaid
flowchart LR
    B[浏览器 HTTP / HTTPS] --> C[访问方 Agent loopback TCP 入口]
    C -->|Agent 内层 TLS 密文| S[Server 授权与帧中继]
    S -->|原密文| A[目标 Agent / 内层 TLS 和访问证明]
    A --> K[Kestrel HTTP / 可选浏览器 TLS 终止]
    K --> Y[YARP / 同一通道策略]
    Y --> T[固定 HTTP / HTTPS Web 上游]
```

按既有 `PeerOpen` → 双侧 `PeerBindData` → 内层 TLS → 随机挑战/HMAC 访问证明执行：

- **强制加密与仅中继**：HTTP 互访必须满足 `endToEndEncryptionEnabled=true` 且强制 `peerRoutingPolicy=relayOnly`（禁止切换为 `preferDirect` P2P QUIC/ICE-TCP），保留 Server 侧连接编排、访问证明校验与帧中继。
- **应用记录解帧**：访问证明成功后由 `PeerApplicationStream` 解开内层 TLS 中既有的 4 字节长度应用记录，再把浏览器字节交给虚拟 HTTP 入口，不先直连 Web 目标。访问方只复制浏览器字节，不修改 Host/Origin、不解密浏览器 HTTPS。浏览器使用 HTTPS 时，内层 TLS 的业务内容仍是一条独立浏览器 TLS 流，由目标 Agent 的 Kestrel 终止这层 TLS。
- **入口就绪标记**：既有互访目标成功标记表示目标 socket 就绪（raw 保留 `byte=1`）；HTTP v5 分支发送 `byte=2` 的入口就绪结果，由目标确认宿主资源与连接额度后在内层 TLS 中发送，访问方消费完整结果后才转发浏览器字节。不能等待浏览器 TLS 握手或首个 Web 请求完成才发送就绪，否则双方将形成死锁互等。公网 `HttpIngressReady` 同样必须先于 `Start`，后续浏览器 TLS 握手属于 active 连接的独立限时阶段。
- **上下文访问证明**：访问证明上下文按域分隔，并绑定 `applicationProtocol`、HTTP 策略摘要/版本、`mappingId`、入口 scheme 与已确认外部 authority，防止同一密钥下模式或入口混淆；访问方映射与目标快照都必须匹配，不能仅在 Server 配对时检查。新增字段或消息按新版本定义，不静默改变旧证明计算。
- **互斥访问边界**：保留 `authorizedClientsOnly` 的互斥访问边界——公开通道没有互访映射，授权通道没有 Server 业务监听；同一 Web 目标可由两个通道分别提供公网与互访，两者复用同一 Agent HTTP 引擎，但配置、配额和池完全隔离。

## 4. 虚拟 HTTP 入口与连接身份

目标 Agent 使用独立业务宿主，不接入既有 Agent 状态页路由。按 `serverProfileId`/`channelId`/`activePolicyVersion`/入口 scheme 创建虚拟 `EndPoint`；每个已授权连接携带不可变连接上下文：

- `connectionId`、目标客户端、通道、配置版本、`accessKind`、入口 scheme
- 公网 `sourceIp`，或互访 `callerClientId`、`mappingId` 与已确认映射 authority
- `channelId` 取自握手与快照，不取自 HTTP 路径或头

连接接入与流转约束：

- **有界接入队列**：以有界接入队列把授权 `Stream` 转为 `ConnectionContext.Transport`，队列上限为 `min(通道连接上限, 32)`；公网 `Start` 或互访就绪标记之后执行非阻塞入队，队列满时立即中断该流——就绪不承诺未来请求必成功，满时拒绝，不阻塞并无限累积 Pending。
- **双向 Pipe 传播**：`Stream`→`Pipe` 两个方向均需支持取消、有限缓冲、背压、EOF 与 Abort 传播；不能把 Bind 帧、内层 TLS 挑战/证明或私有元数据前导字节交给 HTTP 解析器，也不能因预读丢失 ClientHello 或首个 HTTP 字节。
- **严格协议边界**：公网流为 `Start` 后的原始业务流；互访流为访问证明及 `byte=2` 标记后经 `PeerApplicationStream` 解帧的内层 `SslStream` 业务流。HTTPS 虚拟入口随后运行 Kestrel TLS；不按首包嗅探决定 `http`/`https`，不允许客户端自行切换入口 scheme。第一阶段入口与 Web 上游均为 HTTP/1.1，禁用 HTTP/2 与 HTTP/3，避免初期多路复用改变资源与上下文模型。
- **逐请求复核**：每个请求（包括 keep-alive 后续请求）都从其 `ConnectionContext` 获取身份、活跃版本及真实外部入口信息，重新校验 Host/Origin，不能只校验首个请求；禁止从转发头推断请求是公网还是互访。虚拟宿主不创建对 LAN 或 loopback 开放的业务 socket，本机未知进程无法绕过接入门槛直接调用代理。

## 5. TLS 分段与证书部署

| 场景 / 链路段 | TLS 终止位置与保护范围 | 说明 |
|---|---|---|
| 公网 HTTPS：浏览器 → Server → 目标 Agent | 浏览器业务 TLS 在目标 Agent Kestrel 终止 | Server 中继密文；普通隧道业务载荷受浏览器 TLS 保护 |
| 公网 HTTP：浏览器 → Server → 目标 Agent | 无浏览器 TLS | 明文传输，敏感公网部署不采用；控制 TLS 不补足数据段 |
| 互访 HTTP：访问方 Agent → Server → 目标 Agent | 既有内层 TLS 在目标 Agent 终止 | 保留固定 Agent 身份、访问证明；loopback 浏览器段仍为 HTTP |
| 互访 HTTPS：浏览器 → 目标 Agent | 浏览器 TLS 嵌套于 Agent 内层 TLS，在目标 Agent Kestrel 终止 | 两层独立验证，不能关闭内层 TLS |
| 目标 Agent → HTTPS Web 上游 | Agent `SocketsHttpHandler` 建立并验证上游 TLS | 与入口证书及 Agent 互访身份独立 |
| 目标 Agent → HTTP Web 上游 | 无 TLS | 仅用于受信目标段，不得宣称互访 TLS 延伸到 Web 服务 |

安全认知与部署约束：

- **Server 可见范围**：Server 对 HTTPS 业务不解密，不代表所有内容都不可见——公网 HTTP 为明文，且 Server 始终掌握来源、通道与连接元数据；普通数据 Bind 令牌也不受浏览器 TLS 覆盖，仍需最小暴露与受保护网络。Agent 是 HTTP 信任端点并可见明文，不能宣称浏览器到 Web 服务之间只有一条端到端 TLS。上游 HTTPS 与 Host/SNI 行为依据 [YARP TLS 文档](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/https-tls?view=aspnetcore-10.0)。
- **公网证书与中间链**：公网域名证书私钥预置在目标 Agent，Server 仅存 `certificateRef`，控制快照只含资源 ID，不下发私钥。证书资源按 `serverProfileId` 隔离，以固定资源目录和允许 ID 解析，禁止快照任意指定本机文件路径。入口证书 PEM 的首张为叶证书，其后 CA 中间链单独导入并传给 Kestrel `ServerCertificateChain`，避免只读叶证书丢失中间链；材料有效期与 CA 类型在加载时校验，生命周期与宿主一致。既有 Agent 内层 TLS 自签身份不能自动用作浏览器受信 HTTPS 证书。续期通过部署工具完成并重启加载；不引入自动签发、全局根证书安装或忽略校验。
- **互访 HTTPS 名称与信任**：互访 HTTPS 的浏览器 URL 名称必须能解析到访问方 `127.0.0.1`，且目标 Agent 入口证书 SAN 覆盖该名称（例如 `https://panel.peer.example.test:<port>/`，本机 DNS/hosts 由部署方显式配置；也可使用 SAN 含 `localhost`/IP 的受信内部 CA 证书）。端口不进入 SAN，但必须进入 Host/Origin 允许规则。仅信任 Agent 互访证书指纹不能使浏览器自动信任入口证书；访问方系统须信任入口签发链，RelayLink 不自动修改系统信任或 hosts。
- **物理目标与逻辑上游解耦**：普通/互访入口 scheme 与上游 scheme 独立。物理 `targetHost:targetPort` 仍由目标 Agent 连接；逻辑 `upstreamAuthority` 定义 Web 虚拟主机与 TLS 名称。目标 Agent 通过 `ConnectCallback` 对固定物理地址建 socket 并返回未包 TLS 的流，再由 `SocketsHttpHandler` 根据逻辑 URI 建 TLS，避免逻辑域名解析到错误目标。第一阶段 HTTPS 上游的有效 Host 必须与逻辑 authority 主机/有效端口一致；`preserve`/`fixed` 不满足时拒绝配置，不通过跳过验证来绕过。分离 HTTP Host 与 TLS 名称的复杂站点留待后续评审。

## 6. 原始 Host、Origin 与可信转发头

目标 Agent 对每个请求按固定顺序处理：**验证连接授权与 active 版本 → 取得原始入口 scheme/Host → 校验原始 Host/Origin → 删除来访转发头 → 转换 Host/Origin → 连接固定 Web 上游**。必须先检查原始来源，不能在 `fixed` 替换后再校验。Server 无法在 HTTPS 建隧道前检查 Origin，因此非法来源会在目标 Agent 解析请求后返回 `403`（且不会连接 Web 上游）。

| 策略 | 目标 Agent 行为 | 约束 |
|---|---|---|
| `hostMode=upstream`（默认） | 派生固定逻辑上游 Host | HTTPS 名称一致 |
| `hostMode=preserve` | 保留校验后的入口 Host | 受公网/互访 `allowedAuthorities` 各自限制；HTTPS 名称一致 |
| `hostMode=fixed` | 替换为配置的 authority | 无路径/userinfo/CRLF/多值；HTTPS 名称一致 |
| `originMode=preserve`（默认） | 保留合法 Origin 或缺失 | 公网/互访允许列表必须非空；存在值须匹配；WS 缺失拒绝 |
| `originMode=fixed` | 先匹配入口允许来源，再替换固定 Origin | 列表非空且无通配；普通缺失不补值，WS 缺失拒绝 |

来源校验与头部处理细节：

- **Origin 规范化**：按 scheme、DNS host（大小写不敏感）、有效端口精确匹配，禁止 path/query/fragment/userinfo；拒绝 `null`、多值/逗号列表、非法编码和 CRLF，不允许后缀模糊匹配。公网使用显式允许来源；互访允许来源可引用 `entry`，表示由已确认 mapping authority 与 `peerEntryScheme` 派生的唯一来源，而非通配任意 `localhost` 端口。映射端口变化时先确认新上下文并撤销旧连接与来源；访问方状态页展示可用 URL，不修改浏览器 Origin。
- **双模式汇合**：公网与互访可分别指定允许原始入口，但 `hostMode`/`originMode` 转换参数由目标通道统一决定。例如公网允许 `https://panel.example.test`、互访允许 `http://127.0.0.1:<port>`，校验通过后可统一转换并转发给上游 `Host=127.0.0.1:18789`、`Origin=http://127.0.0.1:18789`。未知网站握手返回 `403`。需注意 Origin 可由非浏览器伪造，不能替代访问证明或 Web 登录认证。
- **转发头剥离与重建**：删除所有来访 `Forwarded` / `X-Forwarded-*`，并始终删除客户端提供的 `X-Real-IP`、`True-Client-IP`、`X-Client-IP`、`CF-Connecting-IP`。`stripRequestHeaders` 追加更多精确头名称，清空该列表不会恢复上述内置剥离项。随后由可信上下文及请求实际入口重建 `X-Forwarded-Host` 与 `X-Forwarded-Proto`。公网 `X-Forwarded-For` 使用经控制上下文绑定的 Server 所见来源 IP；互访不凭空生成浏览器公网 IP、不转发伪造 `For`，而是用结构化上下文与日志保留 `callerClientId`。该上下文不作为 HTTP 头发送，也不向上游注入 `PROXY protocol`。Server 是既有受信协调者，其公网来源声明不是对恶意 Server 的独立证明；互访隐私也不升级为抵抗失陷控制平面的安全承诺。
- **透传边界**：`Referer` 保留；不自动生成 CORS 响应，也不改写 `Location`、`Set-Cookie`、`CSP`、HTML 或绝对 URL。目标应用仍应保留自身身份验证，公开基址、Cookie、CSRF 与浏览器安全上下文需在目标应用中实测（[YARP 请求转换](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/transforms-request?view=aspnetcore-10.0)）。

## 7. WebSocket、上游池与资源生命周期

- **WebSocket 支持**：YARP 支持 HTTP/1.1 `Upgrade` 与双向流；入口 `ws`/`wss` 与上游 HTTP/HTTPS 组合分别验证。握手前检查原始 Host/Origin 与请求配额，升级后不改帧或 `Sec-WebSocket-*`。WebSocket 识别按 `Upgrade` 的逗号分隔协议标记进行（大小写不敏感并去掉首尾空白），因此 `websocket, foo` 与重复 `Upgrade` 值同样触发 Origin 校验与 WebSocket 活动超时。空的来源允许列表对 WebSocket 一律拒绝，包括与入口同源的 Origin。`HttpMessageInvoker` 避免全量响应缓冲，固定 `UseProxy=false`、`UseCookies=false`、`AllowAutoRedirect=false`、`AutomaticDecompression=None`，不跟随跳转或接受任意目标（[WebSocket 文档](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/websockets?view=aspnetcore-10.0)）。
- **连接池隔离**：每个前端业务 TCP 连接对应一条普通隧道或互访会话，可承载多个顺序 HTTP 请求；上游连接池位于目标 Agent，不等同于隧道池。池按 `serverProfileId`/`channelId`/`activePolicyVersion`、上游逻辑 authority 与信任策略隔离；各请求携带各自上下文，不把创建上游连接者的身份复用于后续来源。WebSocket 升级后的上游连接独占使用，关闭时不回池。
- **实际默认值与并发上限**：Server 与两侧 Agent 保留隧道/pending 配额及既有审计门槛；目标 Agent 另设 HTTP 并发、上游连接池与接入队列额度（池空闲同样计入上游连接预算）。实际默认值：头总量 `32 KiB`、请求体 `30 MiB`、头读取及浏览器 TLS 握手各 `15s`、上游连接寿命 `0`（`PooledConnectionLifetime=TimeSpan.Zero`，不跨请求复用）、空闲设置 `60s` 仅保留客户端默认约束、普通流式活动空闲 `120s`、WebSocket 活动空闲 `300s`。HTTP 请求与上游连接并发不超过通道上限；`maxWebSocketConnections` 为 `0` 时 WebSocket 并发上限等于通道 `maxConnections`，配置为正数时单独收紧且不得超过通道上限，防止长连接占满后普通请求持续 `503`。以上为实际默认值，不代表容量压测结论。
- **分阶段超时与长连接**：隧道建立沿用 `openTimeoutSeconds`；互访内层 TLS/证明和目标入口 TLS 分阶段限时，不串联绕过总 pending 期限。流式写阻塞期限、有界缓冲、取消、`Pipe` 完成与 TLS close/EOF 传播需单独验证，不把旧 socket `Shutdown(Send)` 直接套用到虚拟 `Pipe` 或嵌套 `SslStream`。SSE 与 WS 不施加短总请求超时；WebSocket 活动空闲默认 `300s`（范围 `0–86400`），其中 `0` 仅表示互访通道的显式无限空闲，公网入口校验拒绝 `0`（若公网运行时见到 `0` 按 `300s` 处理，防止空闲 WebSocket 永久占用连接配额）。长连接仍受外层控制会话存活及撤销约束（[YARP 超时](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/yarp/timeouts?view=aspnetcore-10.0)）。
- **单次送达与无重放**：请求取消即释放请求额度；隧道、内层 TLS、虚拟连接和上游所有权均由租约统一执行一次结束。掉线、撤销、active 版本变化或宿主停止时清空受影响的虚拟队列、连接及上游池，不恢复旧会话。由于 YARP 不重试并不代表底层池没有内部重试，第一阶段使用 HTTP/1.1 并设置 `PooledConnectionLifetime=TimeSpan.Zero`，避免失效复用连接的内部重试路径；测试在上游收到 GET/POST 后主动中断，确认各仅一次送达（返回 `502`）。代价是每次普通请求新建上游 TCP/TLS，后续若恢复复用须单独评审无重放证据（[连接寿命](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.socketshttphandler.pooledconnectionlifetime?view=net-10.0)）。

## 8. 集中配置、能力与激活

配置模型、校验、v5 协议及 HTTP 运行时接入均已实现。脱敏示例见 [http-client.example.json](../../config/examples/http-client.example.json)，HTTP 通道默认禁用；配置校验通过不代表转发已经可用。实现中以 `HttpProxyOptions` 为准：`hostMode`/`hostValue`、`originMode`/`originValue` 与限额字段均在 `http` 下平铺。

| 字段 | 实际含义 |
|---|---|
| `channel.applicationProtocol` | `raw`（缺省）或 `http`；`http` 必须 `transportProtocol=tcp` 且互访强制 `peerRoutingPolicy=relayOnly` |
| `channel.http.publicEntryScheme` / `peerEntryScheme` | 分别为 `http` / `https`，仅在对应访问模式下生效 |
| `channel.http.publicAllowedAuthorities` / `publicAllowedOrigins` | 公网精确允许入口 authority / Origin；公网通道的 Origin 列表必须非空 |
| `channel.http.peerAuthorityHost` / `peerAllowedOrigins` | 解析到 IPv4 loopback 的本机 DNS 名称或 `127.0.0.1`；允许 `entry` 派生已确认映射 scheme/host/port；列表必须非空 |
| `channel.http.certificateRef` / `upstreamTrustRef` | 目标 Agent 受限部署资源 ID；仅引用，不下发私钥或 CA 私密材料 |
| `channel.http.upstreamScheme` / `upstreamAuthority` | 固定 Web 上游 scheme 与逻辑 authority；物理地址沿用 `targetHost`/`targetPort` |
| `channel.http.hostMode` / `hostValue`、`originMode` / `originValue` | 两种入口共享的 Host / Origin 转换规则 |
| `channel.http.maxRequestBodyBytes` / `maxRequestHeaderBytes` / `headerTimeoutSeconds` / `activityTimeoutSeconds` / `webSocketActivityTimeoutSeconds` | 请求体 `1–1 GiB`、头 `1–64 KiB`、头超时 `1–300s`、普通活动 `1–3600s`、WS 默认 `300s`（范围 `0–86400`，公网禁止 `0`） |
| `channel.http.maxWebSocketConnections` | `0` 表示沿用通道连接上限；正数单独限制并发 WebSocket，且不得超过该上限 |
| `channel.http.stripRequestHeaders` | 在内置 `Forwarded`、`X-Forwarded-*` 与四项客户端 IP 头之外再删除的精确头名称，最多 32 个 |
| `mapping` 派生字段 | 应用模式、peer scheme、URL host、实际绑定端口、策略版本；不重复手工维护目标策略 |

配置下发、兼容矩阵与重启激活规则：

- **最小暴露下发**：目标 Agent 快照包含完整 HTTP 策略与资源引用；访问方只得到授权映射、模式、peer scheme/authority、版本与既有密钥/目标身份，不接收 Web 上游凭据或入口私钥。上游凭据仍由目标应用验证，不增加静态 `Authorization` 注入。控制连接在两种模式下都要求启用 TLS。
- **协议 v5 边界**：协议 v5 显式加入 HTTP 能力、快照表示、`Open`/`PeerOpen` 的 `httpIngress` 上下文与 readiness；一次性数据绑定版本必须匹配会话。目标收到 HTTP mode 绝不走旧 socket 直连分支，客户端能力不可由 `AgentVersion` 文本推断。快照摘要和互访证明加入 HTTP 模式与策略版本域；旧版本序列化剥离新增字段及不支持的通道/映射，保留旧摘要形状（[ADR-0025](../adr/0025-v3-client-compatibility.md)）。

| Server / Agent 组合 | raw TCP/UDP | HTTP |
|---|---|---|
| 新 Server + 旧 v3/v4 Agent | 按既有版本矩阵继续支持 | 不下发 HTTP 通道/映射，管理状态显示能力不足，无静默 raw 降级 |
| 新 Server + 新目标 Agent | 继续原能力 | 普通入口可用，需匹配策略/readiness/资源 |
| 新 Server + 新访问方和目标 Agent | 继续原能力 | 加密互访可用（强制 `relayOnly`），双方模式/版本匹配 |
| 互访任一 Agent 无 HTTP 能力 | 既有 raw 不受影响 | 拒绝 HTTP 映射，不回退明文或普通入口 |
| 旧 Server + 新 Agent | 不在本轮承诺自动版本降级 | 明确不支持；升级顺序为先 Server 后相关 Agent |

- **重启激活与状态机（`HttpStatus`）**：通道策略仅由 Server 管理；Agent 重连取得 desired 快照，但 HTTP 宿主在该 profile 的 Worker 创建后首次快照激活其策略与资源，不做热加载。运行中收到新的 HTTP 策略、通道禁用或移除时，先把该宿主移出表，再停止其 `WebApplication` 并释放 `HttpMessageInvoker` 与证书，然后置 `restart_required`。宿主表的准备与接入加锁；对已释放宿主的后续接入返回协议错误或 I/O 失败，不泄漏未处理的 `ObjectDisposedException`。Agent 通过 `HttpStatus`（`type=23`）上报 desired `policyHash` 及 `ready` / `resource_unavailable` / `restart_required`：
  - `ready`：指定 `policyHash` 的入口宿主已激活；
  - `resource_unavailable`：入口证书、信任材料或宿主加载失败（仅隔离受影响 HTTP 通道并报告具体类别，不自动换证书或关闭 TLS）；
  - `restart_required`：desired 与运行中冻结策略不一致或已撤销，须重启目标 Agent 后重新激活；`ConfigAck` 只表示收到配置，不等同于 HTTP 就绪。
- **显式重建与禁止项**：互访入口 scheme/名称/策略变更需要访问方重启激活映射；端口冲突轮换沿用既有机制，新端口与 `entry` 上下文确认前不接入 HTTP。Agent 本机页面既有停用/启用或导入替换会重建该 profile 的 Worker，同样完成显式激活；普通控制重连不重建 HTTP 宿主，不新增热更新。HTTP 禁止 UDP、禁止关闭互访加密、禁止 `preferDirect`（强制 `peerRoutingPolicy=relayOnly`），也不得把 `EndToEndEncryptionEnabled` 当作普通公网隧道 TLS。配置变更以校验 → 备份 → 重启 → readiness 验证生效，见 [HTTP 运维说明](../operations/http-reverse-proxy.md)；管理页面只扩充只读模式/状态/URL，不增加 HTTP 策略写入接口。

## 9. 故障、流量与日志

- **错误码归属**：Server 不生成 HTTP 错误——Agent 离线、能力或 readiness 不足、建立失败或 ACL 拒绝在 TLS/HTTP 处理前直接断开连接，不得把明文 `503` 写入 HTTPS 字节流。目标 Agent 的 Kestrel/YARP 返回非法头 `400`、Host 不允许 `421`、来源拒绝 `403`、请求体越界 `413`、请求配额满 `503`、Web 上游连接或 TLS 失败 `502`、上游超时 `504`；响应已开始或协议升级后只能中断流。入口证书或 TLS 握手失败按 TLS 错误关闭。
- **流量计数**：Server 沿用普通隧道与互访帧载荷字节计数——公网 HTTPS 含浏览器 TLS 开销，互访 HTTPS 包含两层 TLS，均不等同于 Web 正文大小。目标 Agent 按请求记录状态码、耗时、取消、通道、tunnel `connectionId`、`callerClientId`/`mappingId`，不增加未实现的 Server HTTP 聚合计数；多个请求共享隧道时不混淆请求来源。HTTP 详细状态在 Agent 脱敏日志与只读状态中提供，Server 不为聚合而解密或接收正文。
- **日志脱敏与只读视图**：关闭默认完整 URL、查询串与请求头日志；严禁记录 `Authorization`、`Cookie`、密钥、证书私钥、请求/响应正文或 WebSocket 载荷。新模式在两端只读视图明确标识 `http`/`https`、实际可用 URL、加密状态、能力与 desired/active/readiness，不能仅凭 TCP 在线就宣称 HTTP 可用。

## 10. 验证门槛与未覆盖范围

核心验证门禁如下（当前本机执行证据与已通过项见 [验证记录](../testing/http-reverse-proxy-verification.md)，部署指南见 [运维说明](../operations/http-reverse-proxy.md)）：

1. 真实普通/互访授权 `Stream` → 自定义 Kestrel Transport，保证无本机旁路、无前导/预读字节错误、无跨通道/profile 上下文串线；覆盖多请求、队列满、取消、EOF/半关闭与停止释放。
2. 公网 HTTP/HTTPS 与互访 HTTP/HTTPS 四组合；捕获 Server 中继的 HTTPS 与互访业务密文，证明 TLS 终止在目标 Agent、互访不可降级且强制 `relayOnly`；验证公网来源与 mapping 上下文抗替换。
3. 浏览器入口证书、loopback 名称解析、动态端口/`entry` 派生；验证内层 Agent 身份、浏览器入口和 Web 上游信任三者独立，以及 SNI/Host/逻辑 URI 与错名/过期/未知 CA 拒绝。
4. 两种入口的 Host/Origin/转发头负例、`ws`/`wss` 子协议、关闭、嵌套 TLS、SSE、慢读写、上传与请求重放计数；真实 Web 应用 CSRF、登录、跳转、Cookie 与安全上下文。
5. 新旧 Agent 版本矩阵、快照摘要、HTTP 域分隔访问证明、策略 `restart_required`/`HttpReady` 与端口轮换；审计失败、配额满、掉线、池过期与故障清理。
6. Windows/Linux Server 与 Windows/Linux/macOS（Intel/Apple Silicon）两侧 Agent；评估引入 Kestrel/YARP 后的发布体积、ASP.NET Core 运行时依赖与内存预算。

真实业务 Web 登录/CSRF/跳转/Cookie、长期容量压测及实际生产网络抓包仍需在目标环境验证，不能用本机 echo 或跨平台 CI 替代。需求中 A85–A91 的证据覆盖与缺口分别记录，不自动将需求标为 `Done`。
