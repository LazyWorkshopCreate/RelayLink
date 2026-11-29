# 服务端与 Agent 版本更新提示与受控下载需求

文档 ID：REQ-001R\
状态：Draft\
版本：v0.2.0\
更新日期：2026-11-28\
需求日期：2026-11-28\
需求索引：[RelayLink 需求索引](README.md)\
配套：[调研报告 RES-001](../research/update-notification-and-distribution.md)、[技术设计 DES-012](../design/update-notification-and-distribution.md)、[ADR-0044](../adr/0044-assisted-update-without-self-updater.md)、[切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)

## 1. 背景与原则

当前 RelayLink 服务端与 Agent 缺乏版本更新感知与分发指引：运行中进程未注入真实语义化版本号（程序集默认仅返回 `1.0.0.0`），服务端与 Agent 仪表盘均无新版本提示，运维人员或 AI agent 需要人工查询 GitHub Releases、人工辨别操作系统与部署模式（Windows 自包含/框架依赖安装包或压缩包、Linux systemd、macOS Intel/Apple Silicon、Docker Compose）、手工下载并在目标主机执行替换或安装。

2026-11-28 用户提出四项明确约束，并确定默认从公开仓库获取版本发布，作为本需求的不可妥协基线：

1. **不做进程内自动更新**：服务端与 Agent 内部均不内置自替换、自重启、热更新或静默拉起安装器的机制。
2. **服务端对接 GitHub 公开仓库**：服务端从 GitHub 公开仓库检查新版本并按需下载对应安装包/压缩包，输出可执行命令供人工管理员或 agent 通过运行安装包或替换文件完成更新。
3. **客户端对接服务端**：Agent 不直接请求 GitHub，而是从已连接的服务端检查新版本并按需下载更新包，输出可执行命令供人工操作员或 agent 通过运行安装包或替换文件完成更新。
4. **顶部不可关闭 Banner**：版本更新提示放置在仪表盘页面顶部，以全宽 Banner 形态呈现，**不允许关闭或隐藏**。

本文档定义上述能力的功能需求、安全边界与验收标准；当前处于 `Draft` 评审阶段，待实现与完整验证证据齐备前不标记为已完成。

## 2. 范围

### 2.1 本需求包含

- 为 `RelayLink.Server`、`RelayLink.Agent`、`RelayLink.Agent.ConfigMigrator` 及 `RelayLink.Cli` 建立编译期真实语义化版本注入（SemVer 2.0.0，含 `-rc.x` 预发布后缀）与运行时平台/安装形态自检测。
- 服务端周期性及按需向 GitHub 公开仓库（默认 `LazyWorkshopCreate/RelayLink`）查询发行版本与 `SHA256SUMS`，并按需缓存、校验与向外提供更新文件或浏览器下载。
- 服务端通过既有控制连接（异步任务不阻塞心跳）与独立数据端口（隔离并发租约与限流）向在线 Agent 同步推荐更新信息、按需传输已校验的更新文件，不新增任何 Agent 可直连的服务端 HTTP 下载端口。
- Agent 多服务端场景下的更新源汇聚（优先受 TLS 保护的通道并检测跨服版本兼容冲突）、本地校验落盘、本机回环 HTTP API 暴露与命令生成。
- 服务端管理仪表盘（`RelayLink.AdminWeb`）与 Agent 本机仪表盘（`RelayLink.AgentWeb`）顶部的不可关闭更新 Banner、版本/平台/可更新状态展示、一键下载及命令查看交互。
- 供人类运维与本机 AI agent 直接复制或读取执行的结构化平台升级命令（含管理员暂存校验防竞态步骤，不自执行）。

### 2.2 不在本需求内

- 任何形式的进程内自更新（二进制热替换、自行 `StartProcess` 升级自身、自动调用 `systemctl restart` / `launchctl` / `docker compose up`、下载后自动触发重启）。
- 仅用于屏蔽或隐藏顶部更新 Banner 的关闭按钮、跳过版本、“不再提示”持久化设置。
- Agent 进程或 `AgentWeb` 浏览器页面直接连接 GitHub、公网 CDN 或服务端管理端口（`dashboard`）。
- 为 GitHub Release 产物新增 Authenticode 签名或 Apple 公证流水线（延续既有无签名提示与 `SHA256SUMS` 完整性校验口径）。
- 通过新增配置热更新机制修改端口、证书或通道定义；以及为配置或连接面改变既有中继线协议的加密与授权语义。
- 首期不扩展远程 AI 自动化管理面（`AutomationEndpoints` / `relaylink` CLI）的更新查询命令，本机运维与 agent 统一通过运行中 Agent 的本机回环 HTTP API 操作（见 FR-46）。

