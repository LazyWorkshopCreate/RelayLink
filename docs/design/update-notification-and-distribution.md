# 服务端与 Agent 版本更新提示与受控下载技术设计

文档 ID：DES-012\
状态：Draft\
版本：v0.2.0\
更新日期：2026-11-28\
调研日期：2026-11-28\
配套：[调研报告 RES-001](../research/update-notification-and-distribution.md)、[需求 REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md)、[ADR-0044](../adr/0044-assisted-update-without-self-updater.md)、[切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)

本文为吸纳双 Agent 评审意见修订后的拟议技术设计（`v0.2.0`），与 [REQ-001R](../requirements/2026-11-28-update-notification-and-distribution.md) 及 [DEV-006](../development/update-notification-implementation-plan.md) 配套。实现按切片 1–6 推进；示例配置 `config/examples/*.json` 与 `deploy/docker/server.docker.example.json` 随切片 3/4 代码落地同步更新。

## 1. 总体架构与交互流程

### 1.1 系统边界与组件布局

```mermaid
flowchart LR
    GH["GitHub 公开仓 Releases API 与 SHA256SUMS"]
    subgraph ServerHost["RelayLink Server 主机"]
        UC["UpdateCheckService + GitHubReleaseClient"]
        Cache["UpdateCacheStore (数据目录/updates)"]
        Reg["UpdateDownloadRegistry"]
        AdminAPI["Admin HTTP API (127.0.0.1:18080)"]
        AdminUI["AdminWeb 顶部不可关闭 Banner"]
        Control["TunnelAcceptorService (控制端口 7443 TLS)"]
        Data["DataAcceptorService (数据端口 7444)"]
        UC -->|"ETag 条件请求查元数据"| GH
        Cache -->|"按需 Single-Flight 拉取与 SHA-256 校验"| GH
        AdminUI --> AdminAPI
        AdminAPI --> UC
        AdminAPI --> Cache
        Control --> Reg
        Data --> Cache
        Data --> Reg
    end
    subgraph AgentHost["RelayLink Agent 主机 (Win/Linux/macOS)"]
        Coord["AgentUpdateCoordinator"]
        LocalStore["本地更新目录 (配置目录/updates)"]
        AgentAPI["AgentLocalDashboard (127.0.0.1:18081)"]
        AgentUI["AgentWeb 顶部不可关闭 Banner"]
        Ext["外部操作员 / AI agent (暂存复核哈希并执行升级)"]
        Coord -->|"7443 异步控制消息"| Control
        Coord -->|"7444 独立下载流 + SHA-256 校验"| Data
        Coord --> LocalStore
        AgentUI --> AgentAPI
        AgentAPI --> Coord
        Ext -->|"读取命令与校验文件路径"| AgentAPI
        Ext -->|"复制暂存并外部升级"| LocalStore
    end
```

核心设计不变量：

1. **端口零扩展**：Agent 只连接既有的控制端口（`7443`）和数据端口（`7444`），不访问 Server 管理端口（`18080`），也不请求任何公网更新源。
2. **零进程内自更新**：Server 与 Agent 只负责版本发现、文件缓存、字节流验证和命令文本生成；绝不向程序安装目录写入可执行文件，绝不自行启动 `.exe` 或重启自身服务。
3. **Banner 不可关闭**：前端状态机与后端接口均不提供关闭/忽略/跳过状态；仅在确认存在可用更新或处于自身活跃/就绪/下载失败流程时渲染，升级完成后自动消退。

### 1.2 核心时序：检查、异步推送、受控下载与外部升级

```mermaid
sequenceDiagram
    participant GH as "GitHub Releases"
    participant S as "Server (7443/7444)"
    participant A as "Agent"
    participant U as "AgentWeb / AI agent"

    S->>GH: "GET /releases (携带 ETag / If-None-Match)"
    GH-->>S: "200 JSON + SHA256SUMS (或 304)"
    S->>A: "Ready 完成后异步发送 UpdateStatusPush"
    U->>A: "点击一键下载或 POST /api/v2/admin/updates/download"
    A->>S: "控制帧 UpdateDownloadRequest (requestId, targetVersion, assetName, sha256)"
    S-->>A: "立即回送 UpdateDownloadPreparing (不阻塞控制读环)"
    alt "Server 本地缓存缺失该资产"
        S->>GH: "后台任务 Single-Flight 下载资产并流式校验 SHA256SUMS"
        GH-->>S: "资产字节流 (域名白名单校验)"
    end
    S-->>A: "控制帧 UpdateDownloadGranted (downloadToken, lease, fileSize, sha256, expiresAtUtc)"
    A->>S: "连接 7444 DataPort 发送 BindUpdateDownload"
    S-->>A: "UpdateDownloadAccepted (退出握手期限并释放未认证限额) + 限速输出 fileSize 字节 + EOF"
    A->>A: "写 .part 并流式校验 SHA-256 -> 原子重命名"
    U->>A: "GET /api/v2/updates/status 读取路径、SHA-256 与外部升级命令"
    U->>U: "管理员复制到独占暂存区复核哈希后在外部完成安装/替换"
```

## 2. 版本体系、构建注入与平台自检测

### 2.1 共享版本解析与比较（`RelayLink.Protocol`）

新增 `RelayLink.Protocol.RelayLinkVersion` 与 `RelayLinkSemVer`：

- **构建信息读取**：从入口程序集（`Assembly.GetEntryAssembly()`，回退调用方程序集）的 `AssemblyInformationalVersionAttribute` 读取字符串；若包含 `+` 构建元数据（如 SourceLink 自动追加的 `+gitsha`），保留展示用原始字段同时剥离 `+...` 得到规范化无前导 `v` SemVer（如 `0.1.0-rc.16`、`1.0.0`）。**仅当该属性缺失、为空白或剥离 `+...` 后等于 `"0.0.0-dev"` 时，才判定为开发构建（`IsDevelopmentBuild = true`）；绝对不得把 `"1.0.0"` 视为开发构建。**
- **现网旧端四段版本号处理**：未注入版本且无 `UpdateCapability` 的旧版 Agent（`v0.1.0-rc.1`–`rc.16`）在 `Register` 帧恒上报 `"1.0.0.0"`（四段 `System.Version`）。`TryParseSemVer` 严格拒绝四段格式，服务端将其判定为 `legacyUnversioned = true`（不把 `"1.0.0.0"` 视作高于 `0.1.0-rc.17`）。
- **SemVer 2.0.0 解析与比较器**：按 `MAJOR.MINOR.PATCH[-PRERELEASE]` 解析（支持剥离可选前导 `v`）：
  1. 数值比较 `Major`、`Minor`、`Patch`；
  2. 无 `PreRelease` 严格大于有 `PreRelease`（`0.1.0 > 0.1.0-rc.16`）；
  3. 逐段比较点分预发布标识符：纯数字段按无符号整型比较（`rc.9 < rc.10`），字母数字混合段按 ASCII 字典序比较，数字段低于非数字段，段数多的更高。
  4. 开发构建 `0.0.0-dev` 按标准 SemVer 比较，例如 `0.0.0-alpha < 0.0.0-dev`。开发构建的特殊处理在更新策略层完成，UI 标记为本地开发构建。

