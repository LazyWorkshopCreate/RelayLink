# Agent P2P 直连与中继回退

文档 ID：DES-011\
状态：已实现（已通过自动化矩阵、跨主机局域网与跨太平洋公网打洞实测；不可达及对称型 NAT/受限出口自动回退同模式中继）\
版本：v1.1.0\
更新日期：2026-11-29\
调研日期：2026-11-27

## 1. 范围与实现概览

在两端均运行 Agent 的授权互访场景中，Server 始终掌握映射授权、准入控制与配额管理。若两端直连可达，业务流量在两个 Agent 之间直接传输；直连不可达时，自动经由同一台 Server 回退中继，并严格沿用目标通道配置的加密模式。以 RDP 为例，调用方始终连接本地回环地址 `127.0.0.1:<port>`，由目标 Agent 拨号内网目标端口。

```mermaid
flowchart LR
    A[访问方 Agent] <-->|"直连：加密 QUIC 1.3 或明文 ICE-TCP"| B[目标 Agent]
    A <-->|"回退：TCP 数据隧道"| S[RelayLink Server]
    S <-->|"回退：TCP 数据隧道"| B
```

首期能力已按 [ADR-0043](../adr/0043-peer-direct-with-relay-fallback.md) 在 `v0.1.0-rc.18` 落地实现：

- **控制面协议与能力协商**：v5 控制面新增帧 `PeerDirectStart (42)` 至 `PeerDirectClosed (52)`；`Register` / `RegisterAccepted` 显式协商 `peerDirectQuicReady`、`peerDirectPlainTcpReady` 及策略快照 `peerDirectPolicy`。旧端或缺少对应能力的组合继续走原有中继。
- **配置与选路模式**：通道默认 `peerRoutingPolicy = "relayOnly"`；仅 `authorizedClientsOnly=true` 且 `applicationProtocol="raw"` 的 TCP 与单播 UDP 通道支持开启 `"preferDirect"`。HTTP/HTTPS 与自动化回环通道强制 `"relayOnly"`。Server 通过 `peerDirect` 配置节控制 STUN 监听（可选）、探测窗口、租期与探测限流；Agent 通过本地 `peerDirect` 配置 `allowedCidrs`、`allowedPortRanges`、`allowedInterfaces` 与 `stunServers`。Agent 省略 CIDR 或端口列表时继承 Server 策略，配置列表时取精确交集；空 CIDR 列表拒绝私网，空端口列表拒绝全部探测端口。
- **加密与明文双路径**：加密直连（`quic_encrypted`）使用复用到同一 UDP 套接字的 QUIC 1.3（禁用 0-RTT 业务数据）+ 目标证书 SHA-256 指纹固定 + HMAC-SHA256 访问证明；显式关闭加密（`endToEndEncryptionEnabled=false`）时使用 ICE-TCP 双向绑定挑战 + 通道访问证明（`tcp_plaintext`）。
- **租约、防休眠与重启恢复**：Agent 采用包含系统挂起时间的单调时钟（Windows `TickCount64`、Linux `CLOCK_BOOTTIME`、macOS `CLOCK_MONOTONIC`）维护首租与续租；Server 通过 SQLite `direct_lease_occupancy` 在首租签发前持久化占用，重启后保守等待完整最大租期再结清恢复（`server_restart_lease_expired`）。
- **管理面与可观测性**：AdminWeb 与 AgentWeb 展示 `优先直连`、`直连 QUIC`、`直连 TCP` 及审计 `transportPath`，审计按访问方单调 `reportSeq` 去重统计直连字节数。

| 入口场景 | 当前实现行为 |
|---|---|
| 加密授权 raw TCP，选 `preferDirect` | 两端具备 `peerDirectQuicReady` 时探测并建立 QUIC 1.3 直连；任一端无能力或候选用尽时自动回退加密中继 |
| 加密授权单播 UDP，选 `preferDirect` | 按来源建立独立会话；直连在 QUIC 可靠流上以 4 字节长度封装转发报文，回退沿用加密 UDP 中继 |
| 明文授权 raw TCP，选 `preferDirect` | 通过双端绑定认证的 ICE-TCP 直连传输业务字节；不可达时回退明文 TCP 中继 |
| 明文授权单播 UDP，选 `preferDirect` | 每来源会话在独立 ICE-TCP 直连上以 4 字节长度封装传输报文；不可达时回退明文 UDP 中继 |
| 授权 HTTP/HTTPS、自动化管理通道 | 强制内层 TLS 加密并强制 `relayOnly`；HTTP/HTTPS 保留入口上下文证明与 Host/Origin 策略 |
| 云端应用或公网浏览器连接 Server | 由 Server 接入并经既有隧道转发（无访问方 Agent 参与协商） |

