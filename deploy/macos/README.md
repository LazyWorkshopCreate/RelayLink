# macOS Agent 部署

RelayLink 为 macOS 提供两个自包含 Agent 发行包（使用同一配置 schema、协议与通道模型，不包含 macOS 专用通道逻辑）：

- **Intel Mac（`uname -m` 为 `x86_64`）**：`RelayLink-Agent-osx-x64-<version>.tar.gz`
- **Apple Silicon Mac（`uname -m` 为 `arm64`）**：`RelayLink-Agent-osx-arm64-<version>.tar.gz`

> **未签名与未公证说明**：当前发行包未进行 Developer ID 签名与 Apple 公证（流水线未配置公证密钥，打包后不会调用 `codesign` 或 `notarytool`），不能视为面向不受管设备的正式签名发行版。生产交付应在发布链路中加入签名、公证和 stapling，并按组织的 **Gatekeeper / MDM 策略**部署；切勿通过全局关闭 Gatekeeper 绕过校验。在该步骤真正接入前，发布说明继续将 macOS 包标为未签名。

## 目录和账号

建议由管理员或 MDM 创建专用的隐藏服务账号与同名组 `_relaylink-agent`，并为其分配本机未占用的 UID/GID（不同组织的目录服务与 UID 规划不同，本仓库不提供硬编码 UID 的账号创建命令）。

按以下权限准备目录：

- **程序目录**：解压至 `/Library/RelayLink/Agent`，所有者为 `root:wheel`，目录与程序均保持 `0755`（服务账号不可写）。
- **配置与状态目录**：放在 `/Library/Application Support/RelayLink/Agent`，所有者为 `_relaylink-agent:_relaylink-agent`，目录权限 `0700`，配置文件 `agent.json` 为 `0600`；各服务端的身份、端口状态和诊断日志保存于 `state/<profileId>/`。
- **标准输出日志目录**：`/Library/Logs/RelayLink` 由 `root` 创建，所有者设为 `_relaylink-agent:_relaylink-agent`，权限 `0750`。

**日志策略**：Agent 运行日志写入配置目录下的 `logs/`（`agent-*.jsonl` 保留 14 天，`error-*.jsonl` 永久保留，均按天或 10 MiB 轮转）；标准错误仍用于启动脚本、转换器与日志写入失败诊断（详见[安装指南](../../docs/operations/installation-and-usage.md#9-日志与故障定位)）。

从服务端管理页下载该客户端的新格式 Agent JSON，保存为 `/Library/Application Support/RelayLink/Agent/agent.json`。配置包含客户端密钥，严禁提交到仓库、复制到程序目录或授予其他用户读取权限。确保 `/Library/RelayLink/Agent` 中的 `RelayLink.Agent`、`RelayLink.Agent.ConfigMigrator` 与 `start-relaylink-agent.sh` 具备可执行权限，并在安装服务前以服务账号运行转换器与配置检查：

```sh
sudo -u _relaylink-agent /Library/RelayLink/Agent/RelayLink.Agent.ConfigMigrator \
  --config '/Library/Application Support/RelayLink/Agent/agent.json'
sudo -u _relaylink-agent /Library/RelayLink/Agent/RelayLink.Agent \
  --config '/Library/Application Support/RelayLink/Agent/agent.json' \
  --check-config
```

## 安装 launchd 服务

将 [relaylink-agent.plist](relaylink-agent.plist) 安装为 `/Library/LaunchDaemons/com.relaylink.agent.plist`，所有者设为 `root:wheel`，权限设为 `0644`。`launchd` 通过 [启动脚本](start-relaylink-agent.sh) 先运行 `RelayLink.Agent.ConfigMigrator`，成功后通过 `exec` 启动 `RelayLink.Agent`。

校验 plist 并加载启动服务：

```sh
sudo plutil -lint /Library/LaunchDaemons/com.relaylink.agent.plist
sudo launchctl bootstrap system /Library/LaunchDaemons/com.relaylink.agent.plist
sudo launchctl enable system/com.relaylink.agent
sudo launchctl kickstart -k system/com.relaylink.agent
```

查看运行状态与最近日志：

```sh
sudo launchctl print system/com.relaylink.agent
tail -n 100 '/Library/Application Support/RelayLink/Agent/logs/'agent-*.jsonl
tail -n 100 /Library/Logs/RelayLink/agent.stderr.log
```

Agent 本机只读状态页默认监听 `http://127.0.0.1:18081/`（以 Agent JSON 中的 `dashboardPort` 为准，设为 `0` 时关闭）；状态页仅用于查看与本地连接项管理，业务通道仍由服务端统一维护。

## 升级和卸载服务

**升级流程**：先停止服务，仅替换 `/Library/RelayLink/Agent` 中的程序文件（保留 `/Library/Application Support/RelayLink/Agent` 中的配置、身份和端口状态），然后重新加载：

```sh
sudo launchctl bootout system/com.relaylink.agent
sudo launchctl bootstrap system /Library/LaunchDaemons/com.relaylink.agent.plist
sudo launchctl kickstart -k system/com.relaylink.agent
```

**卸载流程**：执行 `sudo launchctl bootout system/com.relaylink.agent` 后，删除 `/Library/LaunchDaemons/com.relaylink.agent.plist` 与 `/Library/RelayLink/Agent`。包含密钥与身份的 `/Library/Application Support/RelayLink/Agent` 目录默认保留，需由管理员在确认不再恢复客户端后单独备份或安全清理。

## 验收边界

- 安装完成后，应确认服务端管理页显示客户端 `Online`、本机状态页可访问，且重启 macOS 后服务自动上线、身份与本机互访入口端口保持不变。
- Intel 与 Apple Silicon 均须在真实硬件或对应架构的 macOS 虚拟机中验证 `launchd` 生命周期、文件权限、Gatekeeper、断网重连和 TCP 转发；在其他平台完成交叉发布仅证明产物可生成，不能替代实机验收。
- 日常 CI 会在 GitHub 托管的 Intel 与 Apple Silicon macOS runner 上执行 [test-macos-agent.sh](../../scripts/test-macos-agent.sh)，原生验证发布架构、配置检查、`launchd` 生命周期、异常退出恢复、目录权限、本机状态页与身份复用。**脚本边界**：该脚本包含系统账号和 `/Library` 目录修改操作，仅允许 GitHub-hosted runner 执行；托管 runner 无法在重启后延续同一作业，也无法模拟真实睡眠/唤醒或浏览器下载产生的 `quarantine` 属性，因此这些项目仍须在自托管或实际设备上完成验收。

## 使用已校验的更新包

1. 从 Agent 本机状态页的「版本状态」下载对应 Intel（`osx-x64`）或 Apple Silicon（`osx-arm64`）发行包；优先使用 Agent 已落盘的文件，以减少浏览器下载引入的 `quarantine` 隔离属性。
2. 以管理员权限将校验文件复制到 `/var/tmp` 下 `root` 独占的暂存目录，运行 `shasum -a 256 -c` 核验副本完整性并完成预解包。
3. 停服后备份旧程序，保留 `/Library/Application Support/RelayLink/Agent` 中的配置与身份状态目录；切换 `/Library/RelayLink/Agent` 程序目录，执行配置检查后重新加载 `launchd` 作业（若未确认实际 `launchd` 作业身份，可按页面提供的前台进程流程处理）。
4. 发行包当前没有 Developer ID 签名或 Apple 公证；升级完成后，在本机核对 Agent 版本号、`launchd` 作业状态及隧道连通性。
