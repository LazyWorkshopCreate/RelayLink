# Linux 部署

## Server

### 1. 发布与目录权限

在构建机运行 `scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Component Server`，将发布产物放入 `/opt/relaylink/server`。将服务端配置、客户端目录与 TLS 私钥放入 `/etc/relaylink`，使用专用的 `relaylink` 系统账号并严格隔离权限：

- `/etc/relaylink`、`/etc/relaylink/clients` 与 `/var/lib/relaylink` 为 `0700`（仅 `relaylink` 所有者可访问）。
- `server.json`、客户端 JSON 与 TLS 私钥为 `0600`。
- 服务端写出客户端 JSON、服务端配置和 SQLite 文件时会自动收紧为仅所有者可读写；若启动时发现上述路径对组或其他用户可读，会在错误日志和标准错误输出 `SECURITY` 告警。
- 进程新建的数据库目录为 `0700`；对于已存在的 `/tmp`、系统临时目录或其他用户可写目录，进程不会修改权限而是直接拒绝在其中打开数据库。
- 数据库路径会先解析符号链接：若文件本身是符号链接，或解析后落在文件系统根目录，启动时拒绝打开；若无法收紧新建数据库文件权限，启动直接失败。`relaylink-server.service` 单元已设置 `UMask=0077`。

创建目录并安装配置：

```bash
sudo install -d -o relaylink -g relaylink -m 0700 /etc/relaylink /etc/relaylink/clients /var/lib/relaylink /var/lib/relaylink/logs
sudo install -o relaylink -g relaylink -m 0600 ./server.json /etc/relaylink/server.json
```

### 2. 日志与 systemd 服务

`relaylink-server.service` 指定 `/var/lib/relaylink/logs` 为运行日志目录：

- 普通日志 `server-*.jsonl` 保留 14 天，错误日志 `server-error-*.jsonl` 永久保留，两类均按天或 10 MiB 轮转。
- `journalctl -u relaylink-server` 保留启动输出与标准错误诊断。
- 配置预检（`--check-config`）不会创建日志文件；从旧版升级时须同步更新 systemd 单元的 `ExecStart` 与 `UMask` 并执行 `systemctl daemon-reload`。

部署并启动服务：

```bash
sudo -u relaylink /opt/relaylink/server/RelayLink.Server --config /etc/relaylink/server.json --check-config
sudo install -m 0644 deploy/linux/relaylink-server.service /etc/systemd/system/relaylink-server.service
sudo systemctl daemon-reload
sudo systemctl enable --now relaylink-server
```

### 3. 网络与协议兼容性

- 服务重启会断开所有控制会话与现存代理连接。
- Agent 必须能够访问控制端口 `tunnel.port` 与独立数据端口 `tunnel.dataPort`（缺省为控制端口加一）；若在 `peerDirect` 中启用了服务端托管 STUN（`stunListenPort`），还需放行对应的 UDP 端口。
- 业务代理端口和仪表盘端口只应在内网可达。普通数据端口当前为明文传输，开放范围应限于 Agent 来源，并依靠受信隔离链路或网络层加密保护；安全组只负责 ACL，不提供保密性。
- 当前 Server 同时接受 v3、v4 和 v5 Agent：可先升级 Server 并继续保留 v3 Agent 的普通 TCP 能力；单播 UDP 需要 v4，HTTP/HTTPS 反向代理及 `preferDirect` 能力需要 v5。参见 [UDP 转发](../../docs/operations/udp-forwarding.md) 与 [HTTP 反向代理](../../docs/operations/http-reverse-proxy.md)。

## Agent

Linux Agent 与 Windows/macOS Agent 共用同一套配置 schema、控制协议、互访通道及本机只读状态页。

### 1. 构建与安装

在构建机准备 `linux-x64` 自包含发布包（或直接从发行页下载）：

```bash
pwsh ./scripts/publish.ps1 -RuntimeIdentifier linux-x64 -Component Agent
```

使用独立的无登录系统账号 `relaylink-agent`。Agent 会在配置文件所在目录的 `state/<profileId>/` 下保存各服务端的身份、端口状态和诊断日志，因此配置目录必须仅允许服务账号读写；程序目录由 `root` 管理且禁止服务账号写入。旧版单服务端配置须先通过 `RelayLink.Agent.ConfigMigrator` 迁移。

```bash
sudo useradd --system --home-dir /var/lib/relaylink-agent --shell /usr/sbin/nologin relaylink-agent
sudo install -d -o root -g root -m 0755 /opt/relaylink/agent
sudo tar -xzf RelayLink-Agent-linux-x64-<version>.tar.gz -C /opt/relaylink/agent
sudo chown -R root:root /opt/relaylink/agent
sudo chmod 0755 /opt/relaylink/agent/RelayLink.Agent
sudo chmod 0755 /opt/relaylink/agent/RelayLink.Agent.ConfigMigrator
sudo install -d -o relaylink-agent -g relaylink-agent -m 0700 /var/lib/relaylink-agent
sudo install -o relaylink-agent -g relaylink-agent -m 0600 ./relaylink-agent-<clientId>.json /var/lib/relaylink-agent/agent.json
sudo -u relaylink-agent /opt/relaylink/agent/RelayLink.Agent.ConfigMigrator --config /var/lib/relaylink-agent/agent.json
sudo -u relaylink-agent /opt/relaylink/agent/RelayLink.Agent --config /var/lib/relaylink-agent/agent.json --check-config
sudo install -m 0644 deploy/linux/relaylink-agent.service /etc/systemd/system/relaylink-agent.service
sudo systemctl daemon-reload
sudo systemctl enable --now relaylink-agent
```