## 2. 控制帧与 7 步建连状态机

v5 直连控制帧全部经已认证的控制 TLS 会话传输。`rc.18` 使用 `42–52`，随后加入的 `PeerDirectLeaseAck (53)` 只由注册时声明该能力且收到首租确认要求的 Agent 发送。

| 帧 ID | 名称 | 方向与职责 |
|---|---|---|
| `42` | `PeerDirectStart` | Server→双端：下发 `PeerRelayBinding`、`attemptSeq`、`directMode`、`serverChallenge`、探测/租期参数、短期绑定密钥（明文）或目标指纹（加密） |
| `43` | `PeerDirectCandidates` | 双端→Server→对端：交换本次尝试收集的合法 IP/端口候选与 ICE 凭据 |
| `44` | `PeerDirectReady` | 双端→Server：上报绑定同一实际传输连接的 `handshakeId` 与 `directPath` |
| `45` | `PeerDirectLeaseGrant` | Server→双端：持久化起始审计与 `direct_lease_occupancy` 后授予首租或续租（含 `leaseId`、`serverNonce`） |
| `46` | `PeerDirectPrepare` | Server→目标：双方确认首租后，携带随机 `preparationId` 允许目标拨号业务端点 |
| `47` | `PeerDirectTargetReady` | 目标→Server→访问方：目标拨号或 UDP 套接字就绪后经 Server 控制面通知访问方开始交付业务数据 |
| `48` / `49` | `PeerDirectCancel` / `PeerDirectCancelAck` | 双向确认同次直连尝试在放行前安全取消，并报告是否曾拨号目标 |
| `50` | `PeerDirectLeaseRenew` | 双端→Server：带单调 `renewalSeq` 申请续租，访问方附带 `reportSeq` 与分方向累计字节数 |
| `51` / `52` | `PeerDirectRevoke` / `PeerDirectClosed` | Server 主动撤权或端点上报直连关闭及最终字节统计 |
| `53` | `PeerDirectLeaseAck` | 声明能力的 Agent→Server：确认收到对应 `leaseId` 首租 |

### 建连流程