### 2.2 构建链版本注入改造清单

| 文件 | 现状（仓库事实） | 拟改动作 |
|---|---|---|
| [Directory.Build.props](../../Directory.Build.props) | 无 `<Version>` | 增加 `<Version Condition="'$(Version)' == ''">0.0.0-dev</Version>` 与 `<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>`（并在 `RelayLink.Sdk.csproj` 显式保留其自身独立包版本属性，不受默认 `0.0.0-dev` 覆盖） |
| [scripts/publish.ps1](../../scripts/publish.ps1) | 无版本参数 | 新增可选 `[string]$Version = '0.0.0-dev'`，向 `dotnet publish` 传递 `-p:Version=$Version` `-p:InformationalVersion=$Version` |
| [scripts/publish-agent-unix.sh](../../scripts/publish-agent-unix.sh) | 无版本参数 | 读取第 3 参数或 `$RELEASE_VERSION`（默认 `0.0.0-dev`），传递 `-p:Version=...` `-p:InformationalVersion=...` |
| [scripts/build-agent-installer.ps1](../../scripts/build-agent-installer.ps1#L3) | 默认 `$Version = '1.0.0'` 且未透传 `publish.ps1` | 默认值改为 `'0.0.0-dev'` 并校验语义化版本（含 `-dev`），并将 `$Version` 传给 `publish.ps1 -Version $Version` |
| [deploy/docker/Dockerfile](../../deploy/docker/Dockerfile) | 无版本参数 | 增加 `ARG RELAYLINK_VERSION=0.0.0-dev`，在 `dotnet publish` 传入 `-p:Version=$RELAYLINK_VERSION -p:InformationalVersion=$RELAYLINK_VERSION` |
| [deploy/docker/compose.yaml](../../deploy/docker/compose.yaml) | 未传 `build.args` | 在 `build:` 下增加 `args: RELAYLINK_VERSION: ${RELAYLINK_VERSION:-0.0.0-dev}` |
| [scripts/start-server-compose.ps1](../../scripts/start-server-compose.ps1) | 未提取与传入版本 | 构建前若 `$env:RELAYLINK_VERSION` 未设置，通过 `git -C $repositoryRoot describe --tags --exact-match HEAD` 提取（剥离前导 `v` 并校验 SemVer，非精确 Tag 回退 `0.0.0-dev`）注入环境变量供 Compose 构建使用 |
| [.github/workflows/release.yml](../../.github/workflows/release.yml) | Linux Server 直接 `dotnet publish` 且未在所有 publish 步骤传版本 | 为 `package-linux`（Server 与 Agent）、`package-windows`（Server 与 Agent）、`package-macos`（Agent）的全部 publish/脚本步骤注入 `RELEASE_VERSION`（与 `-p:Version`/`-p:InformationalVersion`） |
| [ControlSessionWorker.cs](../../src/RelayLink.Agent/ControlSessionWorker.cs#L80)、[AutomationEndpoints.cs](../../src/RelayLink.Server/AutomationEndpoints.cs#L337)、[CliApp.cs](../../src/RelayLink.Cli/CliApp.cs#L1032) | 读取 `Assembly.GetName().Version` | 统一改用 `RelayLinkVersion.CurrentSemVer` |

### 2.3 运行时平台与安装形态探测

定义共享记录 `RelayLinkPlatformInfo(string RuntimeId, string DeploymentMode, string InstallKind, string? ServiceName, bool AssetAvailableForPlatform)`：

1. **真实 `RuntimeId` 探测**：依据 `OperatingSystem`（Windows/Linux/macOS）与 `RuntimeInformation.OSArchitecture`（`X64`/`Arm64` 等）真实映射为 `win-x64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64` 等，**不再硬编码强转不支持的架构**；若当前 `(Component, RuntimeId)` 不在 9 个官方发布资产矩阵内，设 `AssetAvailableForPlatform = false`（仅展示上游版本动态与“当前架构无官方预编译发行包”提示，不匹配错架构二进制）。
2. **Server 形态探测规则（禁止凭无关服务名或同机 unit 文件误判）**：
   - **Docker**：存在 `/.dockerenv`、或 `/proc/1/cgroup` 含容器特征、或环境变量 `RELAYLINK_DEPLOYMENT_MODE=docker` → `docker`（注：Docker 下 `AssetAvailableForPlatform` 保留宿主机重建提示，`docker` 升级不直接运行 `.tar.gz`）；
   - **Linux systemd**：必须同时满足“当前进程确实由 systemd 托管”（`SystemdHelpers.IsSystemdService()` 或非空 `INVOCATION_ID`）且运行目录与 systemd 单元可对应 → `linux-systemd`（记录实际单元名，默认 `relaylink-server`）；否则一律 `standalone`；
   - **Windows Service**：必须由 `WindowsServiceHelpers.IsWindowsService()` 为 `true` **或**通过 CIM/WMI 查询 `Win32_Service` 中 `PathName` 指向当前 `Environment.ProcessPath` 的服务记录（读取实际注册服务名，允许自定义 `-ServiceName`，默认 `RelayLinkServer`）→ `windows-service`；否则 `standalone`。
3. **Agent 形态探测规则**：
   - `DeploymentMode`（仅 Windows 区分）：检查 `Path.Combine(AppContext.BaseDirectory, "coreclr.dll")` 是否存在，存在为 `self-contained`，不存在为 `framework-dependent`；Unix 恒为 `self-contained`；
   - `InstallKind`：
     - **Windows**：先确认是否托管服务（`WindowsServiceHelpers.IsWindowsService()` 或 `Win32_Service.PathName` 匹配当前可执行路径并取得实际 `ServiceName`）。若非托管服务则一律 `standalone`；若确为托管服务且当前目录含 `unins*.exe` 或 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{F34F4AB2-43B3-4E22-9A04-58CC1F15E78B}_is1` 指向当前目录 → `windows-installer`（`.exe`），否则 `windows-archive`（`.zip`）；
     - **Linux**：满足 systemd 托管检测 → `linux-systemd`，否则 `standalone`；
     - **macOS**：进程环境变量 `XPC_SERVICE_NAME` 等于 `com.relaylink.agent`，且程序位于 `/Library/RelayLink/Agent` 并匹配 `/Library/LaunchDaemons/com.relaylink.agent.plist` 的入口 → `macos-launchd`，否则 `standalone`。

| 组件 & `RuntimeId` | `DeploymentMode` | `InstallKind` | 匹配目标资产名称 |
|---|---|---|---|
| Server `linux-x64` | `self-contained` | `linux-systemd` / `standalone` | `RelayLink-Server-linux-x64-{v}.tar.gz` |
| Server `win-x64` | `self-contained` | `windows-service` / `standalone` | `RelayLink-Server-win-x64-{v}.zip` |
| Agent `win-x64` | `self-contained` | `windows-installer` | `RelayLink-Agent-win-x64-self-contained-{v}.exe` |
| Agent `win-x64` | `framework-dependent` | `windows-installer` | `RelayLink-Agent-win-x64-framework-dependent-{v}.exe` |
| Agent `win-x64` | `self-contained` | `windows-archive` / `standalone` | `RelayLink-Agent-win-x64-self-contained-{v}.zip` |
| Agent `win-x64` | `framework-dependent` | `windows-archive` / `standalone` | `RelayLink-Agent-win-x64-framework-dependent-{v}.zip` |
| Agent `linux-x64` | `self-contained` | `linux-systemd` / `standalone` | `RelayLink-Agent-linux-x64-{v}.tar.gz` |
| Agent `osx-x64` | `self-contained` | `macos-launchd` / `standalone` | `RelayLink-Agent-osx-x64-{v}.tar.gz` |
| Agent `osx-arm64` | `self-contained` | `macos-launchd` / `standalone` | `RelayLink-Agent-osx-arm64-{v}.tar.gz` |

## 3. 线协议增量扩展（保持 `NTP1` v5）

### 3.1 握手协商扩展（非破坏性）

继续沿用 `ProtocolConstants.Version = 5`（[ProtocolConstants.cs](../../src/RelayLink.Protocol/ProtocolConstants.cs)），在 [ProtocolMessages.cs](../../src/RelayLink.Protocol/ProtocolMessages.cs) 增补可选字段，并由 [JsonProtocolSerializer.cs](../../src/RelayLink.Protocol/JsonProtocolSerializer.cs#L28-L44) 的 `RemoveNewFields` 对 `v3`/`v4` 显式剔除 `updateCapability`、`platform`、`serverVersion`、`updateServiceState`：

- `RegisterMessage` 新增：
  - `bool UpdateCapability { get; init; }`（`WhenWritingDefault`，仅在 Slice 4 端到端完成后置 `true`）
  - `AgentPlatformDescriptor? Platform { get; init; }`（`WhenWritingNull`，含 `RuntimeId`、`DeploymentMode`、`InstallKind`、`AssetAvailableForPlatform`）
- `RegisterAcceptedMessage` 新增：
  - `bool UpdateCapability { get; init; }`（`WhenWritingDefault`，仅当服务端启用且支持更新分发时为 `true`）
  - `string? ServerVersion { get; init; }`（`WhenWritingNull`，新版 v5 Server **始终填充**）
  - `string? UpdateServiceState { get; init; }`（`WhenWritingNull`，新版 v5 Server 填充 `"enabled"` 或 `"disabled"`，使 Agent 严格区分 `server_update_disabled` 与旧端省略该字段的 `server_unsupported`）

### 3.2 新增帧类型与约束

在 [FrameType.cs](../../src/RelayLink.Protocol/FrameType.cs) 现有枚举空位分配以下帧号：

| 帧名称 | 值 | 通道 | 方向 | 说明 |
|---|---|---|---|---|
| `UpdateStatusPush` | `29` | 控制连接 (7443) | Server → Agent | **仅在 `Ready` 握手完成之后**异步下发推荐更新状态（含 `repository`、`serverVersion`、`agentTargetPolicy`、`agentCheckState`、`recommendedVersion`、`latestGitHubVersion`、`serverUpdatePending`、`assetName`、`fileSize`、`sha256`、`releaseUrl`、`publishedAtUtc`） |
| `UpdateCheckRequest` | `30` | 控制连接 (7443) | Agent → Server | Agent 请求获取或刷新当前已连接服务端的更新状态（带 `RequestId`） |
| `UpdateCheckResponse` | `31` | 控制连接 (7443) | Server → Agent | 对 `UpdateCheckRequest` 的单播应答（带 `RequestId` 与状态载荷） |
| `UpdateDownloadRequest` | `35` | 控制连接 (7443) | Agent → Server | Agent 申请下载目标版本资产（`RequestId`, `TargetVersion`, `AssetName`, `ExpectedSha256?`） |
| `UpdateDownloadPreparing` | `36` | 控制连接 (7443) | Server → Agent | 服务端已受理请求并在后台准备/拉取缓存（`RequestId`），立即返回以保持控制环零阻塞 |
| `UpdateDownloadGranted` | `37` | 控制连接 (7443) | Server → Agent | 缓存就绪并持有原子租约后授予一次性下载凭证（`RequestId`, `DownloadToken`, `Version`, `AssetName`, `FileSize`, `Sha256`, `ExpiresAtUtc`） |
| `UpdateDownloadRejected` | `38` | 控制连接 (7443) | Server → Agent | 服务端拒绝或上游拉取/校验失败（`RequestId`, `ErrorCode`, `Message`, `Retryable`） |
| `BindUpdateDownload` | `39` | 数据端口 (7444) | Agent → Server | 数据连接首帧绑定下载任务（`SessionId`, `RequestId`, `DownloadToken`） |
| `UpdateDownloadAccepted` | `40` | 数据端口 (7444) | Server → Agent | 绑定确认帧（`RequestId`, `FileSize`），此后同一 TCP 流连续输出精确 `FileSize` 字节并正常半关闭 EOF |
| `UpdateDownloadCancel` | `41` | 控制连接 (7443) | Agent → Server | 按当前会话和 `RequestId` 取消准备及尚未认领的数据租约，已认领的数据连接通过关闭套接字取消 |

[FrameConstraints.cs](../../src/RelayLink.Transport/FrameConstraints.cs) 校验：控制帧载荷不超过 `MaxControlPayloadLength`（256 KiB）；`BindUpdateDownload` 与 `UpdateDownloadAccepted` 不超过 `MaxInitialPayloadLength`（8 KiB）。**任何未双方协商 `UpdateCapability == true` 的会话，严禁发送上述帧。**

### 3.3 新旧双向兼容性矩阵

| Server 版本 | Agent 版本 | `UpdateCapability` | 运行表现 |
|---|---|---|---|
| 新版 Server（`enabled=true`） | 新版 Agent | 双方 `true` | 完整支持版本检查、推送、7444 端口下载与版本展示 |
| 新版 Server（`enabled=false`） | 新版 Agent | Server 回 `false`，`UpdateServiceState="disabled"` | Agent 本机标为 `server_update_disabled`，不发更新帧 |
| 新版 Server | 旧版 v3/v4/v5 Agent | Agent 未发送（`false`） | Server 不发 `29–31/35–38` 帧；若上报 `"1.0.0.0"`，管理端标为 `legacyUnversioned` 提示升级；业务零影响 |
| 旧版 Server（v5 无更新能力） | 新版 Agent | Server 回包无 `ServerVersion`/`UpdateCapability` | Agent 识别为 `server_unsupported`，不发更新帧，连接保持正常 |

## 4. 服务端更新引擎设计（`RelayLink.Server`）

### 4.1 `server.json` 新增 `update` 配置段

在 [ServerConfiguration.cs](../../src/RelayLink.Server/Configuration/ServerConfiguration.cs) 增加可选属性 `public UpdateConfiguration? Update { get; init; }`；当 JSON 中省略 `"update"` 时等价于以下**已拍板默认值**：

```json
{
  "update": {
    "enabled": true,
    "repository": "LazyWorkshopCreate/RelayLink",
    "channel": "auto",
    "agentTargetPolicy": "matchServer",
    "checkIntervalMinutes": 360,
    "cacheDirectory": "/var/lib/relaylink/updates",
    "maxCacheSizeMiB": 1024,
    "maxRetainedReleases": 2,
    "maxConcurrentAgentDownloads": 4,
    "maxDownloadBytesPerSecond": 10485760,
    "maxAssetSizeMiB": 256
  }
}
```

[ConfigurationLoader.cs](../../src/RelayLink.Server/Configuration/ConfigurationLoader.cs) 延续 `UnmappedMemberHandling.Disallow` 并做如下校验：

- `repository`：必须匹配 `^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$`（不提供自定义任意 `githubApiBaseUrl`，杜绝 SSRF）。
- `channel`：仅允许 `"auto"`、`"stable"`、`"prerelease"`；`agentTargetPolicy`：仅允许 `"matchServer"`、`"latest"`。
- `checkIntervalMinutes`：`15`–`10080`；`maxCacheSizeMiB`：`128`–`10240`；`maxRetainedReleases`：`1`–`10`；`maxConcurrentAgentDownloads`：`1`–`32`；`maxDownloadBytesPerSecond`：`131072`–`268435456` 或 `0`（不限速）；`maxAssetSizeMiB`：`16`–`1024`。
- `cacheDirectory`：缺省时解析到与 `audit.filePath`（或 `history.filePath`）同父目录下的 `updates/`（否则配置目录下的 `updates/`）。沿用目录安全规则拒绝文件系统根目录、共享临时目录（如 `/tmp`）或符号链接，**但在 `--check-config` 阶段绝不创建目录**。
- **专用权限助手 `UpdateFilePermissions`**：Unix 已有目标目录须由实际运行账号所有，且禁止组和其他用户的全部访问。Windows 创建受保护继承 DACL，授予实际运行账号、`LocalSystemSid` 和 `BuiltinAdministratorsSid` 完全访问。两端校验已有目录和祖先的所有者与权限。提权管理员可用 `--check-config` 只读核对受限服务账号专有、已保护且无额外授权的 Windows 目录。

### 4.2 `GitHubReleaseClient`（GitHub 公开仓库交互）

- **HTTP 客户端与头分离**：`SocketsHttpHandler` 设 `AllowAutoRedirect = false`，手工追踪最多 5 跳重定向；仅允许 `https` 且 Host 属于白名单：`api.github.com`、`github.com`、`objects.githubusercontent.com`、`release-assets.githubusercontent.com`（不包含 `codeload.github.com`）。元数据请求带 `User-Agent: RelayLink-Server/<SemVer>` 与 `Accept: application/vnd.github+json`（15s 超时）；二进制下载及重定向跳转不发送 `Accept: application/vnd.github+json`（20s 连接 / 60s 读写空闲超时）。
- **条件请求与统一限流退避**：缓存响应 `ETag` 并发送 `If-None-Match`；命中 `304` 时复用上一次解析结果以节省流量与解析成本（**不宣称匿名 `304` 零配额消耗**）；周期任务、管理员手动触发与 Agent 触发共享同一限流冷却与退避器，收到 `403`/`429` 或 `X-RateLimit-Remaining: 0` 时按 `Retry-After` / `X-RateLimit-Reset` 设定退避截止时间；稳定发行查询收到 `404` 时轻量探测 `releases?per_page=1`。仓库可访问但无稳定发行时保留 `matchServer` 的 tag 查询，仓库不可访问时标记 `repository_not_found_or_private`。指定 tag 缺失标记 `server_release_missing`。
- **有界分页检查与 `matchServer` 对齐**：
  1. 解析服务端当前无前导 `v` 规范化 `RelayLinkVersion.CurrentSemVer`；
  2. `stable`（或正式版下的 `auto`）查询 `/releases/latest`；`prerelease`（或预发布/`0.0.0-dev` 下的 `auto`）按页查询 `/releases?per_page=30`（最多 5 页有界扫描），过滤 `draft == false` 后按 `RelayLinkSemVer` 选出真实最高版本；
  3. 设 `serverUpdatePending = latestSemVer != null && !IsDevelopmentBuild && latestSemVer > currentServerSemVer`（严格大于，杜绝 Server 领先上游时误报）；
  4. 当 `agentTargetPolicy == "matchServer"`：
     - 若 Server 为 `0.0.0-dev`，**不推荐虚假更新**，标 `agentCheckState = "server_dev_build_unmatched"`、`recommendedVersion = null`；
     - 否则先从已拉列表匹配 `v{currentServerSemVer}`，未命中再查 `/releases/tags/v{currentServerSemVer}`；若 `404` 则标 `agentCheckState = "server_release_missing"`（不影响 Server 自身升级提示）；
- **强制 9 包白名单与 `SHA256SUMS` 严校**：
  - 发布必须存在大小 `<= 1 MiB` 的 `SHA256SUMS`；逐行解析兼容 `<64位hex>  <filename>` 与 `<64位hex> *<filename>`；
  - 仅接受 `.github/scripts/check-release-assets.sh` 约定的 9 项命名白名单；出现格式错误或重复文件名行时整份 `SHA256SUMS` 拒绝，防止歧义覆盖。

### 4.3 `UpdateCacheStore`（按需 Single-Flight 与内容绑定缓存）

- **目录与键设计**：存储路径 `<cacheDirectory>/<normalizedVersion>/<assetName>` 及 `<cacheDirectory>/<normalizedVersion>/SHA256SUMS`；内存索引与 Single-Flight 字典以 **`(string Repository, string Version, string AssetName, string ExpectedSha256)`** 为键！当发布仓通过 `--clobber` 重建同名资产导致哈希变更时，新下载写临时文件后原子覆盖最终路径，而已在传输中的旧版下载流继续持有原本已打开的只读 `FileStream` 与 `ActiveReadLease`（Unix unlink 语义安全；Windows 如遇共享锁无法立即覆写，则在版本目录的 `.<sha256>/` 中保留完整哈希对应的安装包文件。清单提交成功后才发布新的 ready 快照）。
- **Single-Flight 订阅计数**：仅当该 `(Repository, Version, AssetName, ExpectedSha256)` 的所有订阅者全部取消时才取消上游拉取；单个 Agent 或管理员取消只移出自身等待，不影响其余并发请求方。
- **流式校验与磁盘配额**：
  1. 预检 `Content-Length` 与已有缓存 + `.part` 占用，并在读取期间实时累加防止超过 `maxAssetSizeMiB`；
  2. 写入 `<assetName>.<guid>.part` 同步更新 `IncrementalHash.CreateHash(HashAlgorithmName.SHA256)`；
  3. 验证读取字节 `> 0` 且等于期望大小（若 GitHub 元数据给定 `size`）、常量时间比较 `SHA-256` 一致后原子重命名落盘；
  4. 启动时清扫所有遗留 `*.part`；淘汰旧版本时计入在途预留空间，保底保留最近 `maxRetainedReleases` 个版本且永不清理任何 `ActiveReadLease > 0` 的版本文件。

### 4.4 控制面异步派发、`UpdateDownloadRegistry` 原子租约与 `DataAcceptorService`

- **控制读环零阻塞（[TunnelAcceptorService.cs](../../src/RelayLink.Server/Runtime/TunnelAcceptorService.cs)）**：
  - 新增 `SessionRegistry.Snapshot()` 枚举所有在线 `Session`（[SessionRegistry.cs](../../src/RelayLink.Server/Runtime/SessionRegistry.cs)）。
  - 服务端检查完成后的全量推送与 `Ready` 后的初次 `UpdateStatusPush` 均在后台异步执行，发送控制帧时统一传入 `session.LifetimeToken`（严禁传入外部 HTTP `RequestAborted`），单会话失败隔离记录不波及他人。
  - `RunControlReadLoopAsync` 收到 `UpdateCheckRequest` / `UpdateDownloadRequest` 时仅做快速参数检查与单任务占位并立即回送 `UpdateDownloadPreparing`，随即派发绑定 `session.LifetimeToken` 的后台任务处理缓存准备与回送 `UpdateDownloadGranted` / `UpdateDownloadRejected`，确保 `Pong`（45s 超时）与业务 `Open`（20s 超时）永不阻塞。
- **单一原子下载租约（`UpdateDownloadRegistry`）**：
  - 维护 `SemaphoreSlim(maxConcurrentAgentDownloads)`（默认 4）与每个 `Session` 最多 **1 个**活跃下载槽位；
  - 当控制面准备生成 `UpdateDownloadGranted` 时**原子获取**并发信号量与会话槽位，绑定为一个 `DownloadLease`（含 32 字节加密随机 `DownloadToken`、`Version`、`AssetName`、`FileSize`、`Sha256`、`ExpiresAtUtc = +30s`）；超过并发上限直接返回 `UpdateDownloadRejected(CapacityExceeded)`（不占业务 `GlobalConnectionLimit`）；
  - 当 `BindUpdateDownload` 在 7444 端口认领令牌时**直接移交**该 `DownloadLease` 所有权（绝不二次获取信号量！）；
  - 若 30s 过期未绑定、`session.LifetimeToken` 取消或流结束/异常，均幂等执行 `Dispose` 释放该租约。
- **7444 数据端口流式发送（[DataAcceptorService.cs](../../src/RelayLink.Server/Runtime/DataAcceptorService.cs)）**：
  - 校验 `reader.ProtocolVersion == 5`；
  - 认领 `DownloadLease` 并取得缓存只读流及 `ActiveReadLease` 后，在握手 `deadline` 内写回 `FrameType.UpdateDownloadAccepted`；
  - 随即**退出握手 `deadline` 并立即释放 `unauthenticatedLimit`**，使用 `CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lease.SessionLifetimeToken)` 进入有界 64 KiB 缓冲。所有 7444 更新传输共享一个 `TokenBucketRateLimiter`，`maxDownloadBytesPerSecond` 限制服务端聚合更新下行带宽。
  - 对网络流写操作配置 `TcpKeepAlive.Enable(client.Client)` 与单次写无进展超时（`60s`），全部字节发送并 `FlushAsync` 后调用 `client.Client.Shutdown(SocketShutdown.Send)` 通知 EOF。

### 4.5 审计事件与日志（[AuditService.cs](../../src/RelayLink.Server/Runtime/AuditService.cs)）

- 通过 `AddColumnIfMissingAsync` 为 `audit_event` 增量新增可空列 `target_version`、`asset_name`（同步更新 `AuditEvent`、`AuditEventRow` 与前端类型展示）。
- 仅对以下四类低频有意义事件记录审计，且全部以 `try/catch (AuditUnavailableException)` 包裹并在日志告警（绝不让后台更新循环崩掉进程或耗尽业务审计配额）：
  - `update_check_triggered`（仅管理员手动触发时记录，周期无变化检查仅写文件日志）
  - `update_asset_cached`（服务端从 GitHub 拉取并校验落盘）
  - `update_agent_download_granted`
  - `update_agent_download_sent`（如实记录“服务端发送完成字节数”，不越界声称“Agent 已完成校验”）

## 5. 客户端更新协调器设计（`RelayLink.Agent`）

### 5.1 `agent.json` 可选 `update` 配置段

在 [AgentProcessConfiguration.cs](../../src/RelayLink.Agent/AgentProcessConfiguration.cs) 增加可选属性 `public AgentUpdateConfiguration? Update { get; init; }`：

```json
{
  "update": {
    "enabled": true,
    "downloadDirectory": null,
    "trustedRepository": "LazyWorkshopCreate/RelayLink",
    "maxRetainedReleases": 2
  }
}
```

- `enabled`：布尔值，默认 `true`。
- `downloadDirectory`：为空时默认 `<配置目录>/updates`；显式指定须为绝对路径，拒绝临时目录、文件系统根与符号链接；`--check-config` 不创建该目录。Unix 设 `0700`；Windows 采用 `UpdateFilePermissions`（`CurrentIdentity + SYSTEM + BuiltinAdministrators` 继承 DACL，**严禁降低配置/密钥文件自身权限**）。
- `trustedRepository`：明文更新源须匹配本机配置的公开仓，核验链接使用本机值。默认 `LazyWorkshopCreate/RelayLink`。
- `maxRetainedReleases`：`1`–`5`，默认 `2`。保留名额计入当前目标，启动时清扫遗留 `*.part`。
- 显式更新目录须通过祖先权限校验。已有安全目录保持原权限，已有宽松目录拒绝使用。禁用更新时可以省略目录。同目录前台部署的默认目录若落入安装树，后台保留诊断并禁用更新存储。

### 5.2 多服务端汇聚与跨服兼容保护

`AgentUpdateCoordinator` 按 `profileId` 维护各连接项的远端更新状态，并在多服务端场景执行以下确定性聚合规则：

1. 先筛选 `Enabled && Online && ServerSupportsUpdate` 的连接项（同时记录因 `server_unsupported` 或 `server_update_disabled` 不可用的项）；
2. 计算主推荐来源 `selectedSource`：`UseTls == true` 严格高于 `UseTls == false`；同信任级优先支持更新且版本号更高者，同版本按 `ProfileId` 字典序；
3. **跨服务端兼容保护**：所有在线 TLS 连接项都参与落后检测和兼容上限计算，包括使用 `latest` 的连接。其他 TLS 服务端不支持更新、版本无法识别或低于当前候选时，设置 `crossServerCompatibilityWarning` 并列出相关 `profileId`。兼容上限明确时只选可安全对齐的目标。服务端版本无法核实或没有可对齐的目标时阻止推荐下载，提示先处理落后来源。
4. 仅存在 `useTls=false` 明文源有更新时，标注 `insecureSourceOnly = true`，触发下载前强制要求 `confirmInsecureTransport == "CONNECT_WITHOUT_TLS"`。

### 5.3 下载生命周期状态机与校验落盘

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Preparing: "触发下载 (绑定 profileId + version + sha256)"
    Preparing --> Downloading: "收到 UpdateDownloadGranted"
    Preparing --> Idle: "取消下载或 UpdateDownloadRejected (记录 lastError)"
    Downloading --> Verifying: "收满 FileSize 字节并遇 EOF"
    Downloading --> Idle: "取消下载 (删 .part) 或链路中断/超限 (记录 lastError)"
    Verifying --> Ready: "流式 SHA-256 校验通过并原子落盘"
    Verifying --> Idle: "SHA-256 不一致 (删 .part 并记录 lastError)"
    Ready --> Preparing: "存在新目标哈希且用户再次触发下载"
    Ready --> Idle: "外部升级重启后 CurrentSemVer >= TargetVersion"
```

关键实现细节：

- **统一错误记录 + 清理回 `Idle`**：移除原草案中导致横幅滞留的 `Cancelled` / 孤立 `Failed` 终态；失败信息保存在 `download.lastError`（随 Banner 内联提示“重试”按钮，直到下载成功或版本追平清除），取消下载则清理 `.part` 并干净回到 `Idle`。
- **单进程单任务 + 单源哈希绑定**：全局同一时间仅允许 1 个活跃下载；锁定 `(profileId, sessionId, targetVersion, assetName, expectedSha256, useTls)` 后连接 `ServerHost:EffectiveDataPort`，发送 `BindUpdateDownload`（启用 `TcpKeepAlive.Enable`、60s 单次读空闲超时、300s 授权等待上限、`256 MiB` 独立大小上限）。
- **内容寻址校验与旧版本保留**：只有当已落盘文件与当前 `selectedSource`（`version` + `assetName` + `sha256`）全部匹配，且当前正在运行版本 `< targetVersion` 时，`download.state` 才返回 `"ready"`；**一旦升级重启后 `CurrentSemVer >= targetVersion`，即使本地缓存仍保留安装包文件，自身更新的 `download.state` 强制归零为 `"idle"`**。

## 6. 外部更新命令生成规范（面向人 & AI agent）

### 6.1 路径安全转义与防 TOCTOU 原则

- 路径严格来自 `Environment.ProcessPath`、配置路径、`AppContext.BaseDirectory` 与本地校验通过的落盘文件，拒绝含 `\0`、`\r`、`\n` 等控制字符的路径。
- PowerShell 单引号字面量中的 ASCII 与排版单引号字符均逐字符双写。POSIX shell 单引号字面量中的 ASCII 单引号用闭合、转义和重开引号表达。
- **管理员暂存防 TOCTOU**：服务账号对下载落盘路径有写权限。托管服务由管理员提权复制到管理员独占的暂存目录。standalone 前台模式由当前运行账号复制到自己的私有暂存目录。两种流程均先校验暂存副本的 SHA-256，再解压或启动外部安装。
- **明文源命令内嵌警示**：若该资产来自 `useTls=false` 明文控制连接，直接在生成的命令文本顶部注释行内置官方 Release 页 URL（`https://github.com/<repo>/releases/tag/v<ver>`）与人工核对 `SHA256SUMS` 警示，避免调用方只复制 `command` 时遗漏 `notes`。

### 6.2 部署方式与运行步骤

命令模板位于 [UpdateCommands.cs](../../src/RelayLink.Protocol/UpdateCommands.cs)。托管服务先核验实际服务名、账号、程序路径及祖先目录权限。程序路径不安全或安装树与配置、状态数据重叠时，界面显示人工迁移指引。

| 形态 | 暂存与切换 |
|---|---|
| Server 或 Agent 的 Linux systemd | 使用管理员独占的 `/var/tmp/relaylink-upgrade-XXXXXX`。停服前复核包、预解包并检查入口。停服后备份、切换程序目录，以实际服务账号检查配置，再启动服务。Agent 先运行 ConfigMigrator。 |
| macOS launchd | 同样使用 `/var/tmp`，停服后按 `root:wheel` 权限安装，运行配置迁移与检查后重新加载实际 launchd 作业。保留未签名及隔离属性提示。 |
| Windows Service / ZIP | 使用 `ProgramData` 内仅 SYSTEM 和 Administrators 可访问的暂存目录。先检查摘要及预解包，再停止服务，备份并切换程序目录。 |
| Windows Inno Setup | 仅实际默认服务名可使用安装器。交互和静默 `/MODE=update` 版本均先复核暂存副本，成功后清理暂存目录。 |
| standalone | 当前运行账号使用私有暂存目录。手工停进程，完成校验与目录切换后使用原命令启动。Unix 保持原运行账号和文件属主。 |
| Docker | 在宿主机沿用数据根、UID/GID 与原 Compose 参数。指定 `-Upgrade`，缺少现有 `server.json` 时明确退出。自定义部署附加原来的 `-ComposeFiles`、`-ProjectName` 和 `-EnvFile`。 |

Server 的备份清单包含程序、`server.json`、实际客户端目录和已配置的 SQLite 文件（含现有 `-wal`、`-shm`），排除缓存及日志。Agent 的备份清单包含程序、配置与状态。原生命令含恢复原程序、配置及数据库的步骤。保留暂存备份直到完成版本与业务验证。

## 7. HTTP API 与无头调用契约

### 7.1 服务端仪表盘接口（`RelayLink.Server`）

1. **匿名摘要（不含宿主机路径与原始异常栈）**：
   - `GET /api/v1/updates/status`（同时在 `/api/v1/dashboard/snapshot` 顶层附加精简 `update` 对象）：
   - 返回：`enabled`、`currentVersion`、`isDevelopmentBuild`、`runtimeId`、`deploymentMode`、`installKind`、`assetAvailableForPlatform`、`channel`、`agentTargetPolicy`、`latestVersion`、`updateAvailable`、`releaseUrl`、`publishedAtUtc`、`lastCheckedAtUtc`、`checkState`（`idle`/`checking`/`ready`/`rate_limited`/`error`/`disabled`）、`checkErrorCode`（如 `repository_not_found_or_private`、`network_unavailable`、`rate_limited`）、`rateLimitResetAtUtc`、以及**服务端自身更新包**下载状态（`ownDownload`: `state`、`assetName`、`fileSize`、`sha256`、`bytesDownloaded`、`lastError`）。
   - `/api/v1/dashboard/snapshot` 与 `/api/v1/clients` 中每个客户端条目补充：`agentVersion`、`legacyUnversioned`、`agentPlatform`、`agentUpdateSupported`、`agentUpdateAvailable`、`recommendedAgentVersion`。
2. **管理员接口（均需登录会话，写请求另需 `X-RelayLink-CSRF`）**：
   - `GET /api/v1/admin/updates/status`：补充 `cacheDirectory`、自身包 `localFilePath`、`assets[]`（9 项资产各自的按需缓存状态与下载进度，**与服务端自身 `ownDownload` 严格分离**）及 `commands[]`。
   - `POST /api/v1/admin/updates/check`：触发立即检查（共享 60s 冷却与限流；`enabled=false` 返回 `409`）。
   - `POST /api/v1/admin/updates/download`：请求体 `{ "version": "...", "assetName": "...", "scope": "server" | "asset" }`，白名单校验后启动 Single-Flight 拉取返回 `202`（或缓存命中返回 `200`）。
   - `DELETE /api/v1/admin/updates/downloads/{jobId}`：取消当前管理端订阅任务。
   - `GET /api/v1/admin/updates/files/{version}/{assetName}`：**仅流式输出本地已缓存且通过 SHA-256 校验的文件**（`Content-Disposition: attachment`、`X-Content-Type-Options: nosniff`）；未缓存或未启用返回 `404`/`409`，**绝不触发 GitHub 外联下载**。浏览器的复核及响应流共享 4 个并发名额，超限返回 `503`。
3. **与 AI 自动化管理面边界**：首期不修改 `AutomationEndpoints`、`contract/automation-api.openapi.json` 或 `relaylink` CLI；远端自动化只读查询列为后续独立可扩展项。

### 7.2 Agent 本机接口（`RelayLink.Agent`，`127.0.0.1:<dashboardPort>`）

1. **匿名只读状态**：
   - `GET /api/v2/updates/status`（同时在 `/api/v2/status` 顶层附加精简 `update` 摘要对象）：
   - 返回：`enabled`、`currentVersion`、`isDevelopmentBuild`、`platform`（含 `runtimeId`、`deploymentMode`、`installKind`、`serviceName`、`assetAvailableForPlatform`）、`targetAssetName`、`updateAvailable`、`crossServerCompatibilityWarning`、`laggingProfileIds[]`、`selectedSource`（含 `profileId`、`useTls`、`serverVersion`、`agentTargetPolicy`、`agentCheckState`、`recommendedVersion`、`latestGitHubVersion`、`serverUpdatePending`、`requiresServerUpgradeFirst`、`releaseUrl`、`sha256`、`fileSize`）、`sources[]`、`download`（`state`、`jobId`、`profileId`、`version`、`assetName`、`sha256`、`bytesDownloaded`、`totalBytes`、`localFilePath`、`lastError`）、`commands[]`（仅在当前 `download.state == "ready"` 时填充）。
2. **同源写接口与无头/AI agent 调用三步协议（[ADR-0034](../adr/0034-agent-local-write-session.md)）**：
   - 当 `dashboardPort == 0` 时本机页面与 API 均不开启。
   - 本机脚本或 AI agent 调用以下写端点时，必须严格：
     1. 仅使用 `Host: 127.0.0.1:<port>` 与 `Origin: http://127.0.0.1:<port>`；
     2. 先调用 `GET http://127.0.0.1:<port>/api/v2/admin/session`（可附 `Sec-Fetch-Site: same-origin`、`Sec-Fetch-Dest: empty`）获取 `Set-Cookie`（`Path=/api/v2/admin`）与 `csrfToken`；
     3. 携带该 Cookie 与请求头 `X-RelayLink-CSRF: <csrfToken>` 调用：
        - `POST /api/v2/admin/updates/check`
        - `POST /api/v2/admin/updates/download`（若选中源为明文 `useTls=false`，须携带 `confirmInsecureTransport: "CONNECT_WITHOUT_TLS"`）
        - `DELETE /api/v2/admin/updates/download`（取消下载，清理 `.part` 并回退 `idle`）
   - `GET /api/v2/updates/files/{version}/{assetName}`：**仅流式输出当前已校验落盘的本地文件**；未命中返回 `404`。复核及响应流共享 2 个并发名额，超限返回 `503`。

## 8. 仪表盘顶部不可关闭 Banner 与前端设计

### 8.1 布局、样式与不可关闭硬规范

在 [AdminWeb main.tsx](../../src/RelayLink.AdminWeb/src/main.tsx) 与 [AgentWeb main.tsx](../../src/RelayLink.AgentWeb/src/main.tsx) 中：

- 渲染位置：紧接 `<header className="topbar">` 之后、`<main className="main">` 之前全宽渲染；
- **不可关闭约束**：无任何关闭/跳过/忽略按钮，无 `localStorage`/`sessionStorage`/Cookie 屏蔽标记；
- **显示判定 `shouldShowUpdateBanner(update)`**：仅当 `update.enabled === true` 且满足以下之一时渲染：
  - `update.updateAvailable === true`；
  - `update.ownDownload`（Server）/ `update.download`（Agent）的 `state !== 'idle'`（即 `preparing`/`downloading`/`verifying`/`ready`）或存在 `lastError`（且 `updateAvailable === true` 期间）。
  - 后台周期检查失败/限流、`server_dev_build_unmatched`、`server_unsupported`、`server_update_disabled`、`requiresServerUpgradeFirst` 与 9 资产预缓存状态**均在顶栏状态入口与详情弹窗展示**，绝不误触发顶部不可关闭 Banner；当完成外部升级重启使 `currentVersion >= targetVersion` 时，自身 `download.state` 强制为 `'idle'`，Banner 自然消退。

### 8.2 交互状态细节

- **AdminWeb**：
  - 顶栏“版本状态”按钮展示当前版本、检查状态、手动检查入口及“9 项发行资产与升级工具”弹窗（在弹窗打开或存在活跃下载时启用独立 1s 轮询，不受 `editingRef` 暂停影响）；
  - 浏览器保存已缓存安装包统一采用同源 `<a href="..." download>`（不用 `fetch().blob()`）；
  - 当管理员会话失效（401）或退出登录时，立即清空管理员更新路径、9 资产列表与命令数据；
  - 客户端卡片展示 `v{agentVersion}`（或 `旧版 (< v0.1.0-rc.17)`）、平台标识及 `可更新至 v{recommendedAgentVersion}` 标签。
- **AgentWeb**：
  - 顶栏展示本机版本、平台形态及各连接源状态（含 `requiresServerUpgradeFirst`、`server_unsupported`、跨服兼容警告）；
  - 顶部 Banner 内支持一键下载（明文源弹窗输入 `CONNECT_WITHOUT_TLS`）、进度条与取消下载、就绪后一键复制管理员暂存校验更新命令、展开命令详情弹窗与 `<a href download>` 另存为安装包。

## 9. 分阶段切片实施路线

详见 [切片实现计划 DEV-006](../development/update-notification-implementation-plan.md)：

1. **切片 1**：SemVer 2.0.0 版本解析、全构建链（含 Docker Compose 与 `release.yml`）版本注入、`CliApp`/`ControlSessionWorker`/`AutomationEndpoints` 接入、平台/服务名精准探测；
2. **切片 2**：线协议 v5 增量扩展（保持 `UpdateCapability` 默认关闭至切片 3/4 就绪）、`JsonProtocolSerializer` 过滤与交叉兼容单测；
3. **切片 3**：服务端 `update` 配置与 `config/examples/server*.json` + `deploy/docker/server.docker.example.json` 同步、`GitHubReleaseClient`（默认 `LazyWorkshopCreate/RelayLink`）、`UpdateCacheStore`（哈希绑定 + 专用 ACL）、控制异步派发与 7444 原子租约限速发送、SQLite 审计增量列、服务端 HTTP API 及现有测试 Fixture 隔离；
4. **切片 4**：Agent `update` 配置与 `config/examples/agent.example.json` 同步、`AgentUpdateCoordinator`（多服跨服保护、7444 校验落盘、60s 读超时）、8 类防 TOCTOU 外部命令模板、Agent 本机 API 与开启 `UpdateCapability` 门控；
5. **切片 5**：`AdminWeb` 与 `AgentWeb` 顶部不可关闭 Banner、独立 1s 轮询、客户端卡片版本展示、`<a download>` 与前端组件测试；
6. **切片 6**：全量单元/集成/跨平台契约验收与运维文档同步（`A123–A134`）。
