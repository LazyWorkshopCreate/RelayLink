# 版本更新提示与受控下载切片实现计划

文档 ID：DEV-006\
状态：Active\
版本：v1.1.0\
更新日期：2026-11-28\
关联：[调研报告 RES-001](../research/update-notification-and-distribution.md)、[需求 REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md)、[设计 DES-012](../design/update-notification-and-distribution.md)、[决策 ADR-0044](../adr/0044-assisted-update-without-self-updater.md)

本文定义“服务端与 Agent 版本更新提示、受控下载及外部更新命令”能力的分切片实施路线、验证门槛与多代理评审闭环规范；按用户授权实施并完成 3 轮双模型评审与收口修正，暂不执行 `git push`、打版本 tag、发布 GitHub Release 或部署 Pages。

## 1. 垂直切片路线（Slice 1–6）

| 切片 | 交付范围与精确落点 | 验证门槛 | 对应验收 | 状态 |
|---|---|---|---|---|
| **Slice 1：版本基线、构建注入与平台探测** | 1. `RelayLink.Protocol` 新增 `RelayLinkVersion` / `RelayLinkSemVer`（严格 SemVer 2.0.0；仅缺失/显式 `0.0.0-dev` 为开发版，绝不误判 `1.0.0`；拒绝四段 `"1.0.0.0"`）与 `RelayLinkPlatformInfo`（真实 OS/架构探测；校验 Windows/Linux/macOS 真实服务身份与实际服务名，无法确认归 `standalone`，非 9 包矩阵安全降级为 `assetAvailableForPlatform=false`）。<br>2. 构建链版本注入：`Directory.Build.props`（默认 `0.0.0-dev`，保留 `RelayLink.Sdk.csproj` 独立版本）、`scripts/publish.ps1`、`scripts/publish-agent-unix.sh`、`scripts/build-agent-installer.ps1`（默认 `0.0.0-dev`）、`deploy/docker/Dockerfile`、`deploy/docker/compose.yaml`、`scripts/start-server-compose.ps1`（精确 tag 自动注入、`-Upgrade` 护栏与原参数保留）、`.github/workflows/release.yml` 全部发布步骤。<br>3. `ControlSessionWorker`、`AutomationEndpoints` `/version` 与 `CliApp` 改读 `RelayLinkVersion.CurrentSemVer`。 | 单元验证 SemVer 排序、`1.0.0` 非开发态、四段旧版本拒绝、服务身份/架构探测及降级；验证脚本语法与 Docker arg 透传 | A123、A126（探测）、A132（旧端基线） | 已实现（经 3 轮双评审修正） |
| **Slice 2：线协议 v5 增量扩展与兼容门控** | 1. `FrameType` 增补 `29–31`、`35–41`（含 `UpdateDownloadPreparing` 与 `UpdateDownloadCancel`）及 `FrameConstraints` 长度限制。<br>2. `RegisterMessage`、`RegisterAcceptedMessage` 增补能力位、`AgentPlatformDescriptor`、`ServerVersion` 与 `UpdateServiceState`（区分 `server_update_disabled` 与 `server_unsupported`）。<br>3. `JsonProtocolSerializer.RemoveNewFields` 对 v3/v4 剥离新字段。<br>4. 开启完整 `UpdateCapability` 握手与新旧帧交叉兼容单测。 | 协议帧序列化/校验与新旧交叉兼容单元测试全绿 | A132 | 已实现（经 3 轮双评审修正） |
| **Slice 3：服务端更新引擎、缓存与管理 API** | 1. `ServerConfiguration` / `ConfigurationLoader` 新增 `update` 段校验（默认 `repository="LazyWorkshopCreate/RelayLink"`、`enabled=true`、`channel="auto"`、`agentTargetPolicy="matchServer"`、`--check-config` 不创建缓存目录），同步更新 `config/examples/server.example.json`、`config/examples/server.windows.example.json`、`deploy/docker/server.docker.example.json`；同步隔离既有测试套件与本地验收脚本默认 `update.enabled=false`。<br>2. `UpdateFilePermissions` 专用 ACL 与祖先链所有权验证（兼容 Windows 受保护子目录上层 `ProgramData\RelayLink`、内置管理员 `-500`、`--check-config` 单服务账号绑定；Unix 有效 UID 完整 `0700`、macOS SIP 别名与区分大小写边界）。<br>3. `GitHubReleaseClient`（HTTPS 白名单、条件请求与统一退避、有界分页、`stable` 纯预发布仓两级探测、9 包白名单与防重复 `SHA256SUMS`）、`UpdateCacheStore`（按 `(repo,version,asset,sha256)` Single-Flight、代次精准淘汰、失败空目录不排挤健康留存、`*.part` 精确配额）。<br>4. `UpdateCheckService`、`SessionRegistry.Snapshot()`、`TunnelAcceptorService`（`Ready` 后推状态 + 有界后台与取消控制）、`UpdateDownloadRegistry`（30s 原子租约与单锁取消认领语义）与 `DataAcceptorService`（校 v5、退出握手期限并释放未认证限额、KeepAlive、共享 FIFO 限速、60s 写超时、EOF 半关闭）。<br>5. `AuditService` 增量添加 `target_version`/`asset_name` 列并妥善处理 `AuditUnavailableException`；服务端 `/api/v1/updates/*`、`/api/v1/admin/updates/*`（浏览器文件 GET 并发限额且仅返已缓存）与防 TOCTOU 同卷安全回滚命令生成器。 | Mock GitHub 集成测试（`304`/限流/`404`/`--clobber`/篡改/SSRF）、慢速 45s+ 下载心跳与业务中继并发、租约回收、示例校验、审计故障注入与回滚全绿 | A124、A125、A126、A129、A134 | 已实现（经 3 轮双评审修正） |
| **Slice 4：Agent 协调器、7444 下载与本机 API** | 1. `AgentProcessConfiguration` / `AgentProcessConfigurationLoader` 新增 `update` 段（含默认 `trustedRepository="LazyWorkshopCreate/RelayLink"`、`--check-config` 不建目录）并同步更新 `config/examples/agent.example.json`。<br>2. `AgentUpdateCoordinator` / `AgentUpdateDownloads`（明文 `trustedRepository` 强绑定、多服务端信任排序与全体在线 TLS 兼容封顶、`7444` 下载 KeepAlive + 60s 读超时 + `256 MiB` 上限 + 流式 SHA-256 原子落盘、存储失败诊断及重试恢复、版本追平后 `idle` 归零）、防 TOCTOU 外部更新命令（含 `standalone`、保留安全描述符回滚与明文核验警告）。<br>3. `AgentLocalDashboard` `/api/v2/updates/*`、`/api/v2/admin/updates/*`（同源 Cookie + `Origin` + CSRF；`useTls=false` 强制 `CONNECT_WITHOUT_TLS`；`GET .../files/...` 并发限额且仅读本地校验文件）与 `/api/v2/status` 附加摘要。 | 隔离网络 Agent-Server 端到端下载集成测试、篡改/超限/断线/明文可信仓拦截/多服冲突/双宿主 A131 安装树完整性全绿 | A127、A128、A131、A133、A134 | 已实现（经 3 轮双评审修正） |
| **Slice 5：AdminWeb 与 AgentWeb 顶部不可关闭 Banner** | 1. `AdminWeb`：`.topbar` 正下方全宽不可关闭 Banner（无关闭控件、无屏蔽存储、`updateAvailable=false` 时不因历史错锁死横幅）、顶栏“版本状态”诊断入口与 9 资产/命令弹窗（独立 1s 轮询，401 清管理员态）、`<a download>` 流式保存、客户端版本/`legacyUnversioned` 标记、审计筛选补齐 4 类更新事件及中文结果标签。<br>2. `AgentWeb`：顶部全宽不可关闭 Banner、顶栏诊断与来源详情、明文 `CONNECT_WITHOUT_TLS` 确认弹窗、发行页纯文本展示与复制按钮、进度与外部命令复制、`<a download>`。 | `AdminWeb`（Vitest + Testing Library + Typecheck + Format）与 `AgentWeb`（Vitest + Build + Format）全绿 | A130 | 已实现（经 3 轮双评审修正） |
| **Slice 6：全量验证与文档/运维同步** | 1. 补充与更新[安装与使用指南](../operations/installation-and-usage.md)、[Docker 部署](../../deploy/docker/README.md)、[Linux 部署](../../deploy/linux/README.md)、[Windows 部署](../../deploy/windows/README.md)、[macOS 部署](../../deploy/macos/README.md) 与 [仓库结构](../development/repository-layout.md)。<br>2. 运行仓库全套验证（.NET 单元、EnablePeerTlsTests 集成、AdminWeb、AgentWeb、Website、`git diff --check`），对照 `A123–A134` 记录实测证据与原生平台实机未测边界。 | CI 同源全量校验命令全部通过，无秘密泄露或无关遗留改动 | A123–A134 | 已实现（经 3 轮双评审修正） |

