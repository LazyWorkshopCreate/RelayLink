# RelayLink · AI Agent 引导安装指引

> **致执行安装的 AI Agent：** 请严格按以下步骤引导并协助用户完成安装。禁止臆测服务端地址、禁止虚构密钥或私钥；在修改宿主机防火墙规则、创建系统服务账号或覆盖既有 RelayLink 配置前，必须先向用户确认。

---

## 0. 安全与校验前提（必读）

1. **先确认部署角色与环境**：在执行任何提权或写入操作前，请先向用户确认以下信息：
   - 本次要部署 **RelayLink Server** 还是 **RelayLink Agent**（或两者都要）？
   - 目标操作系统与 CPU 架构（`Linux x64`、`Windows x64`、`macOS arm64`、`macOS x64`）？
   - 若部署 **Server**：Agent 将通过哪个可达域名或 IP（`AgentServerHost`）连接服务端？
   - 若部署 **Agent**：用户是否已从服务端管理页面下载对应的单服务端 JSON 配置文件？
2. **校验发行包完整性**：所有二进制压缩包与安装包均应从 `https://github.com/LazyWorkshopCreate/RelayLink/releases` 下载，并在解压或安装前核对同版本 `SHA256SUMS`。
3. **未签名产物提示**：Windows `.exe` 安装包/压缩包与 macOS `.tar.gz` 压缩包当前**未做代码签名与 Apple 公证**，请明确告知用户并严格以 `SHA256SUMS` 为唯一完整性依据。
4. **保护凭据**：禁止在输出、日志或仓库临时文件中回显管理员口令哈希、客户端注册密钥或 TLS 私钥。

---

## 1. 部署 RelayLink Server

### 方式 A：Linux Docker Compose（最快起点）

需要宿主机已安装 **Linux Docker Engine**、**Docker Compose v2** 与 **PowerShell 7（`pwsh`）**（因动态端口监听使用 host 网络，不支持 Docker Desktop 或非 Linux 容器环境）。

1. 克隆仓库并进入根目录：
   ```bash
   git clone https://github.com/LazyWorkshopCreate/RelayLink.git
   cd RelayLink
   ```
2. 执行一键启动脚本（将 `tunnel.example.com` 替换为 Agent 实际可达的域名或 IP）：
   ```powershell
   pwsh ./scripts/start-server-compose.ps1 -AgentServerHost tunnel.example.com
   ```
   脚本会交互式读取管理密码（仅保存 PBKDF2-SHA256 哈希）、以 `0600` 权限生成 `.local/docker-server/config/server.json`、构建镜像、运行 `--check-config` 预检并启动 `relaylink-server`。
3. 检查容器状态与默认端点：
   ```bash
   docker compose -f deploy/docker/compose.yaml ps
   ```
   - **管理页面**：`http://127.0.0.1:18080/`（默认仅监听本机回环；远程管理请走授权互访或 SSH 隧道，勿直接公网暴露明文 HTTP 管理口）
   - **控制端口**：`7443/tcp`（仅对 Agent 来源放行）
   - **数据端口**：`7444/tcp`（仅对 Agent 来源放行）
4. **生产 TLS 提醒**：入门脚本生成的配置默认关闭隧道 TLS；投产或开启 Agent 互访前，务必将证书放入 `.local/docker-server/config/tls/` 并在 `.local/docker-server/config/server.json` 启用 `"tlsEnabled": true`（详见 `deploy/docker/README.md`）。

### 方式 B：Linux 原生部署（`systemd`）

1. 从 GitHub Releases 下载 `RelayLink-Server-linux-x64-<ver>.tar.gz` 与 `SHA256SUMS` 并校验：
   ```bash
   sha256sum -c SHA256SUMS --ignore-missing
   ```
2. 创建专用服务账号 `relaylink` 与受保护目录（`0700`），将程序解压到 `/opt/relaylink/server`，参考 `config/examples/server.example.json` 与 `deploy/linux/README.md` 准备 `/etc/relaylink/server.json`（`0600`）：
   ```bash
   sudo install -d -o relaylink -g relaylink -m 0700 /etc/relaylink /etc/relaylink/clients /var/lib/relaylink /var/lib/relaylink/logs
   sudo install -o relaylink -g relaylink -m 0600 ./server.json /etc/relaylink/server.json
   ```
3. 执行配置预检并启用 `systemd` 服务：
   ```bash
   sudo -u relaylink /opt/relaylink/server/RelayLink.Server --config /etc/relaylink/server.json --check-config
   sudo install -m 0644 deploy/linux/relaylink-server.service /etc/systemd/system/relaylink-server.service
   sudo systemctl daemon-reload
   sudo systemctl enable --now relaylink-server
   ```

### 方式 C：Windows 原生部署（Windows Service）

1. 下载 `RelayLink-Server-win-x64-<ver>.zip` 与 `SHA256SUMS`，用 `Get-FileHash -Algorithm SHA256` 校验后解压到 `C:\Program Files\RelayLink\Server`。
2. 参考 `config/examples/server.windows.example.json` 在 `C:\ProgramData\RelayLink\server.json` 准备配置，确保 `clients` 与 TLS 私钥仅授权服务账号（`NT AUTHORITY\LocalService`）、`SYSTEM` 与 `Administrators`。
3. 在管理员 PowerShell 中执行 `deploy/windows/install-server-service.ps1`：
   ```powershell
   .\install-server-service.ps1 -ExecutablePath 'C:\Program Files\RelayLink\Server\RelayLink.Server.exe' -ConfigurationPath 'C:\ProgramData\RelayLink\server.json'
   ```

---

