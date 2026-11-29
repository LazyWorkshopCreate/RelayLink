# 仓库目录规划

文档 ID：DEV-001\
状态：Active\
版本：v1.16.0\
更新日期：2026-11-29

```text
RelayLink/
├── README.md                              英文产品介绍及文档入口
├── README.zh-CN.md                        中文产品介绍及文档入口
├── AGENTS.md                              仓库级代理协作规则
├── CONTRIBUTING.md                        人员及提交协作规则
├── Directory.Build.props                  全局 .NET 10 编译、分析器与 SemVer 默认注入
├── NuGet.Config                           NuGet 包源配置
├── RelayLink.slnx                         解决方案文件
├── .editorconfig                          基本格式
├── .gitattributes                         文本换行规则
├── .gitignore                             本机产物及敏感文件排除
├── .github/workflows/                     GitHub Actions 流水线
├── website/                               GitHub Pages 产品与使用网站源码
│   └── en/                                英文站点原生文档源码（guides/ 与 docs/）
├── docs/
│   ├── README.md                          文档索引
│   ├── research/                          调研报告与技术选型依据
│   ├── requirements/                      需求和验收标准
│   ├── design/                            技术设计与协议说明
│   ├── adr/                               架构决策记录
│   ├── development/                       开发及文档管理规则
│   ├── operations/                        安装与使用指南
│   ├── testing/                           验证状态和测试证据
│   ├── releases/                          版本发布说明
│   └── intro/                             对外介绍材料的源、插图与重建脚本
├── src/
│   ├── RelayLink.Protocol/                帧协议（v3–v5）、DTO、错误码、SemVer、平台探测和更新辅助
│   ├── RelayLink.Transport/               TLS、帧读写、UDP 封装、双向转发与 P2P 直连传输原语
│   ├── RelayLink.Logging/                 Serilog 文件日志、级别分流与轮转保留策略
│   ├── RelayLink.AdminWeb/                React/TypeScript 管理端源码和构建配置
│   ├── RelayLink.AgentWeb/                React/TypeScript Agent 本机页面源码和构建配置
│   ├── RelayLink.Agent.ConfigMigrator/    Agent 启动前独立配置转换器
│   ├── RelayLink.AutomationClient/        CLI 共用的自动化管理 HTTP / ECDSA 证明客户端
│   ├── RelayLink.Cli/                     AI 自动化命令行（relaylink）
│   ├── RelayLink.Sdk/                     C#/.NET 数据面入口发现与连接 SDK（netstandard2.0/net8.0/net10.0）
│   ├── RelayLink.Server/                  Linux/Windows 服务端、内网仪表盘、管理 API、STUN 与自动化面
│   └── RelayLink.Agent/                   Windows/Linux/macOS 客户端服务与本机回环页宿主
├── sdk/                                   Python、TypeScript、Go、Java、Rust 数据面 SDK（与 RelayLink.Sdk 构成六语言）
├── skills/relaylink-admin/                随 CLI 发行物提供的运维 agent skill
├── contract/                              自动化 OpenAPI、错误码与跨语言一致性用例契约
├── tests/                                 单元测试与集成测试
│   ├── RelayLink.UnitTests/               配置、帧、状态机、直连策略、令牌、更新及 SDK 测试
│   ├── RelayLink.IntegrationTests/        TCP/TLS、P2P 直连、HTTP、CLI、故障和 SQL 集成测试
│   └── Support/                           测试公共夹具与临时目录辅助
├── tools/                                 模拟目标与模拟调用方
│   ├── RelayLink.SimulatedCaller/         模拟业务调用方
│   └── RelayLink.SimulatedTarget/         模拟内网业务目标
├── config/examples/                       可提交的脱敏配置示例（*.example.json）
├── deploy/                                平台部署模板与说明
│   ├── docker/                            Server 容器镜像、Compose 配置及部署说明
│   ├── linux/                             Linux systemd 模板及部署说明
│   ├── macos/                             macOS launchd 模板及部署说明
│   └── windows/                           Windows Server/Agent Service 与 Inno Setup 安装脚本
└── scripts/                               开发、验证、发布和站点构建脚本
```

## 目录职责

- **P2P 优先直连与中继回退（DES-011）分布**：
  - `src/RelayLink.Server/Runtime/` 承载服务端控制面编排、持久化租约恢复与可选 STUN 应答，核心新增模块包括 `DirectLeaseStore.cs`、`PeerDirectSession.cs` 和 `StunServerService.cs`。
  - `src/RelayLink.Agent/` 承载 Agent 端候选交换、探测协同与租约续期，核心新增模块为 `PeerDirectAgentAttempt.cs`。
  - `src/RelayLink.Transport/` 承载跨模式直连传输、探测策略、双向绑定认证、STUN 协议与挂起感知时钟，核心新增模块包括 `PeerQuicDirectTransport.cs`、`PeerPlainTcpDirectTransport.cs`、`PeerProbePolicy.cs`、`PeerDirectAuth.cs`、`StunProtocol.cs` 和 `SuspendAwareClock.cs`。