## 3. 用户需求

| 编号 | 需求描述 |
|---|---|
| U37 | 管理员打开服务端仪表盘时，能在页面顶部直观看到当前版本、GitHub 最新可用版本，并通过一键操作下载服务端更新包及获得针对当前部署方式的升级命令。 |
| U38 | 管理员可在服务端界面总览各在线 Agent 的版本、平台架构与可更新状态（含未注入版本号的现网旧端标识），并按需下载任一平台的发行资产。 |
| U39 | Agent 运行节点（人或本机 AI agent）能在不访问 GitHub 外网的情况下，仅通过已连接的 RelayLink 服务端得知是否有适配当前平台与安装形态的新版本，一键下载校验通过的文件并获得升级命令。 |
| U40 | 服务端与 Agent 仪表盘顶部的更新 Banner 在确认存在可用新版本或处于活跃/就绪/失败下载流程时始终可见，不会被用户误关或隐藏；而在仅因纯离线检查失败或已完成升级重启后不会永久残留误导横幅。 |
| U41 | 运维人员或 AI agent 可通过本机结构化接口触发检查与下载，并拿到完整且路径安全转义的外部更新命令，在不触发 `DuplicateSession` 的前提下完成安装或文件替换。 |
| U42 | 旧版本 Agent 与旧版本 Server 混跑、无外网离线环境、慢速下载期间或禁用更新检查配置时，原有中继、控制心跳与管理功能不受阻断。 |

## 4. 功能要求

### FR-42 语义化版本注入与平台形态自检测

- 构建与发行流程（`Directory.Build.props`、`scripts/publish.ps1`、`scripts/publish-agent-unix.sh`、`scripts/build-agent-installer.ps1`、`deploy/docker/Dockerfile`、`deploy/docker/compose.yaml`、`scripts/start-server-compose.ps1` 与 `.github/workflows/release.yml` 全部发布步骤）必须将真实语义化版本号注入程序集信息版本（`AssemblyInformationalVersion`）；本地未指定版本号的开发构建（以及 `build-agent-installer.ps1` 默认值）统一使用 **`0.0.0-dev`**（标记为开发构建）。**不得将真实正式版 `"1.0.0"` 误判为开发构建。**
- 版本比较严格按 SemVer 2.0.0 规则执行：主/次/补丁号按数值比较，正式版高于同主次补丁预发布版，数值型预发布标识（如 `rc.9` 与 `rc.10`）按数值比较；`+buildMetadata` 不影响版本比较结果。
- `Register` 握手中的 `agentVersion`、`AutomationEndpoints` `/api/v1/automation/version` 与 `CliApp` 必须汇报真实语义化版本。对 `UpdateCapability == false` 且上报四段式 `"1.0.0.0"` 的现网旧版 Agent（`rc.1`–`rc.16`），服务端必须识别为 `legacyUnversioned = true`（未知旧端，展示为旧版需手动升级），不得因字符串比较误判高于 `0.1.0-rc.17`。
- 服务端与 Agent 运行时必须能准确探测实际运行身份与平台，避免同机测试或自定义服务名误停错进程：
  - **服务端**：如实探测 `runtimeId`（如 `linux-x64`、`win-x64`、`linux-arm64`、`osx-arm64` 等）与 `deploymentMode`（`docker` / `linux-systemd`（须核验实际 systemd 服务进程或单元运行路径）/ `windows-service`（须核验实际 Windows 服务身份与 SCM 服务可执行路径并读取真实服务名）/ `standalone`）。不在 9 项发行资产矩阵内的平台降级为 `assetAvailableForPlatform = false`。
  - **Agent**：探测真实 `runtimeId`、`deploymentMode`（Windows 通过 `coreclr.dll` 区分 `self-contained` 与 `framework-dependent`；Unix 恒为 `self-contained`）以及 `installKind`（`windows-installer` / `windows-archive`（须核验实际 Windows 服务名与 SCM 路径）/ `linux-systemd`（须核验服务身份与单元路径）/ `macos-launchd`（须核验 launchd 宿主与程序路径）/ `standalone`）。无法确认服务归属的一律归为 `standalone`，绝不硬编码盲停未确认服务。

