# RelayLink 验证状态

文档 ID：TST-001\
状态：Active\
版本：v1.37.0\
更新日期：2026-11-29

本文记录当前仓库可重复执行的验证证据，不替代[需求文档](../requirements/README.md)的验收标准，也不把未在目标环境运行的项目标记为通过。

## 2026-11-29 公网跨区域实测与回退并发修复

在完成下方局域网与自动化验收后，使用 **东京云主机**（Ubuntu 24.04.4、`libmsquic 2.6.4`，运行 Server + `tokyo-target`）、**硅谷云主机**（Ubuntu 26.04、`libmsquic 2.6.4`，运行 RFC 8489 STUN 应答与 `sv-agent`）与 **Windows 本机**（经 **本地代理出口** 运行 `win-caller`）完成公网跨区域实测；测试防火墙仅按 `/32` 来源放行控制/数据与 `13478/udp` STUN，未放开临时 UDP 高端口，验证真实状态防火墙/NAT 打洞：

- **硅谷云主机 ↔ 东京云主机跨太平洋公网直连与撤权**：
  - `W1`（`tk-q-tcp`，加密 QUIC TCP）：真实跨太平洋打洞直连成功（`transport_path = 'direct_quic'`、`encrypted = 1`，STUN 记录东京云主机公网反射 UDP 端口 `44282/48212/52207`，64 KiB 随机载荷往返及半关闭 `1292.5 ms`，服务端 `:17444` 中继计数 `peerCiphertext = 0`）。
  - `W2`（`tk-q-udp`，加密 QUIC 单播 UDP）：`0 / 1 / 32769 / 65507` 字节报文零重复完整往返（`transport_path = 'direct_quic'`、`encrypted = 1`，`peerDirectBytes = 98277 / 98277`，打洞建连后 1 字节往返延迟 `107.6 ms`，服务端中继字节为 `0`）。
  - `W3`（`tk-p-tcp`，明文通道未放行公网入站）：自动回退至明文中继（`transport_path = 'relay'`、`encrypted = 0`，转发 `65600 / 65568` 字节、`peerDirectOpenedTotal = 0`）。
  - `W4`（实时撤权）：管理员 `DELETE /api/v1/admin/clients/tokyo-target/channels/tk-q-tcp/connections/...` 返回 `204`（审计记 `admin_disconnected`），硅谷云主机侧建连即时收到对端重置（`ConnectionResetError` / `Errno 104`）。
- **发现并修复回退并发竞态与回归验证**：
  - 公网首次实测捕获高 RTT 场景下 `PeerDirectAgentAttempt.CancelPreActive` 在尝试清理释放后触发 `ObjectDisposedException` 导致控制连接重连的问题；已在 [PeerDirectAgentAttempt.cs](../../src/RelayLink.Agent/PeerDirectAgentAttempt.cs) 增加线程安全 `disposed` 与 `SafeCancel` 保护，并在 [PeerDirectTests.cs](../../tests/RelayLink.UnitTests/PeerDirectTests.cs) 新增并发回归用例 `Direct_agent_attempt_cancel_and_revoke_after_dispose_are_noops`。
  - 修复后重跑：单元测试 **404/404**（Release），开启 `EnablePeerTlsTests=true` 的集成测试 **137/137**（Release）全量通过。
  - 更新三端后在 **Windows 本机** 经 **本地代理出口** / NAT 环境下复测 `W5`（Windows 本机 → 硅谷云主机 TCP 64 KiB、`10135.5 ms`）、`W6`（Windows 本机 → 硅谷云主机 UDP `0/1/32769/65507` B）、`W7`（Windows 本机 → 东京云主机 TCP 64 KiB、`9611.9 ms`）：UDP 直连在 6 秒窗口内未能穿透代理出口后均零异常自动回退至内层 TLS 中继（`transport_path = 'relay'`、`encrypted = 1`），无 `ObjectDisposedException` 或控制会话重连。
- **收尾核验**：东京云主机、硅谷云主机临时测试目录、进程与全部临时防火墙规则均已删除并经 `DescribeFirewallRules` 核对恢复原状。对无法保留 UDP 映射的代理或双对称 NAT 路径，系统按设计自动回退至同加密模式中继。

## 2026-11-29 授权互访 P2P 直连与同模式中继回退（DES-011 / ADR-0043）

在 Windows x64（.NET SDK 10.0.115、Release）完成 DES-011 全量单元与集成验证，并与 **局域网 Linux 主机**（Ubuntu 24.04、`libmsquic 2.6.4`）完成跨主机实测：

- **单元测试**：`dotnet test tests/RelayLink.UnitTests/RelayLink.UnitTests.csproj --configuration Release -p:SkipAdminWebBuild=true` 全量 **403/403** 通过（含 [PeerDirectTests.cs](../../tests/RelayLink.UnitTests/PeerDirectTests.cs) 对 IPv4 映射还原与默认拒绝、跨会话 IP/对端探测预算、RFC 8489 STUN 编解码、HMAC 绑定证明、系统挂起后单调租约失效、v3/v4 协议字段剥离以及 SQLite `direct_lease_occupancy` 重启恢复的验证）。
- **集成测试**：`dotnet test tests/RelayLink.IntegrationTests/RelayLink.IntegrationTests.csproj --configuration Release -p:EnablePeerTlsTests=true -p:SkipAdminWebBuild=true` 全量 **137/137** 通过（含 [PeerDirectIntegrationTests.cs](../../tests/RelayLink.IntegrationTests/PeerDirectIntegrationTests.cs) 对 QUIC/ICE-TCP × TCP/UDP × 直连/回退 8 组合矩阵、错误访问证明零回退、`MaxConnections=1` 服务端重启占用保留与 `server_restart_lease_expired` 结清、管理员断开撤销的验证）。
- **前端构建与单测**：AdminWeb **20/20**（`typecheck && test && build && format:check`）通过；AgentWeb **9/9**（`build && test && format:check`）通过，覆盖 `peerRoutingPolicy` 配置、`优先直连` 徽标、活跃直连 `直连 QUIC`/`直连 TCP` 与审计 `transportPath` 展示。
- **跨主机局域网真机验收（Windows 本机 ↔ 局域网 Linux 主机 Ubuntu 24.04）**：
  - `direct_quic`（TCP 与 `0/1/32769/65507` 字节单播 UDP）：`transport_path = 'direct_quic'`、`encrypted = 1`，服务端数据端口转发字节 `peerCiphertextToTarget = 0`、`peerCiphertextToCaller = 0`，`peerDirectOpenedTotal = 1`，去重直连审计字节 `65536 / 65536`。
  - `direct_tcp`（TCP 与 `0/1/32769/65507` 字节单播 UDP）：`transport_path = 'direct_tcp'`、`encrypted = 0`，服务端数据端口转发字节 `peerCiphertextToTarget = 0`、`peerCiphertextToCaller = 0`。
  - **实时撤权**：对活动直连执行 `DELETE /api/v1/admin/clients/.../connections/...` 返回 `204`，审计记 `admin_disconnected` 且 Windows 本机业务连接立即关闭。
  - **强制回退（`allowedCidrs = []`）**：加密与明文入口均未开启直连（`peerDirectOpenedTotal = 0`），自动回退至同模式 `relay`（`encrypted=1` 中继 `66303/67074` 字节；`encrypted=0` 中继 `65600/65568` 字节，UDP 零重复投递）。
- **明确边界**：公网跨云实测见上方 2026-11-29 记录；默认策略仍为 `relayOnly`，候选用尽或缺少探测许可/本机 MsQuic 依赖时均自动回到同模式中继。

## 2026-11-28 授权互访中继与界面审查修复

在 Windows x64、.NET SDK 10.0.115、Release 上，阻塞一个目标的控制写入后，同一访问方仍能从另一目标获得建立许可。取消访问方会释放慢请求的配额。旧握手在准入期间遇到目标从 TCP 改为 UDP 时，会拒绝打开目标，只产生一条有原因的拒绝审计。尚在建立的连接因撤权或断线结束时记录中止。单元测试使用可控时钟验证业务空闲计时从放行开始。[中继准入和审计测试](../../tests/RelayLink.UnitTests/PeerRelayReliabilityTests.cs) · [空闲计时测试](../../tests/RelayLink.UnitTests/RuntimeCorrectnessTests.cs)

在真实 Server 与 Agent 回环进程中，v4 Agent 分别作为访问方和目标，单播 UDP 的加密与明文四种组合均双向收发。旧 v5 Server 使用 rc.14 发行包，两个新 Agent 经旧握手完成加密和明文 UDP 收发，状态接口对旧 Server 未提供的模式返回未知。新版路径上的错误 UDP 访问证明未触达目标服务，目标准备失败时的首包在修复配置后也没有重放。[v4 混合版本](../../tests/RelayLink.IntegrationTests/HttpProxyLegacyAgentTests.cs) · [旧 v5 Server、配置更新及 UDP 拒绝用例](../../tests/RelayLink.IntegrationTests/PeerConnectionTests.cs)

