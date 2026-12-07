# Windows 部署

## 服务端

### 1. 发布产物与目录 ACL

在构建机运行 `scripts/publish.ps1 -RuntimeIdentifier win-x64 -Component Server`，将发布产物安装到受保护目录（例如 `C:\Program Files\RelayLink\Server`），并在 `C:\ProgramData\RelayLink` 中存放 `server.json`、`clients` 目录与 TLS 私钥：

- 部署方预置的 TLS 私钥只允许实际服务账号读取，并禁止非特权用户读取或修改；维护需要时可另外授权 `LocalSystem` 与 `BuiltinAdministrators`。JSON 中的路径可使用绝对 Windows 路径。
- 服务端写出客户端 JSON、服务端配置与 SQLite 文件时使用受保护 DACL，仅授权实际服务账号、`LocalSystem` 与 `BuiltinAdministrators`，管理员组成员可在维护窗口执行备份与排障。对于旧版服务账号独占的配置或数据，请在停服前确认维护账号可读并提前处理。

### 2. 注册与运行 Windows Service

在管理员 PowerShell 中执行：

```powershell
.\install-server-service.ps1 -ExecutablePath 'C:\Program Files\RelayLink\Server\RelayLink.Server.exe' -ConfigurationPath 'C:\ProgramData\RelayLink\server.json'
```

`install-server-service.ps1` 的行为与权限要求如下：

- 安装时校验服务端数据目录及各级祖先，再为受管配置、私钥、数据库与客户端目录设置受保护 ACL。默认目录为 `C:\ProgramData\RelayLink`。如果该目录也部署了 Agent，将 Server 的配置和敏感数据放在专用目录（例如 `C:\ProgramData\RelayLink\Server`），并通过 `-DataDirectory` 指定。
- 先执行静态配置检查（`--check-config`），再创建自动启动的 Windows Service（默认服务账号 `NT AUTHORITY\LocalService`，可通过 `-ServiceAccount` 显式调整），并启用失败恢复与非崩溃失败恢复（`failureflag 1`）。
- 注册或启动阶段失败时自动回滚并删除新建服务；若同名服务已存在，脚本会直接停止并要求管理员显式处理，避免意外覆盖运行中的服务。
- 服务账号必须能够读取 `server.json`、读写 `clients` 与 SQLite/日志目录、绑定配置中的控制/数据/业务/自动化与仪表盘端口，并读取控制 TLS 证书私钥。
- Agent 须能访问控制端口 `tunnel.port` 与独立数据端口 `tunnel.dataPort`；普通数据端口当前为明文传输，须依靠受信隔离链路或网络层加密保护。
- 当前 Server 接受 v3、v4 和 v5 Agent，普通 TCP 可先升级 Server；单播 UDP 需要 v4，HTTP/HTTPS 反向代理及 `preferDirect` 需要 v5。参见 [UDP 转发](../../docs/operations/udp-forwarding.md) 与 [HTTP 反向代理](../../docs/operations/http-reverse-proxy.md)。

### 3. 运行日志

服务端运行日志默认写入配置目录的 `logs/`（例如 `C:\ProgramData\RelayLink\logs`）：

- `server-*.jsonl` 保留 14 天，`server-error-*.jsonl` 永久保留，均按天或 10 MiB 轮转。
- 手动启动可通过 `--log-directory <受保护目录>` 指定路径，服务账号必须具有写入权限。
- 运行日志不依赖 Windows Event Log 事件源，SQLite 审计仍独立保存。

## Agent

### 1. 安装包构建与依赖要求

推荐使用安装包部署 Windows Agent。

- **最低系统要求**：Windows Server 2012 R2 x64。
- **公共运行库依赖**：两种安装包均要求目标机安装 **Microsoft Visual C++ 2015–2022 Redistributable x64**。
- **包类型差异**：
  - **自包含包（`self-contained`）**：已内置 .NET 10 运行时。
  - **框架依赖包（`framework-dependent`）**：额外要求目标机预装 **.NET 10 ASP.NET Core Runtime x64**。

在 Windows 构建机安装 Inno Setup 6.3 或更新版本（需包含 `ISCC.exe`），运行：

```powershell
.\scripts\build-agent-installer.ps1 -Version 1.0.0
```

构建产物说明：

- 安装器：`artifacts/installer/RelayLink-Agent-win-x64-self-contained-1.0.0.exe` 与 `RelayLink-Agent-win-x64-framework-dependent-1.0.0.exe`。
- 发布目录：`artifacts/installer-publish/<构建编号>/win-x64/self-contained/RelayLink.Agent` 与 `.../framework-dependent/RelayLink.Agent`（均不包含任何真实配置、密钥或证书）。
- 同一构建会在 `artifacts/release/` 生成对应的两份程序 ZIP（名称分别带 `self-contained` 和 `framework-dependent`）；GitHub Release 同时附上这四个 Windows Agent 产物。