## 2. 部署 RelayLink Agent

> **前置条件：** 先登录服务端管理页面（`http://127.0.0.1:18080/`），为本机创建独立客户端并下载专属单服务端 JSON 配置（内含客户端密钥与内嵌 CA 信任材料）。

### 方式 A：Linux Agent（`systemd`）

1. 下载 `RelayLink-Agent-linux-x64-<ver>.tar.gz` 与 `SHA256SUMS` 并校验 SHA-256。
2. 创建无登录服务账号 `relaylink-agent` 并部署程序与配置：
   ```bash
   sudo useradd --system --home-dir /var/lib/relaylink-agent --shell /usr/sbin/nologin relaylink-agent
   sudo install -d -o root -g root -m 0755 /opt/relaylink/agent
   sudo tar -xzf RelayLink-Agent-linux-x64-<ver>.tar.gz -C /opt/relaylink/agent
   sudo chown -R root:root /opt/relaylink/agent
   sudo chmod 0755 /opt/relaylink/agent/RelayLink.Agent /opt/relaylink/agent/RelayLink.Agent.ConfigMigrator
   sudo install -d -o relaylink-agent -g relaylink-agent -m 0700 /var/lib/relaylink-agent
   sudo install -o relaylink-agent -g relaylink-agent -m 0600 ./relaylink-agent-<clientId>.json /var/lib/relaylink-agent/agent.json
   ```
3. 执行配置转换器与预检，并注册 `systemd`：
   ```bash
   sudo -u relaylink-agent /opt/relaylink/agent/RelayLink.Agent.ConfigMigrator --config /var/lib/relaylink-agent/agent.json
   sudo -u relaylink-agent /opt/relaylink/agent/RelayLink.Agent --config /var/lib/relaylink-agent/agent.json --check-config
   sudo install -m 0644 deploy/linux/relaylink-agent.service /etc/systemd/system/relaylink-agent.service
   sudo systemctl daemon-reload
   sudo systemctl enable --now relaylink-agent
   ```

### 方式 B：Windows Agent（安装包或压缩包）

- 最低系统要求：**Windows Server 2012 R2 x64**，需安装 **Microsoft Visual C++ 2015–2022 Redistributable x64**（`framework-dependent` 版本还需预装 `.NET 10 ASP.NET Core Runtime x64`，`self-contained` 版本已内置运行时）。
- 下载 `RelayLink-Agent-win-x64-self-contained-<ver>.exe` 与 `SHA256SUMS`，校验 SHA-256 后以管理员身份运行安装（或静默传入 `/CONFIG`）：
  ```powershell
  .\RelayLink-Agent-win-x64-self-contained-<ver>.exe /VERYSILENT /SUPPRESSMSGBOXES '/CONFIG=C:\path\agent.json'
  ```
  （升级已有安装可使用 `/MODE=update` 或 `/MODE=reconfigure /CONFIG=C:\path\new-agent.json`；Server 2012/2012 R2 压缩包部署可使用 `deploy/windows/register-agent-service-legacy.ps1`。）

### 方式 C：macOS Agent（`launchd`）

1. 执行 `uname -m` 判断架构（`arm64` 对应 `osx-arm64`，`x86_64` 对应 `osx-x64`），下载 `RelayLink-Agent-osx-<arch>-<ver>.tar.gz` 与 `SHA256SUMS`，使用 `shasum -a 256 -c SHA256SUMS --ignore-missing` 校验。
2. 将程序解压到 `/Library/RelayLink/Agent`（`root:wheel`、`0755`），将下载的配置放入 `/Library/Application Support/RelayLink/Agent/agent.json`（`_relaylink-agent:_relaylink-agent`，目录 `0700`、文件 `0600`），并创建 `/Library/Logs/RelayLink`（`0750`）。
3. 校验配置并加载 `launchd` 服务（模板见 `deploy/macos/relaylink-agent.plist`）：
   ```sh
   sudo -u _relaylink-agent /Library/RelayLink/Agent/RelayLink.Agent.ConfigMigrator --config '/Library/Application Support/RelayLink/Agent/agent.json'
   sudo -u _relaylink-agent /Library/RelayLink/Agent/RelayLink.Agent --config '/Library/Application Support/RelayLink/Agent/agent.json' --check-config
   sudo plutil -lint /Library/LaunchDaemons/com.relaylink.agent.plist
   sudo launchctl bootstrap system /Library/LaunchDaemons/com.relaylink.agent.plist
   sudo launchctl enable system/com.relaylink.agent
   sudo launchctl kickstart -k system/com.relaylink.agent
   ```

---

## 3. 安装后核验与建立第一条通道

1. 在服务端管理页面（`http://127.0.0.1:18080/`）确认该客户端状态变为 **Online**。
2. 访问 Agent 本机状态页（`http://127.0.0.1:18081/`）确认运行正常；如需同时接入多台服务端，可直接在此页面导入另一份单服务端 JSON。
3. 待客户端在线后创建通道（支持 **TCP**、**单播 UDP** 或 **HTTP/HTTPS v5**），填写 Agent 所在内网可达的目标主机与端口；或在访问方 Agent 添加**授权互访映射**。
4. **投产前检查**：
   - 启用控制端口 TLS（`7443/tcp`）。
   - 防火墙限制 `7443/tcp` 与 `7444/tcp` 仅允许 Agent 来源 IP 访问。
   - 普通代理 TCP/UDP 数据隧道透传原始字节，敏感业务需启用业务自身 TLS 或使用默认加密的授权互访。
   - 定期备份 `server.json`、`clients/` 与 SQLite 数据库（含 `-wal` / `-shm` 文件）。
