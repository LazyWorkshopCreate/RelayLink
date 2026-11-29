<div align="center">
  <img src="src/RelayLink.AdminWeb/public/relaylink-icon.svg" alt="RelayLink 项目图标" width="56" height="56">
  <h1>RelayLink</h1>
  <p>
    <strong>基于 .NET 10 的自托管反向 TCP / 单播 UDP / HTTP(S) 代理。</strong><br />
    内网无需开放公网入站端口 · 服务端集中下发配置 · 客户端互访默认端到端 TLS
  </p>
  <p>
    <a href="https://relaylink.lazyworkshop.site/">产品网站</a> ·
    <a href="#快速开始">快速开始</a> ·
    <a href="#工作原理">架构拓扑</a> ·
    <a href="#安全模型与明确边界">安全与边界</a> ·
    <a href="docs/releases/README.md">发布说明</a> ·
    <a href="README.md">English</a>
  </p>
</div>

---

## 为什么选择 RelayLink？

在多分支机构、客户私有部署与混合云场景中，数据库（`SQL Server :1433`）、远程桌面（`RDP :3389`）以及内部 Web 服务通常位于 NAT 与严格防火墙之后，既无法开放公网入站端口，也往往不适合引入整套 IP 层组网或黑盒 SaaS 隧道。

**RelayLink** 是一根专注、可审计的网络连接管子——不做 VPN，也不触碰你的业务载荷：

- **内网仅需出站**：Windows、Linux、macOS Agent 主动向服务端建立连接，内网侧**零公网入站端口**。
- **服务端集中管控**：客户端凭据、通道规则、互访映射、来源 IP 安全组、流量历史与审计日志全部留在服务端，不在 Agent 本地散落维护隧道配置。
- **清晰的信任边界**：控制面（`7443/tcp`，默认 TLS）与数据面（`7444/tcp`）物理分离，每客户端独立密钥，Agent 互访默认开启内层 TLS。

## 核心能力

- **两种连接模式**
  - **云端访问内网目标**：云端应用连接服务端代理端口，服务端通过已认证 Agent 建立按需数据隧道转发到内网目标。
  - **客户端授权互访**：访问方 Agent 在本机 `127.0.0.1` 暴露回环入口，默认经服务端中继（`relayOnly`）至目标 Agent。两端强制校验访问密钥，业务流默认建立内层 TLS（原始 TCP / UDP 可由管理员显式关闭）。对授权 raw TCP 与单播 UDP 通道，现支持可选 **P2P 优先直连（`preferDirect`，[DES-011](docs/design/peer-direct-and-relay.md)）**：加密通道走复用 UDP 套接字的 **QUIC 1.3**，明文通道走双端认证 **ICE-TCP**，含服务端 STUN、严格探测 CIDR/速率预算与 SQLite 租约恢复，不可达时自动回退至同加密模式中继；HTTP(S) 与自动化通道固定走中继。
- **多协议传输引擎（线协议 v3–v5）**
  - **TCP 字节流**：原始流透传，正确处理半关闭、背压与 KeepAlive（向下兼容 v3 TCP Agent）。
  - **单播 UDP（v4）**：按来源地址与端口隔离会话，通过 TCP 数据隧道封装转发，保留报文边界（单包上限 `65507` 字节）并支持空闲回收。
  - **HTTP/HTTPS 反向代理（v5）**：在目标 Agent 内置 YARP / Kestrel 虚拟入口执行 Host/Origin 策略，支持 WebSocket 与流式响应；公网浏览器 TLS 在目标 Agent 终止，HTTP 互访强制保留内层 TLS。
- **跨平台多服务端 Agent**
  - 原生支持 **Windows Service**、**Linux `systemd`** 与 **macOS `launchd`**（Intel 与 Apple Silicon）。
  - 通过本机状态页（`http://127.0.0.1:18081/`）导入单服务端 JSON 即可同时接入多台独立 Server，配置隔离、支持独立停用/恢复及一键复制入口地址与 Web URL。
- **可观测性、安全组与受控更新**
  - React + TypeScript 服务端管理台（`http://127.0.0.1:18080/`），支持匿名只读总览与登录管理。
  - SQLite 分钟级流量历史与登录/连接审计落库，普通通道支持应用层来源 IP/CIDR 安全组过滤。
  - **辅助更新分发（`v0.1.0-rc.17`）**：服务端向公开仓（默认 `LazyWorkshopCreate/RelayLink`）检查并缓存校验 `SHA256SUMS`，向 Agent 下发版本对齐状态并经 `:7444` 原子租约限速传输，生成平台精确匹配的外部升级命令——故意不内置静默进程自更新。
- **AI 自动化管理面与六语言数据面 SDK**
  - 可选回环 HTTPS 自动化管理面（默认关闭）、`relaylink` CLI 与 `relaylink-admin` Agent Skill（[SKILL.md](skills/relaylink-admin/SKILL.md)），内置一次性配对码（`USER_CODE`）、控制台人工批准与四级风险分级。
  - 提供 **C#/.NET**、**Python**、**TypeScript**、**Go**、**Java**、**Rust** 零外部依赖数据面 SDK（见 [SDK 说明](sdk/README.md)），共用 `contract/` 跨语言一致性契约。

