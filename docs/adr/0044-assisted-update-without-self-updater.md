# ADR-0044：采用辅助下载与外部命令更新，不内置进程自更新

状态：Proposed\
日期：2026-11-28

## 背景

RelayLink 目前没有内置版本发现与更新机制，服务端与 Agent 程序集也未注入真实语义化版本号（运行中进程默认回退为 `1.0.0.0`）。随着服务端（Linux systemd、Windows Service、Docker Compose）和跨平台 Agent（Windows 安装包/压缩包、Linux systemd、macOS launchd）的持续迭代，用户与运维 AI agent 希望在仪表盘第一时间获知新版并能一键下载更新包，同时明确提出四项约束，并拍板默认从公开仓库获取版本发布：

1. 不实现真正的进程内自动更新；
2. 服务端对接 GitHub 公开仓库检查与下载，提供通过安装包或替换文件完成更新的命令；
3. 客户端（Agent）对接服务端检查与下载，提供通过安装包或替换文件完成更新的命令；
4. 更新提示以顶部不可关闭 Banner 呈现于仪表盘。

本 ADR 记录围绕“是否内置自更新”、“Agent 获取更新的传输路径”、“默认策略与安全/并发边界”所做的架构取舍。

## 拟议决定

1. **采用“检测 + 校验下载 + 外部管理员暂存复核与命令升级”，不内置进程自更新机制**：
   - Server 与 Agent 仅将对应平台的更新资产下载并校验落盘到各自受保护数据目录（Windows 下更新缓存采用 `CurrentIdentity + SYSTEM + BuiltinAdministrators` 专用继承 DACL，Unix 为 `0700`，与密钥级私有 ACL 隔离），随后向人类运维人员（仪表盘页面与流式 `<a download>`）或本机 AI agent（回环 API）输出经严格路径转义且**先由管理员复制到独占暂存区复核 SHA-256 再执行升级**的命令，消除 TOCTOU 竞态与权限拒绝。
   - 进程自身严禁向安装程序目录写入二进制、严禁调用安装器或执行服务停启操作；升级重启窗口完全由外部管理员或运维代理控制。

2. **Agent 仅通过既有控制端口（7443）与独立数据端口（7444）从已连接服务端检查与下载更新**：
   - Agent 与 AgentWeb 不直接连接 GitHub，也不向服务端管理页面端口（`18080`）发起连接，维持管理面仅绑 `127.0.0.1` 的既有安全边界。
   - 保持 `NTP1` 线协议版本为 `5`，通过 `Register` / `RegisterAccepted` 可选能力位与 `ServerVersion` / `UpdateServiceState` 区分 `server_update_disabled` 与旧端 `server_unsupported`；`Ready` 之后异步推送更新状态；控制读环收到拉取申请后立即回送 `UpdateDownloadPreparing` 并将 GitHub 下载与回包派发到绑定 `session.LifetimeToken` 的后台任务，绝不阻塞 45s 心跳。
   - 7444 端口大文件传输采用绑定在 `DownloadGrant` 上的单一原子租约（30s 超时或会话断开立即回收）、退出握手期限并释放 `unauthenticatedLimit`，启用 KeepAlive、读写超时与带宽限速，与业务代理配额隔离；缓存与状态按 `(repository, version, assetName, sha256)` 绑定，兼容同 Tag 资产重建覆盖。