> **未签名提示**：当前发行的 `.exe` 安装包与程序包**没有 Authenticode 代码签名**。仓库未配置签名证书，流水线仅校验 Inno Setup 编译器的 SHA-256 与发布者签名，不会为产物签名。在代码签名接入前，下载方必须使用随包的 `SHA256SUMS` 校验文件完整性（注意 `SHA256SUMS` 仅用于完整性校验，不能替代发布者签名）。

### 2. 首次安装与图形向导

1. 以管理员权限运行安装包，依赖检查页会验证操作系统、x64 架构、VC++ 及 .NET 运行时状态；自包含包显示 .NET 已内置，框架依赖包缺少 .NET 10 ASP.NET Core Runtime x64 时会阻止安装（静默安装执行相同检查）。
2. 首次安装必须在向导中选择新格式 Agent JSON 配置文件（`servers[]` 至少可含一个配置项，TLS 信任材料内嵌于各项 `trustedCaPemBase64`，无需单独 PEM 文件）；未选择、文件不存在或扩展名不对时无法开始安装。
3. 安装程序校验配置后复制到 `C:\ProgramData\RelayLink\Agent\agent.json`（目录 ACL 仅授予 `LocalService`、`SYSTEM` 与 `Administrators`），随后通过兼容 Windows PowerShell 与 PowerShell 7 的 CIM 服务接口（`Win32_Service`）将 `RelayLinkAgent` 注册为以 `LocalService` 运行、自动启动的 Windows Service 并立即启动。服务注册或启动失败时安装会报错中止并展示底层原因。
4. 安装成功后在所有用户桌面创建 **“RelayLink Agent Monitor”** 快捷方式，双击以默认浏览器打开 `http://127.0.0.1:dashboardPort/`（缺省为 `18081`，配置为 `0` 时不创建）。
5. 安装包默认启用详细日志，退出时将日志副本保存到 `C:\ProgramData\RelayLink\Agent\installer-logs`（记录依赖结论、安装阶段、脚本退出码与错误原因，不写入 Agent JSON 正文、客户端密钥或 CA 内容）。

> **配置边界**：配置文件只包含服务端地址与端口、客户端 ID、密钥、CA 公钥证书与本机参数，不得包含通道或目标地址。`LocalService` 账号必须能访问服务端控制/数据端口与本地业务目标。旧版单服务端 JSON 须先用 `RelayLink.Agent.ConfigMigrator.exe --input <旧文件> --output <新文件>` 转换后再交给安装包；安装程序直接拒绝旧格式，且不会自动删除原始 JSON 或旧版引用的 PEM 文件，请自行妥善保护或安全清理。

### 3. 升级与重新配置模式

检测到已有安装时，向导要求选择**仅更新软件程序**或**重新配置**。两种模式均会短暂停止并重启当前安装的服务，不会接管其他目录的同名服务：

- **仅更新软件程序（`/MODE=update`）**：停服后清理 `C:\Program Files\RelayLink\Agent` 根目录已知的 Agent 程序、运行时文件与旧版 `wwwroot` 页面资源，写入完整新版本，不要求提供新 JSON；旧版 `program` 子目录会被清理并将服务路径恢复到根目录，同时保留 Inno 卸载记录与安装脚本。首次启动新 Agent 前运行独立转换器 `RelayLink.Agent.ConfigMigrator.exe`，将旧配置（含 Windows PowerShell 生成的 UTF-8 BOM 文件）、端到端身份与端口状态迁入新格式及 `state/primary/`，原材料作为受保护回退来源保留；转换失败时服务保持停止。自包含包与框架依赖包可通过该模式互相切换。
- **重新配置（`/MODE=reconfigure`）**：必须提供新格式 JSON。安装预检会在停服前识别并拒绝旧版单服务端文件；完整校验通过后才清理 Agent 管理的配置、旧身份、端口状态与 `state/<profileId>/`（清理旧版服务账号独占文件前会取得删除权限），写入新配置并按新 `dashboardPort` 更新桌面快捷方式。不会删除未知文件、其他目录或 Windows 事件日志。原身份重建后指纹及入口端口可能改变；若服务端已固定指纹，请先按身份轮换流程处理。执行前请先备份需要保留的配置和日志。

### 4. 静默安装与卸载

首次静默安装必须显式指定配置：

```powershell
.\RelayLink-Agent-win-x64-self-contained-1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES '/CONFIG=C:\path\agent.json'
```

已有安装的静默升级与重配：

- **静默升级**：显式传入 `/MODE=update`（无需 `/CONFIG`）。
- **静默重配**：显式传入 `/MODE=reconfigure /CONFIG=C:\path\new-agent.json`（即确认清理本机旧状态；交互安装仍会弹出确认框）。
- 安装脚本失败时静默安装返回非零退出码。

**卸载行为**：卸载程序会停止并删除服务、程序文件及安装程序创建的桌面快捷方式，但有意保留 `C:\ProgramData\RelayLink\Agent` 中的配置、CA 与身份/端口状态文件（含敏感材料），由管理员决定备份或清理。安装程序不会验证服务端在线或客户端认证成功，安装完成后请在服务端管理页确认客户端 `Online`，再打开本机状态页核查。

