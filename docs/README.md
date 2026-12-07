# 文档索引

`docs/` 是 RelayLink 持续维护文档的唯一入口。以下按需求、调研与技术设计、架构决策记录（ADR）、开发与 CI 规范、运维指南、发布说明及验证证据分类索引。

## 1. 需求文档（REQ-001A–REQ-001R）

完整索引另见 [需求文档索引](requirements/README.md)。

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [核心需求](requirements/2026-09-15-core-requirements.md) | REQ-001A | Accepted | 项目目标、核心功能、SQL 接入、非功能要求与 A01–A17 |
| [Agent 能力需求](requirements/2026-09-17-agent-capabilities.md) | REQ-001B | Accepted | 授权互访、本机入口、Windows 安装包与 A18–A28 |
| [传输、管理与审计需求](requirements/2026-09-18-runtime-and-audit.md) | REQ-001C | Accepted | 控制/数据分离、流量历史、管理安全、审计与 A28–A41 |
| [跨平台 Agent 需求](requirements/2026-09-20-cross-platform-agents.md) | REQ-001D | Accepted | Linux 与 macOS Agent 及 A42–A45 |
| [客户端删除与标签需求](requirements/2026-09-21-client-management.md) | REQ-001E | Accepted | 客户端删除、客户端/通道多标签与列表筛选、A46–A48 |
| [Agent 本机只读 HTTP API 需求](requirements/2026-09-21-agent-local-http-api.md) | REQ-001F | Done | 与状态页共端口的 loopback 只读 API 与 A49–A50 |
| [客户端互访可选加密需求](requirements/2026-09-22-optional-peer-encryption.md) | REQ-001G | Done | 互访通道默认加密、可选明文直接复制与 A51–A53 |
| [Windows Agent 安装与依赖需求](requirements/2026-09-22-windows-agent-installation.md) | REQ-001H | Accepted | Server 2012 R2 最低版本、依赖检查页、兼容服务脚本与 A54–A57 |
| [Server Docker Compose 部署](requirements/2026-09-23-server-docker-deployment.md) | REQ-001I | Accepted | Linux Server 容器化一键启动、持久化、安全边界与 A58–A60 |
| [Agent 多服务端连接需求](requirements/2026-09-28-multi-server-agent.md) | REQ-001J | Draft | 多服务端隔离、启动前迁移、本机页面管理与 A61–A71 |
| [日志与诊断需求](requirements/2026-09-30-logging-and-diagnostics.md) | REQ-001K | Accepted | 两端文件日志、明确拒绝原因、脱敏边界与 A72–A74 |
| [UDP 转发需求](requirements/2026-10-05-udp-forwarding.md) | REQ-001L | Draft | 普通/授权互访单播 UDP、资源边界与 A75–A79 |
| [网站多页重构](requirements/2026-10-05-website-multipage.md) | REQ-001M | Accepted | 首页精简、使用/文档/发布列表与详情、A80–A84 |
| [HTTP/HTTPS 反向代理](requirements/2026-10-12-http-reverse-proxy.md) | REQ-001N | Accepted | 公网与加密互访 HTTP/HTTPS、目标 Agent Host/Origin 策略与 A85–A91 |
| [AI 自动化与服务端管理 SDK](requirements/2026-11-05-ai-automation-and-sdk.md) | REQ-001P | Draft | AI 经加密互访通道管理服务端与控制台授权、六语言数据面 SDK、A108–A119 |
| [移除 Agent 本机页的「连接方式」菜单](requirements/2026-11-28-remove-agent-connection-menu.md) | REQ-001Q | Accepted | 移除普通 TCP 入口快捷菜单、保留地址复制与 Web 入口、A120–A122 |
| [服务端与 Agent 版本更新提示与受控下载](requirements/2026-11-28-update-notification-and-distribution.md) | REQ-001R | Draft | GitHub 版本检查、Agent 经服务端受控下载、外部升级命令、顶部 Banner 与 A123–A134 |

