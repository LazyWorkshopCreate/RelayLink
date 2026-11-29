# UDP 转发使用指南

文档 ID：OPS-002\
状态：Active\
版本：v1.3.0\
更新日期：2026-11-29

## 版本与适用范围

RelayLink 支持在普通云端入口和客户端授权互访上转发**单播 UDP** 报文。早期 [v0.1.0-rc.8 发布说明](../releases/v0.1.0-rc.8.md)（`rc.8`）尚未包含 UDP 扩展；使用 UDP 转发需部署支持线协议 `v4` 及以上的同代组件，不能将站点文档更新视为二进制安装包已自动更新。

当前 Server 同时兼容 `v3/v4` 与 `v5` 线协议，允许先升级服务端并保留旧 `v3` Agent 的 TCP 能力；UDP 转发要求参与通道的相关 Agent 均达到 `v4` 或更高版本。`v3` Agent 不接收 UDP 通道或互访映射，涉及旧端的 UDP 请求会被拒绝。若仍从早期版本迁移，请注意 `v0.1.0-rc.9`（`rc.9`）重传构建版纳入了 v3 兼容修复（此前同名包仍拒绝 v3），务必重新下载并核对最新 `SHA256SUMS`。旧通道 JSON 省略 `transportProtocol` 时仍默认 TCP。需要为授权互访 UDP 开启可选 P2P 直连（`preferDirect`）时，Server 与双端 Agent 须升级至支持 `v5` 直连协商的版本（`v0.1.0-rc.18` 及以上）。技术设计见 [UDP 转发设计](../design/udp-forwarding.md) 与 [P2P 直连与中继回退设计](../design/peer-direct-and-relay.md)，实测证据见[验证状态](../testing/verification-status.md)。

## 创建普通 UDP 通道

1. 按[安装与使用指南](installation-and-usage.md)准备 Server 和 Agent，确认目标 Agent 在线，并能访问目标 UDP 服务。
2. 在服务端管理页创建或编辑通道，选择 `UDP`（`transportProtocol: "udp"`），填写 Agent 所在网络可达的固定目标主机和端口。不要将 TCP 服务的端口直接当成 UDP 服务使用。
3. 填写服务端业务监听地址和端口，配置来源 IP 安全组。TCP 和 UDP 可使用相同数值端口；同协议的监听冲突会被拒绝。
4. 设置 `udpIdleTimeoutSeconds`，默认 `60` 秒，允许 `1–3600` 秒。应用向服务端的业务端口发送 UDP 报文，回包返回原调用来源。

每个来源 IP 和端口形成独立会话，目标看到 Agent 的 socket 地址，不能得到调用方原 IP。目标 socket 初始化成功只说明本机解析和准备完成，不证明目标服务在线或可达。

## 使用客户端授权互访

在服务端创建 UDP 目标通道和访问映射；通道及授权仍由服务端管理。访问方在 Agent 本机页面找到标为 UDP 的回环入口，应用向该 `127.0.0.1:<端口>` 发送 UDP，而非建立 TCP 连接。

入口协议和空闲超时继承目标通道。本机端口仍由访问方 Agent 分配并持久化。互访默认使用内层 TLS（`endToEndEncryptionEnabled = true`），Server 中继密文；管理员明确关闭通道加密（`endToEndEncryptionEnabled = false`）时才采用认证后的明文中继。协议切换或实际配置变化会撤销旧会话并重建相关入口。

### 可选开启 P2P 优先直连（v0.1.0-rc.18）

授权单播 UDP 通道默认保持 `peerRoutingPolicy = "relayOnly"`（全部流量经 Server 中继）。管理员可在 `authorizedClientsOnly = true` 且 `applicationProtocol = "raw"` 的 UDP 通道上显式开启 `peerRoutingPolicy = "preferDirect"`：