## 2. 核心实现约束

1. **严禁进程内自更新**：任何代码不得写安装目录可执行文件、不得启动自安装子进程、不得停启自身服务。
2. **禁止测试访问外网**：既有及新增自动化测试中的 Server 测试配置必须关闭外网更新检查或显式注入本地 Mock GitHub Server，避免 CI 对公网发起未受控请求或撞限流。
3. **不越界改配置与契约**：不改动 `AutomationEndpoints` / `relaylink` CLI；示例 JSON 仅在对应后端解析器同步落地时更新。
4. **保持既有安全与资源边界**：严禁绕过 `AgentLocalDashboard` `Origin`/`Host`/Cookie/CSRF 校验；严禁对匿名请求暴露宿主机绝对路径或异常细节；严禁向日志文件写入密钥、令牌或 Cookie。

## 3. 编排与多轮双 Agent Review 闭环

1. 由 **`gpt-6.2-sol`（`xhigh`）** 作为唯一实现子代理，在当前工作区按 Slice 1 → 6 完成代码、测试、配置示例与运维文档改动（不执行 `git commit` / `git push`）。
2. 实现报告返回后，启动最多 **3 轮**“**Astra 6.2 + Carbon 并行只读 Review → 若有 Blocker/High 或关键问题则由 Sol 6.2 修正并重跑全量校验**”的闭环，直至两位评审员均无阻断性/高危发现或达到 3 轮上限后向用户汇报最终结论与实测证据。