1. **授权**：访问方提交 `requestId` 与 `mappingId`。Server 从已认证会话确定调用方，核对映射、目标通道、加密模式、双方在线与配额后分配 `connectionId`（直连与回退共用该逻辑连接和配额）。仅当双方均支持目标通道直连模式时启动直连协商。
2. **发现地址**：双方经控制 TLS 交换本次候选与短期 ICE 凭据。加密路径收集 UDP 候选，并可从拟用于 QUIC 的同一 UDP 套接字向 Server 托管的 RFC 8489 STUN 服务探测公网反射地址；明文路径独立收集 TCP 候选。控制连接源端口与异种协议端口均不得充当数据候选（[RFC 8489](https://www.rfc-editor.org/rfc/rfc8489.html)）。
3. **检查可达性**：仅探测与当前模式匹配的候选，受次数与时间窗预算限制。同局域网可按策略使用私网候选，可达、无作用域的原生 IPv6 与 IPv4 均可参与，缺省使用双栈套接字。配置 `allowedInterfaces` 后，被动 TCP 和 QUIC 绑定所选网卡的地址，主动明文 TCP 按候选地址族绑定允许的本机地址。明文路径支持 ICE-TCP 主/被动候选配对，双方均无可达被动端时回退（不以跨平台 TCP 同时打开为前提；[RFC 8445](https://www.rfc-editor.org/rfc/rfc8445.html)、[RFC 6544 §3](https://www.rfc-editor.org/rfc/rfc6544.html#section-3)）。
4. **验证对端**：加密路径在选定 UDP 地址对上握手 QUIC 1.3（校验目标证书 SHA-256 指纹并在流内校验访问密钥 HMAC 证明）；明文路径在选定 TCP 连接上完成短期绑定密钥挑战与通道访问证明。两者均绑定双方身份/角色、会话、映射、通道、协议、加密模式、`connectionId`、`attemptSeq` 与随机挑战。双方声明 `DirectAuthV2` 时，证明与握手 ID 使用含 `MappingId` 的长度前缀转录。兼容端继续使用原版转录（[ADR-0011](../adr/0011-client-level-e2e-identity.md)、[RFC 9001](https://www.rfc-editor.org/rfc/rfc9001.html)）。
5. **核对同一条已认证连接**：每次尝试仅允许一条传输连接完成认证。双方生成新随机挑战并将按角色排序的挑战与授权上下文算作同一 `handshakeId`，绑定到底层实际 QUIC/TCP 连接及双向流且终身不换绑。两端分别发送 `PeerDirectReady (44)`。同一角色更换 `handshakeId` 或双方不一致时立即关闭并终止，不回退。
6. **首租确认后才允许拨号**：Server 串行复核授权与配置版本，在同一 SQLite 事务提交起始审计与 `direct_lease_occupancy` 占用后下发 `PeerDirectLeaseGrant (45)`。Server 等待所有声明首租回执能力的端点确认并复核授权。`rc.18` 端沿用控制流顺序。Server 随后发送 `PeerDirectPrepare (46)` 允许目标拨号 TCP 或准备 UDP 套接字（重复指令不重复拨号；单侧收到首租时目标零拨号；[ADR-0013](../adr/0013-sqlite-audit-gate.md)）。
7. **确认业务目标就绪**：目标准备完成后发送 `PeerDirectTargetReady (47)` 回显一次性 `preparationId`，经 Server 核对并转发至访问方。访问方仅在与本地状态及未过期首租一致时才交付业务字节或移交 UDP 队列。数据通道首字节不推进握手状态；目标拨号失败或撤权时关闭连接。

业务 TCP 连接独占一条 Agent 间可靠流（QUIC 禁用 0-RTT 业务数据；明文使用已认证 TCP 连接），保留有界背压与单向半关闭。业务空闲按有效数据活动计时，传输层保活不计入业务空闲（[RFC 9000](https://www.rfc-editor.org/rfc/rfc9000.html)）。

## 3. 明文直连认证边界与单播 UDP 直连

### 明文直连的认证与可见范围

尝试明文直连时，Server 经控制 TLS 下发本次尝试专用的短期绑定密钥（`ephemeralBindKey`）。两端在选定 TCP 连接上按调用方/目标方角色双向完成随机挑战应答，目标方同时校验通道 `accessSecret` 的 HMAC-SHA256 证明（独立用途前缀）。短期密钥不在明文链路传输，仅消费一次。被动监听端只在本次探测窗口内开启，限制未认证并发 accept 数（`maxUnauthenticatedPlaintextTcpAccepts`，默认 16），选路结束后立即关闭监听与未选连接。明文业务与 ICE 检查共用连接，按 [ICE-TCP 分帧规则（RFC 6544 §10）](https://www.rfc-editor.org/rfc/rfc6544.html#section-10) 区分 STUN 与应用字节。

需注意：挑战应答仅保护建连授权；RelayLink 不对明文业务流提供机密性或抗篡改保护，网络路径观察者可读且主动中间人可改写载荷。仅当直连与回退路径均受网络隔离保护，或业务协议自身提供端到端加密与认证时，才应启用明文优先直连（[ADR-0016](../adr/0016-optional-peer-traffic-encryption.md)）。

### 单播 UDP 直连

- **会话与首包排队**：本机 UDP 入口按来源 IP/端口隔离会话，每来源独占一个 `connectionId`、一条 QUIC/TCP 连接与一个目标 UDP 套接字。建立期间首包与后续报文进入同一 `32`-报文有界队列，满时丢弃新报文；若放行前切回中继，由最终路径一次性接管该队列，绝不双路径重复投递首包。
- **封装与空闲回收**：直连流沿用 **4 字节大端长度 + 0–65507 字节载荷**（0 表示有效空报文）；长度越界或截断立即结束会话。任一方向成功转发完整报文即刷新 `udpIdleTimeoutSeconds`；UDP 无半关闭。见 [REQ-001L](../requirements/2026-10-05-udp-forwarding.md)。
- **可靠流取舍**：两种直连均使用可靠流以复用报文编解码并避开 `.NET 10 System.Net.Quic` 未公开 RFC 9221 `DATAGRAM` 接口及路径 MTU 拆包限制（[.NET 10 QuicConnection](https://learn.microsoft.com/en-us/dotnet/api/system.net.quic.quicconnection?view=net-10.0)、[RFC 9221 §5](https://www.rfc-editor.org/rfc/rfc9221.html#section-5)）；代价是单来源路径丢包时存在重传队头阻塞。

## 4. 回退状态机、租约恢复与探测预算

### 何时允许回退

| 情况 | 本次连接处理 |
|---|---|
| 通道设为 `relayOnly`、旧端未声明直连能力、缺本机依赖（如 `libmsquic`）或无合法候选 | 双方支持该业务协议时从一开始直接走中继；任一端不支持协议则拒绝 |
| 本模式候选用尽，直连在认证放行前确认不可达 | 双方控制会话有效、经 `PeerDirectCancel`/`CancelAck` 确认取消且无认证失败时，转入同加密模式中继（探测消耗建立预算的一部分） |
| 固定指纹不符、访问证明错误、授权/配置变更、握手冲突、审计失败 | 立即终止请求，目标零拨号，**严禁回退中继** |
| 已授予首租、放行结果不确定、目标拨号失败或业务建连后断线 | 结束逻辑连接并丢弃残留队列（TCP 由应用重连，UDP 由下一新报文触发新会话）；跨路径不重放已发字节或旧报文 |

高延迟或并发场景下，状态机通过线程安全 `disposed` 标记与 `SafeCancel` 保证尝试清理释放与超时/撤权竞态不引发 `ObjectDisposedException` 或控制会话重连。

### 撤权、挂起感知租约与重启占用恢复

- **撤权**：禁用客户端、删除映射、通道配置变化或管理员强制断开时，Server 先取消待放行并停止续租，再发 `PeerDirectRevoke (51)` 通知两端立即关闭本地业务套接字与对端直连传输。Server 在两端都确认关闭或最后一份已发送租约的保守期限到达后释放连接配额。关闭审计持久化失败时单独重试。（[ADR-0009](../adr/0009-revoke-connections-on-channel-change.md)）
- **挂起感知单调时钟**：每端在发送首个 `PeerDirectReady` 前用包含系统挂起时间的单调时钟（Windows `TickCount64`、Linux `CLOCK_BOOTTIME`、macOS `CLOCK_MONOTONIC`）记录起点，首租与每次续租均以此校验本地期限；两端机器无需时钟同步。系统恢复后在转发读取与写入之间复核期限，作废的租约不能被迟到续租恢复；无法保证该语义的平台不声明直连能力。
- **SQLite 重启占用恢复**：Server 在首租签发前于同一事务写入起始审计与 `direct_lease_occupancy`（含实例 ID、连接 ID、客户端/会话、通道、占用额度与冻结的最大租期）。单实例 Server 重启后，在接纳共用额度的新连接前先重建全局/客户端/通道占用，并从新实例确认旧实例停止签发的本地单调时刻起保守等待每条记录的完整最大租期及误差裕量，到期后以 `server_restart_lease_expired` 幂等释放并写唯一结束审计。
- **计量与界面**：直连由访问方在 `PeerDirectLeaseRenew (50)` 与 `PeerDirectClosed (52)` 中上报分方向累计字节并按 `reportSeq` 去重；只有最终上报的序号更大且两方向计数均单调时，才将最终计数标为完整。其余情况保留最近的有效计数，并将缺失尾部标为未知。AdminWeb 与 AgentWeb 展示 `优先直连`、`直连 QUIC`、`直连 TCP` 与审计 `transportPath`（见[流量与审计设计](audit-and-traffic.md)）。

### 探测目的地白名单与跨会话预算

发起探测的 Agent 在发出首个 UDP 探测或 TCP 连接前强制执行策略检查：

- **目的地白名单**：仅接受 IP 字面量（先还原 IPv4 映射的 IPv6 地址）；拒绝规则优先，默认屏蔽未指定、回环、广播、组播、链路本地（含带作用域 IPv6）及本站排除端点。STUN 客户端验证回复来源与事务标识。当前 Server 只转发与提交方控制连接观测 IP 相符的公网候选，控制与数据出口不同的情况可能回退；私网直连须命中站点独立配置的 `allowedCidrs`、`allowedPortRanges` 与 `allowedInterfaces`（网段重叠无法归属时跳过；对端上报信息不能扩大本地许可）。
- **跨连接预算**：按已认证对端身份（`maxProbesPerMinutePerPeer` 默认 60、`maxConcurrentProbesPerPeer` 默认 8）与规范化目的 IP（`maxProbesPerMinutePerDestIp` 默认 30、`maxConcurrentProbesPerDestIp` 默认 4）跨连接扣减；更换 `connectionId`、重连或换端口不能重置预算。开始前即无合格候选时保持零探测并可由 Server 授权同模式中继（[RFC 6544 §12](https://www.rfc-editor.org/rfc/rfc6544.html#section-12)）。

## 5. 兼容性、实测边界与验收矩阵

Linux 加密 QUIC 直连依赖本机 `libmsquic`；缺少 `libmsquic` 时 Agent 自动将 `peerDirectQuicReady` 降级为 `false`，仍可独立声明 `peerDirectPlainTcpReady` 或走加密中继（[.NET QUIC 依赖](https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/quic/quic-overview)）。v3/v4 旧端由 `JsonProtocolSerializer` 自动剥离直连策略字段；缺省直连能力的 v4+ 端走同模式 UDP/TCP 中继；任一端为 v3 时拒绝 UDP（[ADR-0025](../adr/0025-v3-client-compatibility.md)）。

### 已验证范围与诚实边界

以下能力已在对应发布基线完成验证（详细数据见[验证状态](../testing/verification-status.md)）：

- **自动化回归**：.NET Release 单元测试 **404/404**、开启 Peer TLS 的真实进程集成测试 **137/137**、AdminWeb **20/20**、AgentWeb **9/9** 全部通过。
- **跨主机局域网验收（Windows ↔ Ubuntu 24.04，`libmsquic 2.6.4`）**：验证 `direct_quic` 与 `direct_tcp` 下的 TCP 及 `0/1/32769/65507` B 单播 UDP（Server 数据端口转发字节为 `0`）、实时管理员撤权及禁用 `allowedCidrs` 后的同模式自动回退。
- **跨区域公网打洞实测（东京 Ubuntu 24.04 ↔ 硅谷 Ubuntu 26.04，`libmsquic 2.6.4`）**：防火墙仅放行控制/数据与 STUN UDP 端口、未放行临时高端口的条件下，完成跨太平洋 `direct_quic` TCP 与单播 UDP（`0/1/32769/65507` B）真实打洞直连、未放行入站的明文 `tk-p-tcp` 自动回退中继及实时管理员撤权。
- **代理/受限 NAT 回退实测（本地 Windows → 硅谷/东京）**：经代理出口无法保持 UDP 映射时，在探测超时窗口内零异常自动回退至内层 TLS 中继，控制连接保持零重连。
- **诚实边界**：对于两端均无锥形映射的对称型 NAT 或完全禁止 UDP 出口的网络，系统按设计在探测预算内自动回退至同加密模式中继，不保证 100% 穿透。

| 场景 | 验收目标 |
|---|---|
| 加密/明文 × TCP/单播 UDP × 直连/回退 | 八种组合逐项核对机密性/可读性、审计 `transportPath` 与先审计后放行 |
| 缺省加密、HTTP/HTTPS、自动化管理通道 | 保持默认加密；后两类强制 `relayOnly` 与内层 TLS，禁止明文或直连 |
| 明文候选用尽但 UDP 可达、缺能力、跨模式重放 | 不越权复用其他模式通道；错证/重放零回退且目标零拨号；模式切换即时撤销 |
| 局域网、IPv6 与双独立 NAT 打洞 | 核对选中候选类型与双向大流正确性；直连时 Server 数据端口零业务字节；半关闭尾包完整 |
| 单播 UDP 并发、首包排队与丢包回退 | `0/1/32769/65507` B 边界与双来源隔离；回退不重复投递首包，32 队列溢出丢新包 |
| 禁用 UDP、受限 NAT 与 STUN 不可用 | 仅探测允许协议；不可达时预算内转入同模式中继，目标业务仅准备一次 |
| 混合版本（v3/v4/旧 v5）兼容性 | 缺直连能力走同模式中继；v3 拒绝 UDP 并保留 TCP 回归与旧快照摘要 |
| 错指纹、错证明、重放与起始审计失败 | 逻辑连接拒绝且目标零拨号，明文与中继均不可绕过 |
| 探测超时/就绪竞态、放行丢失与中途断线 | 至多一条选定路径与一次业务拨号，零字节重放，任务与配额清理无泄漏 |
| 撤销映射、手断、静默分区与 Server 重启 | 已知断线即时关闭，静默分区在租期上限内停止；其他服务端配置项隔离不受影响 |
| 单侧首租、超期迟到与系统挂起越过租期 | 未双确认不下发 `PeerDirectPrepare`；过期指令唤醒后绝不拨号或取包 |
| 多候选同时可达并交叉交换 `Ready` | `handshakeId` 不符即拒绝，目标零拨号且无中继回退；重复回执幂等 |
| 目标拨号失败、旧就绪字节与控制面迟到 | 访问方不发业务字节、不移交 UDP 首包；仅当前有效确认后交付提前问候数据 |
| 禁用地址（回环/链路本地/重叠私网）与跨连接刷探测 | 被拒地址零出站包；跨连接按对端身份与目的 IP 持续限流，不受换连接/换端口重置 |
| 全局 `MaxConnections=1` 静默分区后连续重启 | 保守租期内新申请拿不到旧额度；到期后写唯一终态 `server_restart_lease_expired`，缺失字节标未知 |
| 一端报不可达而另一端报认证失败或未确认取消 | 立即终止逻辑连接，禁止回退；仅双方确认取消且无认证错误时允许回退同模式中继 |