## 工作原理

```mermaid
flowchart LR
    subgraph Cloud["云端 / 服务端"]
        APP["云端应用"]
        SRV["RelayLink Server<br/>控制 :7443 (TLS) · 数据 :7444"]
        APP -->|"代理端口 (TCP / UDP / HTTPS)"| SRV
    end

    subgraph PrivateA["内网 A（仅需出站）"]
        AGA["目标 Agent<br/>Windows / Linux / macOS"]
        TGT["SQL Server :1433<br/>RDP :3389 · HTTP(S)"]
        AGA -->|"控制连接 + 按需数据隧道"| SRV
        AGA --> TGT
    end

    subgraph PrivateB["内网 B（可选授权互访方）"]
        CALLER["调用方应用 / 六语言 SDK / CLI"]
        AGB["访问方 Agent<br/>本机回环 127.0.0.1:&lt;port&gt;"]
        CALLER --> AGB
        AGB -->|"内层 TLS 密文中继（默认）"| SRV
        AGB <-.->|"可选 P2P 直连（加密 QUIC / 明文 ICE-TCP）"| AGA
    end
```

1. **主动出站注册**：Agent 使用独立客户端 ID、密钥与内嵌 CA 信任配置主动连接服务端 `:7443`。
2. **集中配置下发**：鉴权通过后由服务端下发通道与互访映射；规则变更实时撤销受影响连接。
3. **按需数据隧道**：业务请求到达时通过 `:7444` 与 32 字节一次性令牌完成绑定，将控制指令与数据流清晰隔离。

## 快速开始

> 生产部署加固、TLS 证书挂载与各系统服务模板请阅读[安装与使用指南](docs/operations/installation-and-usage.md)。