## 2. 调研与技术设计（RES-001 / DES-001–DES-012）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [版本更新提示与分发机制调研](research/update-notification-and-distribution.md) | RES-001 | Draft | 版本注入缺口、默认公开源 `LazyWorkshopCreate/RelayLink`、GitHub API 与分发选型 |
| [技术实现文档](design/technical-design.md) | DES-001 | Draft | 总体架构、协议、配置、状态机与故障处理 |
| [安全互访设计](design/agent-to-agent.md) | DES-002 | Draft | Agent↔Agent 授权、内层 TLS 与协议增量 |
| [审计与流量设计](design/audit-and-traffic.md) | DES-003 | Draft | SQLite 审计放行门槛、分钟流量聚合、迁移与验收设计 |
| [Agent 多服务端技术设计](design/multi-server-agent.md) | DES-004 | Draft | 多服务端运行隔离、启动前转换与本机页面管理方案 |
| [日志与诊断技术设计](design/logging-and-diagnostics.md) | DES-005 | Accepted | Serilog 共享库、轮转保留、错误帧兼容及诊断关联 |
| [UDP 转发技术设计](design/udp-forwarding.md) | DES-006 | Draft | UDP 报文封装、来源会话隔离、协议 v4 与部署边界 |
| [网站多页设计与调研](design/website-multipage.md) | DES-007 | Draft | 静态页面生成、内容来源、路径与双语处理 |
| [HTTP 反向代理设计与 YARP 评估](design/http-reverse-proxy.md) | DES-008 | Draft | 目标 Agent YARP/Kestrel 虚拟入口、Host/Origin 策略与状态上报 |
| [AI 自动化与第三方 SDK 设计](design/ai-automation-and-sdk.md) | DES-010 | Draft | 回环 HTTPS 自动化面、配对与设备绑定令牌、CLI/Skill 契约与六语言 SDK 基线 |
| [P2P 直连与中继回退](design/peer-direct-and-relay.md) | DES-011 | Implemented | QUIC 加密直连、ICE-TCP 明文直连、STUN/探测预算、租约重启恢复与同模式中继回退 |
| [版本更新提示与受控下载设计](design/update-notification-and-distribution.md) | DES-012 | Draft | SemVer 注入、保持 v5 增量协议、Single-Flight 缓存、7444 原子租约传输与 Banner 交互 |

