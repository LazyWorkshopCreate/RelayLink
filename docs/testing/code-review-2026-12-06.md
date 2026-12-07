# RelayLink 深度审查与改进建议报告（2026-12-06）

文档 ID：TST-017\
状态：Active\
版本：v1.1.0\
更新日期：2026-12-07

本文记录基于 `main`（`39e35c5` / `v0.1.0-rc.18`）开展的双模型独立深度盲审、协调者源码交叉核验与改进路线图建议。审查遵循 [代码审查（2026-11-25）](code-review-2026-11-25.md)（`TST-015`）之后的演进基线，不重复已关闭项，并严格尊重既有架构决策与安全边界。

## 1. 范围与双模型盲审方法论

- **审查基线**：`v0.1.0-rc.18`（提交 `39e35c5`），覆盖全部 503 个受管文件。
- **双模型独立盲审**（严格只读且相互隔离）：
  - **Astra 6.2 Max**（`codex / gpt-6.2-astra`，`--effort max`）：提出 26 项发现（10 高、11 中、5 低），并在独立临时导出中执行协议哈希对比、定向单测/集成测试与契约解析核验。
  - **Carbon Max**（`antigravity / gemini-4-carbon`，`--effort high`）：提出 14 项发现（5 高、6 中、3 低），完成全仓静态安全与工程架构审计。
- **协调者交叉核验**：逐一核对两份报告引用的仓库源码行号、配置文件、测试用例与 ADR/设计文档，合并重叠发现、过滤重复表述并校验触发机理，最终形成 **25 项可落地缺陷/风险条目（`CR26B-01`–`CR26B-25`）** 与 **P0/P1/P2 架构演进路线图**。
- **审查范围**：
  - P2P 优先直连与中继回退（[DES-011](../design/peer-direct-and-relay.md)、[ADR-0043](../adr/0043-peer-direct-with-relay-fallback.md)）
  - 辅助更新提示、校验缓存与 `:7444` 受控分发（[DES-012](../design/update-notification-and-distribution.md)、[ADR-0044](../adr/0044-assisted-update-without-self-updater.md)）
  - 核心服务端、Agent、HTTP 反向代理（[DES-008](../design/http-reverse-proxy.md)）、SQLite 审计与流量存储
  - AI 自动化管理面、CLI、Agent Skill 与六语言数据面 SDK（[DES-010](../design/ai-automation-and-sdk.md)）
  - AdminWeb、AgentWeb、官网构建（[DES-007](../design/website-multipage.md)）、部署脚本、CI/CD 与文档治理（[DEV-002](../development/documentation-policy.md)）

## 2. 结论摘要与双模型交叉对比

### 2.1 分级汇总

| 级别 | 数量 | 编号范围 | 重点领域 |
|---|---|---|---|
| 严重（Critical） | 0 | — | 双模型均未发现具备充分实证的 Critical 级缺陷 |
| 高（High） | 12 | `CR26B-01`–`CR26B-12` | 首租与开启审计脱节、站点探测策略反转与入站缺口、旧 v5 快照哈希不兼容、更新清单 9 资产硬编码锁死、QUIC 120s 静置断开、明文 TCP 单连接阻塞、`CancelAck` 阶段认证失败回退、挂起过期租约交付、直连租约恢复与配额卡死、自动化 `PATCH` 覆盖旧密钥、六语言 SDK 多 profile 歧义、公网反射候选与 STUN 来源校验 |
| 中（Medium） | 9 | `CR26B-13`–`CR26B-21` | QUIC 探测移交竞态与阻塞 DNS、探测预算与 STUN 限流重置、Agent 私钥 DACL/Unix umask/Server `LocalService` ACL 缺口、`:7444` 下载取消忽略与并发散列、直连流量历史与 AgentWeb 路径观测缺口、自动化幂等竞态与 `Applying` 滞留、线协议版本帧门禁与直连证明转录规范化、自托管 CI 门禁与直连测试跳过盲区、IPv6 直连与设计漂移 |
| 低（Low） | 4 | `CR26B-22`–`CR26B-25` | `errors.json` 契约不一致/Rust-TS SDK 边界/CLI 子命令解析缺陷、Compose 助手以 root 运行静默覆盖非 root UID、官网预发布标签正则过滤过窄、文档/示例配置漂移与单测 60 秒真实休眠 |

### 2.2 双模型共识与互补分析

- **高共识核心簇（10 项同时被 Astra 与 Carbon 独立命中）**：
  1. `CR26B-01`（首租与 `ADR-0013` 开启审计门禁脱节、预激活阶段漏发撤权/取消）
  2. `CR26B-02`（`PeerProbePolicy.MergeWithAgentOverrides` CIDR 交集反转、端口策略覆盖、NAT64 漏拦与明文 TCP 入站未检策略）
  3. `CR26B-05`（`PeerQuicDirectTransport` 120s `IdleTimeout` 且缺 `KeepAliveInterval` 导致静置断线）
  4. `CR26B-09`（直连租约持久化/重启恢复、`expired_on_restart` 审计丢失、目标端续租未写库、存储异常跳过 `Cleanup` 与表清理缺失）
  5. `CR26B-13`（QUIC 探测移交挂起残余接收、同步 DNS、NAT 改写源端口与非验证首包锁死）
  6. `CR26B-14`（重连清空探测预算、`destIpBuckets` 泄漏与 `StunServerService` 清表式重置）
  7. `CR26B-16`（`:7444` 下载取消、并发大文件 SHA-256 计算与安装器升级命令）
  8. `CR26B-17`（直连字节遗漏于 `TrafficHistoryService` 与 `AdminWeb`，`AgentWeb` 缺实时路径状态）
  9. `CR26B-18`（自动化 `IdempotencyCache` 与 `AutomationChangeService` 取消遗留 `Applying`）
  10. `CR26B-20` / `CR26B-21` / `CR26B-22` / `CR26B-25`（自托管 CI 缺口与 QUIC 测试跳过、IPv6 直连差距、SDK/CLI 契约细节、文档漂移）
- **互补独到发现**：
  - **Astra 独有深挖**：在隔离导出中实证 `rc.17` 与 `rc.18` 开启 `preferDirect` 后 `ConfigurationSnapshotHasher` 哈希不兼容（`CR26B-03`）、等待 `CancelAck` 窗口内 `AuthFailed` 仍可回退（`CR26B-07`）、挂起恢复后过期租约可借由最后发送锚点复活并交付数据（`CR26B-08`）、自动化 `PATCH` 写锁外读旧通道覆盖已轮换密钥（`CR26B-10`）、六语言 SDK 省略 `profileId` 跨环境错连（`CR26B-11`）、Compose root UID 覆盖（`CR26B-23`）与官网 SemVer 预发布正则差异（`CR26B-24`）。
  - **Carbon 独有深挖**：预判 `GitHubReleaseClient.ParseManifest` 固定 9 资产硬校验与 `CheckAsync` 先物化最新版将导致未来加资产即全网升级失败（`CR26B-04`）、`PeerPlainTcpDirectTransport.AcceptTargetAsync` 单连接同步读取阻塞 DoS（`CR26B-06`）、Windows Agent 独立部署缺少显式 DACL 与 `install-server-service.ps1` 缺少 `LocalService` ACL（`CR26B-15`）、`AgentUpdateTests` 单测 60 秒真实等待（`CR26B-25`）。
- **总体评估**：项目核心中继面、TLS 校验、SQLite 审计思路与 6 语言 SDK 测试基座工程完整度高；但 **`preferDirect`（P2P 直连）、辅助更新清单向前兼容以及自动化/多服务端并发边界在正式版（`v1.0.0`）GA 前仍需完成本报告 `P0` 级加固**，在完成对应修复与复验前不建议将 `preferDirect` 设为默认策略或标记为无条件 GA。

## 3. 已确认的设计边界与审慎治理项（不作缺陷改动）

- 普通云端代理数据通道在 `:7444` 单次令牌绑定后直接转发原始明文 TCP/UDP 载荷（见 [ADR-0008](../adr/0008-separated-control-and-raw-data.md)）；
- 服务端管理台支持匿名只读总览、通道、映射与分钟流量（按 [TST-015 §3](code-review-2026-11-25.md) 保持不变）；
- 互访业务流默认强制内层 TLS，仅允许管理员按原始 TCP/UDP 通道显式关闭加密（见 [ADR-0016](../adr/0016-optional-peer-traffic-encryption.md)）；
- Agent 本机管理遵循回环同源会话、CSRF 校验与仅单服务端 JSON 导入（见 [ADR-0022](../adr/0022-import-only-agent-profile-changes.md)、[ADR-0023](../adr/0023-persistent-agent-profile-disable.md)、[ADR-0034](../adr/0034-agent-local-write-session.md)）；
- 辅助更新故意不内置进程内自更新器（见 [ADR-0044](../adr/0044-assisted-update-without-self-updater.md)）；
- 文档审批边界：遵循 [DEV-002](../development/documentation-policy.md)，仅同步修正事实性实现差异与词表对齐，不擅自将尚未经决策人正式拍板的 `Draft` / `Proposed` 需求、设计或 ADR 改标为 `Accepted`。

## 4. 高危发现（High）

### CR26B-01（高 · 双模型共识）P2P 直连首租确认与开启审计门禁脱节，预激活撤权漏发取消/吊销