复跑全部旧端用例时，按[旧端运行参数](http-reverse-proxy-verification.md)设置 rc.8、rc.9 Agent，再将 `RELAYLINK_LEGACY_V5_SERVER_ASSEMBLY` 指向核对过发行包 SHA-256 的 rc.14 `RelayLink.Server.dll`，并在同一命令追加 `-p:EnableLegacyV5ServerTests=true`。解决方案 Release 构建为 0 警告、0 错误。单元测试 314/314，开启互访 TLS 和三组旧端用例的集成测试连续两轮 142/142，均无跳过。

较早一轮中的 HTTP 中间证书链用例失败，随后单项及两轮全量均通过，后续排查见下文。映射磁盘快照与监听切换回滚两个单元用例也曾失败，串行运行全套以及随后单独复测两次均通过，这两项初次失败的原因尚未确认。

- 候选版本的 Linux CI（来源运行 46101852917 / job 140845855370）发现中继异常清理用例读取日志时，后台任务仍可能修改同一个列表。测试改用并发队列，并等待 SQLite 写入异常终止原因后再核对错误日志和连接清理结果。该用例在 Windows 的八个独立测试进程中均通过，随后全量单元测试 314/314 通过。
- Windows 候选校验（来源运行 46102235062 / job 140847029182）中，v3 配置更新用例第一次运行收到 HTTP 400，第二次通过。原用例将同一个仅按 TCP 探测的端口用于 UDP。在本机占用该号 UDP 端口时，可重现监听绑定失败的 HTTP 400。改用按实际协议预留的端口后，在相同占用条件下通过了 UDP 过滤、旧摘要和确认帧断言。测试现在会在更新失败时显示协议和服务端返回的原因。
- 另一次 Windows CI（来源运行 46103022907 / job 140849522005）捕获到 HTTPS 用例在客户端构建 X.509 证书链时失败。夹具对不同密钥反复使用同一签发者名称，本机当前用户的中间证书缓存中有 66 张匹配该名称的旧测试证书。测试现为每条链生成独立签发者名称和密钥标识，客户端只信任本次测试根，并禁用签发者证书下载。Windows 上 HTTP 宿主 28 项用例通过，另在 12 个独立进程中验证了缺中间证书时握手失败且上游未收到请求、提供完整 PEM 链时请求成功。
- AdminWeb 15 项、AgentWeb 5 项和网站 6 项测试通过。Chromium 使用构建产物和模拟 API 响应，在 1440 × 900 与 390 × 844 两种窗口下核对了明文连接标识、HTTP 强制加密、审计原因、可用入口计数和长地址显示。真实进程测试另行验证了状态接口对配置变化的响应。P2P 直连和自动回退的早期设计详见[首期设计](../design/peer-direct-and-relay.md)。

## 2026-11-27 互访中继控制面与 QUIC 路径

Windows x64、.NET SDK 10.0.115、Release。在真实 Server 与 Agent 进程中，加密和明文 raw TCP 的双向传输及半关闭、按来源隔离的 UDP 回包均经现有入口。加密与明文分别以启用和省略新能力的调用端提交错误证明，四种组合的目标拨号计数均为零。状态机测试覆盖不同握手标识、重复角色回执、过期尝试、撤权及数据流中的旧就绪字节。[进程测试](../../tests/RelayLink.IntegrationTests/PeerConnectionTests.cs) · [控制面回归](../../tests/RelayLink.UnitTests/PeerRelayControlTests.cs)

QUIC 实验使用本机 MsQuic、固定证书指纹和两个回环 UDP 端点。收发探测包后保留两个套接字，经同一对地址和端口完成 QUIC 握手、正反向字节校验、空及最大 UDP 记录、半关闭。该实验未经过 NAT（当时尚未开放 ICE 候选交换、直连选路、租约或自动回退）。[QUIC 实验](../../tests/RelayLink.IntegrationTests/PeerQuicPathTests.cs) · [首期设计](../design/peer-direct-and-relay.md)

Astra 对本次实现做了独立代码审查，并复核修订。建立超时可立即结束该尝试，共享控制连接会写完已经开始的帧。目标必须回显本次准备许可，Server 在最终放行时复核截止和授权。等待中的连接继续计入待建立额度，配置摘要按已发布配置和协议版本缓存。回归用例暂停最后一条就绪帧，验证尝试先结束、同一连接随后仍能读出完整心跳。配额用例把全局待建立上限设为 1，验证第二个请求在首个目标确认之前被拒绝。[慢写与握手测试](../../tests/RelayLink.UnitTests/PeerRelayControlTests.cs) · [配额与配置版本测试](../../tests/RelayLink.UnitTests/PeerRelayReliabilityTests.cs)

最终解决方案 Release 构建为 0 警告、0 错误。单元测试 310/310，开启互访 TLS 与两组旧端用例后的集成测试 133/133，均无跳过。v3、v4 分别使用 rc.8、rc.9 的 Windows 发行包，已核对 ZIP 的 SHA-256 及解压 DLL 与包内文件的一致性。此前一次全量运行的 HTTP 中间证书用例失败，在最终全量运行和随后三次单项运行中均通过。[旧端运行参数](http-reverse-proxy-verification.md)

## 2026-10-24 Windows 端口状态替换

Verify windows-latest 40118110170（来源运行）中 `Disabling_referenced_client_preserves_configuration_and_revokes_peer_connections` 失败：调用方 Agent 已绑定 `to-visited`，紧接着写入第二个映射时 `AgentPortAllocator.Persist` 的 `File.Move` 抛出 `UnauthorizedAccessException`，`to-visited-b` 未监听，`mappingsReady` 保持 false。同一运行的 Ubuntu、macOS 与网站检查已通过。调用方与被访问方各自把端口状态写在自己的配置目录 `state/<profileId>/ports.json`。失败发生在同一进程内第二次原子替换刚创建的状态文件；Windows 上 `MoveFileEx(MOVEFILE_REPLACE_EXISTING)` 会在扫描器或未共享删除的读取占用该文件时返回拒绝访问或共享冲突。

修复在同一次进程内端口锁中有限次重试该替换，并让集成夹具读取端口文件时允许删除共享。Linux、.NET SDK 10.0.402、Release、`SkipAdminWebBuild=true`：单元测试 217/217；`EnablePeerTlsTests=true` 的集成测试 85/85，包含原先失败的那一项。该轮未在 Windows 上复跑集成用例。

同一 PR 的 Verify windows-latest 40120383806（来源运行）在单元测试失败 2 项（215 通过 / 217），集成测试未运行。`Agent_port_allocator_persists_second_mapping_while_port_state_is_open` 的 `Assert.False(bound.IsCompleted)` 得到 true。`Task.IsCompleted` 在任务失败时同样为 true：固定端口段 29100–29200 可能落在 Windows 保留的 TCP 段上，第一次绑定碰巧成功后第二次在写入状态前以 `SocketException`（WSAEACCES）结束；即便端口可用，不含 `FILE_SHARE_DELETE` 的读取会让 `MoveFileEx` 一直失败，而约 560ms 的重试预算短于用例里最长 5 秒的 `await Task.Delay` 观察。托管线程池繁忙时，观察恢复时重试已经耗尽，临时文件也已删除。这不是替换忽略了打开的句柄。用例改为先探测一段确实能监听的 loopback 端口，在测试线程上同步看到临时文件后立即放开读取，再要求第二次映射写入成功。`Failed_udp_bind_keeps_existing_binding_and_tcp_can_share_its_port` 在 `TcpListener.Start` 收到 WSAEACCES，与端口状态替换无关；UDP `bind(0)` 可能返回仅禁止 TCP 的端口。用例在交给监听器前确认该端口可以绑定 TCP。本次跟进在 Linux、.NET SDK 10.0.402、Release、`SkipAdminWebBuild=true` 复跑单元测试 217/217。随后 Verify 40122720846（来源运行）在 `8f35a7f` 上通过：Windows 单元测试 217/217、`EnablePeerTlsTests=true` 的集成测试 85/85，Ubuntu、macOS arm64、macOS x86_64 与网站检查同时通过。未创建标签或发行包。

## 2026-10-23 代码审查低优先级项

按 Codex 对当前 main 的复审处理 CR-07、CR-08、CR-10、CR-11、CR-12、CR-13、CR-14、CR-16、CR-17、CR-18。CR-09 的半帧总期限和 CR-15 的匿名只读保持原行为。通道可用性、帧长度、配置访问错误、心跳快照、快照 clientId、监听退出、UDP 处理器隔离、映射磁盘快照、UDP 丢弃计数和互访 RequestId 均有单元测试。

Linux 上 .NET SDK 10.0.402、Release、`SkipAdminWebBuild=true`：`dotnet test tests/RelayLink.UnitTests/RelayLink.UnitTests.csproj` 为 213/213。不可读配置另用真实 Server 进程的 `--check-config` 断言退出码 2。未运行集成测试、前端、网站、Docker 或安装包。

