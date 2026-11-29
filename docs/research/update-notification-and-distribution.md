# RelayLink 版本更新提示与分发机制调研报告

文档 ID：RES-001\
状态：Draft\
版本：v0.2.0\
更新日期：2026-11-28\
调研日期：2026-11-28\
配套：[需求文档 REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md)、[技术设计 DES-012](../design/update-notification-and-distribution.md)、[ADR-0044](../adr/0044-assisted-update-without-self-updater.md)、[切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)

## 1. 调研目标与约束边界

本文针对“为 RelayLink 服务端与 Agent 增加版本更新提示、受控下载及辅助升级指引”进行仓库现状盘点、外部规范核实与架构选型对比。全文严格遵循用户提出的四项核心原则：

1. **不做进程内自动更新**：不实现二进制自替换、热重启、静默拉起安装器或自我修改运行目录；仅让用户与运维自动化方清晰知晓新版本并一键完成下载。
2. **服务端对接 GitHub 公开仓库**：服务端从 GitHub 公开仓库检查新版本并按需下载对应发行产物，向人工管理员或自动化 agent 提供可执行的安装/替换文件升级命令。
3. **客户端对接服务端**：Agent 不直接访问 GitHub；而是从已连接的 RelayLink 服务端检查新版本并按需下载对应产物，向本机操作者或 AI agent 提供可执行的安装/替换文件升级命令。
4. **顶部不可关闭 Banner**：更新提示置于服务端仪表盘与 Agent 本机仪表盘页面顶部，以全宽 Banner 形态呈现，不允许用户关闭、折叠隐藏或通过本地存储屏蔽。

下文按**仓库事实**、**外部事实**与**设计建议**分别表述；尚未落地的架构决策以 `Proposed` / `Draft` 标识，未实测项不写为已验证结论。

## 2. 仓库现状核验（仓库事实）

### 2.1 版本注入缺失与默认源归属现状（关键缺口）

经核查构建配置、发行脚本、CI 工作流与运行时源码，当前代码库存在以下关键事实：