## 4. 实施与 3 轮双评审闭环记录

- **初版实现**：Sol 6.2（`xhigh`）按 Slice 1–6 完成代码、配置示例、前端、运维文档与全套测试，实现并通过全量本地校验。
- **第 1 轮评审与返修**：Astra 6.2（`Changes Requested`：Blocker 1 / High 10 / Medium 15 / Low 4 / Suggestion 1）与 Carbon（`Changes Requested`：Blocker 0 / High 5 / Medium 5 / Low 3 / Suggestion 1）完成后，汇总为 `F-01`–`F-20` 交由 Sol 6.2 全部修复并通过 13 项检查（UnitTests 372、IntegrationTests 125）。
- **第 2 轮复审与返修**：Astra 6.2（`Changes Requested`：Blocker 0 / High 7 / Medium 8 / Low 1 / Suggestion 0）与 Carbon（`Changes Requested`：Blocker 0 / High 2 / Medium 2 / Low 2 / Suggestion 1）均确认 Blocker 清零，剩余与新引入边角项汇总为 `G-01`–`G-15` 交由 Sol 6.2 修复并重跑 13 项检查（UnitTests 387、IntegrationTests 125、禁网 Linux 专项 3 项）。
- **第 3 轮终审与收口返修**：Astra 6.2（`Changes Requested`：Blocker 0 / High 4 / Medium 8 / Low 2 / Suggestion 0）与 Carbon（`Changes Requested`：Blocker 0 / High 2 / Medium 0 / Low 0 / Suggestion 0）完成后，汇总为最终收口清单 `H3-01`–`H3-13` 交由 Sol 6.2 修复完毕。
- **终审收口后自动化验证汇总**（Sol 6.2 实测并汇报）：13 项 CI 同源检查全部通过（`AdminWeb` 19 通过、`AgentWeb` 8 通过、`website` 生成 86 页且 6 通过、`RelayLink.Sdk` Release 三框架 0 警告、`UnitTests` 396 通过、`IntegrationTests` `EnablePeerTlsTests=true` 126 通过、`git diff --check` 通过），另在 Windows 与禁网 Linux 容器通过真实双宿主 A131 安装树完整性测试及 6 项 Linux 权限/挂载/缓存专项。
- **留待原生环境实机人工验收的边界**：Windows 原生系统服务（如 `LocalService` 账号下）与 Inno 安装器实机 `/MODE=update` 升级重启、Linux `systemd` 实机停启恢复、macOS `launchd` 与 APFS 实机升级，以及真实跨物理卷目录回滚实验尚未在对应真实系统服务宿主执行。