- **加密直连（默认开启加密时）**：每个来源会话独占一条直连 **QUIC 1.3** 可靠双向流，保留 4 字节大端长度封装与 `0–65507` 字节报文边界，执行目标证书指纹固定与 HMAC-SHA256 访问证明。Linux 上加密 QUIC 直连依赖本机安装 **`libmsquic`**；缺少 `libmsquic` 时 Agent 自动将 `peerDirectQuicReady` 降级为 `false`，通道自动沿用加密中继。
- **明文直连（显式关闭加密时）**：每个来源会话在通过双端绑定认证与访问证明的 **ICE-TCP** 直连上以长度封装传输完整 UDP 报文。
- **自动同模式回退与真实边界**：当对端缺少直连能力、探测候选不可达（例如双对称 NAT、禁 UDP 出口或未在 `peerDirect.allowedCidrs` 中许可私网地址）、或探测超时时，只要双方控制会话健康且尚未放行，系统在探测预算内自动回退到**同加密模式中继**，并将排队中的首包及后续报文一次性移交给选定路径（不重复投递首包）。若是在认证阶段失败则直接终止请求，不回退；直连放行后若中途断线，会话关闭并清理，由空闲回收后的下一个新报文重新触发授权建连，两条路径之间不重放旧报文。

## 网络与安全

| 入口 | 防火墙协议 | 说明 |
|---|---|---|
| Agent 控制与数据连接 | TCP | 继续使用原有端口（默认 `7443/tcp`、`7444/tcp`），普通转发及中继不新增公网 UDP 数据入口 |
| 可选 P2P 直连探测 / STUN | UDP / TCP | 仅在启用 `preferDirect` 时使用：如开启 Server 托管 STUN 需放行对应 UDP 端口；直连数据面在加密模式走 UDP/QUIC、明文模式走 ICE-TCP |
| Server 普通 UDP 业务端口 | UDP | 仅允许需要的业务来源，并配置应用层安全组 |
| 访问方 Agent 的本机业务入口 | UDP | 回环地址 `127.0.0.1:<端口>`，由访问方应用使用 |
| Agent 到目标服务 | UDP | 目标服务须允许 Agent 的出站来源 |

Linux [Docker Compose](../../deploy/docker/README.md) 采用 host 网络，业务端口不需要单独映射；自定义 bridge 网络须显式发布 `/udp`。普通 UDP 数据隧道不额外提供链路加密；敏感业务需要业务自身保护或默认加密的授权互访。安全组和防火墙不能替代业务身份认证。

## 报文、超时与排障

- 报文边界保留，支持零长度和最多 `65507` 字节载荷。每会话最多排队 `32` 个报文；队列满时丢弃新报文，不无限排队。服务端通道和仪表盘指标中的 `udpDroppedTotal` 累计这些丢弃，用来区分“应用没发”和“队列丢了最新报文”。
- 任一方向成功转发完整报文后刷新空闲时间（默认 `60` 秒）。超时会释放会话，下一个报文触发新会话；不恢复、重试或重放之前的载荷。
- 无论经由 Server 独立 TCP 隧道中继，还是经 `preferDirect` 的 QUIC / ICE-TCP **可靠流**转发，底层重传均会带来同会话内的队头阻塞（首期未使用 RFC 9221 QUIC DATAGRAM）。业务仍须自行处理超时、重试、丢包和重复，不承诺实时延迟或无损传递。
- 不支持广播、组播、通用服务发现或动态端口改写。UDP 1434 通道不等于 SQL Browser 命名实例自动发现；RDP UDP 的真实业务兼容性仍需目标环境验证。

没有回包时，依次确认应用使用 UDP、入口协议与端口正确、目标 Agent 在线、安全组和防火墙放行、Agent 可达固定目标。启用 `preferDirect` 时，可在管理台审计或日志中核对 `transportPath`（`direct_quic`、`direct_tcp` 或 `relay`），确认是直连成功、已回退中继还是被 `allowedCidrs` 策略过滤。仅看到会话已建立不能证明目标服务已经响应。进一步的封装、配额与生命周期说明见 [UDP 技术设计](../design/udp-forwarding.md)与[P2P 直连设计](../design/peer-direct-and-relay.md)。
