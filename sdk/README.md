# RelayLink SDK（数据面）

RelayLink SDK 让第三方应用直接通过标准 TCP 或 UDP 套接字访问已发布的 RelayLink 内网服务。按 [ADR-0036](../docs/adr/0036-third-party-sdk-over-entries.md) 与 [DES-010](../docs/design/ai-automation-and-sdk.md)，**SDK 不实现中继线协议（`NTP1`）**，只面向「入口」连接：

- **授权互访入口**：连接本机访问方 Agent 暴露的 `127.0.0.1:<port>` 回环端口。
- **普通代理入口**：连接服务端业务监听地址 `host:port`。

## 能力边界（务必先读）

- **不持有中继密钥**：客户端密钥、通道访问密钥、绑定令牌或凭据明文均不进入 SDK 进程。
- **不实现传输协议栈**：不实现 `NTP1` 帧、多路复用、打洞或 VPN；连接建立与数据流转交由本机 Agent 或 Server 负责。
- **加密强度由通道配置决定**：授权互访默认启用 Agent 间内层 TLS（或经 `preferDirect` 协商的加密 QUIC），SDK 不关闭也不降级；普通代理入口的传输明文属性由部署网络和业务自身 TLS 承担，SDK 不宣称已加密。
- **不隐藏连接池或自动重连**：通道存在并发配额与实时撤销语义，隐藏重试会导致配额冲突与半可用状态，重连与退避策略由上层应用显式控制。
- **有限管理面范围**：本目录与 `RelayLink.Sdk` 当前聚焦数据面。按 [DES-010](../docs/design/ai-automation-and-sdk.md) 设计约束，其余五种语言遵循零外部依赖基线（无法读取系统凭据库），首期仅 C#/.NET 承诺配套管理面（经 `RelayLink.AutomationClient` 复用配对凭据；`RelayLink.Sdk` 当前已实现数据面）。

## 入口发现与显式配置

- **授权互访入口自动发现**：可查询本机 Agent 的 v2 只读 API（`http://127.0.0.1:<dashboardPort>/api/v2/mappings`，默认 `dashboardPort=18081`），按 `targetClientId` + `targetChannelId`（以及多服务端场景下可选的 `profileId`）匹配已启用的映射并返回 `EntryDescriptor`。
- **普通代理入口必须显式配置**：本机 Agent 的 `AgentChannelView` / `AgentMappingView` 只上报授权互访的 loopback 实际绑定地址（`localAddress`），不包含服务端普通通道的 `ListenAddress` / `ListenPort`，因此普通代理无法自动发现。
- **优先级**：显式构造的 `EntryDescriptor` 永远优先于自动发现。

## 支持语言与验证基线

| 语言 | 目录 | 最低版本 / 目标 | 外部依赖 | 验证状态 |
|---|---|---|---|---|
| C# / .NET | [src/RelayLink.Sdk](../src/RelayLink.Sdk) | `netstandard2.0` / `net8.0` / `net10.0` | 仅 BCL | 已通过三目标编译与 `SdkDataPlaneTests` |
| Python | [python](python) | Python 3.9+ | 仅标准库 | 已通过 `unittest` 一致性与 IPv6/UDP 用例（3/3） |
| TypeScript / Node | [typescript](typescript) | Node.js 20+ | 仅内置模块 | 已通过 `tsc` 编译与 `node:test` 一致性用例（3/3） |
| Go | [go](go) | Go 1.22+ | 仅标准库 | 已通过 `go vet` 与 `go test` 一致性用例（6/6） |
| Java | [java](java) | JDK 17+ | 仅 JDK | 已通过 OpenJDK 17 `javac` 编译与 `ConformanceRunner` / JUnit 5 |
| Rust | [rust](rust) | Rust 1.75+ (2021) | 无外部依赖（`std::net`） | 已通过 `cargo test` 一致性用例（4/4） |

六种实现均已在 **Windows x64** 上编译并跑通 [contract/conformance/data-plane.json](../contract/conformance/data-plane.json) 对应的用例及 UDP/IPv6/半关闭扩展场景，且均已接入 GitHub Actions 标准 CI（macOS/arm64 与 Linux musl 目标需在对应平台验证）。详情见 [TST-014](../docs/testing/ai-automation-verification.md) 与 [TST-015](../docs/testing/code-review-2026-11-25.md)。

## 六语言调用示例（发现入口 → TCP 连接 → 单向半关闭）

### C# / .NET

```csharp
using RelayLink.Sdk;

var entry = await EntryDiscovery.DiscoverMappingAsync(
    EntryDiscovery.DefaultDashboardPort, "target-client", "sql-1433");
using var client = await TcpEntry.ConnectAsync(entry, TimeSpan.FromSeconds(10));
// 写入请求后仅关闭发送方向，继续读取响应
TcpEntry.ShutdownWrite(client);
```

