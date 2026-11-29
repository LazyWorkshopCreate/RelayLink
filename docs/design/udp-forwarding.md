# UDP 转发技术设计

文档 ID：DES-006\
状态：Draft\
版本：v1.4.0\
更新日期：2026-11-29\
调研日期：2026-10-05\
关联：[需求](../requirements/2026-10-05-udp-forwarding.md)、[ADR-0024](../adr/0024-udp-over-independent-tunnels.md)、[P2P 直连与中继回退](peer-direct-and-relay.md)

## 1. 传输与兼容

标准云端入口及默认互访（`relayOnly`）使用经 Server 配对的 TCP 数据隧道承载单播 UDP。自 `v0.1.0-rc.18` 起，授权互访单播 UDP 在开启 `preferDirect` 时也可通过 P2P 直连建立的可靠流转发：加密通道走复用同一 UDP 套接字的 QUIC 1.3 双向流，显式关闭加密时走双端认证的 ICE-TCP 流；直连不可达时自动回退至同加密模式的 TCP 中继。无论走中继还是直连可靠流，两者均沿用下文定义的 **4 字节大端长度帧**、`65507` 字节载荷上限、每来源 `32` 报文有界队列与 `udpIdleTimeoutSeconds` 空闲回收契约，具体直连协商、候选探测预算及回退状态机见[P2P 直连与中继回退](peer-direct-and-relay.md)。

中继路径保留 `NTP1` magic、控制与数据端口分离、独立隧道绑定及认证。线协议在 v4 引入 UDP 能力（v5 扩展 HTTP 与 P2P 控制面）。新版 Server 同时接受 v3、v4 与 v5，按首个注册帧锁定控制会话版本，响应使用同版本帧头：

- **v3 兼容边界**：v3 初始与更新快照排除 UDP 通道及 UDP 目标映射，序列化自动剥离新增 UDP 字段并按旧字段顺序计算配置摘要，保留 TCP 普通代理和新旧 Agent 间的 TCP 互访。
- **UDP 版本门禁**：UDP 仅在参与端均为 v4 及以上时放行；v1/v2、未知版本和连接内版本切换均被拒绝。
- **数据绑定一致性**：数据绑定必须与所属控制会话版本一致，错误版本不消耗一次性令牌。兼容策略见 [ADR-0025](../adr/0025-v3-client-compatibility.md)。
- **配置默认兼容**：JSON `schemaVersion` 不变；旧通道文件缺少增量字段时仍默认 TCP。普通 TCP 绑定后维持原始字节复制；UDP 在同一条已绑定 TCP 数据连接中使用报文封装。每来源会话独占一条数据隧道或直连流，不复用多个会话。

### 报文帧封装

UDP 应用记录固定为 **4 字节大端有符号非负长度 + 对应载荷**，有效载荷范围为 `0–65507` 字节：

- 长度 `0` 表示有效空报文，TCP/流 EOF 才是隧道结束信号。
- 读取长度越界或未读全载荷即终止该会话，绝不投递部分报文。
- 该应用记录内部不使用 `NTP1` `Data` 帧头。
- 互访中继时，应用记录写入访问证明完成后的 `FramedDuplexStream`（明文模式）或其上的 `SslStream`（加密模式）；外层 `Data` 的 `32 KiB` 上限不变，大报文可跨多个 `Data` 与 TLS 记录传输，在接收端重新组装完整记录后才发送单播 UDP。TCP 互访的业务半关闭记录不适用于 UDP。

### 快照同步与切换

`ChannelSnapshot` 下发 `transportProtocol` 与 `udpIdleTimeoutSeconds`；`OutboundMappingSnapshot` 从目标通道配置派生相同字段，不在映射 JSON 中重复保存。普通 `Open` 按当前配置版本解析协议；`PeerOpen` / `PeerOpenGranted` 携带协议字段，两端 Agent 对照各自快照拒绝不一致模式。目标通道协议或空闲超时变更时，Server 同时推送依赖它的访问方快照并重建对应本机入口；短暂快照不同步期间拒绝建立，绝不误将 TCP 字节解释为 UDP。

## 2. 会话与生命周期

`DatagramListener` 为每个入口持有一个独占绑定的 `UdpClient`，并以来源 `IPEndPoint` 为键维护有限会话表：

