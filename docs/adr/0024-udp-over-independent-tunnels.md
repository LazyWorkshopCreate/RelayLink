# ADR-0024：UDP 使用独立 TCP 数据隧道

状态：Proposed\
日期：2026-10-05（2026-11-29 补充 P2P 演进关联）

## 背景

用户明确要求新增单播 UDP 转发能力。既有的 [ADR-0001](0001-independent-tcp-tunnels.md) 与 [ADR-0008](0008-separated-control-and-raw-data.md) TCP 架构已经完整具备会话认证、一次性绑定令牌、SQLite 审计门槛、资源配额以及互访内层 TLS 加密机制。若在服务端新增原生公网 UDP 数据入口，则必须重新设计并验证独立的身份认证、抗重放、NAT 状态映射及数据加密协议。

## 决定

标准云端入口及默认互访 UDP 均按入口来源 IP/端口建立独立会话，复用现有每连接一条 TCP 数据隧道的架构，并在流内增加 4 字节大端长度封装以保持 UDP 报文边界（`0–65507` 字节）；授权互访保留现有 HMAC 访问证明及可选内层 TLS。通道新增 `transportProtocol` 与 `udpIdleTimeoutSeconds` 字段，旧配置默认 TCP；线协议自 v4 起承载 UDP；新版 Server 按 [ADR-0025](0025-v3-client-compatibility.md) 保留 v3 TCP 兼容。原有 TCP 原始字节复制及半关闭决策继续有效。（后续在 [ADR-0043](0043-peer-direct-with-relay-fallback.md) 中扩展授权互访 `preferDirect` 时，单播 UDP 直连亦沿用相同的 4 字节长度封装与可靠流承载。）

本 ADR 记录实现采用的架构取舍；由于详细参数尚未独立评审，状态保持 `Proposed`，用户“支持 UDP”指示已扩展首期范围，不代表所有工程默认参数均已完成评审定稿。

## 备选与取舍

| 方案 | 取舍 |
|---|---|
| 新增原生公网 UDP 数据隧道 | 延迟语义更贴近 UDP，但需在 Server 数据面重建认证、加密、抗重放与 NAT 状态维护 |
| 全局单条复用隧道 | 可降低 TCP 连接数量，但显著增加跨来源流量隔离、公平调度与故障扩散复杂度 |
| 仅支持普通云端入口 | 无法覆盖既有的客户端授权互访使用模式 |

## 后果

- **复用的收益**：完全复用既有的认证、一次性令牌、起始审计、配额与安全边界。
- **独立资源与回收**：每个来源会话独占一条数据连接与目标 UDP socket，必须配合 `32` 报文有界队列与 `udpIdleTimeoutSeconds` 空闲回收。
- **延迟与语义边界**：TCP 重传存在队头阻塞，不承诺实时 UDP 延迟；不支持广播、组播与来源 IP 透传，也不重放已丢弃报文。
- **升级要求**：启用 UDP 的参与端 Agent 须升级至 v4 及以上；v3 Agent 保持原有 TCP 兼容能力。

## 关联

- [UDP 转发需求](../requirements/2026-10-05-udp-forwarding.md)
- [UDP 转发技术设计](../design/udp-forwarding.md)
- [ADR-0043 · 授权互访优先直连与回退](0043-peer-direct-with-relay-fallback.md)
- [验证状态](../testing/verification-status.md)
