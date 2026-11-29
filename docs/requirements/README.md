# RelayLink 需求索引

本目录按需求首次提出日期和主题拆分。日期前缀表示该组需求首次进入范围的日期；后续修订继续更新原主题文档，不另建“最终版”副本。

| 文档 | ID | 状态 | 范围 |
|---|---|---|---|
| [核心需求](2026-09-15-core-requirements.md) | REQ-001A | Accepted | 项目目标、核心功能、SQL 接入、非功能要求、A01–A17 |
| [Agent 能力需求](2026-09-17-agent-capabilities.md) | REQ-001B | Accepted | 授权互访、本机入口、Windows 安装包、A18–A28 |
| [传输、管理与审计需求](2026-09-18-runtime-and-audit.md) | REQ-001C | Accepted | 控制/数据分离、流量历史、管理安全、审计，A28–A41；日志与诊断另见 REQ-001K |
| [跨平台 Agent 需求](2026-09-20-cross-platform-agents.md) | REQ-001D | Accepted | Linux 与 macOS Agent、A42–A45 |
| [客户端删除与标签需求](2026-09-21-client-management.md) | REQ-001E | Accepted | 客户端删除、客户端/通道 tag 与列表筛选、A46–A48；已实现，验证证据见验证状态文档 |
| [Agent 本机只读 HTTP API 需求](2026-09-21-agent-local-http-api.md) | REQ-001F | Done | 与状态页共端口的 loopback 只读 API、A49–A50；实现与自动化验收已完成 |
| [客户端互访可选加密需求](2026-09-22-optional-peer-encryption.md) | REQ-001G | Done | 互访通道默认加密及可选明文直接复制、A51–A53；实现与自动化验收已完成 |
| [Windows Agent 安装与依赖需求](2026-09-22-windows-agent-installation.md) | REQ-001H | Accepted | Server 2012 R2 最低版本、依赖检查页、兼容服务脚本、失败可见性与安装日志、A54–A57 |
| [Server Docker Compose 部署](2026-09-23-server-docker-deployment.md) | REQ-001I | Accepted | Linux Server 一键容器启动、持久化、安全边界与安装文档重构、A58–A60 |
| [Agent 多服务端连接需求](2026-09-28-multi-server-agent.md) | REQ-001J | Draft | 多服务端隔离、启动前转换、新版安装配置与本机页面管理，A61–A71；A72 日志验收归入 REQ-001K |
| [日志与诊断需求](2026-09-30-logging-and-diagnostics.md) | REQ-001K | Accepted | Server/Agent 文件日志、明确拒绝原因、诊断关联与敏感信息边界，A72–A74 |
| [UDP 转发需求](2026-10-05-udp-forwarding.md) | REQ-001L | Draft | 普通/授权互访 UDP、配置和资源边界、A75–A79 |
| [网站多页重构](2026-10-05-website-multipage.md) | REQ-001M | Accepted | 首页精简、使用/文档/发布列表与详情、A80–A84 |
| [HTTP/HTTPS 反向代理](2026-10-12-http-reverse-proxy.md) | REQ-001N | Accepted | 保留 TCP 透传，公网与加密互访均支持目标 Agent HTTP/HTTPS 和 Host/Origin 策略，A85–A91；已实现基线，完整验收证据与目标环境缺口单列 |
| [AI 自动化与服务端管理 SDK](2026-11-05-ai-automation-and-sdk.md) | REQ-001P | Draft | 供 AI agent 的 skill/CLI/API 经端到端加密通道管理服务端设置、控制台人工授权、风险分级与变更申请；供第三方应用的 SDK：六语言数据面齐备，管理面首期仅 C#/.NET，A108–A119 |
| [移除 Agent 本机页的「连接方式」菜单](2026-11-28-remove-agent-connection-menu.md) | REQ-001Q | Accepted | 移除普通 TCP 入口的快捷操作，保留地址复制及已就绪的 Web 入口，A120–A122 |
| [服务端与 Agent 版本更新提示与受控下载](2026-11-28-update-notification-and-distribution.md) | REQ-001R | Draft | 服务端 GitHub 检查下载、Agent 经服务端检查下载、外部升级命令、顶部不可关闭 Banner，A123–A134 |

需求编号和验收编号沿用原文，不因拆分重排。当前存在两个历史 `A28`：一个属于 Windows 安装包升级，一个属于控制/数据入口验证；本次只做结构拆分，不改写既有编号语义。

`Accepted` 表示需求内容已经冻结；只有需求及其全部验收均完成时才使用 `Done`。当前实现与验收进度以[技术实现文档](../design/technical-design.md)和[验证状态](../testing/verification-status.md)为准。