- **来源**：Astra H1 + Carbon H-02
- **位置**：[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L301-L389)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L433-L439)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L968-L978)、[DirectLeaseStore.cs](../../src/RelayLink.Server/Runtime/DirectLeaseStore.cs#L100-L151)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L995-L1023)、[DES-011](../design/peer-direct-and-relay.md#L60-L61)
- **现象与影响**：
  1. `OpenDirectThenMaybeFallbackAsync` 先写 `DirectLeaseStore.CommitFirstLeaseAsync`，随即下发 `PeerDirectLeaseGrant` 与 `PeerDirectPrepare` 触发目标 Agent 实际拨号内部业务服务，直到 `WaitTargetReadyAsync` 返回后才调用 `audit.RecordAsync("peer_connection_opened")`。若审计库此时不可用，目标侧业务连接已经建立，违反 `ADR-0013`“放行前必须完成开启审计”的 fail-closed 约束；且服务端在未等待双方应用层确认收到首租前即允许拨号。
  2. 当管理员撤权或通道变更发生在 `relay.Direct` 存在但 `Active == false`（探测或等待 `TargetReady` 阶段）时，`FinishCleanupAsync` 仅对 `Active: true` 发送 `PeerDirectRevoke`、仅对 `Direct is null` 发送 `PeerRelayAborted`，而 `OpenDirectThenMaybeFallbackAsync` 的兜底分支也未发送 `PeerDirectCancel`/`PeerDirectRevoke`，导致两端 Agent 继续探测或持留目标连接直到超时。
- **修复建议**：将 `direct_lease_occupancy` 首租写入与 `peer_connection_opened` 开启审计合并为同一 SQLite 事务并在发送 `PeerDirectLeaseGrant`/`PeerDirectPrepare` 前提交；协商双端首租确认回执（兼容旧版 `rc.18` 时保留能力判定，对新端等待双方确认 `LeaseId` 后再下发 `PeerDirectPrepare`）；在 `FinishCleanupAsync` 与取消/异常路径按 `LeaseCommitted || Active` 统一确定性下发 `PeerDirectRevoke` 或 `PeerDirectCancel`。
- **处置（2026-12-07）**：**已修复**。首租占用与开启审计在同一 SQLite 事务提交，支持回执的双端确认 `LeaseId` 后才允许准备业务目标；清理按首租是否已提交发送撤权或取消。审计写入失败回滚及双端回执由单元测试覆盖。

### CR26B-02（高 · 双模型共识）`PeerProbePolicy.MergeWithAgentOverrides` 策略交集反转、未约束外拨/监听网卡且明文 TCP 入站缺口

- **来源**：Astra H3 + Carbon H-01 / H-05
- **位置**：[PeerProbePolicy.cs](../../src/RelayLink.Transport/PeerProbePolicy.cs#L41-L63)、[PeerProbePolicy.cs](../../src/RelayLink.Transport/PeerProbePolicy.cs#L148-L204)、[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L50-L137)、[PeerPlainTcpDirectTransport.cs](../../src/RelayLink.Transport/PeerPlainTcpDirectTransport.cs#L56-L138)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L645-L658)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L952)
- **现象与影响**：
  1. **本机空列表被远端覆盖**：`agentAllowedCidrs` 为空时直接回退采用 `serverPolicy.AllowedCidrs`，在多服务端场景下远端服务端可单方面解锁 Agent 对本机私网 RFC1918 探测；当需要保留“未配置（`null`）继承服务端、显式空数组 `[]` 拒绝私网”语义时当前结构未做区分。
  2. **CIDR 交集判断反转**：`serverList.Where(sc => agentList.Any(ac => ac.Contains(sc.BaseAddress)))` 当服务端为 `/16`、本机为同基址 `/24` 时反而保留更宽的 `/16`；当服务端为 `10.0.0.0/8`、本机为 `10.20.30.0/24` 时因 `10.0.0.0` 不在 `10.20.30.0/24` 内导致结果变空。
  3. **本机端口范围被无条件忽略**：`serverPolicy.AllowedPortRanges` 非空（默认 `"1024-65535"`）时完全覆盖并丢弃 `agentAllowedPortRanges`。
  4. **过渡前缀、网卡绑定、DNS 服务端排除与入站校验缺口**：`PrivateAndSpecialCidrs` 漏拦截 NAT64（`64:ff9b::/96`、`64:ff9b:1::/48`）、6to4（`2002::/16`）、Teredo（`2001::/32`）与 `100::/64`；`AllowedInterfaces` 仅过滤通告候选而未绑定实际 UDP/TCP socket；`serverHost` 为域名时 `BuildProbePolicy` 无法识别解析后服务端 IP；`PeerPlainTcpDirectTransport.AcceptTargetAsync` 监听 `IPAddress.Any` 且完全未用 `PeerProbePolicy` 校验入站对端端点。
- **修复建议**：将 `AgentPeerDirectConfiguration.AllowedCidrs` / `AllowedPortRanges` 设为可空（`null` 继承、`[]` 严格拒绝），并改为双策略独立判定或精确数学 CIDR/端口区间交集；补充 NAT64/6to4/Teredo/保留前缀拦截；按已连接控制套接字远端地址动态补充服务端端点排除；对单网卡允许配置实际绑定收发 socket；在 `PeerPlainTcpDirectTransport.AcceptTargetAsync` 引入 `PeerProbePolicy` 入站端点拦截。
- **处置（2026-12-07）**：**已修复**。本地 CIDR 与端口列表按数学交集计算，区分缺省与空列表，屏蔽 IPv6 过渡前缀及已解析的控制服务端端点，并对明文 TCP 入站和配置网卡约束实际套接字。策略单测覆盖交集、空列表及禁止前缀。

### CR26B-03（高 · Astra 独有且实测证实）开启 `preferDirect` 后旧 v5（`rc.10`–`rc.17`）Agent 注册与配置推送永久失败

- **来源**：Astra H2
- **位置**：[ConfigurationSnapshotFactory.cs](../../src/RelayLink.Server/Runtime/ConfigurationSnapshotFactory.cs#L11-L26)、[ConfigurationSnapshotFactory.cs](../../src/RelayLink.Server/Runtime/ConfigurationSnapshotFactory.cs#L48-L64)、[ConfigurationSnapshotHasher.cs](../../src/RelayLink.Protocol/ConfigurationSnapshotHasher.cs#L7-L15)、[ProtocolMessages.cs](../../src/RelayLink.Protocol/ProtocolMessages.cs#L39-L53)
- **现象与影响**：当服务端存在任意启用 `preferDirect` 的通道或映射时，`ConfigurationSnapshotFactory` 对所有 `protocolVersion >= 5` 会话均输出并哈希 `PeerRoutingPolicy`。Astra 已实测对比 `v0.1.0-rc.17` 与 `v0.1.0-rc.18` 的 `RelayLink.Protocol` 程序集：旧 v5 Agent（`rc.10`–`rc.17`）反序列化忽略未知 `peerRoutingPolicy` 字段后重算快照哈希（`c85ff250...`）与新版服务端下发哈希（`603aaa5c...`）不一致，`ControlSessionWorker` 判定配置损坏并触发永久错误慢重连，影响同一客户端的既有中继通道（违背 [v0.1.0-rc.18 发布说明](../releases/v0.1.0-rc.18.md) 兼容承诺）。
- **修复建议**：在 `RegisterMessage` 协商 `PeerRoutingPolicyStatus`（同时对已声明 `PeerDirectQuicReady || PeerDirectPlainTcpReady` 的 `rc.18` 端视为支持），将快照能力纳入 `ConfigurationSnapshotFactory` 缓存键；对不支持该能力的旧 v5 会话省略 `PeerRoutingPolicy` 的序列化与哈希计算。
- **处置（2026-12-07）**：**已修复**。注册能力控制 v5 快照字段及缓存键，既有直连能力也视为支持。快照单测验证旧 v5 哈希保持一致并与新能力快照隔离。

### CR26B-04（高 · Carbon 独有）`GitHubReleaseClient.ParseManifest` 固定 9 资产强校验将在未来新增发行文件时全网锁死升级检查

- **来源**：Carbon H-03
- **位置**：[GitHubReleaseClient.cs](../../src/RelayLink.Server/Runtime/GitHubReleaseClient.cs#L80-L95)、[GitHubReleaseClient.cs](../../src/RelayLink.Server/Runtime/GitHubReleaseClient.cs#L146-L159)、[GitHubReleaseClient.cs](../../src/RelayLink.Server/Runtime/GitHubReleaseClient.cs#L245)、[UpdateAssets.cs](../../src/RelayLink.Protocol/UpdateAssets.cs#L11-L17)
- **现象与影响**：`ParseManifest` 要求 `SHA256SUMS` 每一行都必须精确属于 `UpdateAssets.ForVersion` 硬编码的 9 个文件名且 `checksums.Count == names.Count`，`ChecksumPattern` 还禁止文件名包含下划线 `_`。一旦未来版本（例如新增 `RelayLink-Cli`、`linux-arm64`、SBOM 或 `.sig` 校验文件）在 `SHA256SUMS` 中出现第 10 个文件，所有线上 `rc.17`/`rc.18` Server 会持续抛出 `invalid_manifest` 而无法升级；此外 `CheckAsync` 在执行 `matchServer` 对齐之前无条件物化 `latestRelease`，新版清单校验失败或半上传状态会直接连带打断同版本 Agent 对齐分发。
- **修复建议**：放宽 `ChecksumPattern`（允许 `_`、忽略空行）、在全清单维度去重防止同名碰撞后允许忽略当前程序未知的额外资产条目，只要当前版本所需的已知资产校验和完整存在即放行；在 `CheckAsync` 中对 `AgentTargetPolicy == "matchServer"` 隔离 `latestRelease` 物化失败，确保仍能物化 Server 当前版本供 Agent 下载对齐。
- **处置（2026-12-07）**：**已修复**。校验整份清单的文件名唯一性，允许未知未来资产及空行，只返回有摘要的资产。`matchServer` 优先解析同版本资产；单测覆盖新增文件和新版清单缺失。

### CR26B-05（高 · 双模型共识）`PeerQuicDirectTransport` 缺 `KeepAliveInterval` 致 120s 静置断线，且未校验 QUIC 证书有效期

- **来源**：Carbon H-04 + Astra M3
- **位置**：[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L220-L236)、[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L349)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L489-L495)
- **现象与影响**：`QuicClientConnectionOptions` 与 `QuicServerConnectionOptions` 均设置 `IdleTimeout = TimeSpan.FromSeconds(120)` 却未设置 `KeepAliveInterval`（默认为 `TimeSpan.Zero` 禁用）。交互式 SSH / RDP / SQL 连接在无应用层字节往返约 30–120 秒后，先遭遇公网 NAT UDP 映射老化，进而即使在局域网也会触发 MsQuic 120 秒空闲强制关停——使 [ServerConfiguration](../../src/RelayLink.Server/Configuration/ServerConfiguration.cs#L100) `tcpIdleTimeoutSeconds`（默认 900s，RDP 常设为 `0`）失效，直接重现 [TST-016](rdp-peer-idle-freeze-diagnosis.md) 的静置断线问题。同时 `RemoteCertificateValidationCallback` 仅比对指纹而未校验 `NotBefore`/`NotAfter` 有效期。
- **修复建议**：在客户端与服务端 `Quic*ConnectionOptions` 统一配置 `KeepAliveInterval = TimeSpan.FromSeconds(20)`（传输层保活不刷新业务 `RelayIdleWatch`，由 `tcpIdleTimeoutSeconds` 决定业务空闲断连）；复用 `NotBefore <= utcNow <= NotAfter` 检查强化 QUIC 证书校验。
- **处置（2026-12-07）**：**已修复**。QUIC 客户端与服务端均使用 20 秒保活和 120 秒空闲超时，并核对固定证书的有效期。QUIC 集成回归覆盖正常建连与错误证书指纹。

### CR26B-06（高 · Carbon 独有）`PeerPlainTcpDirectTransport.AcceptTargetAsync` 单连接同步读取阻塞可导致整个探测窗口 DoS

- **来源**：Carbon H-05
- **位置**：[PeerPlainTcpDirectTransport.cs](../../src/RelayLink.Transport/PeerPlainTcpDirectTransport.cs#L130-L188)
- **现象与影响**：尽管函数创建了容量为 `maxUnauthenticatedAccepts`（默认 16）的 `acceptSemaphore`，但 `await stream.ReadExactlyAsync(intro, deadline.Token)` 直接在 `while` 接收循环内顺序执行，未完成后不会回到 `AcceptTcpClientAsync`。任意同机或局域网连接仅完成 TCP 握手而不发送够 68 字节，即可挂死 `AcceptTargetAsync` 直到 `probeTimeoutMs` 耗尽，导致真实调用方必然超时。
- **修复建议**：结合 `CR26B-02` 的对端地址策略校验，在 `acceptSemaphore` 并发上限内为每个入站 socket 启动独立限时握手子任务，首个通过认证的连接触发 `TaskCompletionSource` 完成交接，其余未决任务与连接在 `finally` 统一取消与释放。
- **处置（2026-12-07）**：**已修复**。明文被动端在有界并发槽内独立认证，选出首条通过认证的连接后取消并清理余下套接字。独立的明文集成测试覆盖其他连接仍处于握手阶段的情况。

### CR26B-07（高 · Astra 独有）等待 `CancelAck` 窗口内到达的认证失败仍可能回退至同模式中继

- **来源**：Astra H5
- **位置**：[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L399-L431)、[PeerDirectSession.cs](../../src/RelayLink.Server/Runtime/PeerDirectSession.cs#L204-L226)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L1139)
- **现象与影响**：若一端先上报连通失败引发回退分支，而在服务端等待双方 `PeerDirectCancelAck` 的 2 秒窗口期间另一端上报了 `AuthFailed`（密钥/证书错误），第 418 行仅检查 `!direct.CancelTargetDialed && direct.IsAuthorized() && caller.IsReady && target.IsReady && !relay.Completed` 而未重新校验 `!direct.AuthFailed`，导致已认证失败的连接仍可能继续回退至中继建立；此外 `PeerSessionCoordinator` 当前也未将真实拨号意图/结果精确写入 `CancelAck`。
- **修复建议**：在 `PeerDirectSession` 统一锁内记录终态迁移与 `AuthFailed` 标志，最终回退条件必须原子校验 `!direct.AuthFailed`、真实目标拨号状态与两端可用性；发现 `AuthFailed` 即立即终止并回复 `ErrorCode.AuthFailed`。
- **处置（2026-12-07）**：**已修复**。在状态锁内以最新认证结果决定是否回退，目标端回执记录本次是否发起拨号。单元测试覆盖收到取消回执后报告认证失败的时间窗口。

### CR26B-08（高 · 双模型共识）系统挂起恢复后过期租约可继续交付业务数据与复活续租，且缺少直连写超时保护

- **来源**：Astra H6 + Carbon M-05
- **位置**：[PeerDirectAgentAttempt.cs](../../src/RelayLink.Agent/PeerDirectAgentAttempt.cs#L103-L112)、[PeerDirectAgentAttempt.cs](../../src/RelayLink.Agent/PeerDirectAgentAttempt.cs#L182-L190)、[PeerDirectAgentAttempt.cs](../../src/RelayLink.Agent/PeerDirectAgentAttempt.cs#L221-L266)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L782)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L1101)
- **现象与影响**：
  1. 租约到期检查仅在后台独立续租循环中定时执行，而 `PeerDirectRelayHelper` TCP/UDP 转发只监听取消令牌；OS 休眠唤醒瞬间数据 I/O 可能抢先于续租检查执行；更甚者，若旧续租回执在期限刚过时到达，`ReceiveLeaseGrant` 按 `lastRenewalSentAtMs + duration` 重设 `leaseDeadlineMs` 可意外延长已过期租约。
  2. `RelayDirectTcpStreamAsync` 未对 `WriteAsync`/`SendAsync` 设置单次阻塞写超时（不同于中继 `RelayPump`），在 `tcpIdleTimeoutSeconds == 0` 或单向流量刷新下若对端零窗口卡死将长期悬挂协程与租约续期。
- **修复建议**：在 `PeerDirectAgentAttempt` 引入单调原子 `EnsureLeaseValid()`（不可逆过期终态，数据收发前与每次周期/接收路径复核），为续租响应绑定递增 `RenewalSeq` 防止迟到回执复活已过期租约，并为 `RelayDirectTcpStreamAsync` 增加与中继对齐的阻塞写超时控制。
- **处置（2026-12-07）**：**已修复**。续租回执绑定递增序号，单调挂起时钟过期终态不可恢复，TCP / UDP 转发复核租期，TCP 写入设置阻塞超时。单测覆盖迟到和乱序续租回执。

### CR26B-09（高 · 双模型共识）直连租约持久化、重启恢复配额释放、终态审计与清理缺陷

- **来源**：Astra H7 + H8 + M2 + M11 + Carbon M-01
- **位置**：[DirectLeaseStore.cs](../../src/RelayLink.Server/Runtime/DirectLeaseStore.cs#L38-L92)、[DirectLeaseStore.cs](../../src/RelayLink.Server/Runtime/DirectLeaseStore.cs#L121-L297)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L39-L129)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L441-L452)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L497-L585)、[PeerDirectSession.cs](../../src/RelayLink.Server/Runtime/PeerDirectSession.cs#L234-L242)、[AuditService.cs](../../src/RelayLink.Server/Runtime/AuditService.cs#L112-L217)
- **现象与影响**：
  1. **目标端续租未写库**：`HandleDirectFrameAsync` 仅在 `isCaller` 时调用 `leaseStore.RenewLeaseAsync`，若 Caller 静默或控制通道卡滞而仅 Target 续租，服务端内存延长租约却未延长 SQLite `expires_at_utc`，重启后将被误判已过期而提前释放配额。
  2. **重启恢复依赖墙钟与二次重启丢失审计**：`InitializeAndRecoverAsync` 以 `DateTimeOffset.UtcNow` 对比历史到期时间，宿主机时钟前跳可跳过占用；将状态提前标为 `'expired_on_restart'` 后若在写入 `server_restart_lease_expired` 审计前再次停机，后续重启会跳过该记录导致终态审计永久丢失；重启审计还将字节数硬编码写为 `0` 而未沿用持久化 `last_bytes_*`。
  3. **先关端丢弃调用方尾字节与异常跳过清理**：目标端先报 `PeerDirectClosed` 即终止等待使调用方最后一次上行字节被丢弃；活动循环 `catch` 内若 `MarkRecoveredSettledAsync` 抛异常则直接跳过 `Cleanup`，永久卡死全局/客户端/通道并发名额。
  4. **无界累积与并发写争用**：`direct_lease_occupancy` 的 `'closed'` 行从未随保留策略清理，且 `DirectLeaseStore` 与 `AuditService` 各自独立写 `audit.db`。
- **修复建议**：双端续租均原子刷新 SQLite `expires_at_utc`（仅 Caller 更新累计字节）；启动恢复改用“新实例单调时钟起算的剩余保守等待 + 不可跳过中间态直到同一/衔接事务落盘终态审计并沿用持久化字节”；目标先关闭时给 Caller 最终关闭报告留有限等待窗口并按 `reportSeq` 保留最近可信字节；将 `Cleanup` 移入必定执行的 `finally`（存储异常仅记录并重试结算）；周期按保留天数清理已完结 `direct_lease_occupancy` 行。
- **处置（2026-12-07）**：**已修复**。双方续租均持久化期限，调用方累计字节随序号更新。重启按单调期限恢复配额，结束审计与关闭状态同事务提交，目标先关时等待调用方尾报，持久化故障下由后台继续结算并回收在用配额。单测覆盖两次恢复和最后字节，集成覆盖重启配额保持。

### CR26B-10（高 · Astra 独有）自动化 `PATCH` 在写锁外拼装完整通道对象，并发可静默覆盖新轮换密钥或加密策略

- **来源**：Astra H9
- **位置**：[AutomationEndpoints.cs](../../src/RelayLink.Server/AutomationEndpoints.cs#L441-L510)、[ChannelConfigurationEditor.cs](../../src/RelayLink.Server/Runtime/ChannelConfigurationEditor.cs#L20-L44)
- **现象与影响**：`PATCH /api/v1/automation/clients/{clientId}/channels/{channelId}` 在 `ConfigurationWriteLock` 之外读取内存中的旧 `ChannelConfiguration` 快照，再把未修改的安全字段（`AccessSecret`、`EndToEndEncryptionEnabled`、`PeerRoutingPolicy`、`AuthorizedClientsOnly` 等）一并填入 `ChannelUpdateRequest` 传给 `editor.UpdateAsync`。若同一窗口管理员在 Web 管理台轮换密钥或开启加密，仅修改 `displayName` 或 `tags` 的自动化请求拿到写锁后会将旧密钥或旧明文设置写回磁盘。
- **修复建议**：为 `ChannelConfigurationEditor` 提供专门的局部字段补丁方法（仅传递可为空的允许变更字段：`DisplayName`、`Enabled`、`MaxConnections`、`TargetConnectTimeoutSeconds`、`UdpIdleTimeoutSeconds`、`Tags`），并在 `ConfigurationWriteLock` 内部针对最新从磁盘加载的通道对象合并，不触碰其余安全配置。
- **处置（2026-12-07）**：**已修复**。自动化 PATCH 在写锁内将显式字段合并到最新通道配置。值无变化时直接返回，保留最新密钥和加密配置。现有自动化与配置编辑测试参与 Release 单测。

### CR26B-11（高 · Astra 独有）六语言数据面 SDK 在多服务端同名映射且省略 `profileId` 时静默命中首项

- **来源**：Astra H10
- **位置**：[EntryDiscovery.cs](../../src/RelayLink.Sdk/EntryDiscovery.cs#L81-L106)、[data_plane.py](../../sdk/python/relaylink_sdk/data_plane.py#L208)、[dataPlane.ts](../../sdk/typescript/src/dataPlane.ts#L293)、[dataplane.go](../../sdk/go/relaylink/dataplane.go#L257)、[EntryDiscovery.java](../../sdk/java/src/main/java/com/relaylink/sdk/EntryDiscovery.java#L133)、[lib.rs](../../sdk/rust/src/lib.rs#L251)
- **现象与影响**：在多服务端 Agent（`REQ-001J`）环境下，若两个服务端连接项配置了相同的 `targetClientId` 与 `targetChannelId`（例如生产与预发环境）且均已启用，调用方省略 `profileId` 时，六语言 SDK 均直接返回 `servers` 枚举中的第一个匹配项（此前 `CR26-26` 仅修复了显式传入 `profileId` 的场景），极易因 profile 加载顺序变化将流量路由至错误环境。
- **修复建议**：在全部六语言 SDK 遍历全部匹配（`enabled != false` 且通过端点解析）的服务端条目：仅命中 1 个时返回，命中 ≥2 个不同 `profileId` 且调用方未指定 `profileId` 时统一抛出确定性错误（`configuration_drift` / `invalid_usage`，按设计契约清晰提示歧义并要求传入 `profileId`），并在 [conformance/data-plane.json](../../contract/conformance/data-plane.json) 增加跨语言一致性测试向量。
- **处置（2026-12-07）**：**已修复**。六语言 SDK 在跨连接项匹配歧义时返回 `configuration_drift` 并提示 `profileId`，复用一致性用例并加入各语言回归。当前机器运行了 .NET、Python 与 TypeScript 测试。

### CR26B-12（高 · Astra 独有）公网反射候选与 STUN 响应缺少来源及会话关联校验

- **来源**：Astra H4
- **位置**：[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L85-L130)、[StunProtocol.cs](../../src/RelayLink.Transport/StunProtocol.cs#L28-L55)、[StunServerService.cs](../../src/RelayLink.Server/Runtime/StunServerService.cs#L42)、[PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs#L519)、[DES-011](../design/peer-direct-and-relay.md#L103)
- **现象与影响**：`PeerQuicDirectTransport` 发出 STUN Binding 请求后 `ReceiveAsync` 未校验响应报文的 `RemoteEndPoint` 是否属于当前请求的 STUN 服务器地址；`StunProtocol.TryParseBindingRequest` / `TryParseBindingSuccessResponse` 未充分校验属性 TLV 边界与 RFC 8489 必懂属性（`0x0000..0x7FFF`）；`PeerRelayRegistry` 转发对端 `PeerDirectCandidates` 中的公网候选时未核验其是否与控制通道实际远端公网 IP（或经服务端观测关联的反射候选）一致，导致单端可引导另一端在认证前向任意公网端点发送 UDP 探测包或发起 TCP 拨号。
- **修复建议**：客户端严格核对 STUN 响应来源端点匹配被请求的 STUN 服务器；完善 `StunProtocol` 属性 TLV 越界与必懂未知属性拦截；服务端转发公网 `srflx`/`host` 候选前结合对端控制连接观察地址或可信 STUN 观测边界进行合理性检查/过滤，跳过无法核验的任意公网自报地址。
- **处置（2026-12-07）**：**已修复**。STUN 响应必须来自查询端点，解析器完整验证 TLV 与填充。Server 将公网候选限制在已观测控制连接 IP。协议单测覆盖 IPv4、IPv6、未知必懂属性及截断。

## 5. 中危发现（Medium）

### CR26B-13（中 · 双模型共识）`PeerQuicDirectTransport` 探测移交竞态、同步阻塞 DNS 与非认证包锁死

- **来源**：Astra M4 + Carbon M-05
- **位置**：[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L100)、[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L340-L371)、[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L482-L495)、[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L543-L570)
- **现象与影响**：(1) `ProbeAsCallerAsync`/`ProbeAsTargetAsync` 在返回胜利端点前已预先启动下一次 `socket.ReceiveAsync`，随后 `ForwardUdpLoopAsync` 再次读取同一 `UdpClient` 时残余接收任务可吞掉首帧 QUIC 握手包；(2) `ProbeAsTargetAsync` 对 `candidates` 内任意非 `RLKP` UDP 包即退出探测并锁定 `ForwardUdpLoopAsync` 远端，易受杂散包或单向垃圾包黑洞；(3) `ProbeAsCallerAsync` 严格比对 `candidates` 源端口，NAT 端口改写下的合法 HMAC `TargetPong` 会被丢弃；(4) `ParseStunServers` 同步调用 `Dns.GetHostAddresses` 阻塞异步线程池；(5) `AcceptTargetAsync` 在进入 `try` 清理范围前创建并写入 `listener`/`targetAdapter`。
- **修复建议**：仅在确定继续循环时投递下一次接收；Target 仅接收来自 `RLKP` 已验证对端的长包头 QUIC Initial 包；Caller 对 `probePolicy.Evaluate` 允许的合法 HMAC `TargetPong` 放行；改为 `Dns.GetHostAddressesAsync`；将 `QuicListener` 与 `targetAdapter` 纳入统一异常释放范围。
- **处置（2026-12-07）**：**已修复**。探测只在继续读取时发起下一次接收，目标端只向认证过的候选移交符合 QUIC 首包形状的报文。允许通过策略且证明有效的改写源端口，使用可取消 DNS，并统一释放监听与适配器。QUIC 直连、回退和认证用例参与集成回归。

### CR26B-14（中 · 双模型共识）探测预算跨重连重置、桶泄漏与 STUN 全表清空复位

- **来源**：Astra M1 + Carbon M-05
- **位置**：[ControlSessionWorker.cs](../../src/RelayLink.Agent/ControlSessionWorker.cs#L106)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L43)、[PeerProbePolicy.cs](../../src/RelayLink.Transport/PeerProbePolicy.cs#L232-L260)、[StunServerService.cs](../../src/RelayLink.Server/Runtime/StunServerService.cs#L62)
- **现象与影响**：每次控制重连都会新建 `PeerSessionCoordinator` 与 `PeerProbeBudgetTracker` 使跨会话预算清零；`SendAllAsync` 每 120ms 重发未计入发送频次；`destIpBuckets` 在对端预算检查失败时仍已分配桶且永不清理；`StunServerService` 在超过 4096 个来源 IP 时调用 `windows.Clear()` 瞬间抹除所有正常 IP 的限流记录。
- **修复建议**：将 `PeerProbeBudgetTracker` 提升至 profile 级跨重连长期持有；在分配或计数 `destIpBuckets` 前先完成对端预算检查并按过期时间淘汰长期不活跃桶；`StunServerService` 改用按时间戳过期与容量上限淘汰最旧来源，禁止全表 `Clear()`。
- **处置（2026-12-07）**：**已修复**。探测额度由连接项跨控制重连持有，发送重试也扣减速率额度。目的 IP 桶按过期时间淘汰，STUN 按来源回收过期窗口。预算与 STUN 单测参与回归。

### CR26B-15（中 · Carbon 独有）Windows Agent 独立部署密钥缺显式 DACL、Unix 目录存在 umask 窗口且 Server 安装脚本缺 `LocalService` ACL

- **来源**：Carbon M-02
- **位置**：[AgentProcessRuntime.cs](../../src/RelayLink.Agent/AgentProcessRuntime.cs#L258-L280)、[AgentIdentity.cs](../../src/RelayLink.Agent/AgentIdentity.cs#L51-L56)、[AgentConfigurationMigrator.cs](../../src/RelayLink.Agent/AgentConfigurationMigrator.cs#L168-L207)、[relaylink-agent.service](../../deploy/linux/relaylink-agent.service#L6-L10)、[install-server-service.ps1](../../deploy/windows/install-server-service.ps1#L6-L54)
- **现象与影响**：非安装包方式部署 Windows Agent 时，`agent.json` 与无密码保护的 `identity.pfx` 仅以默认 `FileStream` 写入，在普通目录会继承 `BUILTIN\Users` 读权限；Unix 端先 `Directory.CreateDirectory` 再 `SetUnixFileMode` 且 `relaylink-agent.service` 缺少 `UMask=0077`；`install-server-service.ps1` 默认以 `NT AUTHORITY\LocalService` 注册服务却未对 `C:\ProgramData\RelayLink` 及数据/证书目录执行 `icacls` 隔离，导致 `SecretFilePermissions.EnsureDatabaseDirectory` 因继承 `Users` 权限在服务启动时直接拒载。
- **修复建议**：参考 `SecretFilePermissions` 为 Windows Agent 秘密文件与目录显式剥离 `Users`/`Authenticated Users` 继承并授予当前用户/管理员/`SYSTEM`/运行服务账号 DACL；Unix 端使用 `Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)` 并在 `relaylink-agent.service` 增加 `UMask=0077`；在 `install-server-service.ps1` 补全与 `install-agent-service.ps1` 同等的受保护 `icacls` 设置。
- **处置（2026-12-07）**：**已修复**。Agent 在 Windows 以显式受限 DACL 创建秘密文件与状态目录，Unix 私有目录以 `0700` 创建，systemd 启用 `UMask=0077`。Server 安装脚本为配置、客户端、证书及数据路径配置服务账号、管理员和 SYSTEM 的 ACL。验证覆盖 Windows Agent 文件操作及 PowerShell 语法，未执行真实服务安装。

### CR26B-16（中 · 双模型共识）`:7444` 更新下载忽视控制取消、并发大文件校验未节流且安装器升级命令冲突

- **来源**：Astra M5 + Carbon M-03
- **位置**：[DataAcceptorService.cs](../../src/RelayLink.Server/Runtime/DataAcceptorService.cs#L140-L169)、[UpdateDownloadRegistry.cs](../../src/RelayLink.Server/Runtime/UpdateDownloadRegistry.cs#L45-L56)、[UpdateCheckService.cs](../../src/RelayLink.Server/Runtime/UpdateCheckService.cs#L145-L175)、[UpdateCheckService.cs](../../src/RelayLink.Server/Runtime/UpdateCheckService.cs#L415)、[UpdateCommands.cs](../../src/RelayLink.Protocol/UpdateCommands.cs#L133-L168)
- **现象与影响**：Agent 发送 `UpdateDownloadCancel` 取消已认领租约后，`UpdateDownloadRegistry.Cancel` 因 `Claimed` 直接跳过，且 `DataAcceptorService.SendUpdateAsync` 未链接 `lease.Pending.Token`，造成黑洞连接最长挂死 60 秒并拒绝后续重试；多 Agent 同时拉取已缓存包时在获取并发槽位前先各自全盘计算 SHA-256；`UpdateCommands` 为 `windows-installer` 拼接了只读检查却既无实际备份拷贝，又会在旧版 `LocalService` 独占 ACL 的 `.pfx` 上误报拒绝访问。
- **修复建议**：将 `lease.Pending.Token`（以及支持认领后主动取消的控制令牌）链接到 `SendUpdateAsync` 生命周期；对更新准备与校验加并发队列或按缓存代次合并结果；修复 `windows-installer` 升级命令：在 `$stage` 外留存可读配置/状态时间戳备份，并兼容迁移由 `LocalService` 持有的旧版 `.pfx`（不在预检阶段阻断提权安装器）。
- **处置（2026-12-07）**：**已修复**。认领后仍可取消更新数据流，归还槽位并保持句柄单一所有者。缓存档案并发复验限制在两个任务内，安装器命令把配置及可读状态复制到独立备份目录。取消竞争、升级模板及 1 秒停读测试参与 Release 单测。

### CR26B-17（中 · 双模型共识）直连字节未计入流量历史与 `AdminWeb`，`AgentWeb` 缺实时传输路径显示

- **来源**：Carbon M-04 + Astra L1
- **位置**：[TrafficHistoryService.cs](../../src/RelayLink.Server/Runtime/TrafficHistoryService.cs#L41-L48)、[types.ts](../../src/RelayLink.AdminWeb/src/types.ts#L17-L80)、[main.tsx](../../src/RelayLink.AdminWeb/src/main.tsx#L874-L886)、[main.tsx](../../src/RelayLink.AdminWeb/src/main.tsx#L1163-L1181)、[AgentLocalDashboard.cs](../../src/RelayLink.Agent/AgentLocalDashboard.cs#L55-L71)、[main.tsx](../../src/RelayLink.AgentWeb/src/main.tsx#L800-L926)
- **现象与影响**：`TrafficHistoryService` 统计通道与总览分钟增量时统计了 `PeerOpenedTotal`（含直连开启次数），却漏计 `PeerDirectBytesToTarget` 与 `PeerDirectBytesToCaller`；`AdminWeb` 未接入这两个字段导致纯直连通道长期显示 `0 B`；`AgentLocalDashboard`（`/api/v2/status`）与 `AgentWeb` 仅显示配置的静态 `peerRoutingPolicy`，在发生 `preferDirect` 自动回退时无法直观反映当前实际路径（`direct_quic` / `direct_tcp` / `relay`）。
- **修复建议**：将 `PeerDirectBytes*` 纳入 `TrafficHistoryService` 增量与 `AdminWeb` 类型/卡片展示（保留中继密文与直连明/密文分项）；在 `AgentLocalDashboard` `/api/v2/status` 为映射暴露活跃连接的实测路径计数并在 `AgentWeb` 呈现。
- **处置（2026-12-07）**：**已修复**。分钟流量历史新增直连分类及总量，AdminWeb 显示直连次数、流量与路径提示，Agent v2 状态和 AgentWeb 显示每个映射按直连协议与中继统计的活跃数。分钟采样断言与 Web 测试覆盖。

### CR26B-18（中 · 双模型共识）自动化 `IdempotencyCache` 并发竞态与管理员断连遗留 `Applying`

- **来源**：Astra M6 + M7 + Carbon L-01
- **位置**：[AutomationEndpoints.cs](../../src/RelayLink.Server/AutomationEndpoints.cs#L462-L525)、[AutomationEndpoints.cs](../../src/RelayLink.Server/AutomationEndpoints.cs#L823-L858)、[AutomationChangeService.cs](../../src/RelayLink.Server/Automation/AutomationChangeService.cs#L274-L295)
- **现象与影响**：`IdempotencyCache` 未按 `GrantId` 隔离且在 `TryReserve` 后立即向并发重复请求返回虚假的 `200 OK { replayed = true, auditStatus = "recorded" }`（即便首次请求尚在执行或随后失败/审计异常），且无实际变更的 `PATCH` 仍触发落盘与会话对账；`AutomationChangeService` 进入 `Applying` 状态后沿用 HTTP 请求 `cancellationToken`，管理员关闭浏览器会跳过补偿，在重启对账前锁死该变更。
- **修复建议**：按 `(GrantId, IdempotencyKey)` 分区并保存异步进行中任务/最终响应对象，并发重试等待原操作完成再返回真实状态与 `auditStatus`；零实际字段改动提前返回且不写盘；进入 `Applying` 后改用与请求断开解耦的有界服务端执行与终态结算令牌。
- **处置（2026-12-07）**：**已修复**。以 `(GrantId, key)` 缓存进行中任务与真实终态，重复提交共享结果，结构变更进入 `Applying` 后使用独立有界期限并写入 `Applied` 或 `Failed`。单测覆盖并发相同键、跨授权隔离和失败终态。

### CR26B-19（中 · 双模型共识）线协议版本帧门禁不全与直连认证转录缺少长度前缀/`MappingId`

- **来源**：Astra M8 + Carbon L-01
- **位置**：[FrameConstraints.cs](../../src/RelayLink.Transport/FrameConstraints.cs#L7-L12)、[PeerDirectAuth.cs](../../src/RelayLink.Transport/PeerDirectAuth.cs#L38-L66)、[PeerDirectAuth.cs](../../src/RelayLink.Transport/PeerDirectAuth.cs#L109)
- **现象与影响**：`FrameConstraints.ValidateVersion` 仅拦截了 v5 更新帧，对 v3 会话未拦截 v4 `UdpDatagram` 及 v5 `Http*`/`PeerRelay*`/`PeerDirect*` 控制帧；`PeerDirectAuth.ReadAuthFrameAsync` 允许 16–128 字节可变字段，但 `ComputeDirectProof` / `ComputeDirectHandshakeId` 拼接未加长度前缀且未纳入 `binding.MappingId`（与 `DES-011 §2.4` 不完全一致）。
- **修复建议**：补全所有 v4/v5 `FrameType` 的最小协议版本门禁；固定 `ReadAuthFrameAsync` 接收精确 32 字节随机数/证明（或加 4 字节长度前缀），并在向后兼容前提下将 `MappingId` 纳入长度前缀化的新版直连证明转录（通过能力位协商避免破坏旧端互操作）。
- **处置（2026-12-07）**：**已修复**。v5 专用控制帧现在同时经读写版本门禁。v4 UDP 仍通过业务隧道内的长度数据报传输，入口已有协议版本检查。认证帧要求 32 字节随机数和证明，协商新版时认证绑定 `MappingId` 并采用长度前缀。

### CR26B-20（中 · 双模型共识）自托管发行 CI 缺少三语言 SDK 校验，且直连测试跳过盲区掩盖明文测试

- **来源**：Astra M9 + Carbon M-06
- **位置**：来源仓库自托管 CI 工作流、[PeerDirectIntegrationTests.cs](../../tests/RelayLink.IntegrationTests/PeerDirectIntegrationTests.cs#L38-L173)
- **现象与影响**：来源仓库自托管 CI 工作流发布前门禁当时未运行 Go、Rust、Java SDK 检查，Python SDK 在缺失解释器时以通知放行，macOS 作业也跳过 `test-macos-agent.sh`；此外 `PeerDirectIntegrationTests` 在缺少 `libmsquic` 的主机上于混合用例首行 `return`，不仅跳过 QUIC 也连带跳过了同方法内的明文 TCP 校验。
- **修复建议**：将 Go/Rust/Java/Python SDK 检查与 `test-macos-agent.sh` 补齐进来源仓库自托管 CI 工作流；将 `PeerDirectIntegrationTests` 中 QUIC 与明文 TCP 拆分独立用例（QUIC 缺失仅作用于 QUIC 用例并通过 `[SkippableFact]` 或独立分类显式可见）。
- **处置（2026-12-07）**：**已修复**。QUIC、明文与回退分开执行，缺少 QUIC 依赖时显示仅相关跳过项。自托管 CI 补齐 Go、Rust、Java、Python 与隔离的 macOS `launchd` 检查，并按自托管 runner 实际环境能力探测降级（具备对应版本工具链或免密提权/`pwsh` 时执行，缺失时输出 `notice` 跳过；Windows 部署预检保持强制，完整六语言 SDK 与 macOS `launchd` 仍由公开仓 GitHub-hosted `ci.yml` 强制门禁）。当前机器验证了集成和脚本语法，自托管与公开仓作业待推送后实测。

### CR26B-21（中 · 双模型共识）原生 IPv6 直连能力与 `DES-011` 设计声明存在实现差距

- **来源**：Astra M10 + Carbon M-05
- **位置**：[PeerQuicDirectTransport.cs](../../src/RelayLink.Transport/PeerQuicDirectTransport.cs#L58-L137)、[PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs#L952)、[DES-011](../design/peer-direct-and-relay.md#L56-L57)
- **现象与影响**：`GetLocalHostAddresses`、`CreateExternalUdpSocket` 与 `passiveTcp` 监听器均硬编码 IPv4（`AddressFamily.InterNetwork` / `IPAddress.Any`），与 `DES-011` 声称支持 IPv4/IPv6 双栈候选不符，纯 IPv6 主机间无法建立直连。
- **修复建议**：实现按地址族分离的双栈或原生 IPv6 UDP/TCP 外部候选采集与监听套接字（仅在可用协议族上探测并在不兼容时清晰回退同模式中继），并补充原生 IPv6 单元/集成测试与 `DES-011` 边界同步。
- **处置（2026-12-07）**：**已修复**。候选采集、外部 UDP / STUN 和被动 TCP 支持原生 IPv6，保留双栈缺省行为。新增原生 IPv6 端到端测试；本机没有可用的无作用域 IPv6 地址，该测试显示跳过。

## 6. 低危发现（Low）

### CR26B-22（低 · 双模型共识）SDK 错误码契约不一致、Rust/TS SDK 边界与 `RelayLink.Cli` 子命令解析缺陷

- **来源**：Astra L2 + Carbon L-02
- **位置**：[errors.json](../../contract/errors.json#L30-L35)、[lib.rs](../../sdk/rust/src/lib.rs#L103-L117)、[lib.rs](../../sdk/rust/src/lib.rs#L204-L360)、[dataPlane.ts](../../sdk/typescript/src/dataPlane.ts#L110-L116)、[CliApp.cs](../../src/RelayLink.Cli/CliApp.cs#L547-L555)、[CliApp.cs](../../src/RelayLink.Cli/CliApp.cs#L653-L723)、[commands.md](../../skills/relaylink-admin/reference/commands.md#L3-L57)
- **现象与影响**：(1) `contract/errors.json` `dataPlaneCodes` 为旧大写列表，与 `conformance/data-plane.json` 及六语言实现不符；(2) Rust SDK 发现 HTTP 响应读取缺容量上限且 chunked 解码加法未用 `checked_add`，连接 `localhost` 仅尝试首地址并忽略 `connect_timeout`；(3) TypeScript SDK `shutdownWrite` 未异步等待 `socket.end` 错误回调；(4) `CliApp.MappingsAsync` 未校验子命令名（执行 `relaylink mappings rm` 会静默执行 `ls` 返回 `0`）、`ChangesAsync` 在 `--dry-run` 仍先校验在线会话、`ParseSubArguments` 误吞 `-` 开头参数值，且 Skill 参考文档与 CLI 实际输出存在偏差。
- **修复建议**：统一 `contract/errors.json` 为 7 个小写 `snake_case` 错误码；加固 Rust SDK 响应上限/`checked_add` 及多地址超时拨号循环；完善 TS `shutdownWrite` 异步错误边界；严格校验 `CliApp.MappingsAsync` 子命令并修复 `--dry-run` 与带参数选项解析，同步 `commands.md`。
- **处置（2026-12-07）**：**已修复**。SDK 契约统一为七个稳定小写错误码，Rust 响应与分块边界有界并尝试解析得到的全部地址，TypeScript 半关闭等待实际完成。CLI 校验映射子命令，变更预览可离线，带值选项明确声明。

### CR26B-23（低 · Astra 独有）以 `root`/`sudo` 运行 `start-server-compose.ps1` 时静默将容器 UID/GID 设为 `0`

- **来源**：Astra L3
- **位置**：[start-server-compose.ps1](../../scripts/start-server-compose.ps1#L99-L100)、[compose.yaml](../../deploy/docker/compose.yaml#L14)
- **现象与影响**：Linux/macOS 未显式传参时，脚本默认取 `id -u`/`id -g` 写入 `RELAYLINK_UID`/`RELAYLINK_GID`。若管理员用 `sudo pwsh` 执行，将静默以 `0:0`（root）运行容器进程，覆盖 `compose.yaml` 的非 root `10001:10001` 默认加固配置。
- **修复建议**：检测到调用者 UID 为 `0` 且未显式指定非零 UID/GID 时默认回退非 root `10001:10001`（或明确报错要求指定非零运行身份），并确保挂载目录属主匹配。
- **处置（2026-12-07）**：**已修复**。Compose 脚本在 root 运行且未指定身份时使用 `10001:10001`，首次部署同步挂载目录和配置属主。保留参数及环境覆盖，此机执行了 PowerShell AST 检查。

### CR26B-24（低 · Astra 独有）官网构建与站点测试对合法 SemVer 预发布标签过滤过窄

- **来源**：Astra L4
- **位置**：[build-website.mjs](../../scripts/build-website.mjs#L40-L42)、[site.test.mjs](../../website/tests/site.test.mjs#L14)、[release.yml](../../.github/workflows/release.yml#L36)
- **现象与影响**：`release.yml` 接受任意合规 SemVer 预发布标签（如 `v1.0.0-beta`），而网站构建与测试正则 `-[a-z]+\.\d+` 仅匹配点分数字格式，造成合法预发布说明在官网中英文页面静默缺席且测试依然通过。
- **修复建议**：放宽并统一 `build-website.mjs` 与 `site.test.mjs` 的 SemVer 2.0.0 标签正则与预发布排序比较逻辑，按文档目录独立枚举验证收录完整性。
- **处置（2026-12-07）**：**已修复**。官网按 SemVer 2.0 预发布规则枚举及排序，测试独立从发布目录枚举并验证 `beta`、数字段和构建标识。

### CR26B-25（低 · 双模型共识）文档实现描述滞后、示例配置缺失 `peerDirect` 且单测固定休眠 60 秒

- **来源**：Astra L5 + Carbon L-03
- **位置**：[documentation-policy.md](../../docs/development/documentation-policy.md#L27)、[ai-automation-and-sdk.md](../../docs/design/ai-automation-and-sdk.md#L239-L327)、[peer-direct-and-relay.md](../../docs/design/peer-direct-and-relay.md)、[update-notification-and-distribution.md](../../docs/design/update-notification-and-distribution.md)、[AgentUpdateTests.cs](../../tests/RelayLink.UnitTests/AgentUpdateTests.cs#L28-L91)
- **现象与影响**：`DEV-002` 状态词表尚未收录 `docs/README.md` 已使用的 `Implemented`；`DES-010` 列出 8 个尚未在 `AutomationEndpoints`/`CliApp` 落地的管理接口且 `AutomationScopes` 暴露对应空权限作用域；`DES-012` 仍以未实现口吻描述 `rc.17` 已交付机制；`config/examples/` 缺 `peerDirect` 配置示例；`AgentUpdateTests` 中 `stalled` 用例硬等待 60 秒真实流超时拖慢单测。
- **修复建议**：在 `DEV-002` 补全 `Implemented` 状态定义（同时严守规则不擅自将待审批 `Draft`/`Proposed` 改标 `Accepted`）；在 `DES-010`、`DES-011`、`DES-012` 准确标注已交付基线与远期规划边界；为 `config/examples/*.json` 补充 `peerDirect` 脱敏示例；为 `AgentUpdateDownloads` 注入可控读超时使 `AgentUpdateTests` 降至 1–2 秒内完成。
- **处置（2026-12-07）**：**已修复**。补充 `Implemented` 定义、已交付接口与后续范围、直连设置及更新行为；更新停读回归使用 1 秒注入期限。检查了中英文索引、站点构建、示例 JSON 与 .NET 测试。

## 7. 架构演进、工程质量与 `v1.0` 路线图建议

以下结构性改进建议面向 `v0.1.0` GA 评审及后续演进（注意遵循仓库“不擅自扩展需求”原则，新增功能与接口扩展须先由需求与 ADR 评审拍板）：

### P0 — 正式版（`v0.1.0` GA）前必改与门禁

1. **收敛直连租约与策略闭环（`CR26B-01`、`CR26B-02`、`CR26B-05`–`CR26B-09`、`CR26B-12`）**：优先保证 `ADR-0013` 事务性审计门禁、本机网络策略绝对优先级、QUIC `KeepAliveInterval`、挂起时钟安全与重启配额恢复精确性；未全部完成并通过回归前不推荐将 `preferDirect` 设为默认策略。
2. **保障跨版本与向前升级链路（`CR26B-03`、`CR26B-04`、`CR26B-16`）**：尽早合入 `rc.17` 快照哈希兼容与 `SHA256SUMS` 宽容解析，确保未来发布扩展资产（`RelayLink.Cli`、`linux-arm64`、签名等）不致引发已部署服务端断链。
3. **补全服务安装安全权限与 CI 门禁对称（`CR26B-15`、`CR26B-20`）**：堵住非安装器 Windows Agent 秘密文件 DACL 与 Server 服务脚本权限缺口，确保自托管发行 CI 覆盖全部六语言 SDK 与 macOS `launchd` 验收。
4. **消除多环境误连与并发覆写风险（`CR26B-10`、`CR26B-11`、`CR26B-18`）**：完成写锁内 `PATCH` 局部合并、六语言 SDK 多 profile 歧义拦截与自动化幂等态串行/隔离。

### P1 — 近期迭代高收益工程演进

1. **单文件巨石模块拆分（可维护性）**：
   - 将 [PeerRelayRegistry.cs](../../src/RelayLink.Server/Runtime/PeerRelayRegistry.cs)（1,192 行）拆分为中继转发编排、P2P 直连状态机/租约协同与配额管理器；
   - 将 [PeerSessionCoordinator.cs](../../src/RelayLink.Agent/PeerSessionCoordinator.cs)（1,210 行）拆分为本机入口监听、中继数据建连与直连探测尝试；
   - 将 [Server/Program.cs](../../src/RelayLink.Server/Program.cs) 管理端路由按模块拆出 `AdminEndpoints` / `DashboardEndpoints`，与 `AutomationEndpoints`、`UpdateEndpoints` 对齐；
   - 将 [AdminWeb/src/main.tsx](../../src/RelayLink.AdminWeb/src/main.tsx)（2,400+ 行）与 [AgentWeb/src/main.tsx](../../src/RelayLink.AgentWeb/src/main.tsx)（1,200+ 行）按客户端卡片、通道弹窗、映射弹窗、活动连接、更新横幅拆分为独立组件。
2. **统一 SQLite `audit.db` 串行写通道与直连流量/路径可观测性（`CR26B-09`、`CR26B-17`）**：合并 `AuditService` 与 `DirectLeaseStore` 的写锁/连接调度，补全直连流量历史与 AgentWeb 实测路径反馈，为后续（经评审后）暴露只读 Prometheus/OpenTelemetry 指标预留计数抽象。
3. **集中完成挂起 `Draft`/`Proposed` 文档评审**：待人类评审会签后，将已在主线交付且证据充分的 `REQ-001J`/`REQ-001L`/`REQ-001P`/`REQ-001R`、`DES-001`–`DES-012` 与 `ADR-0001`/`0018`/`0024`/`0035`/`0036`/`0044` 正式更新审批状态，并将待确认的 `DES-010` 8 个未落地接口或纳入计划实现、或明确移出首期契约。

### P2 — 中长期（`v0.2+` / `v1.0`）演进

1. **供应链签名与全平台产物矩阵**：待 `CR26B-04` 在存量服务端上线窗口充分铺开后，为 Windows 安装包/CLI 增加 Authenticode 代码签名、为 macOS 增加 Developer ID 公证、增加 `RelayLink.Cli` 与 `linux-arm64` 发行归档及 `SHA256SUMS` 签名。
2. **线协议清理与模糊测试**：在文档化的升级过渡期后规划精简 `v3`/`v4` 兼容分支，并为 `StunProtocol`、`FrameReader`、`PeerProbePolicy` 与 `UpdateCommands` 增加模糊测试（Fuzzing）及长时间高并发压测流水线。
3. **跨网双栈与对称 NAT 穿透增强**：在完善 IPv6 直连测试环境的基础上评估双端锥形 NAT 下 TCP 同时打开（Simultaneous Open）的收益与复杂度。

## 8. 验证与闭环记录

- **本阶段（2026-12-06 审查汇总）**：双模型只读盲审 + 协调者源码交叉核验全部完成，原主工作树代码零非授权改动，网站静态生成与站点测试待索引更新后复验。
- **2026-12-07 子工作树验证**：基于 `39e35c5` 完成 25 项整改。Release 解决方案构建通过，0 警告、0 错误。.NET Release 单测 405 通过、0 失败；开启 Peer TLS 的集成测试 139 通过、0 失败、1 跳过。跳过项为原生 IPv6 直连，本机没有可用的无作用域 IPv6 地址。
- **Web 与 SDK**：AdminWeb 类型、构建、格式及测试均通过（20 通过、0 失败）。AgentWeb 构建、格式及测试均通过（9 通过、0 失败）。官网生成 94 页，中英文各收录 18 个版本（8 通过、0 失败）。TypeScript SDK 和本机 WSL Python SDK 均为 3 通过、0 失败。Go、Rust、Java 工具链在本机不可用。
- **本地检查**：Skill 包装器语法、18 份 PowerShell 脚本的 AST、2 条生成的 Windows 安装器命令的 AST、macOS 验收脚本 Bash 语法、CLI 离线预览与无效子命令返回值均已核验。改动文本为无 BOM UTF-8 和 LF，示例 JSON 可解析，英文索引无汉字，`git diff --check` 通过。真实服务安装与自托管 CI 作业待相应运行环境验证。

### 2026-12-07 第 1 轮复审整改

| 复审项 | 整改与回归 |
| --- | --- |
| 1–2 | Windows Server 安装器将敏感文件、SQLite 及其伴随文件限制在专用数据目录内，拒绝重解析点和硬链接。现有文件归管理员组所有，受保护 DACL 只授权服务账号、管理员组和 SYSTEM。运行时保留满足权限要求的 DACL，单测覆盖仅有 Modify 权限的服务账号和额外宽松授权。 |
| 3–5 | Caller 在唤醒请求等待者前同步登记直连尝试。Server 在状态锁内检查首租确认、取消和撤销，再进入 Prepare。首租与打开审计共用 1024 项审计入口并在同一事务提交。回归覆盖相邻控制帧、双确认后取消与审计入口饱和。 |
| 6–7、11–12 | 单条直连续租写入失败只撤销该连接。撤销后保留 500 ms 接收 Caller 的最终计数，未收到时标记计数尾部未知。重启前的全部占用计入配额，单调期限到达即释放，审计结算继续重试。回归注入 SQLite 续租故障、模拟末尾报告及超时，并阻塞结算验证降额后的历史配额。 |
| 8、19–20 | 自动化安全变更只在配置写锁内修改加密字段，保留同期写入的其他字段。终态持久化失败后后台依据已保存配置对账，避免重放写入。PATCH 在进入幂等缓存前拒绝含 null 的 tags。回归覆盖并发配置更新、终态落库故障及无效 tags。 |
| 9 | QUIC 只接受已通过策略且预留探测预算的候选 IP。允许策略范围内的 NAT 端口变化，应答和重发均计入对端与目标 IP 预算。回归覆盖候选校验及预算消耗。 |
| 10、17–18 | Agent 启动和恢复时保护既有旧配置备份。Windows 为受管文件和目录建立显式保护的 DACL，Unix 保留已有的安全只读权限。回归覆盖旧备份与安全只读文件。 |
| 13–14 | 发布就绪需要完整的已知资产与校验值，未来额外资产可忽略。Server 最新发布和 Agent 对齐版本分别报告结果。回归包含最新元数据 5xx 及对齐版本缺少资产和校验值。 |
| 15–16 | 每个未认证 TCP 握手有独立期限，超时后释放并发槽位。QUIC 内部适配器、监听和客户端选用相符的回环地址族。回归先占满 TCP 握手槽位，并建立原生 IPv6 回环 QUIC 连接。 |
| 21–22 | Compose 切换到非 root 账号前检查历史挂载属主及符号链接，拒绝不安全升级并提示调整属主。自托管 CI 预检 Python、Go、Rust 和 JDK 版本，CI 文档同步 SDK 和 macOS launchd 检查。 |
| 23–25 | 六语言 SDK 先检查匹配条目的传输协议，再判断多 profile 歧义。共享契约增加无效 transportProtocol 场景。Rust 将 DNS 与多地址连接纳入同一总时限，并保留 UDP 绑定错误码，增加限时与地址分配测试。 |
| 26–29 | CLI 对全局和子命令共用带值选项解析，可通过等号传入与选项同名的值。AdminWeb 历史提示区分中继与直连的数据来源。同步 Skill 权限、DES-010 已交付 PATCH 字段、DES-011 的 rc.18 和后续 frame 53。校验变更文件编码、换行与结尾。 |

- **.NET Release**：解决方案及两套 Web UI 构建通过，0 警告、0 错误。单元测试 418 通过、0 失败、0 跳过。开启 Peer TLS 的集成测试 140 通过、0 失败、1 跳过。原生 IPv6 回环 QUIC 用例通过。原生 IPv6 明文远端候选测试因本机缺少可用的非回环、无作用域 IPv6 地址而跳过。
- **Web**：AdminWeb 类型检查、构建和格式检查通过，21 个测试通过、0 失败。AgentWeb 构建和格式检查通过，9 个测试通过、0 失败。官网生成 94 页，中英文各收录 18 个版本，8 个测试通过、0 失败。
- **SDK**：TypeScript 3 通过，WSL Python 3 通过，Go 6 通过且 `go vet` 通过，Rust 2 个单测和 4 个一致性用例通过，均为 0 失败。使用本机 JDK 21.0.8 编译并直接运行 Java `ConformanceRunner`，6 组验证通过。
- **本地检查**：18 份 PowerShell 脚本 AST、Skill 包装器语法、macOS 验收脚本 Bash 语法、Windows 安装路径夹具、示例配置 JSON、英文索引及 `git diff --check` 均通过。102 个变更或新增文件为无 BOM UTF-8、仅 LF，并以 LF 结尾。Windows 路径夹具覆盖专用路径、共享目录、祖先联接点和硬链接。实际 Windows 服务注册、Compose 部署和 macOS launchd 验收未在本机执行。

### 2026-12-07 第 2 轮复审整改

| 复审项 | 整改与回归 |
| --- | --- |
| 1–3、13 | 关闭时停止授予租约，保留全局、客户端、通道配额至双端确认传输关闭或最后发出的租约保守到期。已开始发送的续租计入期限。确认放行与取消共用状态锁，候选在接收端 Start 发出后转发，最终字节要求报告序号和计数有效。回归覆盖单端确认、到期释放、相邻 TargetReady 与 Cancel、候选顺序及无效最终计数。 |
| 4–9 | Windows Server 安装器按父目录到叶子的顺序保护敏感路径及其全部受管祖先，Windows 安装脚本显式读取 UTF-8 JSON。Agent 创建旧备份前验证祖先，拒绝 Windows 硬链接，Unix 替换需要收紧权限的备份。正常启动也检查旧备份；Windows 验证所有者、继承和所需权限，指纹命令用同一方式保护两级目录。回归覆盖恶意链接、启动权限修复以及 Windows PowerShell 5.1 中文路径。 |
| 10–11 | 在配置写锁内读取最新通道并检查当前自动化入口及通道类型。后台重试同一已知执行结果，启动按申请 ID 的持久化结果恢复，未知结果交管理员核对。回归覆盖设置执行前的写锁内配置变化、终态写入故障及其间的后续管理修改、存在同名目标时的无证明恢复。 |
| 12 | Agent 的 `matchServer` 状态依据对齐版本和缓存可用性，Server 最新版本错误单独报告。回归分别核验 Server 状态、本地 Agent 状态和控制帧推送。 |
| 14–15 | Caller 在握手期间对已批准端点的认证探测重发应答，并计入预算。允许绑定多地址和地址族，释放未获选的套接字。回归覆盖首个应答丢失、TCP 监听并发和候选上限内保留 IPv6。 |
| 16–17 | Compose 在首次部署及升级写权限前验证现有路径与祖先，按目标 UID、GID 和权限位验证已有挂载。夹具覆盖首次部署的符号链接、非 root 的历史属主、组权限和属主位优先。 |
| 18–21 | CLI 拒绝给 `--reset` 等无值选项附加值；Rust 在连接时限内等待 DNS 槽位；Go 保留地址校验错误；CI 按各工具的版本行解析，忽略 Java 环境提示。各项均有输入边界回归。 |

- **.NET Release**：解决方案与两套 Web UI 构建通过，0 警告、0 错误。单元测试 431 通过、0 失败、0 跳过，其中独立运行的 C# SDK 一致性测试 3 通过。开启 Peer TLS 的完整集成测试 140 通过、0 失败、1 跳过。原生 IPv6 回环 QUIC 通过。原生 IPv6 明文直连因本机无可用的非回环 IPv6 地址而跳过。
- **Web**：AdminWeb 类型检查、构建、格式检查通过，21 个测试通过。AgentWeb 构建、格式检查通过，9 个测试通过。官网生成 94 页和每种语言 18 个版本，8 个测试通过。三套 Web 测试均为 0 失败。
- **SDK**：TypeScript 3 通过，Python 3 通过，Go 6 通过且 `go vet` 通过，Rust 3 个单测与 4 个一致性测试通过，均为 0 失败。本机 JDK 21.0.8 的 Java `ConformanceRunner` 直接运行，6 组通过。带 `JAVA_TOOL_OPTIONS=-Xmx2g` 的实机工具链预检与版本解析夹具均通过。
- **语法与文件**：19 份 PowerShell AST、5 份 ESM、2 份 Bash 脚本语法通过。部署夹具分别在 Windows PowerShell 5.1 与 PowerShell 7 通过。111 个变更或新增文件为无 BOM UTF-8、仅 LF，并以 LF 结尾。`git diff --check` 通过。实际 Windows 服务安装、Compose 部署和 macOS launchd 验收未执行。

### 2026-12-07 第 3 轮复审整改与最终验收

| 复审项 | 整改与回归 |
| --- | --- |
| 1–3 | Windows Agent 安装与更新使用同一权限流程，对 `agent.json`、旧版备份和受管状态设置管理员组所有权及受保护的三方 SID 许可。状态目录及身份文件在使用前逐级验证。迁移校验内容前保护旧备份，内容不同仍停止迁移。回归覆盖继承 DACL 的升级、状态根与配置档案目录联接点、旧备份内容不一致。 |
| 4–6 | 直连状态锁冻结第一份有效关闭报告。新租约以 `-1` 表示尚无 Caller 字节报告，使首份 `reportSeq = 0` 的关闭报告在内存、SQLite 和审计中一致。续租字节在事务提交后立即计入运行时指标，再判断是否授权续租。回归覆盖冲突关闭报告、无续租关闭，以及撤权与续租事务交错。 |
| 7–10 | 明文 TCP 各监听器共用接受容量，轮流接受已就绪监听器上的连接，握手期限从接受后开始。Caller 每次拨号独立获取并释放预算。IPv4 和 IPv6 在候选限额前各保留可用地址。QUIC 给因并发限制延后的接口保留探测时间，接口探测期限结束后释放预算。回归包括双监听器单槽位、多本地拨号、IPv4 优先枚举及首个 UDP 接口无响应。 |
| 11–12 | Compose 在首次写入前核对调用者和目标 UID/GID，校验已有挂载文件，并在启动前复查。按实际配置定位 SQLite 父目录、数据库及伴随文件、配置与私钥，验证它们的目标 UID 所有权和专用权限。夹具覆盖首次启动身份不匹配、预放置文件、非标准数据库扩展名和组可写目录。 |
| 13 | Go SDK 跳过无效端口的候选，再继续查找可用入口。保留已解析端点的空主机错误以及未知传输协议错误。回归将 `127.0.0.1:0` 放在可用映射之前。 |

- **.NET Release**：解决方案及两套 Web UI 构建通过，0 警告、0 错误。单元测试 440 通过、0 失败、0 跳过。单独运行的 C# SDK 一致性用例 3 通过。启用 Peer TLS 的完整集成测试 140 通过、0 失败、1 跳过。IPv6 回环 QUIC 通过，只有需要非回环、无作用域 IPv6 地址的明文直连用例因本机缺少该地址而跳过。
- **Web**：AdminWeb 类型、构建和格式通过，21 项测试通过。AgentWeb 构建和格式通过，9 项测试通过。官网生成 94 页，中英文各收录 18 个版本，8 项测试通过。三套 Web 共 0 失败。
- **SDK**：TypeScript 3 项、Python 3 项、Go 6 项、Rust 7 项、Java 一致性 6 组验证通过，均为 0 失败。Go `go vet` 通过。Java 使用本机 JDK 21.0.8 编译并直接运行 `ConformanceRunner`。
- **脚本与文件**：部署夹具在 Windows PowerShell 5.1 和 PowerShell 7 均通过。19 份 PowerShell 的 AST、2 份 Bash 和 5 份 ESM 的语法检查通过；`scripts/check-sdk-toolchains.sh --self-test` 通过。111 个变更或新增文件为 UTF-8 无 BOM、仅 LF，并以 LF 结尾。`git diff --check` 通过。已清理 Vite 与 Vitest 缓存，工作树无未跟踪的临时缓存目录。Windows 服务安装和 Compose 部署以本地权限与挂载夹具验证，实际服务注册、容器部署及真实远程 CI 运行待推送后校验。