### FR-43 服务端检查 GitHub 公开仓库与按需缓存

- `server.json` 新增可选 `update` 配置段（缺省沿用已拍板的默认策略）：`enabled`（默认 `true`，离线不阻塞且支持配置 `false` 彻底关闭零外联）、`repository`（默认 **`"LazyWorkshopCreate/RelayLink"`**，仅接受受限 `owner/repo` 格式）、`channel`（`auto` / `stable` / `prerelease`，默认 **`auto`**）、`agentTargetPolicy`（`matchServer` / `latest`，默认 **`matchServer`**）、`checkIntervalMinutes`（默认 `360`，范围 `15`–`10080`）、`cacheDirectory`（默认置于服务端受保护数据目录下，禁止 `/tmp` 或符号链接）、`maxCacheSizeMiB`（默认 `1024`）、`maxRetainedReleases`（默认 `2`）、`maxConcurrentAgentDownloads`（默认 `4`）、`maxDownloadBytesPerSecond`（默认 `10485760`）和 `maxAssetSizeMiB`（默认 `256`）。`--check-config` 校验配置文件时**严禁**创建或修改 `cacheDirectory`。
- 服务端仅通过 HTTPS 访问 GitHub 官方接口（`api.github.com`），携带 `User-Agent` 及 `ETag`/`If-None-Match` 条件请求头以减少载荷解析；二进制资产重定向跳转不携带 `Accept: application/vnd.github+json`，且仅允许落到 GitHub 官方域（`api.github.com`、`github.com`、`objects.githubusercontent.com`、`release-assets.githubusercontent.com`）。**所有触发路径共用限流与退避状态**，当收到 `403`/`429` 或限流提示时按响应头退避；当 `/releases` 返回 `404` 时明确报告 `repository_not_found_or_private`。
- 通道匹配策略：`stable` 仅追踪非草稿、非预发布的最新正式发行版；`prerelease` 与开发/预发布态下的 `auto` 通过有界分页扫描 `/releases`（跳过草稿）按 SemVer 2.0.0 选出最高版本；一旦当前服务端自身为正式版，`auto` 自动收敛为仅追踪 `stable`。
- 服务端支持管理员手动触发立即检查，受统一冷却（默认 `60` 秒）与 Single-Flight 请求合并保护。
- 服务端缓存采用**按需拉取与内容绑定**：
  - 仅识别 9 项白名单发行资产文件名与 `SHA256SUMS`（拒绝重名或格式歧义清单行）；
  - 仅在管理员明确触发或在线 Agent 申请下载某项资产时，由 Single-Flight 任务下载单个文件，**流式限制最大字节数（`maxAssetSizeMiB`）** 并边写 `.part` 边校验精确长度与 `SHA256SUMS` 中列出的 SHA-256，失败立刻删除 `.part`；
  - 缓存与分发状态按 `(repository, version, assetName, sha256)` 绑定（支持同 Tag 重建替换新哈希且保护旧读租约不断流）；启动时自动清理残留 `.part` 文件；淘汰旧版本时计入在途预留与 `.part` 占用并跳过正在被读取的租约。

### FR-44 服务端一键下载与外部更新命令

- 检测到可用新版本且管理员已登录时，支持通过 `POST` 动作一键触发服务端对应平台资产下载，或通过“发行资产面板”按需拉取 9 项资产中的任意一项；已校验缓存的文件支持经 `GET /api/v1/admin/updates/files/{version}/{assetName}` 流式下载到本地（**`GET` 端点仅返回本地已缓存且校验通过的文件，缓存未命中不得隐式发起 GitHub 下载**）。
- 服务端必须针对探测到的部署方式（`linux-systemd`、`windows-service`、`docker`、`standalone`）生成准确、路径安全转义、防 TOCTOU 的外部更新命令与备份提示：
  - **Linux / Windows 原生部署**：先由管理员以提权命令将服务落盘文件复制到**管理员独占暂存目录**并校验 SHA-256（不依赖当前工作目录），再提示/协助备份配置及一致 SQLite（停服或在线安全备份 `-wal`/`-shm`）和旧程序目录，随后停服、预解包替换、`--check-config`、启服，失败时指引回滚；命令使用实际探测到的服务名（而非硬编码）。
  - **Docker Compose**：明确提示容器内不能自行更新宿主镜像，给出宿主机保留原 `RELAYLINK_DOCKER_ROOT`、`RELAYLINK_UID`/`GID` 与 Compose 参数并显式注入 `RELAYLINK_VERSION='<TARGET_VERSION>'` 的构建与重建命令及配置/SQLite 备份提示。
  - **Standalone**：提供停进程、备份、替换程序目录与校验启动的明确步骤。