3. **按最佳实践确立运行与安全默认值，并收紧顶部不可关闭 Banner 渲染边界**：
   - **`update.repository` 默认 `"LazyWorkshopCreate/RelayLink"`**：私有开发源仓库 对免 Token 请求返回 `404`；默认对接公开分发仓（支持配置覆盖），并对 `404` 明确报告 `repository_not_found_or_private`。
   - **`agentTargetPolicy` 默认 `"matchServer"`**（保留 `"latest"` 可选）：遵守“先升服务端再升 Agent”原则；`0.0.0-dev` 开发服务端标为 `server_dev_build_unmatched` 且不推虚假更新；多服务端聚合核对所有在线连接项以防单个升级服务端引导 Agent 破坏其余旧服务端兼容性。
   - **`update.enabled` 默认 `true`（离线安全降级）**：使用条件请求 `ETag`/`If-None-Match` 节省解析与带宽（全部触发共用限流与退避，不宣称匿名 `304` 零配额），无外网不阻塞启动与 `/health/ready`，支持配置 `false` 彻底零外联（`GET` 文件接口仅读本地已校验缓存，严禁触发外联）。
   - **`channel` 默认 `"auto"`**：预发布/开发版追踪含预发布在内的最高 SemVer；正式版自动收敛仅追踪稳定版。**严格不把 `"1.0.0"` 误判为开发构建**；旧版 `"1.0.0.0"` Agent 标为 `legacyUnversioned`。
   - **明文控制（`useTls=false`）显式二次确认**：多服务端严格优先 `useTls=true`；仅明文源触发下载须提交 `CONNECT_WITHOUT_TLS`，并在命令文本注释行直接内嵌官方 `SHA256SUMS` 人工核对警示。
   - **不可关闭顶部 Banner**：仅在确认有可用新版本或自身存在活跃/就绪/失败下载流程时渲染，不提供关闭、跳过或本地持久化隐藏开关；升级重启后 `currentVersion >= targetVersion` 强制将自身 `download.state` 归零 `idle`，保证 Banner 自动消退，纯后台检查失败不挂永久错误横幅。
   - 构建链（含 `Dockerfile` / `compose.yaml` / `start-server-compose.ps1` / `release.yml`）统一注入真实 SemVer 2.0.0 `AssemblyInformationalVersion`，开发构建默认为 `0.0.0-dev`。

## 备选与取舍

| 备选方案 | 优点 | 拒绝原因 / 取舍 |
|---|---|---|
| 进程内自替换 / 静默拉起安装器自重启 | 用户点击一次即可完成重启 | 违反用户“不做自动更新”原则；与 `LocalService`、systemd `ProtectSystem=strict`、macOS `root:wheel` 只读目录及 Docker `read_only: true` 权限模型冲突；易在中途失败导致服务无法拉起并在非维护窗口切断业务隧道 |
| 为 Agent 开放服务端公网 HTTP 下载端口 | 实现简单，复用静态文件下载 | 违背 RelayLink 管理与 HTTP 面不直面公网的最小暴露原则，需额外维护跨节点认证与 TLS 证书分发 |
| 在 7443 控制帧中分片传输安装包 | 无需在 7444 新增绑定帧 | 控制帧有 256 KiB 上限且单流顺序读取，大文件传输会阻塞心跳和业务 `Open` 控制信号 |
| 升级线协议至 `v6` 强制要求更新能力 | 消息更规整 | 导致新版 Agent 无法兼容现有 v5 服务端，破坏平滑升级路线 |
| 另起一次性 CLI 进程直连服务端拉包 | 与运行中 Agent 解耦 | 违背 `SessionRegistry` 每 `ClientId` 单会话约束，会触发 `DuplicateSession` 拒绝，因此 AI agent 必须经运行中 Agent 的本机回环 HTTP API 操作 |

## 后果

- **权限边界保持不变**：Server 与 Agent 继续以受限低权限身份运行，程序安装目录保持只读；仅将更新缓存/下载目录授予必要的管理员读权限并配以管理员暂存校验命令。
- **向下与向上兼容保留**：未协商更新能力的旧版 v3/v4/v5 Agent 与旧版 Server 之间不收发更新帧，既有中继与互访零破坏；对旧版 `"1.0.0.0"` 上报进行显式识别，避免版本倒挂漏报。
- **运维流程显式可控**：Windows 安装包无 Authenticode 签名、macOS 包无公证的现状不变，依赖服务端 `SHA256SUMS` 与管理员暂存复核保证字节一致性。
- **可分批增量实施与隔离测试**：按 [DEV-006](../development/update-notification-implementation-plan.md) 分 6 个切片交付，集成测试默认关闭外网检查或使用本地模拟源。

## 关联文档

- [调研报告 RES-001](../research/update-notification-and-distribution.md)
- [需求文档 REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md)
- [技术设计文档 DES-012](../design/update-notification-and-distribution.md)
- [切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)
- [Windows 安装根目录布局 ADR-0020](0020-flat-windows-agent-installation.md)
- [Agent 导入管理 ADR-0022](0022-import-only-agent-profile-changes.md)
- [v3 客户端兼容 ADR-0025](0025-v3-client-compatibility.md)
- [Agent 本机写接口同源会话 ADR-0034](0034-agent-local-write-session.md)
- [AI 自动化经加密互访通道 ADR-0035](0035-ai-automation-over-peer-channel.md)