1. **启动 Server**（Linux 主机已安装 Docker Engine、Compose v2 与 PowerShell 7 时最快）：
   ```powershell
   pwsh ./scripts/start-server-compose.ps1 -AgentServerHost tunnel.example.com
   ```
   将 `tunnel.example.com` 替换为 Agent 实际可达的域名或 IP；也可前往 [GitHub Releases](https://github.com/LazyWorkshopCreate/RelayLink/releases) 下载各平台发布包。
2. **创建客户端**：登录管理页面（`http://127.0.0.1:18080/`），为每台 Agent 创建独立客户端并下载专属 JSON 配置。
3. **安装 Agent**：按平台使用 Windows 安装包、Linux `systemd` 或 macOS `launchd` 部署并导入配置；Agent 本机状态页默认位于 `http://127.0.0.1:18081/`。
4. **添加通道或互访入口**：待客户端在线后创建 TCP / 单播 UDP / HTTP(S) 通道，或在访问方添加授权互访映射。

## 定位与方案对照

| 方案类型 | 核心定位 | 与 RelayLink 的取舍边界 |
|---|---|---|
| **Mesh VPN 组网** | 虚拟网卡与三层 IP 互联 | 适合整网互通场景；RelayLink 不引入虚拟网卡或 L3 路由，只暴露显式声明的服务端口。 |
| **传统端口转发（`frp` / `ssh -R`）** | 通用隧道与命令行转发 | 同类方案也可通过外围扩展满足需求；RelayLink 将客户端授权、通道规则、流量统计与审计集中于服务端统一管理。 |
| **RelayLink** | 面向内网服务的集中式反向代理 | 专注「零入站端口 + 服务端集中配置 + 默认端到端加密互访」，降低小团队与多节点运维成本。 |

## 安全模型与明确边界

- **控制加密与普通数据通道边界**：控制连接默认启用 TLS（`7443/tcp`）。**普通代理（云端访问内网）的 TCP / UDP 数据隧道直接透传原始字节，不提供链路加密**——敏感业务必须依赖业务自身 TLS（如 SQL Server TLS）或受保护的网络链路；应用层来源 IP 安全组不能替代加密。
- **互访内层 TLS**：Agent 间互访默认在数据隧道内建立端到端内层 TLS（HTTP 互访强制保留内层 TLS）。仅原始 TCP/UDP 通道允许管理员显式关闭加密，此时服务端可读取未经业务自身加密的内容。
- **明确不提供的能力**：
  - 不提供 VPN、TUN/TAP 或 IP 层组网。
  - 不解析 SQL / TDS 等业务协议，也不替代目标服务自身的账号认证与权限控制。
  - 不支持 UDP 广播/组播或 SQL Browser 动态端口改写。
  - TCP 连接中断后不重放业务请求或恢复原连接。
  - **P2P 直连边界与实测范围**：[DES-011](docs/design/peer-direct-and-relay.md) / [ADR-0043](docs/adr/0043-peer-direct-with-relay-fallback.md) 的 `preferDirect` 默认关闭（新旧通道缺省 `relayOnly`），仅适用于授权 raw TCP 与单播 UDP（HTTP 与自动化通道固定 `relayOnly`）；私网/局域网探测需在 Agent 显式配置 `peerDirect.allowedCidrs`，Linux QUIC 直连依赖本机 `libmsquic`。已完成 Windows ↔ Ubuntu 24.04 局域网实测，以及腾讯云**东京 ↔ 硅谷**跨区域公网 `direct_quic`（TCP + 单播 UDP）状态防火墙打洞与代理/受限 NAT 自动回退同模式中继验收；双对称型 NAT 无法建立 UDP 映射时自动回退中继。
  - Windows 安装包与 macOS 发行包当前**未进行代码签名或 Apple 公证**，执行外部升级前请核对 `SHA256SUMS`。

## 仓库结构

```text
RelayLink/
├── RelayLink.slnx                      # .NET 10 解决方案
├── website/                            # 双语产品与文档静态网站源码（GitHub Pages）
├── src/
│   ├── RelayLink.Server/               # 服务端、管理 API 与回环自动化管理面
│   ├── RelayLink.Agent/                # Windows / Linux / macOS Agent（含 YARP HTTP 宿主）
│   ├── RelayLink.Agent.ConfigMigrator/ # Agent 启动前配置转换器
│   ├── RelayLink.Protocol/             # 协议帧、DTO、错误码与版本辅助
│   ├── RelayLink.Transport/            # TCP、TLS、UDP-over-TCP 与流量转发
│   ├── RelayLink.Logging/              # 服务端与 Agent 共用的 Serilog 文件日志
│   ├── RelayLink.AutomationClient/     # CLI 与 .NET 共用的自动化管理客户端
│   ├── RelayLink.Cli/                  # 自动化管理命令行（relaylink）
│   ├── RelayLink.Sdk/                  # C#/.NET 数据面入口发现与连接 SDK
│   ├── RelayLink.AdminWeb/             # React + TypeScript 服务端管理前端
│   └── RelayLink.AgentWeb/             # React + TypeScript Agent 本机前端
├── sdk/                                # Python / TypeScript / Go / Java / Rust 数据面 SDK
├── skills/relaylink-admin/             # 随 CLI 提供的 AI Agent 运维 skill
├── contract/                           # OpenAPI、错误码与跨语言一致性契约
├── tests/                              # 单元与集成测试
├── tools/                              # 模拟目标与模拟调用方
├── config/examples/                    # 脱敏配置示例
├── deploy/                             # Docker、Linux、Windows、macOS 部署模板
├── scripts/                            # 构建、本地验收与验证脚本
└── docs/                               # 需求、设计、ADR 与验证证据
```

各目录职责详见[仓库目录规划](docs/development/repository-layout.md)。

## 开源组件与技术栈

| 组件 | 说明 |
|---|---|
| [.NET 10 / ASP.NET Core](https://dotnet.microsoft.com/en-us/apps/aspnet)、`WindowsServices`、`Systemd`、[YARP](https://microsoft.github.io/reverse-proxy/) | 服务端与 Agent 运行框架、系统服务托管、目标 Agent HTTP/HTTPS 反向代理 |
| [Microsoft.Data.Sqlite](https://www.nuget.org/packages/Microsoft.Data.Sqlite/) | 分钟级流量历史与审计日志 SQLite 持久化 |
| [Serilog](https://serilog.net/) | 分级文件日志（普通日志按天/大小轮转，错误日志永久保留） |
| [React](https://react.dev/)、[TypeScript](https://www.typescriptlang.org/)、[Vite](https://vite.dev/)、[Radix Dialog](https://www.radix-ui.com/)、[Lucide](https://lucide.dev/) | 管理端与 Agent 本机页面前端（发布运行产物不依赖 Node.js） |
| [xUnit.net](https://xunit.net/)、[Vitest](https://vitest.dev/)、[Testing Library](https://testing-library.com/)、[Prettier](https://prettier.io/) | .NET 与前端单元测试、集成测试与格式校验 |
| [Inno Setup](https://jrsoftware.org/isinfo.php) | 生成 Windows Agent 安装包（仅构建期使用） |

## 文档导航

- **产品网站**：[relaylink.lazyworkshop.site/](https://relaylink.lazyworkshop.site/)
- **文档索引**：[docs/README.md](docs/README.md)
- **使用指南**：[安装与使用指南](docs/operations/installation-and-usage.md) · [UDP 转发指南](docs/operations/udp-forwarding.md) · [HTTP/HTTPS 反向代理指南](docs/operations/http-reverse-proxy.md)
- **设计与安全**：[技术设计](docs/design/technical-design.md) · [客户端安全互访](docs/design/agent-to-agent.md) · [AI 自动化与 SDK](docs/design/ai-automation-and-sdk.md) · [SDK 说明](sdk/README.md)
- **部署模板**：[Docker Compose](deploy/docker/README.md) · [Linux](deploy/linux/README.md) · [Windows](deploy/windows/README.md) · [macOS](deploy/macos/README.md)
- **发布与协作**：[发布说明](docs/releases/README.md) · [配置示例](config/examples/) · [CI 流水线](docs/development/ci.md) · [贡献指南](CONTRIBUTING.md)