### FR-45 Agent 经服务端检查更新与受控下载

- Agent **不得**连接 `github.com`、`api.github.com` 或任何公网更新源，也不得尝试连接服务端明文管理端口（`dashboard`）。`--check-config` 不创建本地更新目录。
- Agent 与支持更新能力的服务端建立控制连接（`7443`）时，通过可选能力位与版本字段协商更新功能并上报真实 `agentVersion` 与平台描述符；控制循环收到更新查询/下载请求后立即在后台异步任务执行拉取，**绝不阻塞控制帧读取与 45s 心跳保活**。
- 服务端根据已敲定的 `agentTargetPolicy` 策略计算推荐版本：
  - `matchServer`（默认）：当 Agent 低于当前 Server 版本时，推荐与 Server 对齐的同版本 Tag 发行包；若上游存在严格更高版本（`latest > server`）时，通报 `serverUpdatePending = true` 与 `latestGitHubVersion`（仅只读信息，不触发 Agent 越级下载）；若 Server 自身为 `0.0.0-dev` 开发构建，不推送虚假更新，标为 `server_dev_build_unmatched`；若 Server 自身 Tag 在上游缺失，标为 `server_release_missing` 而不掩盖 Server 自身升级提示。
  - `latest`（可选）：直接向 Agent 推荐 GitHub 最高版，若高于当前 Server 版本须强制警示“请先升级服务端以防协议不兼容”。
- Agent 下载仅走 `7444` 数据端口与控制面授予的单一原子租约（绑定 `SessionId`、30s TTL、断线/过期立即回收，独立于 `unauthenticatedLimit` 与业务转发限额）；Agent 侧同时执行 `TcpKeepAlive`、60s 读空闲超时、独立 `256 MiB` 大小上限及流式 SHA-256 校验，通过后原子落盘 `<downloadDirectory>/<version>/<assetName>` 并保留 `(profileId, version, assetName, sha256, trustLevel)` 清单。
- **多服务端 `servers[]` 聚合与跨服保护**：`useTls=true` 源严格优先于 `useTls=false`；同时核对所有其余在线连接项，若存在不支持更新的旧服务端或处于更低版本且要求对齐的 TLS 服务端，必须标记跨服兼容冲突（按可信对齐上限封顶或强制列出冲突 `profileId` 告警），禁止静默引导 Agent 越过另一已连接服务端兼容边界。
- **明文控制保护**：仅存在 `useTls=false` 源时，UI 与本机 API 必须高亮警示，触发下载须显式提交 `confirmInsecureTransport: "CONNECT_WITHOUT_TLS"`，并在生成外部更新命令文本注释行中直接内置 GitHub 官方 Release 地址与人工核对 `SHA256SUMS` 的警示。

### FR-46 Agent 一键下载、外部更新命令与本机 API（面向人与 AI agent）

- Agent `agent.json` 新增可选 `update` 配置段（`enabled` 默认 `true`、`downloadDirectory` 默认 `<配置目录>/updates`、`maxRetainedReleases` 默认 `2`）。本地更新目录权限：Unix 为 `0700`（`root`/`sudo` 可读）；Windows 为受保护继承 DACL（`CurrentIdentity` + `SYSTEM` + `BuiltinAdministrators`），允许管理员直接复制到暂存区检验并安装。
- 校验落盘后，Agent 返回精确落盘文件路径、期望 SHA-256 与分形态的管理员暂存复核+外部更新命令（`windows-installer` 含交互与静默 `/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MODE=update` 且正确引用日志参数、使用实际检测到的服务名；`windows-archive`、`linux-systemd`、`macos-launchd` 含 `sudo` 复制到暂存区检验、`ConfigMigrator`、`--check-config` 与 `(launchctl bootout || true)`；以及 `standalone` 模板）。macOS `notes` 优先建议直接使用服务落盘文件以避免浏览器隔离属性。
- **本机人与 AI agent 调用规范**：所有无头查询、下载与命令读取均经运行中 Agent 的 `127.0.0.1:<dashboardPort>` 回环 API 执行（禁止另起 `RelayLink.Agent` 引发 `DuplicateSession`）；非 GET 写操作必须携带 `Host: 127.0.0.1:<port>`、`Origin: http://127.0.0.1:<port>`、来自 `GET /api/v2/admin/session` 的 Cookie 及 `X-RelayLink-CSRF`；当 `dashboardPort=0` 时本机 API 与页均关闭。