## 3. 架构决策记录（ADR-0001–ADR-0044）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [首期隧道方案](adr/0001-independent-tcp-tunnels.md) | ADR-0001 | Proposed | 独立数据隧道的方案取舍 |
| [运行时通道配置](adr/0002-runtime-channel-configuration.md) | ADR-0002 | Superseded | 历史上的监听更新及配置下发决定（由 ADR-0009 替代） |
| [流量历史持久化](adr/0003-traffic-history-persistence.md) | ADR-0003 | Superseded | 历史 JSONL 流量快照方案（由 ADR-0010 替代） |
| [独立管理前端](adr/0004-standalone-admin-web.md) | ADR-0004 | Accepted | React/Vite 管理端项目及 Server 托管方式 |
| [互访架构决策](adr/0005-agent-to-agent-tls.md) | ADR-0005 | Superseded | 服务端协调互访决策（身份登记与强制内层 TLS 部分分别由 ADR-0011、ADR-0016 替代） |
| [Agent 自主管理入口端口](adr/0006-agent-owned-access-ports.md) | ADR-0006 | Accepted | 本机端口选择、持久化、状态上报及只读页面 |
| [Agent 配置内嵌受信 CA](adr/0007-embedded-agent-trust-ca.md) | ADR-0007 | Accepted | 下载配置中的 CA 信任材料与旧配置兼容 |
| [控制和原始数据分离](adr/0008-separated-control-and-raw-data.md) | ADR-0008 | Accepted | 独立数据端口、单次绑定、普通 TCP 原始流复制及安全取舍 |
| [通道变更撤销连接](adr/0009-revoke-connections-on-channel-change.md) | ADR-0009 | Accepted | 实际变更后按通道或映射撤销待建立和已建立连接 |
| [SQLite 分钟流量历史](adr/0010-sqlite-minute-traffic-history.md) | ADR-0010 | Accepted | 分钟聚合、端到端流量与 90 天保留 |
| [客户端级端到端身份](adr/0011-client-level-e2e-identity.md) | ADR-0011 | Accepted | Agent 自动上报、首次固定、拒绝旧通道指纹字段 |
| [应用层安全组](adr/0012-application-security-groups.md) | ADR-0012 | Accepted | 普通通道按来源 IP/CIDR 限制访问及规则变更撤销连接 |
| [SQLite 审计与放行门槛](adr/0013-sqlite-audit-gate.md) | ADR-0013 | Accepted | 登录和连接开始前审计落库、查询与故障拒绝 |
| [Linux Agent](adr/0014-linux-agent.md) | ADR-0014 | Accepted | Linux 自包含发布、systemd 托管及复用互访访问管理页 |
| [macOS Agent](adr/0015-macos-agent.md) | ADR-0015 | Accepted | Intel/Apple Silicon 自包含发布与 launchd 托管 |
| [互访业务流可选加密](adr/0016-optional-peer-traffic-encryption.md) | ADR-0016 | Accepted | 按通道选择内层 TLS 或认证后的明文直接复制 |
| [Windows Agent 框架依赖发布](adr/0017-windows-agent-framework-dependent.md) | ADR-0017 | Superseded | 原单一框架依赖交付决定（由 ADR-0019 替代） |
| [Agent 多服务端隔离](adr/0018-agent-multi-server-isolation.md) | ADR-0018 | Proposed | Agent 按服务端配置项隔离会话、状态并授权本机增删的拟议取舍 |
| [Windows Agent 双模式发布](adr/0019-dual-windows-agent-distribution.md) | ADR-0019 | Superseded | 自包含与框架依赖双产物（安装目录布局由 ADR-0020 调整） |
| [Windows Agent 安装根目录布局](adr/0020-flat-windows-agent-installation.md) | ADR-0020 | Accepted | 根目录程序文件清理、旧子目录迁移和 ProgramData 分离 |
| [独立 Agent 本机前端](adr/0021-standalone-agent-web.md) | ADR-0021 | Accepted | React/Vite Agent 本机页面及静态资源托管 |
| [Agent 服务端配置仅通过导入修改](adr/0022-import-only-agent-profile-changes.md) | ADR-0022 | Accepted | 导入式新增与修改、身份保留和单项重连 |
| [Agent 服务端连接项持久化停用](adr/0023-persistent-agent-profile-disable.md) | ADR-0023 | Accepted | 服务端连接项停用、重新启用与重启后状态保留 |
| [UDP 独立隧道方案](adr/0024-udp-over-independent-tunnels.md) | ADR-0024 | Proposed | UDP over TCP 取舍及兼容性 |
| [v3 客户端兼容](adr/0025-v3-client-compatibility.md) | ADR-0025 | Accepted | 非破坏性增量保留 v3 TCP，UDP 按会话版本隔离 |
| [目标 Agent HTTP 与隧道复用](adr/0026-http-proxy-over-tcp-tunnels.md) | ADR-0026 | Accepted | 目标端统一处理 HTTP，公网 TLS 透传、互访保持加密 |
| [Agent 本机管理令牌](adr/0027-agent-local-management-token.md) | ADR-0027 | Superseded | 原令牌方案（由 ADR-0034 替代） |
| [Agent 本机写接口同源会话](adr/0034-agent-local-write-session.md) | ADR-0034 | Accepted | 移除本机管理令牌，写请求依赖 Host/Origin、HttpOnly SameSite=Strict 会话与 CSRF |
| [AI 自动化经加密互访通道](adr/0035-ai-automation-over-peer-channel.md) | ADR-0035 | Proposed | 不新增公网管理入口；一次性配对 + 管理页面批准 + 短时设备绑定令牌 |
| [第三方 SDK 面向入口](adr/0036-third-party-sdk-over-entries.md) | ADR-0036 | Proposed | 不开放 `NTP1` 协议；SDK 只连入口，管理面复用自动化 API |
| [Agent 本机页的系统工具入口](adr/0042-agent-native-tool-links.md) | ADR-0042 | Accepted | 使用浏览器链接、系统 SSH 和 RDP 连接文件 |
| [授权互访优先直连](adr/0043-peer-direct-with-relay-fallback.md) | ADR-0043 | Accepted | 按通道启用 `preferDirect`，默认 `relayOnly`，不可达时回退同模式中继 |
| [辅助下载与外部命令更新决策](adr/0044-assisted-update-without-self-updater.md) | ADR-0044 | Proposed | 不内置进程自更新、复用控制/数据端口分发、管理员暂存与顶部不可关闭 Banner |