- **构建与程序集未注入语义化版本**：
  - [Directory.Build.props](../../Directory.Build.props) 仅设置 `TargetFramework=net10.0`、`TreatWarningsAsErrors=true` 等全局编译属性，未声明 `<Version>` 或 `<InformationalVersion>`。
  - [Server 项目文件](../../src/RelayLink.Server/RelayLink.Server.csproj) 与 [Agent 项目文件](../../src/RelayLink.Agent/RelayLink.Agent.csproj) 均未配置版本属性。
  - [publish.ps1](../../scripts/publish.ps1)、[publish-agent-unix.sh](../../scripts/publish-agent-unix.sh)、[Dockerfile](../../deploy/docker/Dockerfile)、[compose.yaml](../../deploy/docker/compose.yaml) 与 [start-server-compose.ps1](../../scripts/start-server-compose.ps1) 均未传入或透传版本构建参数；[build-agent-installer.ps1](../../scripts/build-agent-installer.ps1#L3) 默认参数为 `[string]$Version = '1.0.0'`，且 [发行工作流](../../.github/workflows/release.yml) 第 96 行 Linux Server 直接执行 `dotnet publish` 亦未注入版本号，仅把 `RELEASE_VERSION` 用于压缩包与 Inno 安装包文件名及 Inno `AppVersion`。
  - [ControlSessionWorker.cs](../../src/RelayLink.Agent/ControlSessionWorker.cs#L80)、[AutomationEndpoints.cs](../../src/RelayLink.Server/AutomationEndpoints.cs#L337) 与 [CliApp.cs](../../src/RelayLink.Cli/CliApp.cs#L1032) 均读取 `Assembly.GetName().Version`，未注入时恒为 `1.0.0.0`（或丢失 `-rc.x` 预发布标签）。
- **现网旧版 Agent 上报值影响**：已发布的 `v0.1.0-rc.1`–`v0.1.0-rc.16` Agent 在 `Register` 帧中恒上报四段式 `"1.0.0.0"` 且不带任何版本更新能力字段。若服务端直接按数字大小对比 `"1.0.0.0"` 与 `"0.1.0-rc.17"`，会出现 `1.0.0 > 0.1.0-rc.17` 的版本倒挂误判。
- **私有源仓与公开分发仓分离现状**：原私有开发源仓库工作流默认校验私有仓库事件，该源仓库，免 Token 访问其 GitHub Releases API 恒返回 `404`；而面向用户与部署节点的公开分发仓为 **`LazyWorkshopCreate/RelayLink`**。经用户确认，默认公开仓库源采用 `LazyWorkshopCreate/RelayLink`（并支持在 `server.json` 中显式配置覆盖）。

### 2.2 现有发行资产矩阵与签名边界

根据 [发布产物校验脚本](../../.github/scripts/check-release-assets.sh)、[发行工作流](../../.github/workflows/release.yml) 与 [GitHub Actions 流水线](../../docs/development/ci.md)，每次打 `v*` tag 发布恰好产出 9 个程序/安装包以及 1 份 `SHA256SUMS`：

| 组件 | 平台 / 架构 | 交付形态 | 文件名约定 | 备注 |
|---|---|---|---|---|
| Server | `linux-x64` | 自包含压缩包 | `RelayLink-Server-linux-x64-<ver>.tar.gz` | 用于 Linux 原生升级；Docker 使用源码构建或镜像 |
| Server | `win-x64` | 自包含压缩包 | `RelayLink-Server-win-x64-<ver>.zip` | 用于 Windows Service 升级 |
| Agent | `linux-x64` | 自包含压缩包 | `RelayLink-Agent-linux-x64-<ver>.tar.gz` | 含 `ConfigMigrator` |
| Agent | `osx-x64` | 自包含压缩包 | `RelayLink-Agent-osx-x64-<ver>.tar.gz` | 含 `ConfigMigrator` 与 `start-relaylink-agent.sh` |
| Agent | `osx-arm64` | 自包含压缩包 | `RelayLink-Agent-osx-arm64-<ver>.tar.gz` | 含 `ConfigMigrator` 与 `start-relaylink-agent.sh` |
| Agent | `win-x64` | 自包含 Inno 安装包 | `RelayLink-Agent-win-x64-self-contained-<ver>.exe` | 支持 `/MODE=update` 保留配置 |
| Agent | `win-x64` | 框架依赖 Inno 安装包 | `RelayLink-Agent-win-x64-framework-dependent-<ver>.exe` | 需机器预装 .NET 10 ASP.NET Core Runtime x64 |
| Agent | `win-x64` | 自包含程序 ZIP | `RelayLink-Agent-win-x64-self-contained-<ver>.zip` | 解压覆盖程序目录 |
| Agent | `win-x64` | 框架依赖程序 ZIP | `RelayLink-Agent-win-x64-framework-dependent-<ver>.zip` | 解压覆盖程序目录 |
| 清单 | 全平台 | SHA-256 校验表 | `SHA256SUMS` | 由 `sha256sum` 在发布流水线生成并复核 |

关键限制与仓库事实：

- 当前历史版本（[发布说明索引](../releases/README.md)）全部为预发布版本（`v0.1.0-rc.1` 至 `v0.1.0-rc.16`），尚未发布正式无后缀版本。
- [.github/workflows/release.yml](../../.github/workflows/release.yml#L336) 使用 `gh release upload ... --clobber`，允许重复执行同一 tag 时覆盖同名资产；[安装指南 §10](../operations/installation-and-usage.md#10-升级与备份) 也记录了 `rc.9` 同名包重建变更哈希的历史先例。因此缓存与就绪状态**不能仅以 `(version, assetName)` 为唯一键**，必须将 `SHA-256` 纳入绑定标识。
- Windows `.exe` 安装包当前**没有 Authenticode 代码签名**，macOS 压缩包**没有 Developer ID 签名与 Apple 公证**（见 [ci.md](../development/ci.md) 与 [macOS 部署](../../deploy/macos/README.md)）；`SHA256SUMS` 仅证明文件与 GitHub Release 产物字节一致，不能替代操作系统的发布者签名校验。
- Windows Agent 安装包通过 [relaylink-agent.iss](../../deploy/windows/relaylink-agent.iss) 编译，使用固定 `AppId`（`{F34F4AB2-43B3-4E22-9A04-58CC1F15E78B}`）与默认服务名 `RelayLinkAgent`（可自定义），已内置 `Update`（仅更新程序文件、运行 [AgentConfigurationMigrator.cs](../../src/RelayLink.Agent/AgentConfigurationMigrator.cs)、保留配置与状态、并在结束时自动保存日志到 `ProgramData\RelayLink\Agent\installer-logs`）和 `Reconfigure` 两种模式；自包含与框架依赖产物可以通过运行目录中是否存在 `coreclr.dll` 明确区分（见 [build-agent-installer.ps1](../../scripts/build-agent-installer.ps1#L52-L57)）。

### 2.3 部署形态、运行身份与目录写权限

经核查各平台部署资源与文档（[安装与使用指南](../operations/installation-and-usage.md)、[Docker Compose](../../deploy/docker/compose.yaml)、[start-server-compose.ps1](../../scripts/start-server-compose.ps1)、[Linux systemd](../../deploy/linux/relaylink-server.service)、[macOS launchd](../../deploy/macos/relaylink-agent.plist)、[install-server-service.ps1](../../deploy/windows/install-server-service.ps1)、[install-agent-service.ps1](../../deploy/windows/install-agent-service.ps1)）：

| 组件与宿主 | 程序目录与权限 | 可写数据/配置目录 | 运行身份 | 升级动作 |
|---|---|---|---|---|
| Docker Server | 容器只读根文件系统 `read_only: true` | `/etc/relaylink`、`/var/lib/relaylink`（宿主机 bind mount） | 非 root `10001:10001`（或透传 `RELAYLINK_UID`/`GID`），`cap_drop: ALL` | 容器内无法更新自身或宿主机镜像，必须由宿主机拉源码/镜像并保留原数据根重建容器 |
| Linux Server (systemd) | `/opt/relaylink/server`（只读，`ProtectSystem=strict`） | `/etc/relaylink`、`/var/lib/relaylink`（`ReadWritePaths`） | `relaylink` | `sudo` 暂存校验后停服、备份配置与一致 SQLite、替换程序目录、配置检查、启服 |
| Windows Server | `C:\Program Files\RelayLink\Server`（对服务账号只读） | `C:\ProgramData\RelayLink`（及审计/日志目录） | 默认 `LocalService`（服务名可配置） | 管理员复制到暂存校验后停服、替换程序目录、`--check-config`、启服 |
| Windows Agent | `C:\Program Files\RelayLink\Agent`（对服务账号只读） | `C:\ProgramData\RelayLink\Agent`（`LocalService` + `SYSTEM` + `Administrators`） | `LocalService`（服务名可配置） | 管理员校验后运行 `.exe /MODE=update` 或替换目录、`ConfigMigrator`、`--check-config` 后启服 |
| Linux Agent (systemd) | `/opt/relaylink/agent`（`root:root 0755`，`ProtectSystem=strict`） | `/var/lib/relaylink-agent`（`ReadWritePaths`） | `relaylink-agent` | `sudo` 暂存校验后停服、替换程序、`ConfigMigrator`、`--check-config`、启服 |
| macOS Agent (launchd) | `/Library/RelayLink/Agent`（`root:wheel 0755`） | `/Library/Application Support/RelayLink/Agent` | `_relaylink-agent` | `sudo` 暂存校验后 `(launchctl bootout || true)` → 替换程序 → `ConfigMigrator` → `bootstrap` + `kickstart -k` |

**重要权限事实与约束**：

1. 所有规范生产部署中，Server 与 Agent 进程对各自程序安装目录**无写权限**，下载目录必须落在受保护数据/配置目录下（不可落入 `/tmp` 或符号链接）。
2. [SecretFilePermissions.cs](../../src/RelayLink.Server/Runtime/SecretFilePermissions.cs#L279-L345) 的 Windows `CreatePrivateWindowsDirectory` 与 `RestrictWindows` 仅授权**当前服务账号 SID**（不包含 `BuiltinAdministratorsSid` 或 `LocalSystemSid`）。若 Windows Server 的更新缓存目录直接复用该密钥级 ACL，外部管理员在 PowerShell 读/验/解压安装包会直接报 `Access Denied`。因此更新缓存目录必须采用专用的非密钥目录权限 helper（授予 `CurrentIdentity + SYSTEM + BuiltinAdministrators` 继承 ACL），而不能直接套用 `SecretFilePermissions.PrepareDatabase` / `RestrictFile`。
3. 服务账号对缓存/下载目录具有写权限，而安装命令由管理员或 `sudo` 以更高权限执行，若管理员直接对服务账号可写目录中的文件做“校验 → 使用”，存在并发覆盖（TOCTOU）窗口。最佳实践要求管理员先将目标资产复制到**管理员独占暂存目录**，再对暂存副本执行哈希校验与解压/安装。

### 2.4 网络边界与现有协议基线

- **仪表盘隔离边界**：[Server Program.cs](../../src/RelayLink.Server/Program.cs#L46-L51) 与 [安装指南](../operations/installation-and-usage.md#42-tls-与网络边界) 明确规定 `dashboard` 是明文 HTTP，默认且推荐只绑定 `127.0.0.1:18080`（配置为非回环地址时写 `SECURITY` 告警但允许启动，因此接口鉴权与匿名错误屏蔽不可松懈）。Agent 唯一主动出站连接的服务端端口只有控制端口 `tunnel.port`（默认 `7443`，默认 TLS）和独立数据端口 `tunnel.dataPort`（默认 `7444`）。
- **线协议版本与兼容性**：[ProtocolConstants.cs](../../src/RelayLink.Protocol/ProtocolConstants.cs) 当前线协议版本为 `Version = 5`；[FrameReader.cs](../../src/RelayLink.Transport/FrameReader.cs#L31) 严格校验帧头版本号仅接受 `3`、`4` 或 `5`，且未知 `FrameType` 会抛出 `ProtocolException`。同时，[ProtocolMessages.cs](../../src/RelayLink.Protocol/ProtocolMessages.cs#L5-L19) 在 `v0.1.0-rc.16` 采用了在 `RegisterMessage` 与 `RegisterAcceptedMessage` 上增加可选能力字段（如 `RelayControlReady`、`MappingEncryptionStatus`）并由 [JsonProtocolSerializer.cs](../../src/RelayLink.Protocol/JsonProtocolSerializer.cs#L28-L44) 按协议版本裁剪的做法，可在保持 v5 下实现增量功能协商。
- **控制读取环与超时保护**：[TunnelAcceptorService.cs](../../src/RelayLink.Server/Runtime/TunnelAcceptorService.cs#L289-L310) 采用单循环顺序读控制帧，心跳超时 `HeartbeatTimeoutSeconds` 默认 `45s`；[DataAcceptorService.cs](../../src/RelayLink.Server/Runtime/DataAcceptorService.cs#L58-L100) 将首帧读取放在握手 `deadline` 与 `unauthenticatedLimit` 内，并在确认绑定后立即退出握手 `deadline`、释放未认证名额，再进入长期转发；[TcpKeepAlive.cs](../../src/RelayLink.Transport/TcpKeepAlive.cs) 对隧道套接字开启 30/10/3 OS KeepAlive。因此**控制循环绝不能同步等待上游下载**，7444 更新传输也必须在退出握手 `deadline` 与释放 `unauthenticatedLimit` 后进行流式发送，并配置无进展超时以防半死链。
- **多服务端隔离与单会话限制**：Agent 按 `servers[]` 维护多个独立的 `ServerContext`（[AgentProcessRuntime.cs](../../src/RelayLink.Agent/AgentProcessRuntime.cs)、[DES-004](../design/multi-server-agent.md)），各连接项的 `useTls` 与服务端版本可以不同；[SessionRegistry.cs](../../src/RelayLink.Server/Runtime/SessionRegistry.cs#L13-L19) 对每个 `ClientId` 只允许一条活跃控制会话，若另起临时 CLI 进程复用同一 `agent.json` 直连服务端，会立刻收到 `DuplicateSession` 拒绝或挤占状态。因此 AI agent / 本机 CLI 获取更新状态或触发下载必须经**运行中 Agent 的本机回环 HTTP API**。

### 2.5 前端结构、交互规范与请求约束

- [AdminWeb main.tsx](../../src/RelayLink.AdminWeb/src/main.tsx#L167-L236) 在弹窗打开时（`editingRef.current === true`）会暂停 5 秒主轮询；[api.ts](../../src/RelayLink.AdminWeb/src/api.ts#L78-L98) 的 `downloadAgentConfig` 使用 `fetch().blob()`（仅适合数 KB JSON，不适合百 MB 安装包）。另外，`/api/v1/dashboard/snapshot` 当前已返回 `agentVersion`，但客户端卡片未显示该字段，也尚未携带 `agentPlatform`、`agentUpdateAvailable` 等汇总信息。
- [AgentLocalDashboard.cs](../../src/RelayLink.Agent/AgentLocalDashboard.cs#L120-L186) 绑定 `127.0.0.1:<dashboardPort>`（`dashboardPort=0` 时关闭页面与 API），对写请求强制校验：`Host == 127.0.0.1:<port>`（拒绝 `localhost`）、`Origin == http://127.0.0.1:<port>`、`HttpOnly SameSite=Strict` 会话 Cookie（`Path=/api/v2/admin`）与 `X-RelayLink-CSRF` 请求头。本机无头脚本或 AI agent 调用写接口时必须完整遵循该流程。

## 3. 外部事实与参考方案调研（查阅日期：2026-11-28）

### 3.1 GitHub REST API Releases 特性

1. **`/releases/latest` 的预发布过滤语义**：GitHub REST API `GET /repos/{owner}/{repo}/releases/latest` 仅返回最新一个非草稿（non-draft）、非预发布（non-prerelease）的 Release；当仓库仅发布 `-rc.*` 预发布版本时，该端点直接返回 `404 Not Found`。若需包含预发布版本，必须请求 `GET /repos/{owner}/{repo}/releases?per_page=30`（按页有界查询并过滤 `draft == false` 后按 SemVer 2.0.0 排序，因为发布时间/列表顺序未必等于最高 SemVer）；若需按服务端自身版本精确匹配资产，可先复用已拉列表，缺失时再请求 `GET /repos/{owner}/{repo}/releases/tags/v{version}`。
2. **速率限制与条件请求（ETag / 304）**：依据 [GitHub REST API 最佳实践](https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api#use-conditional-requests)，未认证请求的默认主限流为 **60 次/小时/IP**，且强制要求携带有效的 `User-Agent` 请求头；**仅已认证的条件请求**命中 `304 Not Modified` 时官方明确不计入主限额，匿名请求命中 `304` 虽能省去响应体解析与传输带宽，但没有官方零配额保证。因此服务端必须将全部触发入口纳入统一限流与响应头退避（遵循 `X-RateLimit-Remaining`、`X-RateLimit-Reset`、`Retry-After`）。
3. **资产下载重定向域名与请求头**：访问 Release 资产下载链接时，GitHub 通常返回 HTTP `302` 重定向到 `objects.githubusercontent.com` 或 `release-assets.githubusercontent.com`。服务端拉取时必须禁用自动重定向并校验每跳均为 HTTPS 且属于 GitHub 官方域白名单；二进制下载跳转不得携带 `Accept: application/vnd.github+json`（避免目标对象存储拒绝）。

### 3.2 SemVer 2.0.0 比较语义

- 版本格式为 `MAJOR.MINOR.PATCH[-PRERELEASE][+BUILD]`。
- 比较优先级先逐段比较数值 `MAJOR`、`MINOR`、`PATCH`；正式版（无预发布后缀）高于同主次补丁号的预发布版（如 `0.1.0-rc.16 < 0.1.0`）；两段预发布比较时，纯数字段按数值比较而非字典序（如 `0.1.0-rc.9 < 0.1.0-rc.10`）；`+buildMetadata` 不参与版本高低判定。

### 3.3 各平台托管服务的外部更新实践

- **Windows Inno Setup**：[relaylink-agent.iss](../../deploy/windows/relaylink-agent.iss) 已完整支持静默仅更新参数 `/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MODE=update`，可在停服后保留配置、端到端身份和端口状态并运行配置转换器，且在退出时默认自动落盘安装日志至 `C:\ProgramData\RelayLink\Agent\installer-logs`（若显式传 `/LOG="..."` 且路径含空格时须正确加引号）。
- **Linux systemd / macOS launchd / Docker**：行业内对不可写程序目录通常采用“守护进程仅提示与暂存校验产物 + 外部受控命令由 `sudo`/管理员在独占暂存区复核哈希后执行替换重启”。在 Docker 容器只读根架构下，容器内既无 Docker Socket 也不应挂载 Docker Socket，更新必须交由宿主机保留原有挂载路径、UID/GID 并注入版本参数后重建容器。

## 4. 核心方案对比与选型结论（设计建议）

### 4.1 架构原则对照：辅助下载 + 外部命令 vs 进程内自动更新

| 维度 | 进程内自动更新（自替换/热重启） | 辅助下载 + 校验 + 外部更新命令（拟采用） |
|---|---|---|
| 符合用户约束 | 违背原则 1、2、3（禁止内部自更新机制） | 完全符合原则 1、2、3 |
| 权限与容器兼容性 | 与 `LocalService`、systemd `ProtectSystem=strict`、Docker `read_only: true` 冲突，需提权或挂载 Docker Socket | 进程保持最低权限；写操作仅限受保护数据目录；更新由运维/agent 在外部安全上下文执行 |
| 回滚与可观测性 | 自替换中途断电/文件锁定易导致服务无法拉起且难以恢复 | 先下载并全量 SHA-256 校验，管理员暂存复核后显式停服/备份/替换/配置校验/启服，每步可审计可回滚 |
| 业务连接影响 | 隐式热重启会在不可预期时刻切断转发连接 | 由管理员或运维 agent 在维护窗口主动执行更新命令 |

### 4.2 Agent 检查与下载传输通道对比

| 备选通道 | 安全性与边界 | 工程可行性 | 结论 |
|---|---|---|---|
| 开放 Server HTTP 下载端点供 Agent 直连 | 违背仪表盘仅绑 `127.0.0.1` 的核心边界，增加公网攻击面与独立鉴权复杂度 | 需管理证书、公网端口与认证 | **拒绝** |
| 复用控制端口（7443）分片传输大文件 | 控制连接有 TLS，但单帧上限 256 KiB | 传输百 MB 包会阻塞控制帧与心跳/业务 `Open`，触发 45s 断线重连 | **拒绝** |
| **控制端口（7443）异步任务传元数据与凭证 + 独立数据端口（7444）传字节流** | 复用既有身份认证、一次性令牌与限流架构；控制环绝不等待上游拉包；数据流用控制 TLS 下发的 SHA-256 做端到端校验 | 与既有 `BindData` / `PeerBindData` 模式一致，无需新开防火墙端口 | **拟采用** |

### 4.3 服务端对 Agent 的版本推荐策略与已定稿默认值

经结合项目兼容原则（[安装指南 §10](../operations/installation-and-usage.md#10-升级与备份)）与双评审反馈，原 `R-04` 四项待决策略已按最佳实践拍板确定：

1. **默认公开仓库 `update.repository` → `"LazyWorkshopCreate/RelayLink"`**（支持在 `server.json` 配置覆盖，避免对私有开发源仓库匿名请求恒返 `404`）。
2. **`agentTargetPolicy` → 默认 `"matchServer"`**（保留 `"latest"` 可选配置）：严格遵守先升服务端再升 Agent 的兼容性纪律；开发构建 `0.0.0-dev` 不向 Agent 推送虚假更新（标记 `server_dev_build_unmatched`）；当多服务端场景中存在落后 `profileId` 时，以信任源对齐或显式强兼容警示避免 Agent 领先其他在线服务端升级。
3. **`update.enabled` → 默认 `true`（离线安全降级）**：后台 15s 超时、不阻塞启动与 `/health/ready`，支持配置 `false` 彻底零外联；且**收紧顶部不可关闭 Banner 渲染边界**：仅在确认有可用新版本或处于主动下载/就绪/下载失败流程时挂出顶部不可关闭 Banner，后台周期检查失败/限流仅在顶栏状态与详情弹窗提示。
4. **`channel` → 默认 `"auto"`**：自适应当前运行版本（预发布/开发版追踪含预发布的最高 SemVer，正式版自动收敛为仅追踪稳定版）。
5. **明文控制（`useTls=false`）保护 → 强制 `CONNECT_WITHOUT_TLS` 二次确认**：多服务端严格优先 `useTls=true`；仅明文源触发下载时必须显式传 `confirmInsecureTransport: "CONNECT_WITHOUT_TLS"`，并在命令正文注释中内置 GitHub Release 官方 `SHA256SUMS` 人工核对警告。

## 5. 风险清单与评审收口结论

| 编号 | 风险点 | 收口措施（已同步 REQ-001R / DES-012 / ADR-0044） |
|---|---|---|
| R-01 | Windows `.exe` 未签名与 macOS 未公证 | 仅承诺字节与 GitHub `SHA256SUMS` 一致，不伪称为发布者签名；macOS 命令提示优先使用服务直接落盘包（无 `com.apple.quarantine`）与组织策略要求 |
| R-02 | GitHub 限流 / 无外网 / 仓库 `404` | 区分 `repository_not_found_or_private`、`server_release_missing` 与网络离线；后台失败不写高频审计、不挂顶部不可关闭 Banner；测试套件默认关闭外网检查 |
| R-03 | 大文件传输阻塞心跳、泄漏许可或饿死业务 | 控制面读循环绝不等待拉包；7444 使用绑定在 `DownloadGrant` 上的单一原子租约（30s 超时/断线回收）、脱离握手期限、KeepAlive + 60s 写无进展超时及独立带宽限速 |
| R-04 | 权限、TOCTOU 竞态与升级后横幅不消退 | Windows 缓存采用专用 `CurrentIdentity + SYSTEM + Administrators` ACL；外部命令均通过管理员独占暂存复制→哈希校验→备份→安装流程；升级后版本号持平强制将自身下载状态归零 `idle` |

## 6. 调研结论

结合 RelayLink 现有只读程序目录权限模型、回环仪表盘边界、`7443/7444` 双端口分离设计以及 Windows/Linux/macOS 多形态部署约束，上述方案与已拍板默认策略可完全满足用户四项硬原则并平滑兼容现网组件。经 Astra 6.2 与 Carbon 双评审发现的问题已全部收口至 [REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md)、[DES-012](../design/update-notification-and-distribution.md) 与 [ADR-0044](../adr/0044-assisted-update-without-self-updater.md)，可按 [切片实现计划 DEV-006](../development/update-notification-implementation-plan.md) 推进实施与复审。