### 2. 运行检查、日志与状态页

- 通过 `systemctl status relaylink-agent` 检查服务状态；`journalctl -u relaylink-agent` 可查看启动脚本、`RelayLink.Agent.ConfigMigrator` 与标准错误输出。
- 运行日志位于 `/var/lib/relaylink-agent/logs/`：`agent-*.jsonl` 保留 14 天，`error-*.jsonl` 永久保留，均按天或 10 MiB 轮转（详见[安装指南](../../docs/operations/installation-and-usage.md#9-日志与故障定位)）。
- 本机只读状态页默认监听 `http://127.0.0.1:18081/`（可在配置中修改 `dashboardPort`，设为 `0` 时关闭）。
- `relaylink-agent.service` 通过 `ExecStartPre` 在每次启动前运行 `RelayLink.Agent.ConfigMigrator`（新格式只作校验；转换失败时阻止 Agent 启动）。升级时仅替换 `/opt/relaylink/agent` 中的程序文件并重启服务，切勿覆盖 `/var/lib/relaylink-agent` 中的配置与身份状态。状态目录不放在 `/var/lib/relaylink/` 下，避免被 Server 服务账号目录的权限设置阻断遍历。

### 3. 优先直连（`preferDirect`）与 `libmsquic` 依赖

对于授权互访的加密 raw TCP 与单播 UDP 通道，若管理员启用了 `preferDirect`，Linux Agent 需要本机安装 **MsQuic 原生运行库（`libmsquic`）** 才能发起或接收加密 QUIC 直连（例如从 Microsoft 软件源或发行版仓库安装 `libmsquic` 2.x）。

如果宿主机未安装 `libmsquic`：

- Agent **不会启动失败**，而是自动将本机 `peerDirectQuicReady` 能力标记为 `false` 并在注册时上报给 Server。
- 加密通道会自动无缝降级为同模式加密中继；若目标通道显式关闭了业务加密且两端均支持纯文本直连，仍可尝试明文 ICE-TCP 直连或明文中继。详见 [P2P 直连与中继回退设计](../../docs/design/peer-direct-and-relay.md)。

## 通过互访通道访问服务端管理页

无需增加管理页面专用协议。可以在 RelayLink Server 所在的同一台 Linux 主机上运行一个标准 Linux Agent，通过普通授权互访通道暴露管理页面：

1. 将 Server 的 `dashboard.listenAddress` 保持为 `127.0.0.1`、端口设为 `18080`（与示例和 Docker 入门配置一致）。管理端口为明文 HTTP，不直接开启 TLS；若绑定到非 loopback 地址，启动时会在错误日志和标准错误输出 `SECURITY` 告警。
2. 在管理页为同机 Linux Agent 创建一个启用的授权互访通道，目标指向 `127.0.0.1:18080`（例如通道 ID 使用 `server-dashboard`），并开启“仅允许授权客户端互访”。
3. 为获准运维的另一台客户端创建指向该 Linux Agent 与 `server-dashboard` 通道的端到端访问入口。
4. 在访问方 Agent 本机状态页读取实际分配的入口地址，并在访问方同机浏览器打开 `http://127.0.0.1:<入口端口>/`。

**安全边界**：浏览器到访问方 Agent 仅走本机 loopback；两个 Agent 之间保持互访内层 TLS、目标证书指纹固定与访问密钥证明；同机 Linux Agent 到服务端管理页仅走服务端本机 loopback。切勿将访问方入口改绑到 LAN 或公网地址。若同机 Agent 使用服务端 TLS 域名连接控制入口，应通过本机解析使该域名指向可达地址且保持与证书 SAN 匹配，不要为绕过名称校验而将 `serverHost` 改成证书未包含的 `127.0.0.1`。

## 使用已校验的更新包

1. 从管理页或 Agent 状态页顶栏「版本状态」查看目标更新与宿主机操作命令。
2. 准备就绪后，使用管理员终端将校验文件复制到 `root` 独占的暂存目录（命令默认使用 `/var/tmp` 管理员暂存区），执行 `sha256sum -c` 核验副本完整性并在停服前完成预解包与入口检查。
3. 停服前与停服后妥善备份：
   - **Server**：按清单在停服后备份 `server.json`、`clients/`、实际 SQLite 数据库及现存 `-wal` / `-shm` 文件（排除缓存与日志目录）。
   - **Agent**：配置、端到端身份与端口状态均保留在 `/var/lib/relaylink-agent`，无需改动。
4. 更新包缓存目录归服务账号所有且权限为 `0700`（服务端默认位于审计数据库同级目录，Agent 位于配置目录同级）。
5. 按实际 `systemd` unit 停止服务并保留旧程序树以便回退；替换 `/opt/relaylink/server` 或 `/opt/relaylink/agent` 中的程序后，Agent 须先执行 `RelayLink.Agent.ConfigMigrator`，再执行对应二进制的 `--check-config`。
6. 启动服务并核对新进程版本号与隧道连通状态。若为前台运行而非托管 `systemd` 服务，请按版本详情中的手工停进程流程操作。
