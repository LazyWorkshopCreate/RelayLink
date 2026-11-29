# ADR-0043：授权互访优先直连并按通道加密策略回退

状态：Accepted\
日期：2026-11-29（2026-11-27 提出，已于 `v0.1.0-rc.18` 完成跨主机局域网与跨区域公网实测验收）

## 背景

在原有互访架构下，即使两个 Agent 位于同一局域网或各自具备可穿透 NAT，全部业务流量仍需经由 Server 数据端口转发，导致 RDP、大文件传输等高带宽场景受限于 Server 出口带宽与延迟；另一方面，面对对称型 NAT、禁用 UDP 出口或严苛防火墙策略时，仅依赖直连会破坏既有互访可用性。

## 决定

为 `authorizedClientsOnly=true` 且 `applicationProtocol="raw"` 的授权 TCP 与单播 UDP 通道引入可选 **P2P 优先直连与同模式中继自动回退**：

- **默认策略保持不变**：通道默认 `peerRoutingPolicy = "relayOnly"`；仅管理员显式选择 `"preferDirect"` 且通道符合 raw TCP/UDP 条件时才触发候选发现与直连探测（HTTP/HTTPS 与自动化回环通道强制 `"relayOnly"`）。
- **双路径承载与加密一致性**：
  - 加密通道（默认）使用复用到同一 UDP 套接字的 **QUIC 1.3**（禁用 0-RTT 业务数据）+ 目标证书 SHA-256 指纹固定 + HMAC-SHA256 访问证明；不可达时仅能回退至**内层 TLS 中继**。
  - 显式关闭加密（`endToEndEncryptionEnabled=false`）的通道使用双端认证的 **ICE-TCP** 直连（短期绑定密钥挑战 + 通道访问证明）；不可达时仅能回退至**明文中继**（[ADR-0016](0016-optional-peer-traffic-encryption.md)）。
- **可靠流契约**：QUIC 与 ICE-TCP 直连均采用可靠流承载：TCP 传输原始字节并保留半关闭，单播 UDP 沿用 4 字节大端长度封装（`0–65507` 字节、每来源 `32` 报文队列、`udpIdleTimeoutSeconds` 回收）。放行前确认仅因可达性失败且无认证错误时允许回退；认证失败或授权冲突立即终止。跨路径不重放已发字节或旧报文。
- **探测白名单、跨会话预算与挂起感知租约恢复**：探测前强制检验 IP 字面量（还原 IPv4 映射 IPv6）、站点白名单及跨连接的对端/目的 IP 预算。两端就绪回执绑定同一条实际传输连接并经控制 TLS 确认目标就绪；Agent 使用包含挂起时间的单调时钟维护租约，Server 在首租前于 SQLite `direct_lease_occupancy` 持久化占用并在重启后保守等待完整最大租期再结清恢复（[DES-011](../design/peer-direct-and-relay.md)）。

## 备选与取舍

| 方案 | 取舍 |
|---|---|
| 继续全量中继 | 兼容现有部署且 Server 可直接断开数据流，但带宽集中在中继主机；保留为 `relayOnly` 默认值 |
| 仅允许直连（不回退） | 禁用 UDP 或双对称型 NAT 环境将完全失去互访可用性 |
| 明文通道也复用 QUIC | QUIC 强制传输加密，无法表达“显式关闭端到端加密以兼容明文可见语义”的开关；采用 ICE-TCP 保留该语义，代价是维护并验证第二套直连传输 |
| 另行部署独立 TURN 中继 | 可提供标准 ICE 中继候选，但需额外引入 TURN 分配、认证与运维体系；直接复用既有具备审计、配额与认证的 Server TCP 中继更简洁 |
| 单播 UDP 直连采用 QUIC `DATAGRAM` | 可避免单流重传队头阻塞，但 `.NET 10 System.Net.Quic` 尚未公开 `DATAGRAM` 接口且受路径 MTU 约束；首期采用可靠流保持 65507 字节契约 |
| 每次续租写盘刷新到期时间 | 可缩短部分重启后额度等待，但会在热路径引入高频 SQLite 写入与跨时钟比较风险；首期采用首租冻结最大租期实现保守恢复 |

## 后果

- **控制与撤权模型变化**：直连仍依赖 Server 授权、起始审计与控制会话，但断开数据面改由端点执行撤权，控制面静默分区时的撤权延迟由有限租期（`leaseDurationSeconds`）兜底，Server 通过访问方单调 `reportSeq` 上报统计直连字节。
- **平台与安全边界**：Linux 端 QUIC 直连依赖 `libmsquic`，缺失时自动降级关闭 QUIC 能力并走加密中继或明文直连；明文直连允许路径第三方读取或篡改未经业务自身加密的载荷，沿用 ADR-0016 的部署隔离边界。
- **关联约束**：继续受 [连接撤销（ADR-0009）](0009-revoke-connections-on-channel-change.md)、[客户端身份固定（ADR-0011）](0011-client-level-e2e-identity.md) 与 [SQLite 起始审计门槛（ADR-0013）](0013-sqlite-audit-gate.md) 约束。