### FR-47 仪表盘顶部不可关闭更新 Banner

- **位置与不可关闭硬约束**：`AdminWeb` 与 `AgentWeb` 顶部 `.topbar` 正下方全宽渲染更新 Banner；**严禁**提供关闭/忽略/跳过按钮或本地持久化隐藏标记（无 `localStorage`/`Cookie` 隐藏状态）。
- **准确渲染边界与消退**：
  - 仅在“自身确认有可升级新版本（`updateAvailable=true`）”或“自身更新存在活跃/就绪/下载失败任务（`download.state != idle`）”时展示不可关闭 Banner；
  - 一旦外部升级重启使 `currentVersion >= targetVersion`，即使旧版或当前版缓存仍留在 `updates/` 目录中，自身 `download.state` 必须归零 `idle`，保证 Banner 自动消退；
  - 服务端按 `U38` 缓存 9 项平台包（供 Agent 或浏览器提取）与“服务端自身更新 Banner 状态”严格隔离；取消下载立即清理临时文件并回退 `idle`；
  - 纯后台检查失败/限流、`server_dev_build_unmatched`、`server_unsupported`、`server_update_disabled`、`requiresServerUpgradeFirst` 不挂不可关闭 Banner，而在顶栏状态入口与更新详情弹窗清晰呈现。
- **前端细节**：`AdminWeb` 在更新弹窗开启或下载中保持 1s 独立状态轮询（不受编辑暂停机制冻结），并在登录失效（401）/退出时清空管理员态路径与命令；浏览器保存更新包使用同源流式 `<a href download>`；客户端卡片补充展示 `agentVersion`（含旧端标识）、平台架构及可更新标记。

### FR-48 安全边界、非自更新约束与资源保护

- **严禁进程内自更新**：Server 与 Agent 代码中绝不允许写入安装目录二进制、自行运行安装器或调用服务停启操作。
- **防止并发、磁盘与路径攻击**：Single-Flight 合并上游拉取、7444 单一原子租约隔离并发与速率限制、路径与文件名严格正则白名单且绝不在缓存未命中时响应 GET 下载；启动清理孤立 `.part`。
- **防止命令注入**：仅引用进程内可信路径与白名单文件名，拒绝含控制字符的路径并按目标 Shell 严格单引号转义。
- **审计与日志**：Server 通过 `AddColumnIfMissingAsync` 增量扩展 `audit_event`（`target_version`、`asset_name`），仅对手动检查、实际缓存落盘、授予下载与完成发送（`update_agent_download_sent`，不越界声称远端已校验）记录审计并捕获 `AuditUnavailableException` 防止宿主退出或阻塞业务审计；运行日志不泄露任何密钥、令牌或 Cookie。

### FR-49 协议兼容性与离线降级

- 线协议维持 `NTP1` v5，能力位 `UpdateCapability` 仅在端到端实现（Slice 3/4）就绪后开启；新版 Server 通过 `ServerVersion` + `UpdateServiceState` 区分 `server_update_disabled` 与旧端 `server_unsupported`。
- 新旧交叉组合与纯离线环境绝不阻塞服务启动、`/health/ready` 或既有 TCP/UDP/HTTP 转发与控制心跳。

## 5. 验收标准