1. **首包登记**：收到首包后先创建并登记 `DatagramSession`，再写入有界队列并调用处理器。处理器同步抛出或异步任务失败时只取消并释放该来源会话，将异常交由宿主记录，其他来源继续正常收发。
2. **前置校验**：每会话拥有独立队列、取消令牌源（CTS）及目标 UDP socket。普通安全组与 Agent 在线检查在创建队列前执行，后续每份报文进入时再次检查来源规则。
3. **目标准备**：服务端和 Agent 沿用现有容量、待建立配额与审计门槛。目标 UDP socket 通过异步 DNS 解析选择首个 IPv4/IPv6 地址并执行 `Connect`，仅接收来自该目标地址/端口的回包。UDP `Connect` 仅表示本机 DNS 解析与 socket 初始化完成，**不证明目标服务在线或可达**，状态输出须按此语义理解；目标连接超时覆盖 DNS 解析与 socket 初始化阶段。

`DatagramRelay` 运行两个异步方向：一个从本机 UDP/队列读取并写入流，另一个从流读取完整应用记录并发送 UDP。空闲计时器从转发启动时开始计算，任一方向成功转发完整报文（含 0 字节空报文）即刷新。任一方向退出后立即取消另一方向并等待两任务结束：空闲超时正常结束，控制断线、撤权及服务停止按外部取消结束。UDP 没有半关闭。监听停止时取消所有入口会话；后台每秒清理已结束的队列与取消源；本机端口持久化文件（`<clientId>.ports.json`）仅记录映射端口，不记录载荷或会话。

## 3. 资源边界与观测指标

| 参数 / 机制 | 约束与实现行为 |
|---|---|
| 每来源队列容量 | 固定 **32** 个报文；队列满时丢弃最新报文，绝不无限排队 |
| 单报文载荷上限 | **65507** 字节（单会话排队载荷至多约 2 MiB，另含双向当前报文、socket 与框架缓冲） |
| 丢包统计与日志 | 服务端每丢弃一次递增该通道 `udpDroppedTotal`（展示于通道与仪表盘指标，不逐包刷警告）；Agent 本机入口同策略丢弃，最多每 30 秒记录一条累计警告 |
| 并发与限额 | 入口会话数受通道/客户端 `MaxConnections` 约束；转发建立任务受全局与待建立限额约束；不重试因满队列、离线、容量或 ACL 丢弃的报文 |
| Socket 发送缓冲 | RelayLink UDP socket 发送缓冲至少设为 **128 KiB**，避免 macOS 默认缓冲限制 `65507` 字节大报文（受系统上限约束，不修改系统全局参数） |
| 写入超时 | 默认 **30 秒**；普通服务端侧沿用 `blockedWriteTimeoutSeconds` |

- **计量口径**：普通通道流量累加实际 UDP 载荷字节（不含 4 字节长度头）；互访中继统计外层 `Data` 载荷（含应用头、访问证明及加密模式的 TLS 开销），`preferDirect` 直连按访问方上报去重计数。空报文的载荷字节计为 `0`。
- **审计与隐私**：连接列表与配额中的“连接”对 UDP 表示来源会话。审计复用 proxy/peer 起止事件与 `connectionId`，不记录 UDP 载荷。普通 UDP 与普通 TCP 同样不提供隧道加密；需保密时使用业务自身加密或授权互访内层 TLS / QUIC。

## 4. 运维约束与已知限制

- **端口放行**：业务入口防火墙须放行对应 UDP 端口；Server 控制（`:7443`）与数据（`:7444`）端口仍只放行 TCP（若开启 `preferDirect` 托管 STUN 或 QUIC 直连，另按[直连设计](peer-direct-and-relay.md)放行对应 UDP 端口）。Linux Docker Compose 使用 `host` 网络，无需新增每通道映射；若使用自定义 `bridge` 网络，须显式发布 `/udp`。TCP 与 UDP 可使用相同数值端口，既有 TCP 控制/数据/管理监听不占用 UDP 端口。
- **能力边界**：不向目标保留调用方原 IP（目标见 Agent socket 地址）；不支持广播、组播、发现报文改写、原生 QUIC `DATAGRAM` 路由、应用层重传或无损迁移。源 IP 存在伪造可能，须配合安全组、防火墙与业务层鉴权限制入口。
- **队头阻塞**：中继 TCP 隧道及 `preferDirect` 使用的可靠 QUIC/ICE-TCP 流均存在单会话内重传与队头阻塞；若同一来源发生丢包，后续报文会等待重传。

实现采用官方支持取消令牌的 [UdpClient.ReceiveAsync](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.udpclient.receiveasync?view=net-10.0) 与 [SendAsync](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.udpclient.sendasync?view=net-10.0)。API 依据与工程参数分开：32 报文队列、60 秒默认空闲及独立可靠流隧道是本项目实施方案。

测试覆盖与目标环境验证状态见[验证状态](../testing/verification-status.md)。
