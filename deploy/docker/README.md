# Docker Compose 部署

该方案用于 Linux Docker Engine。RelayLink Server 会根据通道配置动态监听业务端口，因此容器使用 host 网络；Docker Desktop 与非 Linux 容器环境不作为该方案的支持目标。

## 一键启动

需要 Docker Engine、Docker Compose v2 和 PowerShell 7：

```powershell
pwsh ./scripts/start-server-compose.ps1 -AgentServerHost tunnel.example.com
```

首次运行会：

1. 创建 `.local/docker-server/config/clients` 和 `.local/docker-server/data`。
2. 交互读取管理密码并只保存 PBKDF2-SHA256 哈希。
3. 生成 `.local/docker-server/config/server.json`。
4. 构建镜像并在临时容器中执行配置预检。
5. 预检通过后以后台方式启动服务。

再次执行会保留原配置和数据。默认管理页为 `http://127.0.0.1:18080/`，控制端口为 `7443`，数据端口为 `7444`。

入门配置把管理页绑定在 `127.0.0.1`。Compose 使用 host 网络，所以这就是 Docker 主机的 loopback，在主机浏览器打开上述地址即可，同机 Agent 也可以把互访目标指到 `127.0.0.1:18080`。管理端口是明文 HTTP，远程访问应走[端到端加密互访通道](../../docs/operations/installation-and-usage.md#8-通过互访访问-server-管理页)，不要把管理端口映射到其他网卡。若把 `dashboard.listenAddress` 改成非 loopback 地址，Server 启动时会在错误日志和标准错误写 `SECURITY` 告警。

### 启用 TLS

生成的入门配置没有启用隧道 TLS，只适合受控环境验证普通代理。生产使用或启用 Agent 互访前，必须把证书放入 `.local/docker-server/config/tls`，再修改 `server.json`：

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

这里仅展示需调整的字段，不是完整配置。私钥、真实配置和 `.local` 数据不得提交到仓库。

## 常用命令

```powershell
# 查看状态和日志
docker compose -f deploy/docker/compose.yaml ps
docker compose -f deploy/docker/compose.yaml logs -f --tail 200

# 应用配置或镜像变更
pwsh ./scripts/start-server-compose.ps1

# 停止服务；保留配置和数据库
pwsh ./scripts/stop-server-compose.ps1
```

直接使用 Compose 时，先按 [server.docker.example.json](server.docker.example.json) 准备 `.local/docker-server/config/server.json` 和空的 `clients` 目录，然后运行：

```bash
docker compose -f deploy/docker/compose.yaml up -d --build
```

## 网络与数据

| 项目 | 默认值 | 说明 |
|---|---:|---|
| 管理页面 | `127.0.0.1:18080/tcp` | 示例只绑定 loopback。Compose 使用 host 网络，因此该地址就是 Docker 主机本机；用主机浏览器或同机 Agent 的授权互访通道访问，不要把管理端口映射到其他网卡 |
| UDP 业务通道 | 配置的 `端口/udp` | 业务来源与应用层安全组；host 网络无需端口映射，自定义 bridge 网络须显式发布 `/udp` |
| Agent 控制 | `7443/tcp` | 仅允许 Agent 来源访问 |
| Agent 数据 | `7444/tcp` | 仅允许 Agent 来源访问 |
| 普通通道 | 动态端口 | 由管理页中的通道配置决定，按需配置主机防火墙 |
| 运行身份与能力 | `UID/GID 10001` | 容器默认以非 root `relaylink` 用户（`10001:10001`）、`cap_drop: ALL` 与 `no-new-privileges:true` 运行；`start-server-compose.ps1` 在 Linux/macOS 自动透传当前 `RELAYLINK_UID`/`RELAYLINK_GID` 匹配宿主机挂载权限，并按 `0700`/`0600` 创建目录与 `server.json`；容器内自带 `/health/ready` `HEALTHCHECK` |
| bridge 模式覆盖 | `compose.bridge.yaml` | 若仅使用静态映射端口而不需动态监听，可叠加 `docker compose -f deploy/docker/compose.yaml -f deploy/docker/compose.bridge.yaml up -d` 取消 host 网络隔离 |
| 配置和客户端 | `.local/docker-server/config` | 容器内路径 `/etc/relaylink`。目录应为 `0700`，`server.json` 和客户端 JSON 为 `0600`；服务端写出这些文件时只保留所有者读写 |
| SQLite 数据 | `.local/docker-server/data` | 容器内路径 `/var/lib/relaylink`，备份时须包含 WAL 相关文件 |
| 服务端运行日志 | `.local/docker-server/data/logs` | 容器内 `/var/lib/relaylink/logs`，普通日志 14 天，错误日志永久保留 |

服务端使用 Serilog 将 JSONL 写入数据卷的 `logs/`，普通文件名为 `server-*.jsonl`，错误文件名为 `server-error-*.jsonl`，两类均按天或 10 MiB 轮转；普通日志保留 14 天，Error/Critical 不自动删除。Compose 对标准输出/错误仍启用单文件 10 MiB、最多 5 个文件的轮换，主要用于启动、配置预检及日志库写入失败诊断。停止容器不会删除配置、数据库和运行日志；不要在未备份时手工删除 `.local/docker-server`。

## 升级与排障

```powershell
git pull
pwsh ./scripts/start-server-compose.ps1
docker compose -f deploy/docker/compose.yaml logs --tail 200 relaylink-server
```

服务重建或重启会断开现有 Agent 和代理连接。若容器立即退出，优先检查日志以及 `.local/docker-server/config/server.json` 中的路径、端口冲突和 TLS 文件。host 网络下端口占用发生在 Docker 主机本身，可用主机工具检查监听状态。

### 借助版本提示升级

查看服务端仪表盘「版本状态」中的上游版本和宿主机命令。先在宿主机备份配置与 SQLite 数据目录，保留原 `RELAYLINK_DOCKER_ROOT`、`RELAYLINK_UID`、`RELAYLINK_GID`、Compose 覆盖文件及自定义参数。切换到目标发行 tag 后，用 `RELAYLINK_VERSION` 将对应 SemVer 注入构建。启动脚本在变量缺省时读取 HEAD 的精确版本 tag，其他源码构建采用 `0.0.0-dev`。启动脚本默认沿用已设置的 `RELAYLINK_DOCKER_ROOT`。升级请加 `-Upgrade` 并复用原来的 `-ComposeFiles`、`-ProjectName`、`-EnvFile` 等参数。缺失现有配置时直接退出。

默认更新缓存位于容器挂载的 `/var/lib/relaylink/updates/`。容器管理页可预缓存发行资产供 Agent 使用。更新 Server 镜像时，在宿主机完成重建与配置检查后验证 `/health/ready`，再检查 Agent 恢复上线。