## 2026-10-12 HTTP/HTTPS 反向代理

核心运行接入已实现：协议 v5、目标 Agent YARP 2.3.0/Kestrel 虚拟传输、公网 HTTP/HTTPS、强制内层 TLS 的互访 HTTP/HTTPS、Host/Origin 校验及覆写、来源上下文、重启激活及只读状态。HTTP 完整证据、四入口实际 Server/Agent 进程和未覆盖的目标环境范围见[HTTP 验证记录](http-reverse-proxy-verification.md)。Windows Release 单元 125/125、含真实 v3/v4 发行包的完整集成 87/87、HTTP 专项 23/23 无跳过通过，前端和网站检查通过。de76df7 的五项跨平台 CI 通过；后续入口中间链独立补充及最终 SHA 核对见 HTTP 验证记录。旧文档阶段的“未实现/仅文档”结论由本轮实现证据替代，REQ-001N 为 Accepted，未因本机基线通过自动标为 Done；暂不发布。

## 2026-10-05 网站多页重构与客户端兼容

### 2026-10-05 网站多页重构（REQ-001M / A80–A84）

网站多页重构的静态构建、全站链接和浏览器证据单独记录在[网站重构验证](website-multipage-verification.md)，对应 A80–A84；该轮不执行代理后端测试或线上发布。

### 2026-10-05 v3 客户端兼容修复

按用户明确决定与 [ADR-0025](../adr/0025-v3-client-compatibility.md)，Server 保留 v3 TCP 兼容：按首帧锁定版本，同版本响应、初始/更新快照与旧摘要；不向 v3 下发 UDP 通道和映射，普通及互访 UDP 在涉及旧端时拒绝。数据绑定版本与控制会话一致，错误版本不消耗一次性令牌。认证、TLS、审计及配额仍走既有路径。rc.9 最初发布不包含此修复；用户要求将修复合入同一标签并重新发布。重建发行结果以该标签最新 GitHub Actions 和 SHA256SUMS 为准；本轮未升级运行实例。重新发布验证在 Linux 上捕获连续配置下发时覆盖待确认版本的竞态，已改用有界待确认队列逐项确认；v3/v4 的连续确认、乱序/重复拒绝和队列溢出关闭均有单元测试。