### Python

```python
from relaylink_sdk import DEFAULT_DASHBOARD_PORT, TcpEntry, discover_mapping

entry = discover_mapping("target-client", "sql-1433", DEFAULT_DASHBOARD_PORT)
with TcpEntry.connect(entry, connect_timeout=10.0) as sock:
    TcpEntry.shutdown_write(sock)
```

### TypeScript / Node

```ts
import { DEFAULT_DASHBOARD_PORT, connectTcp, discoverMapping, shutdownWrite } from "./dist/dataPlane.js";

const entry = await discoverMapping("target-client", "sql-1433", DEFAULT_DASHBOARD_PORT);
const socket = await connectTcp(entry, 10_000);
shutdownWrite(socket);
```

### Go

```go
entry, err := relaylink.DiscoverMapping("target-client", "sql-1433", relaylink.DefaultDashboardPort)
if err != nil {
    return err
}
conn, err := relaylink.ConnectTCP(entry, 10*time.Second)
if err != nil {
    return err
}
defer conn.Close()
_ = relaylink.ShutdownWrite(conn)
```

### Java

```java
import com.relaylink.sdk.EntryDescriptor;
import com.relaylink.sdk.EntryDiscovery;
import com.relaylink.sdk.TcpEntry;
import java.net.Socket;

EntryDescriptor entry = EntryDiscovery.discoverMapping(
    "target-client", "sql-1433", EntryDescriptor.DEFAULT_DASHBOARD_PORT);
try (Socket socket = TcpEntry.connect(entry, 10_000)) {
    TcpEntry.shutdownWrite(socket);
}
```

### Rust

```rust
use std::time::Duration;
use relaylink_sdk::{connect_tcp, discover_mapping, shutdown_write, DEFAULT_DASHBOARD_PORT};

let entry = discover_mapping("target-client", "sql-1433", DEFAULT_DASHBOARD_PORT)?;
let stream = connect_tcp(&entry, Duration::from_secs(10))?;
shutdown_write(&stream)?;
```

> 如需连接普通代理通道或使用 UDP 数据报，请直接构造 `EntryDescriptor`（例如 `transport = "udp"`），并按各自语言的 `bindUdp` / `sendUdp`（限制单报文不超过 `65507` 字节）收发。

## 共享契约与一致性验证

所有语言共用以下仓库级契约：

- [contract/errors.json](../contract/errors.json) — 稳定错误码与 CLI 退出码映射的单一来源
- [contract/conformance/data-plane.json](../contract/conformance/data-plane.json) — 与语言无关的数据面行为用例
- [contract/automation-api.openapi.json](../contract/automation-api.openapi.json) — 自动化管理面 OpenAPI 3.1 契约（供 C#/.NET 管理面与 CLI 参考）

各语言必须在各自异常/错误类型上保留以下 7 个稳定 `code` 字符串：`entry_unavailable`、`entry_not_found`、`tunnel_rejected`、`target_connect_failed`、`timeout`、`configuration_drift`、`invalid_usage`。

本地一致性测试命令（仓库根目录执行）：

- **C# / .NET**：`dotnet build src/RelayLink.Sdk/RelayLink.Sdk.csproj -c Release && dotnet test tests/RelayLink.UnitTests/RelayLink.UnitTests.csproj -c Release --filter SdkDataPlaneTests`
- **Python**：`python3 -m unittest discover -s sdk/python/tests -v`（Windows 可用 `python`）
- **TypeScript / Node**：`npm --prefix sdk/typescript ci && npm --prefix sdk/typescript test`
- **Go**：`(cd sdk/go && go vet ./... && go test -v ./...)`
- **Java**：`javac -encoding UTF-8` 编译主代码与 `ConformanceRunner`，运行零依赖 `java ... com.relaylink.sdk.ConformanceRunner`（配置 Maven/JUnit 环境时可通过 `sdk/java/pom.xml` 运行 `ConformanceTest`）
- **Rust**：`cargo test --manifest-path sdk/rust/Cargo.toml`

## 新实现接入检查清单

1. 错误码字符串与 [contract/errors.json](../contract/errors.json) 完全一致。
2. `EntryDescriptor` 对空 host 与非 `1–65535` 端口抛出 `invalid_usage`。
3. TCP 支持单向半关闭（关闭发送方向后仍可继续读取对端回包）。
4. UDP 单报文超过 `65507` 字节时明确报错，不得静默截断。
5. 不引入任何中继密钥、客户端密钥或 `NTP1` 线协议帧实现。