## 4. 开发与 CI 规范（DEV-001–DEV-007）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [目录规划](development/repository-layout.md) | DEV-001 | Active | 仓库文件归属、模块依赖边界及命名规范 |
| [文档管理规则](development/documentation-policy.md) | DEV-002 | Active | 文档命名、状态机、同步更新、脱敏与引用规则 |
| [GitHub Actions 流水线](development/ci.md) | DEV-003 | Active | CI 检查矩阵、发行打包产物、Pages 部署与安全边界 |
| [网站维护说明](development/website.md) | DEV-004 | Active | 静态站点构建、预览、内容清单、英文翻译与部署 |
| [HTTP 代理实施计划](development/http-proxy-implementation-plan.md) | DEV-005 | Active | HTTP/HTTPS 反向代理分批提交与验收推进规范 |
| [版本更新切片实现计划](development/update-notification-implementation-plan.md) | DEV-006 | Active | 切片 1–6 交付范围、测试隔离门槛与多代理评审闭环规范 |
| [公开仓库同步](development/public-repository-sync.md) | DEV-007 | Active | 版本来源、脱敏和公开适配 |

## 5. 运维与使用指南（OPS-001–OPS-003）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [安装与使用指南](operations/installation-and-usage.md) | OPS-001 | Active | Docker/原生 Server 部署、Agent 安装、通道配置和排障 |
| [UDP 转发使用指南](operations/udp-forwarding.md) | OPS-002 | Active | UDP 版本要求、普通与授权入口、网络放行、报文限制和排障 |
| [HTTP 代理部署](operations/http-reverse-proxy.md) | OPS-003 | Active | v5 升级、集中配置、目标资源、重启激活与 URL 规则 |

## 6. 发布说明与对外介绍（DOC-001–DOC-002）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [对外介绍材料](intro/README.md) | DOC-001 | Active | 演示文稿与公众号文章的源文件、插图及重建脚本 |
| [发布说明](releases/README.md) | DOC-002 | Active | 各版本 GitHub Release 正文的仓库内唯一说明来源 |

## 7. 验证状态与审查记录（TST-*）

| 文档 | ID | 状态 | 用途 |
|---|---|---|---|
| [验证状态](testing/verification-status.md) | TST-001 | Active | 已执行单元/集成/跨主机实测检查与未完成验收证据 |
| [本地多场景验收方案](testing/local-acceptance-plan.md) | TST-002 | Active | 隔离启动、场景判定、运行记录与安全停止 |
| [Agent 多服务端验收记录](testing/multi-server-agent-verification.md) | TST-003 | Active | REQ-001J 的自动化测试与 Windows Sandbox 安装验收证据 |
| [网站重构验证](testing/website-multipage-verification.md) | TST-004 | Active | 全站静态检查、内容完整性及浏览器验收 |
| [HTTP 代理验证](testing/http-reverse-proxy-verification.md) | TST-005 | Active | 四入口实际进程、TLS/WS/流式、来源、旧端与验证边界 |
| [2026-10-23 代码审查](testing/code-review-2026-10-23.md) | TST-006 | Active | 静态审查发现、严重级别与修改建议 |
| [AI 自动化与 SDK 验证](testing/ai-automation-verification.md) | TST-014 | Active | 自动化管理面、CLI、skill 与六语言 SDK 验证记录及未验证项 |
| [2026-11-25 代码审查](testing/code-review-2026-11-25.md) | TST-015 | Active | 全仓同步后代码审查、38 项发现及整改验证记录 |
| [RDP 互访静置卡死排查与修复](testing/rdp-peer-idle-freeze-diagnosis.md) | TST-016 | Active | macOS 经互访通道 RDP 静置卡死的现场排查、根因分析与验证记录 |
| [2026-12-06 代码审查](testing/code-review-2026-12-06.md) | TST-017 | Active | rc.18 全仓审查、25 项发现与整改验证记录 |

---

需求及首期技术文档来自 2026-09-15 的调研设计，2026-09-16 迁入 RelayLink 并统一名称；2026-09-17 增补互访设计及本机验证。此目录中的文件是后续维护入口；原交付副本保留为交付记录，不再作为同步维护对象。

## 状态说明

- **Draft**：待评审的需求或技术设计草案，不代表已经批准或已全部实现。
- **Proposed**：待采纳的架构决策（ADR）建议。
- **Accepted**：需求、设计或架构决策已明确采纳；其中需求内容已冻结，但不代表全部验收项已完成。
- **Implemented**：技术设计的核心能力已在主线实现并通过对应自动化/实机验证，细节及未覆盖边界以验证文档为准。
- **Done**：需求实现及其全部验收项均已有完整证据。
- **Active**：当前持续执行的开发规则、运维手册、发布说明与验证记录。
- **Superseded**：已被后续 ADR 或新方案替代的历史决定。