### 5. 免安装包手动部署（含 Server 2012 R2 兼容脚本）

也可使用 `scripts/publish.ps1` 构建免安装包版本：

- 自包含：`scripts/publish.ps1 -RuntimeIdentifier win-x64 -Component Agent -WindowsAgentMode SelfContained`
- 框架依赖：`scripts/publish.ps1 -RuntimeIdentifier win-x64 -Component Agent -WindowsAgentMode FrameworkDependent`

两种输出分别位于 `artifacts/publish/win-x64/<模式>/RelayLink.Agent`。选择其一复制到受保护的 `C:\Program Files\RelayLink\Agent`（切换构建模式前先清理旧程序与运行时文件），在管理员 PowerShell 中运行：

```powershell
.\install-agent-service.ps1 -ExecutablePath 'C:\Program Files\RelayLink\Agent\RelayLink.Agent.exe' -ConfigurationPath 'C:\path\agent.json'
```

注意事项：

- 脚本先校验新格式配置，再复制配置并安装自动启动且含失败恢复策略的 Windows Service；无配置文件无法首次安装，已有同名服务不会被隐式覆盖。
- 手动复制安装或卸载脚本时，必须一并复制同目录的 `agent-monitor-shortcut.ps1` 与 `RelayLink.Agent.ConfigMigrator.exe`。
- 调试时可先运行转换器，再通过 `--config 'C:\ProgramData\RelayLink\Agent\agent.json'` 直接启动 Agent。
- **Windows Server 2012 / 2012 R2 兼容注册脚本**：若系统自带 Windows PowerShell 版本过旧导致无法执行 `install-agent-service.ps1`，在确认程序与配置已复制到目标路径后，以管理员身份运行仅依赖系统 WMI 与 `sc.exe` 的兼容脚本：

  ```powershell
  Set-ExecutionPolicy -Scope Process Bypass
  .\register-agent-service-legacy.ps1
  ```

  脚本默认使用 `C:\Program Files\RelayLink\Agent\RelayLink.Agent.exe` 与 `C:\ProgramData\RelayLink\Agent\agent.json`，注册前执行配置检查。若此前失败留下同名服务，先用 `sc.exe qc RelayLinkAgent` 核对目标，再显式传入 `-ReplaceExisting` 停止并删除旧服务后重建。使用非默认路径须分别传入 `-ExecutablePath` 与 `-ConfigurationPath`，并确保 `LocalService` 对程序和配置可读、对配置所在状态目录可写。

### 6. 本机状态页与互访端口

- Agent 默认在本机 `http://127.0.0.1:18081/` 提供按服务端分组的状态页（可在 `agent.json` 中调整 `dashboardPort`，设为 `0` 关闭页面与 API），无需管理密码；所有写请求均校验本机来源与页面会话 CSRF 令牌，切勿将其代理到公网。
- 新增与修改连接项只能导入从服务端下载的单服务端新格式 JSON；已注册项支持在页面停用（断开连接并停止重连，保留配置、密钥和身份，重启后保持停用）与重新启用，删除仍在本机页面完成。
- 互访入口端口由 Agent 在 `outboundPortRangeStart`–`outboundPortRangeEnd`（默认 `20000–59999`）内自动分配并记录于配置目录的 `state/<profileId>/ports.json`，重启优先复用，冲突时自动轮换；服务账号须对该目录有写入权限且能绑定相应本地端口。

## 使用仪表盘辅助升级

1. 在服务端管理页或 Agent 状态页的「版本状态」下载并校验对应更新包。
2. 以管理员 PowerShell 将校验后的文件复制到受保护暂存目录，并使用 `Get-FileHash -Algorithm SHA256` 复核副本完整性（Windows 产物当前无 Authenticode 签名，维护窗口应始终核对发行页 `SHA256SUMS`）。
3. 新的更新缓存目录会向当前服务账号、`SYSTEM` 与 `Administrators` 授权，已有目录须先通过权限校验；生成的命令在 `C:\ProgramData\RelayLink` 下创建仅管理员和 `SYSTEM` 可访问的暂存区，校验包和解压入口后切换程序目录并保留备份用于回退。
4. 按部署方式选择对应升级路径：
   - **Inno Setup 安装包部署**：使用暂存后的安装器执行 `/MODE=update`（静默操作可直接使用详情面板提供的命令），安装日志见 `C:\ProgramData\RelayLink\Agent\installer-logs`。
   - **ZIP 压缩包或自定义服务名部署**：先确认实际 SCM 服务名并停服，备份配置、程序与完整 Server SQLite 数据；替换程序后，Agent 须先执行 `RelayLink.Agent.ConfigMigrator.exe` 与 `--check-config`（Server 执行 `--check-config`），随后启服验证版本号与隧道连接。