- **HTTP/HTTPS 反向代理（DES-008）**：宿主与 YARP 位于 `src/RelayLink.Agent/HttpProxyRuntime.cs`；`PeerApplicationStream` 在 `RelayLink.Transport` 解开既有互访 TLS 应用记录，`RelayLink.Protocol` 定义 v5 HTTP 配置/上下文/状态；`RelayLink.Server` 负责集中配置、版本/readiness 及中继。业务 HTTP 虚拟入口不创建 OS socket，现有状态页独立。部署与证据见[运维指南](../operations/http-reverse-proxy.md)和[HTTP 验证](../testing/http-reverse-proxy-verification.md)。
- **Agent 本机页面（AgentWeb）**：为已就绪的 HTTP/HTTPS 互访入口提供浏览器链接与 URL 复制，为普通 TCP 与单播 UDP 入口提供本机地址展示与复制（原普通 TCP 入口「连接方式」菜单已按 [REQ-001Q](../requirements/2026-11-28-remove-agent-connection-menu.md) 移除），并按 [DES-004](../design/multi-server-agent.md) 展示当前直连模式、活跃直连传输路径（`direct_quic` / `direct_tcp` / `relay`）以及版本更新状态横幅。
- **共享库边界**：根目录使用 `RelayLink.slnx` 与各项目 csproj。共享库不得依赖 Server 或 Agent；Protocol 不依赖宿主。除共享更新平台探测、目录权限校验与外部升级命令辅助所需的系统路径检查外，Protocol 不访问宿主文件系统，也不承载配置文件读写。
- **文件日志**：Server 与 Agent 通过 `RelayLink.Logging` 复用文件日志策略；组件分别决定日志目录与名称，日志库不依赖协议、运行配置或业务载荷。
- **辅助更新分发（DES-012）**：共享 SemVer 解析与外部命令生成在 `src/RelayLink.Protocol/`；Server 侧检查、缓存、租约与接口在 `src/RelayLink.Server/Runtime/`（`GitHubReleaseClient.cs`、`UpdateCacheStore.cs`、`UpdateCheckService.cs`、`UpdateDownloadRegistry.cs`）和 `UpdateEndpoints.cs`；Agent 侧协调与限流下载在 `src/RelayLink.Agent/AgentUpdateCoordinator.cs` 与 `AgentUpdateDownloads.cs`。
- **配置与部署模板**：`config/examples/` 仅存脱敏示例，命名 `*.example.json`。真实部署配置放仓库外；临时本地配置如必须留在仓库目录，放被忽略的 `.local/`。`deploy/` 保存实际部署模板（`docker/`、`linux/`、`macos/`、`windows/`）；`docs/design/` 解释策略，避免长期维护两份相同模板。
- **脚本、工具与 CI**：`scripts/` 保存可重复执行的开发、打包、网站构建与本地验收脚本；实验文件放被忽略的 `work/`，构建产物放被忽略的 `artifacts/`。`.github/workflows/` 保存日常验证、tag 发行和 GitHub Pages 部署，不存真实配置或部署凭据，说明见 [GitHub Actions 流水线](ci.md)。`tools/` 保存独立的模拟目标与模拟调用方程序，不作为服务端或 Agent 的运行依赖。
- **产品网站与多语言文档（website/ 与 website/en/）**：`website/` 保存 GitHub Pages 静态网站模板、社交预览图（`og-image.png`）、AI Agent 安装指引（`install.md` / `install.zh-CN.md`）、文章目录（`content.json`）、快速开始片段（`quickstart.html`）、英文界面及发布说明翻译（`locale.js`、`release-translations.en.json`）、锁定构建依赖和站点测试（`tests/site.test.mjs`）。`website/en/` 存放通过 `content.json` 的 `sourceEn` 关联的原生英文文档（`website/en/guides/` 与 `website/en/docs/`）。`scripts/build-website.mjs` 从仓库 Markdown 生成使用/文档/发布列表及详情，并在解析 `website/en/` 中的相对链接时按对应中文 `source` 所在目录基准解析；构建输出位于被忽略的 `artifacts/site/`，中文位于根路径，英文位于 `/en/`；维护方法见[网站维护说明](website.md)。
- **对外演示材料**：`docs/intro/` 是演示文稿与公众号文章的唯一位置，`pages.json` 是页码来源；生成的 PPTX 与插图提交，`.build/`、`.cache/`、`.slidep/` 和 `legacy-bak/` 由目录内 `.gitignore` 排除。
- **独立前端产物**：管理端源码放 `src/RelayLink.AdminWeb`，Agent 本机页面源码放 `src/RelayLink.AgentWeb`；构建生成的 `dist/` 均不提交，分别在 Server 与 Agent 构建/发布时复制到输出目录的 `wwwroot/` 由同源 Kestrel 托管；参见 [ADR-0004](../adr/0004-standalone-admin-web.md) 与 [ADR-0021](../adr/0021-standalone-agent-web.md)。
- **AI 自动化与六语言 SDK**：自动化管理面位于 `src/RelayLink.Server/Automation/`（配置段、配对、令牌、证明校验、变更申请、状态库），HTTP 端点在 `src/RelayLink.Server/AutomationEndpoints.cs`，与配置写锁、审计、编辑器同进程共享状态。CLI 在 `src/RelayLink.Cli/`（产物名 `relaylink`）；共用客户端库在 `src/RelayLink.AutomationClient/`；C#/.NET 数据面 SDK 在 `src/RelayLink.Sdk/`（**只依赖 BCL**，不引用未多目标化的 `RelayLink.Protocol`）；其余五语言（Python、TypeScript、Go、Java、Rust）位于 `sdk/`。`contract/` 保存 OpenAPI 描述、错误码与退出码映射及跨语言一致性用例，是各语言实现的单一契约来源；`skills/relaylink-admin/` 是随 CLI 发行物提供的运维 agent skill（`SKILL.md`、`references/` 与包装脚本 `scripts/relaylink.mjs`）。见 [DES-010](../design/ai-automation-and-sdk.md)。

## 命名

项目、程序集、命名空间使用 `RelayLink` 前缀。Linux 部署路径使用 `/opt/relaylink`、`/etc/relaylink`，服务账号建议 `relaylink`。协议中的 `NTP1` 属于原设计线格式标识，不能因为品牌改名静默修改；后续变更必须更新协议设计和兼容性说明。
