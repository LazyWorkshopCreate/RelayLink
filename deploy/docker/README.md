# Docker Compose 部署

该方案面向 **Linux Docker Engine**。RelayLink Server 会按通道配置动态监听业务端口，因此默认使用 `host` 网络模式；Docker Desktop 与非 Linux 容器环境不作为支持目标。

## 一键启动

前置依赖：Docker Engine、Docker Compose v2 和 PowerShell 7（`pwsh`）。

```powershell
pwsh ./scripts/start-server-compose.ps1 -AgentServerHost tunnel.example.com
```

首次运行会自动完成以下步骤：

1. 创建 `.local/docker-server/config/clients` 与 `.local/docker-server/data`（及日志子目录）。
2. 交互式读取管理密码，仅保存 PBKDF2-SHA256 哈希。
3. 生成 `.local/docker-server/config/server.json`。
4. 构建镜像并在临时容器中执行 `--check-config` 配置预检。
5. 预检通过后以后台方式启动服务。

再次执行会保留原有配置与数据。默认监听地址与端口：

- **管理页面**：`http://127.0.0.1:18080/`
- **Agent 控制端口**：`7443/tcp`
- **Agent 数据端口**：`7444/tcp`

> **Loopback 管理面边界**：入门配置将 `dashboard.listenAddress` 绑定在 `127.0.0.1`。Compose 使用 `host` 网络，即绑定 Docker 宿主机本机回环；请直接通过宿主机浏览器访问，或由同机 Agent 通过[端到端加密互访通道](../../docs/operations/installation-and-usage.md#8-通过互访访问-server-管理页)访问。管理端口为明文 HTTP，切勿映射到其他网卡；若将 `dashboard.listenAddress` 改为非 loopback 地址，Server 启动时会在错误日志和标准错误输出 `SECURITY` 告警。

### 启用 TLS

生成的入门配置默认未启用隧道 TLS，仅适合在受控环境中验证普通代理。在生产使用或启用 Agent 互访前，必须先将证书放入 `.local/docker-server/config/tls`，再修改 `server.json`：

```json
{
  "tunnel": {
    "tlsEnabled": true,
    "certificatePemPath": "/etc/relaylink/tls/fullchain.pem",
    "privateKeyPemPath": "/etc/relaylink/tls/privkey.pem",
    "trustedCaPemPath": "/etc/relaylink/tls/root-ca.pem"
  }
}
```

以上仅展示需要调整的字段，并非完整配置。私钥、真实配置与 `.local` 目录数据严禁提交到仓库。

## 常用命令

```powershell
# 查看容器状态与日志
docker compose -f deploy/docker/compose.yaml ps
docker compose -f deploy/docker/compose.yaml logs -f --tail 200

# 应用配置或镜像变更
pwsh ./scripts/start-server-compose.ps1

# 停止服务（保留配置与数据库）
pwsh ./scripts/stop-server-compose.ps1
```

若直接使用 `docker compose` 而不经脚本初始化，请先参考 [server.docker.example.json](server.docker.example.json) 准备 `.local/docker-server/config/server.json` 与空的 `clients` 目录，再运行：

```bash
docker compose -f deploy/docker/compose.yaml up -d --build
```

## 网络与数据

| 项目 | 默认值 | 说明 |
|---|---|---|
| 管理页面 | `127.0.0.1:18080/tcp` | 仅绑定宿主机 loopback；明文 HTTP，远程应通过同机 Agent 授权互访访问 |
| Agent 控制 | `7443/tcp` | 仅对 Agent 来源放行 |
| Agent 数据 | `7444/tcp` | 仅对 Agent 来源放行 |
| 普通通道 | 动态端口 | 由管理页中的通道配置决定，按需配置宿主机防火墙 |
| UDP 业务通道 | 配置的 `<端口>/udp` | 配合安全组限制来源；`host` 网络无需映射，使用自定义 bridge 网络须显式发布 `/udp` |
| 优先直连 STUN（可选） | 配置的 `peerDirect.stunListenPort/udp` | 若启用 Server 托管 RFC 8489 STUN 协助 `preferDirect` 打洞，需在宿主机防火墙（或 bridge 覆盖文件）放行对应 UDP 端口；Server 不直接终结 QUIC 数据流（`libmsquic` 仅 Linux Agent 侧需要） |
| 运行身份与加固 | `UID/GID 10001` | 容器默认以非 root `relaylink`（`10001:10001`）、`cap_drop: ALL`、`no-new-privileges:true` 与 `read_only: true`（`/tmp` 挂载 16 MiB tmpfs）运行；`scripts/start-server-compose.ps1` 在 Linux/macOS 自动透传当前 `RELAYLINK_UID`/`RELAYLINK_GID` 匹配宿主机挂载权限，并按 `0700`/`0600` 创建目录与 `server.json`；容器内置 `/health/ready` `HEALTHCHECK` |
| Bridge 模式覆盖 | `deploy/docker/compose.bridge.yaml` | 若仅使用静态映射端口而无需动态监听，可叠加 `docker compose -f deploy/docker/compose.yaml -f deploy/docker/compose.bridge.yaml up -d` 取消 `host` 网络隔离（默认仅映射 `127.0.0.1:18080`、`7443/tcp` 与 `7444/tcp`） |
| 配置与客户端 | `.local/docker-server/config` | 挂载到容器 `/etc/relaylink`；目录应为 `0700`，`server.json` 与客户端 JSON 为 `0600`（服务端写出时收紧为仅所有者读写） |
| SQLite 数据 | `.local/docker-server/data` | 挂载到容器 `/var/lib/relaylink`，备份时必须一并包含 `-wal` / `-shm` 文件 |
| 服务端运行日志 | `.local/docker-server/data/logs` | 容器内 `/var/lib/relaylink/logs`；普通日志 `server-*.jsonl` 保留 14 天，错误日志 `server-error-*.jsonl` 永久保留 |

**日志轮转与生命周期**：服务端通过 Serilog 将 JSONL 写入数据卷 `logs/`（`server-*.jsonl` 与 `server-error-*.jsonl` 均按天或 10 MiB 轮转，Error/Critical 不自动删除）。Compose 对标准输出/错误保留单文件 10 MiB、最多 5 个文件的轮换，用于启动、预检及日志库写入失败诊断。停止容器不会删除配置、数据库与日志；未备份前切勿手工删除 `.local/docker-server`。

## 升级与排障

常规源码更新与重启：

```powershell
git pull
pwsh ./scripts/start-server-compose.ps1
docker compose -f deploy/docker/compose.yaml logs --tail 200 relaylink-server
```

服务重建或重启会断开现有 Agent 与代理连接。若容器立即退出，优先排查容器日志以及 `.local/docker-server/config/server.json` 中的路径、端口冲突和 TLS 证书路径。在 `host` 网络下，端口占用直接发生在 Docker 宿主机上，可使用宿主机网络工具检查监听状态。

### 借助版本提示升级

1. 在服务端管理页「版本状态」查看目标上游版本及生成的宿主机命令。
2. 在宿主机备份配置与完整 SQLite 数据目录，并记录原部署使用的 `RELAYLINK_DOCKER_ROOT`、`RELAYLINK_UID`、`RELAYLINK_GID`、Compose 覆盖文件及其他自定义参数。
3. 切换到目标发行 tag，通过 `RELAYLINK_VERSION` 将对应 SemVer 注入镜像构建（该环境变量缺省时，启动脚本自动读取 `HEAD` 的精确 `v*` tag，其他源码构建使用 `0.0.0-dev`）。
4. 启动脚本默认沿用已设置的 `RELAYLINK_DOCKER_ROOT`。执行升级时追加 `-Upgrade` 并复用原有参数（如 `-ComposeFiles`、`-ProjectName`、`-EnvFile`）；若指定目录下缺少现有 `server.json`，脚本会直接退出以避免误初始化：

   ```powershell
   pwsh ./scripts/start-server-compose.ps1 -Upgrade
   ```

5. 容器管理页预缓存的发行资产默认存放在挂载卷 `/var/lib/relaylink/updates/` 供 Agent 拉取。Server 镜像重建与配置预检完成后，验证 `/health/ready` 返回正常，再确认在线 Agent 恢复连接。