| 编号 | 验收场景 | 预期结果 | 所需证据 |
|---|---|---|---|
| A123 | 版本注入与 SemVer 预发布/正式版比较 | 分别以 `0.1.0-rc.9`、`0.1.0-rc.10`、`0.1.0`、`1.0.0` 构建各组件，`Register`、自动化 `/version`、`CliApp` 与仪表盘均准确返回对应版本；`0.1.0-rc.9 < 0.1.0-rc.10 < 0.1.0 < 1.0.0`，绝不把 `1.0.0` 判为开发版 | 构建产物输出、SemVer 单元测试用例 |
| A124 | 服务端 GitHub 检查、条件请求与预发布通道 | Mock GitHub API：`channel=auto` 在 `0.1.0-rc.15` 时追踪 `0.1.0-rc.16` 预发布，在 `1.0.0` 时仅追踪稳定版；携带 `If-None-Match` 收到 `304` 复用缓存且共用限流退避计数；`/releases` 返回 `404` 报 `repository_not_found_or_private`；`--check-config` 不创建缓存目录 | Mock HTTP 用例日志、请求头与状态快照 |
| A125 | 服务端安全拉取、`SHA256SUMS` 与域名白名单 | 非白名单重定向或携带多余 JSON Accept 头被拒绝；重复/歧义清单行或超限大文件立即中止；文件篡改立即删 `.part`；`--clobber` 同名新哈希替换不打断已有传输租约；`GET .../files/...` 缓存未命中拒绝触发外联 | 篡改/SSRF/重建覆盖/GET 隔离单测与集成测试 |
| A126 | 服务端多形态命令、Windows ACL 与 Docker 注入 | 验证 `docker`（含 `RELAYLINK_VERSION` 与原数据根保留）、`linux-systemd`（`sudo` 暂存校验）、`windows-service`（`Administrators` 可读暂存校验）与 `standalone` 探测与防 TOCTOU 命令输出 | 四形态探测与命令生成单测、Dockerfile/Compose 构建核验 |
| A127 | Agent 仅经服务端检测与受控下载 | 关闭 Agent 外网，仅经 `7443`/`7444` 完成发现、授权与拉取；Agent 侧检验独立 256 MiB 上限与 60s 读空闲超时；篡改流任意 1 字节即删除 `.part` 报错 | 隔离网络集成测试、超时与篡改负例 |
| A128 | 多服务端汇聚、跨服冲突与 `useTls=false` | `useTls=true` 优先于明文源；存在落后在线 TLS 服务端时识别并警示跨服兼容冲突；仅明文源无 `CONNECT_WITHOUT_TLS` 拒绝（400），且生成命令注释内置 GitHub 官方 `SHA256SUMS` 警示 | 多服务端聚合与跨服冲突单测、明文确认用例 |
| A129 | Single-Flight、原子租约、限流与慢速拉包保活 | 5 台 Agent 并发拉取仅触发 1 次上游下载；超并发返回 `CapacityExceeded`，断线/超时自动归还唯一租约不泄漏；慢速下载持续超过 45s 心跳窗口期间控制心跳与业务隧道零断开 | 并发/租约回收/慢速下载心跳保活集成测试 |
| A130 | 顶部不可关闭 Banner 状态与升级后消退 | 新版/下载中/就绪/下载失败时 Banner 全宽渲染在 `.topbar` 下且无任何关闭控件或持久化隐藏；升级重启后即使旧缓存仍在，`download.state` 归零 `idle` 且 Banner 自然消退；缓存 Agent 包或后台检查离线不触发自身 Banner；`AdminWeb` 弹窗轮询正常 | 前端组件测试（AdminWeb & AgentWeb）与状态验证 |
| A131 | 严禁进程内自更新（静态与运行校验） | 下载完成前后 Server 与 Agent 安装目录内容及进程 PID 均无变化，无子进程安装或自重启调用 | 静态审查与运行前后进程/文件核对 |
| A132 | 双向兼容、旧端 `"1.0.0.0"` 与离线降级 | 新旧双向兼容；上报 `"1.0.0.0"` 且无能力位旧端标记 `legacyUnversioned`；新版关闭更新区分 `server_update_disabled` 与 `server_unsupported`；断网启动与 `/health/ready` 不受阻断 | 交叉兼容测试、`legacyUnversioned` 测试、断网启动测试 |
| A133 | 本机回环 API 完整链路演练 | 无头脚本/AI agent 按 `Host` + `Origin` + `/api/v2/admin/session` + CSRF 协议调用 Agent 回环 API 完成检查、下载与提取外部安装命令，未产生 `DuplicateSession` | 回环 API 集成测试与响应快照 |
| A134 | 路径注入防护、转义与审计隔离 | 含 `..`/斜杠/换行路径被拒；含空格和单引号路径正确转义；SQLite `audit_event` 增量列正确且 `AuditUnavailableException` 不导致宿主崩溃或阻断业务审计；逐值扫描无秘密泄露 | 安全负例单测、审计故障注入与日志扫描 |

## 6. 当前状态与后续计划

本需求文档已完成首轮双模型评审意见修订（`v0.2.0`），状态仍保持 `Draft`。切片拆分、验证门槛与编排评审流程见 [切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)。