Windows 本机使用 .NET SDK `10.0.200-preview.0.26103.119`、Debug 配置。旧 Agent 取自私有仓库 rc.8 的框架依赖 ZIP，已核对发行 `SHA256SUMS`，二进制未修改。单元测试 101/101、完整集成测试 59/59 通过（`EnablePeerTlsTests=true`、`EnableLegacyAgentTests=true`，无跳过）；其中 9 项使用真实 rc.8 Agent，覆盖普通 TCP、旧端普通/互访 UDP 拒绝，以及旧→旧、旧→新、新→旧的 TLS/明文 TCP 互访、100 KB 回显与半关闭。常规用例另覆盖 v3 配置在线 TCP→UDP→TCP 更新、旧结构摘要、心跳、版本锁定、错误数据版本不消耗令牌及既有 UDP/TCP 回归。网站构建及 5 项检查通过，`git diff --check` 通过。首次新测试存在未等待端口上报、半关闭后重取 GetStream 和错误方向 Ping 的夹具问题，修正后完整复跑通过。复现命令见[CI 说明](../development/ci.md#本地-v3-发行包兼容验证)。跨平台与跨主机部署兼容仍需后续流水线和目标环境验证。

## 2026-10-05 UDP 转发（REQ-001L）

新增[UDP 需求](../requirements/2026-10-05-udp-forwarding.md)、[UDP 设计](../design/udp-forwarding.md)和 [ADR-0024](../adr/0024-udp-over-independent-tunnels.md)。普通与授权互访入口均实现单播 UDP；每来源独立隧道和目标 socket，保留零长度与大报文边界，有界队列和空闲回收；管理页与两端只读 API 展示协议。初次实现升级到 v4 并拒绝版本 1–3；该限制现按上述 v3 兼容修复调整，旧通道配置默认 TCP。需求/设计和 ADR 的详细取舍尚未单独评审，保持 Draft / Proposed，不因实现自动标记完成。

Windows 本机 .NET SDK `10.0.200-preview.0.26103.119`、Debug 配置：单元测试 94/94，管理前端组件测试 9/9，AdminWeb 与 AgentWeb 的 TypeScript/Vite 构建及 Prettier 检查通过；变更文档的 UTF-8/LF、相对链接、代码围栏与 JSON 示例检查通过。启用 `EnablePeerTlsTests=true` 的完整真实进程集成测试 48/48 通过（无跳过）；包含普通 UDP、加密/明文 UDP 互访、在线协议切换及既有 TCP 回归。解决方案 Debug 构建通过，`git diff --check` 通过。

首轮私有仓库 CI（017e7c3）的网站、Linux 与 Windows 检查通过；macOS x86_64/arm64 各有 4 项 UDP 集成测试失败，原因是默认 UDP 发送缓冲不足以发送最大报文，以及测试使用未配置的 `127.0.0.2` 回环地址。已将 RelayLink UDP socket 的发送缓冲至少设为 128 KiB，测试端同步设置；ACL 测试改用标准回环地址，通过管理 API 更新规则验证拒绝与允许。修复后 Windows 本机单元测试 95/95、UDP 集成测试 4/4 通过（含加密/明文互访），不跳过大报文测试。修复后的跨平台 CI 结果以对应提交的 GitHub Actions 为准，尚不代表服务部署或长期容量验收。

| 验收 | 本机证据 | 仍待验证 |
|---|---|---|
| A75 | `Udp_proxy_preserves_datagrams_isolates_sources_and_reclaims_idle_sessions` 与 `Udp_peer_preserves_empty_large_and_isolated_datagrams`：普通、加密和明文互访分别覆盖 `0/1/32769/65507` 字节及两个来源；UDP 专项共 5 项通过 | 跨主机、真实业务与目标平台 |
| A76 | 配置/快照默认值及非法字段、同协议通配重叠、TCP/UDP 共用端口、UDP 占用失败保留旧监听、按协议建议端口；前端组件覆盖新增、保存和回读 UDP 协议/空闲参数 | 浏览器目视、跨平台端口行为 |
| A77 | 编解码碎片读取、长度越界/截断拒绝、队列满丢弃、入口来源数量上限、停止取消、空闲回收后原来源重新建立会话 | 高压力下全局/客户端配额、句柄和内存长期观测 |
| A78 | UDP 来源安全组拒绝；真实双 Agent 进程在线 UDP→TCP→UDP 切换推送依赖映射并重建入口；v1/v2 与未知版本拒绝、v3 TCP 兼容；共同授权/审计/撤销路径沿用既有 TCP 负向回归 | UDP 专项断网、禁用/删除、规则变更、错误证明、审计写入故障与日志脱敏组合场景 |
| A79 | 同轮既有 TCP、互访 TLS、半关闭与多服务端回归 | 稳定版 .NET、Linux/macOS 服务环境、跨公网 NAT、真实 UDP 应用和 24 小时容量验收 |

未部署运行实例，未生成/安装新发行包；未验证 SQL Browser 动态发现、RDP UDP 业务兼容性或 UDP 实时延迟。本机 echo 与协议切换结果不能替代这些业务验收。

## 2026-10-01 发布检查修正

rc.8 发布前 CI 的 macOS Intel 大流量互访用例跨越分钟边界，历史接口返回两个通道各两条采样；原断言误要求总共恰好两条。修正为按通道累加所有分钟采样，仍要求两个指定通道均达到预期密文流量并逐条校验统计隔离。首次 CI 的 Linux、Windows 和 macOS ARM 检查通过；修正后的跨平台检查结果以 GitHub Actions 为准。

## 2026-09-30 日志与诊断（REQ-001K / A72–A74）

### 控制注册拒绝原因与 Server 文件日志（A73 / A74）

两端通过 `RelayLink.Logging` 共用 Serilog 策略，协议 v3 的 Error 帧新增可选数值 `reason`，既有错误码数值与无扩展帧形状保持不变。Windows .NET 10 预览 SDK 下解决方案 Debug 构建通过、单元测试 82/82；覆盖 8 种固定原因的 Agent 描述、旧帧与未知/畸形原因安全回退、两组件级别分流、14 天普通日志清理、旧错误文件保留及超过 31 个大小轮转文件。新增 7 项集成测试覆盖不存在/停用/错误密钥/无效身份/已固定身份不匹配的注册拒绝、重复会话与错误配置确认，以及真实 Server 进程到 Agent 工作线程的错误码、原因和配置项归属落盘；扫描运行日志未发现测试密钥。默认集成测试最终 30 项通过、1 项完整双 Agent 互访场景按既有开关跳过。初次回归因新增夹具将未绑定指纹写为 null 而触发既有“字段尚不存在”断言，修正夹具省略 null 后复跑通过；Server 日志测试初次读取时文件匹配也包含错误日志，收紧测试文件匹配后通过。Server 真实进程冒烟验证自定义日志目录、配置错误落盘及 `--check-config` 不创建目录；Compose 配置检查与 `git diff --check` 通过。使用 `SkipAdminWebBuild=true`，未重新构建前端；未构建/运行新 Docker 镜像，未部署生产或升级安装包，也未在 Linux/macOS 服务环境验证文件权限。注册期间配置变更竞态与兼容旧二进制的跨版本运行仍需目标环境复验。

### Agent Serilog 文件日志（A72）

Windows .NET 10 预览 SDK 下 Agent Debug 构建通过，单元测试 66/66；其中 3 项日志测试覆盖 Info/Warning 与 Error/Critical 分流、`ILogger` 服务端 scope 和异常、旧普通文件清理与旧错误文件保留，以及超过 31 个大小轮转文件和重启后记录不丢失。既有多服务端集成测试 6/6；新增 HTTP 保存失败集成测试 1/1，注入 `UnauthorizedAccessException` 后页面返回通用 500，错误文件保留底层异常及 `profileId`，配置与停用状态保持原样，全部运行日志不含测试注册密钥。首次执行该新增测试时因读文件未允许共享写入而失败，修正测试读取方式后通过。真实 Agent 进程的无效配置启动冒烟验证退出码为 2 且错误落盘、无配置正文泄露，`--check-config` 不创建日志目录。上述构建与测试使用 `SkipAdminWebBuild=true`，未重新构建前端；尚未更新运行中的 Windows Service，也未在 Linux/macOS 服务环境复验。

## 2026-09-23 Docker Compose 与 Windows 安装包依赖修复

### Windows Docker Desktop Compose 验证（A58 / A59）

在 Windows Docker Desktop Linux 引擎和独立的 `.local/compose-validation-desktop` 目录验证 Compose：`docker compose config --quiet` 通过，配置解析结果为 host 网络、只读根文件系统、配置和数据库分别绑定挂载。首次运行 `start-server-compose.ps1 -NoBuild` 生成仅含 PBKDF2-SHA256 哈希、无模板占位符的配置，容器配置预检通过并启动；容器网络内 `/health/ready` 返回 200，SQLite 文件已创建。重复运行脚本未改写配置，重启后就绪仍为 200；运行 `stop-server-compose.ps1` 后容器移除，配置和数据库保留。因此 A58、A59 的本地检查通过。Docker Desktop 的 host 网络未将管理端口映射到 Windows `127.0.0.1`，该环境不作为 Linux Docker Engine 的 A60 验收；动态普通通道转发尚未验证。构建时发现原 Dockerfile 引用不存在的 .NET 10 `bookworm-slim` 镜像标签，已改用官方 `10.0` 标签；修正后的 `docker compose build` 完整通过，生成 `relaylink-server:local`，用该镜像再次执行配置预检、启动和容器内就绪检查均通过。曾尝试新建独立的 Multipass Ubuntu 24.04 实例，但实例持续停在 Starting，随后 Multipass 命令无响应；当前账户无权重启 Multipass 服务或读取 Hyper-V 事件，因此尚未在该 Linux VM 执行 A60。

### Linux Server Docker Compose 交付

增加 Linux Server Docker Compose 交付：多阶段镜像构建 Server 与 React 管理前端，Compose 使用 host 网络支持运行时动态业务端口，并把配置、客户端文件和 SQLite 数据挂载到 `.local/docker-server`；容器根文件系统只读，Docker JSON 日志启用大小和数量轮换。首次启动脚本交互生成管理员密码哈希、保留既有配置、先执行配置预检再启动，停止脚本默认保留数据。PowerShell 语法、Docker JSON 示例、`docker compose config --quiet`、`git diff --check` 和 Server Release 构建通过；构建机使用 .NET 10 预览 SDK。当前 Docker Engine 未运行，因此镜像实际构建、Linux 容器启动、重启持久化和动态通道转发仍需在 Linux Docker 主机完成，A60 尚未通过。

### Windows Agent 安装包运行时检测与取消对话框修复

- **32 位注册表视图修复**：修复 Windows Agent 安装包在已安装 .NET 10 ASP.NET Core Runtime x64 时仍显示未安装的问题。官方 x64 .NET 安装器将 `InstalledVersions\x64\sharedfx` 写入 32 位注册表视图（物理路径为 `WOW6432Node`），原检查误用 `HKLM64`。安装包现优先检查 `HKLM32` 并兼容回退 `HKLM64`；本机注册表和 `dotnet --list-runtimes` 均确认存在 `Microsoft.NETCore.App` 与 `Microsoft.AspNetCore.App` 10.x。Inno Setup 编译验证见本次改动记录，Server 2012 R2 目标机仍需用新安装包复验页面结果。
- **取消向导 Type Mismatch 修复**：同日修复依赖检查页点击取消时报 `Runtime error ... Type Mismatch`：错误发生在退出向导调用的日志持久化路径。现为 `GetDateTimeString` 提供明确的有效分隔符，并在复制前确认 `{log}` 路径非空且文件存在。使用相同 `DeinitializeSetup` 代码构建无需管理员权限的最小安装器，实际运行退出码为 0 且日志副本生成；完整安装包重新编译通过。目标机仍需用新安装包复验交互式取消操作。

## 2026-09-22 Windows 安装包与互访可选加密

### Windows Agent 安装与依赖需求（REQ-001H）

新增 Windows Agent 安装与依赖需求 REQ-001H，并完成首轮实现，随后按用户决定改为框架依赖发布：安装包新增操作系统、x64、VC++ 与 .NET 10 ASP.NET Core Runtime x64 检查页，失败依赖显示红叉和官方下载链接；交互及静默安装均以依赖结果为门槛。主安装、预检及卸载脚本改用 Windows PowerShell 4.0 可用语法，服务创建改走 `Win32_Service.Create`，避免 Server 2012 R2 上 `sc.exe create` 的带空格参数解析错误；安装/卸载脚本通过错误报告文件把底层原因返回向导。Inno Setup 默认记录详细日志并尝试持久化至 ProgramData。PowerShell 脚本语法检查与 Inno Setup 6.7.3 测试安装包编译通过，发布目录确认含 runtimeconfig 且不含 `coreclr.dll`、`hostfxr.dll`、`hostpolicy.dll` 和 `System.Private.CoreLib.dll`；依赖页实际显示、失败注入、静默返回码、日志持久化及完整安装卸载仍需在干净目标机复验，因此 A54–A57 尚未标记完成。

### 互访业务流按通道可选加密（REQ-001G / A51–A53）

完成互访业务流按通道可选加密。配置字段 `endToEndEncryptionEnabled` 缺失和新建均默认 `true`；管理页面仅在“仅允许授权客户端互访”模式显示加密勾选，并明确标识加密/明文。协议版本升为 3，服务端把模式同时通知两端；加密路径保留内层 TLS，明文路径仍执行绑定到模式的 HMAC 访问证明，成功后直接复制 `Data/Fin/Reset`。真实双 Agent 进程测试验证 4096 字节随机流、目标标记回包与半关闭；服务端明文转发计数精确为业务载荷加 32 字节证明（反向另含 32 字节挑战和 1 字节状态），排除 TLS 握手记录。加密和明文错误证明均在目标 TCP Connect 前拒绝；在线切换模式只撤销对应通道连接。Release 配置下单元测试 40/40、启用完整互访测试的集成测试 29/29、前端组件测试 8/8、TypeScript/Vite 构建、Prettier 和 `git diff --check` 全部通过。构建机使用 .NET SDK 10.0.200 preview，尚未在跨主机或正式稳定版运行时复验。

## 2026-09-21 客户端管理与 Agent 本机只读 HTTP API

### 客户端删除、多标签与筛选（REQ-001E / A46–A48）

增加客户端删除，以及客户端/通道多 tag 配置、展示和列表筛选。单元测试验证 tag 数量、长度、大小写去重规则，以及 tag 不改变 Agent 配置摘要和通道运行设置；真实 Server 进程集成测试验证管理员带 CSRF 保存客户端 tag、匿名聚合快照返回 tag、删除未被引用的客户端后配置文件和运行时条目均消失；前端组件测试覆盖一个或多个客户端/通道 tag 的全匹配筛选、tag 去重提交与客户端二次确认删除。Windows .NET 10 预览 SDK 下 Debug 解决方案构建通过，单元测试 38/38、默认集成测试 16/16（另 1 项按配置跳过）、前端组件测试 8/8、TypeScript/Vite 构建、Prettier 和 `git diff --check` 通过。尚未部署到运行实例，也未执行真实浏览器目视验收。

### Agent 本机只读 HTTP API（REQ-001F / A49–A50）

完成 Agent 本机只读 HTTP API：状态页现有 Kestrel loopback 监听器新增 `/api/v1/status`、`/api/v1/channels` 和 `/api/v1/mappings`，旧 `/api/status` 保持兼容。新增测试以真实 `127.0.0.1` HTTP 监听验证通道、入口和聚合 JSON，确认入口实际地址、`Cache-Control: no-store`、敏感字段不泄漏以及 POST 返回 405。Release 配置下单元测试 39/39、默认集成测试 16/16（另 1 项按配置跳过）、启用端到端 TLS 的完整集成测试 27/27 通过；`dotnet build RelayLink.slnx -c Release --no-restore` 与 `git diff --check` 通过。构建机使用 .NET SDK 10.0.200 preview，仍应在正式发布环境使用稳定版 SDK 重跑。

## 2026-09-20 跨平台 Agent 与管理台性能优化

### macOS Agent 双架构交付（REQ-001D / A44–A45）

增加 macOS Agent 双架构交付：发布脚本可生成 `osx-x64`（Intel）和 `osx-arm64`（Apple Silicon）自包含 Agent，tag 发行流水线新增两个压缩包并将资产完整性检查从四项调整为六项；新增独立低权限账号运行的 launchd 模板、部署说明和 ADR-0015。GitHub Actions 运行 35501952662（来源运行）在 `macos-15-intel` 与 Apple Silicon `macos-15` 托管虚拟机上分别完成原生验收：两边启用端到端 TLS 的集成测试均为 26/26；两个自包含程序的 Mach-O 架构、配置检查、专用服务账号、程序/状态/配置/plist 权限、launchd 启动、异常退出恢复、本机只读状态页和端到端身份复用均通过。验收过程中实际发现并修复 macOS 不支持 `EphemeralKeySet` 加载 PKCS#12 身份，以及 PowerShell 发布脚本反斜杠路径导致 macOS 输出目录嵌套的问题；同时收紧客户端重新启用用例，使其等待配置确认后的真实可用性。该轮 Ubuntu、Windows 和前端既有检查也全部通过。GitHub 托管虚拟机无法覆盖系统重启后的开机自启、真实睡眠/唤醒、浏览器下载 quarantine、Developer ID 签名和 Apple 公证，因此 A44–A45 仍保留这些实机/正式发行验收项。

### 管理台分页聚合快照修复 N+1 轮询

修复管理台每 5 秒对每个客户端分别读取 channels 和 mappings 造成的 N+1 请求风暴：新增分页聚合快照 `GET /api/v1/dashboard/snapshot`，单页同时返回总览、客户端、通道指标和入口运行地址；原细粒度接口保持兼容。前端后续分页改为顺序读取，并使用单飞保护阻止慢请求与下一个轮询周期重叠。真实 Server 进程测试验证聚合结构、分页上限及响应不含客户端密钥/访问密钥；前端组件测试断言管理台只请求聚合快照、不再读取每客户端子资源。Windows .NET 10 预览 SDK 下 Release 构建通过，单元测试 36/36、启用端到端 TLS 的集成测试 26/26、前端组件测试 6/6、TypeScript/Vite 构建和 Prettier 检查通过。该版本已部署到测试服务器 `198.51.100.10`：配置预检、systemd 重启和 `/health/ready` 通过，4/4 Agent 自动重连；经本机互访入口读取聚合快照返回 4 个客户端及其通道/入口，现场请求约 14 ms。刷新内置浏览器后，服务端最近轮询日志只出现会话与聚合快照接口，不再出现按客户端读取 channels/mappings。旧 Server 程序目录已保留为回滚备份，上传和本地临时发布物已清理。尚未执行 100 客户端/500 通道的 P95 性能验收。

### Linux Agent 正式交付与部署验证（A42–A43）

增加 Linux Agent 正式交付路径：Agent 注册 systemd 生命周期，发布脚本和发行流水线生成 `linux-x64` 自包含压缩包，并新增受限服务账号的 systemd 模板。Windows .NET 10 预览 SDK 下解决方案 Release 构建、单元测试 36/36、启用端到端 TLS 的集成测试 25/25 通过；新增用例使用标准授权互访通道把目标 Agent 指向 Server 自身 `127.0.0.1` 管理端口，再从访问方 loopback 请求管理 API。`linux-x64` 自包含发布成功，并在 WSL Ubuntu 中实际启动后完成脱敏配置检查。

同日将该自包含 Linux Agent 安装到测试服务器 `198.51.100.10`：程序由 root 管理，服务以无登录账号 `relaylink-agent` 运行，独立状态目录 `/var/lib/relaylink-agent` 为 `0700`、配置为 `0600`，systemd 已启用并处于 active/running。创建标准客户端 `server-local` 和仅授权客户端互访的 `server-dashboard` 通道，目标为 Server loopback `127.0.0.1:18080`；只为本机客户端 `client-a` 创建访问映射。本机 Agent 分配 `127.0.0.1:32330`，经该入口请求 `/health/ready`、管理首页及概览 API 均成功，Codex 内置浏览器实际显示 4/4 客户端在线及该入口“已监听”。重启 Linux systemd 服务后 Agent 自动上线、端到端身份指纹保持不变、同一本机入口恢复并再次返回 ready。安装阶段发现 Server 的 `/var/lib/relaylink` 为专用账号 `0750`，因此 Agent 状态目录最终独立为 `/var/lib/relaylink-agent`，未放宽 Server 目录权限；上传的配置和安装包暂存文件及错误目录中的重复配置均已清理。尚未执行断网期间连接释放、未授权真实客户端负向访问及长时压力验收，因此 A42–A43 仍为部分通过。

### 测试服务器 Server 部署与 glibc SQLite 兼容修复

将当前最新版 Server 部署到测试服务器 `198.51.100.10`。首次切换暴露 Ubuntu 20.04 的 glibc 2.31 无法加载发布物中捆绑 SQLite 的问题，因此 Linux 发布改为通过 `SQLitePCLRaw.provider.sqlite3` 使用系统 `libsqlite3.so.0`，并从 linux-x64 发布目录剔除未使用的 `libe_sqlite3.so`。三份旧客户端配置已在保留逐文件备份后迁移到客户端级指纹，服务端配置预检和自动回滚均生效。随后发现旧 Agent 会把已移除的通道级证书字段纳入配置摘要；曾短暂在服务端恢复该字段以保持 3/3 旧 Agent 在线，但两台 Agent 更新后又因新版摘要不包含该字段而无法确认配置。按升级决策，服务端最终移除兼容字段：`client-a` 与 `client-b` 两台新版 Agent 已重新上线，尚未更新的 `client-c` 按预期离线，需升级后才能上线。服务在 7443/7444 与本机 18080 正常监听，`/health/ready` 返回 ready，端口建议接口路由存在且匿名返回 401，部署后无 warning/error。Windows .NET 10 预览 SDK 下单元测试 36/36 通过；尚未在该测试服务器执行真实通道字节流或数据库业务回归。

### Windows Agent 安装包 InitializeWizard 修复

修复 Agent 安装包在全新计算机启动时于 `InitializeWizard` 过早展开 `{app}`、导致安装目录尚未初始化便报错的问题；已有安装检测改用该阶段可用的 `{autopf}` 默认目录，并继续优先检查 `RelayLinkAgent` 服务。使用 Inno Setup 6.7.3 和本机 .NET 10 预览 SDK 成功生成 win-x64 自包含测试安装包 `0.0.0-regression`，`git diff --check` 通过。当前构建机已有 Agent 服务和默认目录，未能在完全无安装痕迹的管理员环境执行向导，因此仍需在干净 Windows 虚拟机或目标机完成首次安装实测。

## 2026-09-19 真实环境稳定性观察

用户报告两处真实环境投产：跨公网 RDP 已在自有服务器 `198.51.100.10` 上连续运行一天，公网访问端经隧道登录内网 Windows 桌面并按真实使用方式使用；SQL Server 数据通道已在另一环境完成部署并投入生产。这两项说明普通代理通道的跨公网、跨 NAT 路径已在真实负载下可用，不再是仅有本机证据的功能。需要同时记下的边界：连续运行一天属于真实场景下的稳定性观察，**不构成受控容量验收**——A16 的 24 小时满载多发压测仍未执行，需求文档中的 100 客户端 / 500 通道 / 1000 连接 / 100 Mbps 仍是拟定基线；下文记录的“RDP 登录后数十秒才出画面”现象的根因仍未通过访问端关闭 UDP 的 A/B 复测确认，只能记为“生产可用、根因未定位”，不得写成已解决。

## 2026-09-18 传输分离、审计、安全组与数据库验证

### 本地多场景隔离验收

按[本地多场景验收方案](local-acceptance-plan.md)新增隔离脚本，现场启动 1 个本地服务端、2 个 Agent 和 3 个模拟目标：3 条通道各 1 条 64 KiB 与各 8 条 1 MiB 并发随机流精确回显、标记隔离及半关闭通过，错误控制/数据首帧被拒绝，三个客户端/通道组合均有 SQLite 分钟样本；当前实例仍运行。随后真实进程集成测试 24/24、单元 36/36、前端组件 6/6 通过，匿名审计查询返回 401。运行目录、端口、停止方式和未覆盖项详见该方案；Docker SQL、跨主机、安装包升级及长时容量验收未在本轮执行。

### 控制/数据分离、原始 TCP 流与跨公网 RDP 诊断

- **控制与数据分离（[ADR-0008](../adr/0008-separated-control-and-raw-data.md)）**：分离控制与数据入口并改造普通代理为原始 TCP 双向复制；`TargetReady/Start` 改走控制连接，帧版本升为 2 以拒绝旧版本。`dotnet build RelayLink.slnx --no-restore` 通过，单元测试 26/26 通过（含旧版本拒绝、控制会话结束取消数据寿命及数据端口冲突）；`ServerTunnelTests` 2/2 通过，覆盖正确绑定后的原始字节、双向半关闭，以及未认证数据绑定和跨入口错误首帧拒绝。在允许 Windows 当前用户证书容器访问的本机环境以 `-p:EnablePeerTlsTests=true` 运行完整集成测试 9/9 通过；包括互访两通道 16 并发、每条 1 MiB 随机字节、128 KiB 半关闭、错误访问证明拒绝及动态配置下发。沙箱内同一互访测试因证书私钥 PFX 导入权限失败，故此结论仅对应上述本机运行条件。
- **控制/数据分离冒烟脚本**：使用 `scripts/start-local-control-data-smoke.ps1` 启动本机 Server、Agent、模拟目标并运行模拟调用方；控制和数据端口仅绑定 `127.0.0.1`，未认证绑定及错误首帧均被拒绝，32 路并发每路 1 MiB 随机字节、发送方向半关闭与回包 EOF 全部通过。该结果不等于跨公网 RDP 登录显示恢复，也不验证普通数据通道的链路机密性：它目前是明文 TCP；旧版 Server/Agent 不兼容新的双端口部署。
- **跨公网 RDP 诊断**：已将独立控制/数据端口版本部署到 `198.51.100.10` 和本机 Windows Service，云端 7443/7444/19000 监听、客户端在线、通道可用；无凭据的 RDP 初始握手经代理与本机直连均收到相同的 19 字节响应。用户随后实测登录仍然黑屏，因此不能把跨公网 RDP 验收标记为通过。为继续定位，普通代理两端新增按连接 ID 的建连阶段、10 秒双向字节与空闲时间、单向 EOF/错误及最终结果日志；Agent 日志落在受保护的配置目录并按 4 MiB 轮换。新增日志文件单元测试后单元测试 27/27、默认集成测试 3/3 通过，另 1 项互访测试按原设置跳过；完整图形登录仍需在两端诊断版部署后复测。
- **诊断版连接日志证据**：两端诊断版部署后，用户确认公网访问端 `203.0.113.20` 在 09:04–09:05 的连接为本人复测：连接 ID `00000000-0000-4000-8000-000000000001` 的服务端与 Agent 日志显示，约 40 秒时访问端→目标约 19 MiB，目标→访问端仅约 33 KiB；约 50 秒时反向增至约 382 KiB，80 秒时约 568 KiB，两端计数相符。目标 Windows RDP 事件于 09:04:13 记录会话重连成功、等待图形子系统；09:04:56 记录多传输通道因未收到 UDP 包而改用 TCP，距登录约 43 秒。09:05:38 的下一次重连也在 09:06:21 出现相同的约 43 秒 UDP 等待。此前 08:37 的内网直连记录为客户端不支持 UDP、立即走 TCP。用户补充黑屏一段时间后画面会恢复；这些时间关联支持“访问端尝试 UDP、超时后 TCP 回退造成主要等待”的假设，但尚未通过访问端关闭 UDP 的 A/B 复测确认。期间服务端接收队列曾积压约 2.8 MiB，说明还需观察回退后的背压；RDP 目标日志中其他连接的密码错误事件不能归因于本次成功重连。完整图形交互和时延验收仍未通过。

### 审计、连接控制、安全组与客户端管理

- **审计日志接入**：服务端 SQLite 持久化登录成功/失败/注销、Agent 会话、普通代理及端到端连接生命周期元数据；成功登录和业务连接在审计起始事件写入确认后才放行。管理员查询接口支持范围、类型、客户端和分页，匿名拒绝。仓库测试覆盖登录事件脱敏、普通/端到端连接同 ID 起止查询、数据库锁冲突时拒绝登录和普通代理 Start、重启补记未闭合连接；页面支持管理员弹窗查看。隔离输出测试为单元 36/36、启用端到端 TLS 的集成测试 24/24、前端 6/6。运行中的本机/远端服务尚未更新；磁盘满、只读目录、高并发背压与真实部署待验收。
- **当前连接查看与定向断开**：服务端真实进程集成测试覆盖普通代理连接匿名列表、连接 ID 对应控制通道 Open、匿名/缺 CSRF 拒绝、错误通道返回 404、管理员断开后调用方 EOF 及列表清空；端到端测试覆盖已建立加密连接列表及管理员断开。隔离输出测试为单元 34/34、集成 `EnablePeerTlsTests=true` 21/21；前端组件测试 5/5，构建通过。运行中实例未更新，尚未执行页面手工验收。
- **应用层安全组**：服务端单元测试覆盖 IPv4/IPv6 单地址与 CIDR 匹配、默认开放、错误网段及引用拒绝；真实进程集成测试覆盖匿名/缺 CSRF 拒绝、创建与持久化、普通通道绑定、引用中删除拒绝、允许来源发起 Open、收紧规则撤销待建立连接及新来源拒绝、解除绑定后删除。隔离输出测试为单元 34/34、集成 `EnablePeerTlsTests=true` 19/19；前端测试 4/4、构建和格式检查通过。尚未部署到本机或远端运行实例；未对真实 NAT/IPv6 入口做部署验收。
- **客户端禁用及安全撤销**：单元测试验证被访问客户端禁用后，其他客户端的已配置入口仍通过结构和授权校验，密钥不一致仍被拒绝；真实进程集成测试验证管理员禁用被引用的客户端可保存完整客户端/入口 JSON，活动端到端连接立即断开、新请求被拒、重新启用后恢复通信；普通代理测试验证禁用后活动连接结束、云端监听停止及新 Agent 认证拒绝。隔离输出测试：单元 33/33、集成 `EnablePeerTlsTests=true` 18/18 通过。运行中的本机或远端实例未更新。
- **匿名访问入口表格**：真实服务进程集成测试对无需登录的 `GET /api/v1/clients/{id}/mappings` 验证入口/目标元数据可见、未知客户端返回 404，且响应不含访问密钥或目标证书指纹；管理写接口维持原鉴权。`EnablePeerTlsTests=true` 集成测试 16/16 通过，服务端隔离输出构建通过。前端组件测试验证匿名入口表格、本机地址和无删除按钮，`pnpm test` 3/3、`pnpm build`、`pnpm format:check` 通过。运行中的服务端与浏览器页面未更新，尚未做部署后目视验收。
- **客户端级端到端证书指纹**：单元测试覆盖授权通道无需指纹、客户端指纹格式校验、旧通道字段直接拒绝加载（不兼容、不迁移）；真实服务进程集成测试覆盖认证注册并确认配置后写入客户端 JSON、原通道不再带指纹、更换指纹注册被拒且原值保持，互访 TLS 全套集成仍可连通。使用隔离输出目录（避免覆盖正在运行的本机实例）执行单元测试 32/32、集成测试 `EnablePeerTlsTests=true` 16/16；前端 `pnpm build`、`pnpm test` 3/3、`pnpm format:check` 与 `git diff --check` 通过。未更新本机或远端运行中的 Server/Agent，也未执行浏览器端实时验收。仓库忽略目录 `.local` 内仍有一份旧字段验收配置，未自动改写。
- **新增通道端口建议**：单元测试覆盖从 19000 开始、跳过服务端端口/普通通道已分配端口/探测不可绑定端口（授权通道不占云端端口）；真实服务进程集成测试验证接口仅管理员可用、OS 新占用端口后建议值变化、用旧建议值保存返回 400 且不写入通道。前端组件测试验证先填 19001、创建后再次打开填 19002。Release .NET 测试为单元 31/31、集成 15/15；前端 `pnpm test` 3/3、`pnpm build`、`pnpm format:check` 和 `git diff --check` 通过。运行中的本机和远端服务尚未更新。
- **SQLite 分钟流量**：单元测试验证普通与端到端密文字节在同一 UTC 分钟聚合、重复采样不重计、通道删除后仍采集已有计数、90 天清理、旧 JSONL 只导入一次且原件保留。真实进程双 Agent、多授权通道的 16 条并发加密传输后，历史 API 对两个通道分别返回端到端密文字节且普通字节为零。`dotnet test RelayLink.slnx -c Release --no-restore -p:EnablePeerTlsTests=true -p:SkipAdminWebBuild=true` 通过：单元测试 29/29、集成测试 14/14；前端 `pnpm test` 3/3、`pnpm build`、`pnpm format:check` 通过。审计日志当时只完成调研与设计，未实现、未验收；本机和远端运行实例也尚未更新。此前表格中的 JSONL/累计值结果保留为历史测试记录，不代表当前实现。
- **端到端访问入口调整**：前端测试验证目标选定后只读展示自动生成的入口 ID、创建请求只发送两个目标 ID、无编辑按钮；真实进程集成测试验证新 ID 下发并完成双向数据通信、重复创建返回 400、PUT 修改返回 405、删除旧 ID 的入口会断开对应存量连接且不影响另一入口。Release 配置下 `dotnet test RelayLink.slnx -c Release --no-restore -p:EnablePeerTlsTests=true -p:SkipAdminWebBuild=true` 为单元测试 27/27、集成测试 14/14 通过；前端 `pnpm test` 3/3、`pnpm build` 和 `pnpm format:check` 通过。仍未重新部署已运行的本机或云端服务。
- **通道配置变更撤销连接**：真实进程集成测试验证普通代理通道的相同内容重复保存不断开、显示名修改/禁用/删除后断开存量连接；端到端访问验证相同内容保存不断开、目标通道修改或访问方入口删除后仅断开对应连接，另一条通道仍可完整回传。尚未对目标授权通道的删除和多访问方竞态单独做真实进程验收。

### SQL Server / PostgreSQL 本地与互访数据库验收

- **普通代理数据库验收**：使用 `scripts/run-local-database-acceptance.ps1` 在 Windows Docker Desktop 启动 SQL Server 2022 和 PostgreSQL 17 容器，以随机本地端口映射到仅监听 loopback 的目标端口；另启动一套本机 Server/Agent，分别配置 MSSQL 与 PostgreSQL 两条独立 TCP 通道。通过代理端口使用 SQLCMD 和容器内 `psql` 充当调用方，两个数据库均完成建表与三行种子数据插入；`SELECT COUNT(*)=3`、客户/订单联表分组得到 `Ana=30、Bo=7`、`UPDATE` 后总额 `39`、事务 `ROLLBACK` 后仍为 `39`、临时 `INSERT` 后总额 `50`、`DELETE` 后行数回到 `3`，全部断言通过。验收后 Server/Agent 仍运行、两容器仍启动，仪表盘显示 1 个在线客户端、2 条可用通道、双向字节数非零。本次是本机明文 RelayLink 通道功能验证，不覆盖 SQL TLS、跨公网、连接池、事务中断或大结果集。脚本每次生成独立配置、随机凭据和端口，运行状态及测试凭据分别位于被忽略的 `.local/database-acceptance/<运行 ID>/state.json` 和 `test-credentials.json`，不要将后者提交到仓库。
- **互访数据库验收**：同日使用 `scripts/run-local-database-peer-acceptance.ps1` 复用上述数据库容器和数据，另启一套本机 Server、被访问 Agent 与访问方 Agent。为该隔离环境生成一次性控制 TLS CA/服务端证书、被访问 Agent 身份证书，以及两条通道各自独立的 32 字节访问密钥；被访问 Agent 的证书 SHA-256 指纹固定在服务端通道与访问方映射中。通过访问方自选的两个 `127.0.0.1` 入口，SQLCMD 与 `psql` 分别完成 MSSQL、PostgreSQL 的行数/总额 `3/39`、联表分组 `Ana=30、Bo=9`、事务内临时插入得到 4 行并回滚到 3 行，全部断言通过。目标通道无匿名云端监听；服务端普通业务字节统计为 0，互访密文方向统计分别为 10,411/14,770 字节。另以 `-p:EnablePeerTlsTests=true` 运行 `PeerConnectionTests`，7/7 通过，覆盖内层 TLS 与半关闭、双通道并发、未授权映射与错误访问证明拒绝、在线下发及端口轮换。该结果证明本机互访路径及 SQL 通信可用，不等同于 SQL 协议自身 TLS 或跨主机链路验收；本机 .NET SDK 为 10.0.200 预览版，正式运行环境仍需稳定版复验。脚本输出本地状态文件位于被忽略的 `.local/database-peer-acceptance/<运行 ID>/state.json`。

## 2026-09-17 互访集成、内嵌 CA 与延迟排查

- **双 Agent 互访集成与半关闭修复**：在 WSL Linux `dev_a` 的 .NET 10.0.100 稳定 SDK 上，以 `-p:EnablePeerTlsTests=true -p:SkipAdminWebBuild=true` 显式运行 Agent 互访集成测试，6 项通过、1 项旧 TLS 测试按原设置跳过；单元测试单独运行 15/15 通过。Windows 上先发现 Schannel 不支持从 PEM/PFX 直接使用临时私钥及 TLS `close_notify` 半关闭差异；修复文件私钥运行时导入和 TLS 内业务 EOF 后，以本机 Windows .NET 10 预览 SDK 重跑互访集成测试，6 项通过、1 项旧 TLS 测试跳过，单元测试 15/15 通过。Windows 目标机仍需用稳定运行时实机复验。
  - 互访集成覆盖：双 Agent 外层 TLS 注册、端到端证书固定和访问密钥挑战、128 KiB 随机字节精确回显及半关闭；双通道 16 并发连接、每条 1 MiB 且回包目标标识正确；无映射的已注册客户端和错误 HMAC 证明被拒绝、被访问目标零连接；匿名云端代理端口关闭且 API 不泄漏访问密钥；管理端登录/CSRF 后新增映射自动下发至在线 Agent 并实际连通。并发测试还确认服务端普通业务流量保持 0，互访密文计数各方向大于实际有效载荷（TLS 开销），不混入普通历史采样。前端 TypeScript 构建、3 项组件测试及 Prettier 检查通过。
- **Agent 自选端口回归**：新增 Agent 自选端口后，Windows 预览版与 Linux 10.0.100 稳定版最终回归均为单元测试 17/17、互访集成 7/7（另 1 项旧 TLS 用例按原设置跳过）；集成包含真实 Agent 进程重启、旧端口占用、新端口连通、服务端状态上报和 Agent loopback 网页只读内容。前端构建、3 项组件测试及格式检查通过。Windows Server 的 Service 生命周期、端口绑定及证书私钥权限尚未在目标主机执行实机验证。
- **Agent 配置内嵌 CA**：单元测试 20/20、管理前端组件测试 3/3、TypeScript/Vite 构建及 Prettier 检查通过。单元测试覆盖服务端生成含 Base64 CA 的配置并由 Agent 无旁路文件加载、无效 Base64 拒绝，以及旧 PEM 路径兼容和双重信任来源拒绝。win-x64 自包含 Agent 和 Inno Setup 6.7.3 安装包 `1.0.1` 编译成功；尚未在目标 Windows 主机执行安装。Linux 服务端已在当前云主机完成配置检查、部署与重启，SSH 转发页面及就绪检查返回 200，新页面不再显示 CA 路径字段。当前 Windows 预览 SDK 下完整集成测试仍在 `TunnelAcceptorService.LoadServerCertificate` 的测试 PFX 导入处失败（1 失败、2 跳过），因此不能把本次完整集成测试标记为通过；需在稳定运行时或 Linux 环境再跑端到端互访。
- **客户端 ID 大写提示修复**：同日修复创建客户端时大写 ID 触发的笼统 `dashboard update` 错误：表单将大写字母转为小写并限制 ID 格式，服务端对非法 ID 返回具体规则。单元测试 21/21、前端组件测试 3/3、构建和格式检查通过；Linux 服务端重新部署后，经 SSH 转发的页面及就绪检查均返回 200，新前端资源包含 ID 转小写提示。未在生产环境创建额外测试客户端。
- **桌面监控快捷方式检查**：Agent 安装包新增桌面监控快捷方式后，使用 Windows PowerShell 5.1 对默认端口 18081、自定义端口、`dashboardPort=0`、卸载移除和同名快捷方式冲突保护进行本地检查；Inno Setup 6.7.3 已成功编译 win-x64 安装包 `1.0.3`，发布目录未发现 Agent 配置或证书/私钥文件，单元测试 21/21 通过。尚未在管理员会话中执行完整安装、桌面双击与卸载，因此 A27 仅完成本地脚本和构建验证。
- **云端普通通道 RDP 小包延迟验证**：Windows Agent 主机向本机 `127.0.0.1:3389` 发送无凭据 RDP 协商请求，5 次响应约 6–20 ms；经 `198.51.100.10:19000` 转发，修复前 5 次约 295–317 ms，服务端单侧启用 `TCP_NODELAY` 后约 131–160 ms，服务端与 Agent 均更新后约 74–88 ms。每次均收到 19 字节协商响应。服务端重新发布、配置校验和健康检查通过；本机 Windows Service 更新 Agent DLL、重启后显示在线。该测试只覆盖 TCP 建连、隧道建立和 RDP 初始协商，不包含账号登录、图形传输或持续操作；登录后黑屏是否消除仍待实际 mstsc 复验。此次 Windows 预览 SDK 单元测试 23/23 通过，完整 TLS 集成测试仍受测试 PFX 导入失败限制。

## 2026-09-16 首期基线检查（scripts/test.ps1）

运行 `scripts/test.ps1` 可执行依赖还原、Release .NET 测试、前端 Vitest/格式检查及 `git diff --check`。首期基线结果为：

| 项目 | 结果 | 覆盖范围 |
|---|---|---|
| 单元测试 | 通过 | NTP1 分帧、非法 DATA、帧往返、部分帧期限、异常方向中止、配置摘要、重复 JSON、证书路径、一次性令牌、Agent 本地通道拒绝 |
| 本地 TLS/TCP 集成测试 | 跳过 | 测试代码覆盖服务端进程、注册、配置确认、Bind、Start 与字节回显；当前 Windows 沙箱的 Schannel 无法创建客户端凭据，未执行该测试 |
| 格式检查 | 通过 | `git diff --check` |
| 本地纯 TCP 多通道隔离 | 通过 | 三个通道各以不同响应标识回显；每通道 3 条并发、每条 1 MiB，调用方同时校验目标标识和随机载荷，未发现串流 |
| 本地纯 TCP 大流量与配额 | 通过 | 单通道 5 条并发、每条 2 MiB；三个通道各 3 条并发、每条 4 MiB；超出单通道上限时 6 条中 5 条成功、1 条受控拒绝 |
| 流量历史持久化与查询 | 通过 | 两秒采样写入本地 JSONL；2 条并发、每条 64 KiB 回显后，历史接口返回 echo 通道累计上行 131,072 字节、下行 131,092 字节及 2 条连接计数 |
| 本地纯 TCP 多客户端并发 | 通过 | 两个独立密钥客户端、五条具唯一目标标识的通道同时传输 7 条访问连接、每条 1 MiB；所有调用方均完成标识和随机载荷校验，历史样本分别归属两个客户端 |
| 独立管理前端构建与托管 | 通过 | React/TypeScript 类型检查、Prettier 检查通过；Server Release 发布连续两次成功，独立发布目录包含 `wwwroot/index.html`、`assets/app.js`、`assets/index.css`；发布物在 `127.0.0.1:18080` 提供页面与 JS |
| 管理页面匿名浏览 | 通过 | 浏览器确认两个客户端、五条通道、登录入口、搜索过滤、按通道历史流量弹窗；未登录客户端新增请求返回 401 |
| 管理 API 与配置下发 | 通过 | 隔离测试实例上完成登录、客户端创建/编辑/禁用/启用、Agent 配置下载、通道创建/编辑/禁用/删除；缺少 CSRF 的已登录写入返回 401。在线 Agent 收到目标端口更新后，3 条各 4 KiB 带标识模拟调用成功；禁用后监听端口关闭，历史样本记录目标方向 12,288 字节、访问方方向 12,294 字节 |
| 管理前端组件回归 | 通过 | Vitest + Testing Library 2 项测试覆盖匿名只读与历史图表、登录态切换、客户端与通道创建、通道禁用与删除，以及管理写请求携带 CSRF；TypeScript 与 Prettier 检查通过 |

## 需求验收状态

| 验收项 | 当前状态 | 所需后续证据 |
|---|---|---|
| A01–A06（认证、会话、配置） | 部分由单元测试覆盖 | 在真实 TLS 环境执行正/负配置与同 ID 会话测试 |
| A07–A09（字节流、半关闭、目标故障） | 本机纯 TCP 字节流及三通道隔离已验证 | Linux 或 Windows Server + Windows/Linux Agent 的真实 TLS 集成测试及半关闭、目标故障证据 |
| A10–A14（恢复、令牌竞争、配额与慢读） | 未验收 | 故障注入、并发/慢读测试与资源计数检查 |
| A15（仪表盘/API） | 本地独立前端、匿名只读、组件回归、管理 API、在线下发及历史图表已验证；全量轮询已改为分页聚合快照并覆盖无 N+1 请求回归 | 在部署环境核对 HTTPS/内网保护、会话过期及 100 客户端/500 通道页面 P95；真实浏览器中的登录后表单提交仍需部署环境回归 |
| A16（容量与 24 小时压测） | 未执行 | 按需求文档指定资源、RTT 和负载记录报告 |
| A17（安全组） | 未执行 | 云网络安全组和内外网端口实机验证 |
| A18–A22（Agent 安全互访） | 双 Agent 本机 Linux 与 Windows 集成通过；跨主机部分待验 | Windows 稳定版运行时及服务身份、两台真实内网主机经服务端中继、错误指纹/慢读/断线资源回收、长时压力与容量基线 |
| A23–A24（Agent 自选端口与本机网页） | Windows 和 Linux 单元与双 Agent 本机集成通过：首次分配、重启复用、占用轮换；网页显示地址且不含密钥，服务端上报断言通过；两平台均执行真实 Agent 进程重启、端口冲突轮换及新地址连通 | Windows Service 实际权限、跨主机及重启现场验证 |
| A25–A26（Windows Agent 安装包） | win-x64 框架依赖发布和 Inno Setup 6.7.3 安装包编译成功；产物确认不含 `coreclr.dll`、`hostfxr.dll`、`hostpolicy.dll` 与 `System.Private.CoreLib.dll`，包含 runtimeconfig；PowerShell 安装/卸载脚本语法检查与 `git diff --check` 通过 | 需在管理员会话实测依赖缺失、无配置/无效配置拒绝、有效配置安装后 Online、重启自启及卸载保留状态；当前构建机 SDK 为 .NET 10 预览版，正式发布需稳定版复验并签名安装包 |
| A27（桌面监控快捷方式） | Windows PowerShell 5.1 本地验证默认端口、自定义端口、状态页关闭、卸载移除和同名冲突保护；`1.0.3` 安装包编译成功 | 在目标 Windows 管理员会话中完整安装，双击确认由默认浏览器打开正确地址，并验证卸载清理 |
| A28–A29（独立控制/数据与原始流） | 本机错误入口/无授权令牌拒绝、正确绑定后原始字节、32 路每路 1 MiB 半关闭模拟通过；互访端到端实验 9/9 通过；云端与本机 Agent 已部署；跨公网 RDP 已在自有服务器连续运行一天（生产使用），登录后数十秒才出画面的现象根因未确认 | 访问端关闭 UDP 后 A/B 复测延迟与图形交互；SQL TLS、受信网络或网络层加密、持续大流量和资源压测 |
| A42–A43（Linux Agent 与管理页互访） | `linux-x64` 自包含发布、WSL 配置检查及真实进程集成测试通过；测试服务器已按最小文件权限安装 systemd 服务，重启后复用身份并自动上线；指定 Windows 客户端经标准授权互访入口访问 Server loopback 管理页，API 与内置浏览器实测通过 | 未授权真实客户端负向访问、断网/停止时连接与资源释放、长时压力及正式稳定版运行时复验 |
| A44–A45（macOS Agent 双架构） | GitHub 托管 Intel 与 Apple Silicon macOS 使用稳定版 .NET 10 原生运行：两边集成测试 26/26，双 RID 自包含架构、配置检查、低权限 launchd 启动与异常恢复、文件权限、状态页和身份复用通过 | 系统重启后的开机自启、真实睡眠/唤醒、浏览器下载 quarantine、物理 Mac 长时运行；Developer ID 签名、公证和 stapling |
| A49–A50（Agent 本机只读 HTTP API） | 已完成：真实 loopback HTTP 测试覆盖三个 v1 GET 接口、当前通道与入口地址、禁止缓存、敏感字段过滤和写请求 405；监听器与状态页共用端口并显式绑定 `IPAddress.Loopback` | 无 |
| A51–A53（互访可选加密） | 已完成：旧配置和新建默认加密；前端可关闭并标识明文；真实双 Agent 的加密/明文随机字节和半关闭、两种模式错误证明、明文无 TLS 记录计数及在线切换撤销均通过 | 跨主机受信网络及正式稳定版运行时复验不阻塞本需求完成，可作为部署验证补充 |
| SQL Server / PostgreSQL 数据库代理验收 | 本机普通代理与双 Agent 端到端加密互访的常见 SQL、事务回滚通过；另有用户报告的另一环境 SQL Server 通道已投产 | 固定端口与 SQL 协议自身 TLS、跨公网、事务中断、大结果集及连接池场景 |

## 执行前置条件

- Linux 或 Windows 目标机满足 .NET 10 原生运行依赖，具备有效服务端证书及最小权限服务账号；自包含发布不代表可以忽略目标发行版与 OpenSSL 等系统依赖的兼容性验证。
- Windows Agent 目标机能够使用 Schannel 验证服务端证书链和名称。
- 云端内网、目标 SQL Server、固定 TCP 端口与安全组规则已经按需求配置。
- 压测环境必须记录 CPU、内存、NIC、运行时补丁、RTT、丢包、SQL 与驱动版本；没有这些条件的数字不得作为容量结论。
