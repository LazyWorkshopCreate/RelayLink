# Agent 安全互访技术设计

文档 ID：DES-002\
状态：Draft\
版本：v1.15.0\
更新日期：2026-11-29\
调研日期：2026-09-17

## 1. 范围与总体架构

授权互访允许访问方 Agent 在本机 `127.0.0.1` 暴露受控映射入口，使本地应用或 SDK 经授权访问目标 Agent 所在内网的服务：

- **默认中继与 P2P 优先直连**：通道默认使用 `peerRoutingPolicy = "relayOnly"`，业务流量经 Server 帧中继转发；对于 `authorizedClientsOnly=true` 且 `applicationProtocol="raw"` 的 TCP 与单播 UDP 通道，管理员可按需开启 `preferDirect`，使两端在满足探针预算与策略许可时优先建立加密 **QUIC 1.3** 或明文 **ICE-TCP** 直连，并在直连不可达时自动回退至同加密模式中继。直连协商、候选探测与租约恢复详述于 [P2P 直连与中继回退（DES-011）](peer-direct-and-relay.md)。
- **HTTP/HTTPS 互访方向**：详见 [REQ-001N](../requirements/2026-10-12-http-reverse-proxy.md)、[DES-008](http-reverse-proxy.md) 与 [ADR-0026](../adr/0026-http-proxy-over-tcp-tunnels.md)。目标 Agent 在内层 TLS 与访问证明后由 YARP/Kestrel 虚拟宿主处理 HTTP，支持 `Host`/`Origin` 覆写与浏览器端嵌套 HTTPS；HTTP 互访**禁止关闭内层加密**且强制 `relayOnly`。本文下述 raw TCP/UDP 的可选加密与协议行为保持不变，HTTP 能力字段、证明上下文与就绪标记不得静默套用于旧端。

`Register` / `ConfigUpdate` 通过独立控制端口下发配置；普通 `Open` / `BindData` 路径在绑定后直接复制明文 TCP 字节，服务端可见业务数据。授权互访路径必须额外验证访问方身份，并按目标通道选择端到端加密或显式明文模式。

依据 [TLS 1.3 RFC 8446](https://www.rfc-editor.org/rfc/rfc8446.html) 与 [.NET SslStream](https://learn.microsoft.com/en-us/dotnet/api/system.net.security.sslstream?view=net-10.0)，默认在两端 Agent 间的服务端帧中继之上运行内层 `SslStream`（包裹可读写流），避免自研加密协议。证书校验禁止返回恒真：访问方对目标证书执行固定 SHA-256 指纹校验。管理员也可按 raw 通道显式关闭内层 TLS；此时仍强制校验通道访问密钥证明，但业务字节直接复制，服务端与数据链路观察者均可见明文。访问密钥经控制快照下发，因此启用互访配置始终强制开启 **Agent↔Server 控制连接 TLS**；独立数据端口（`:7444`）不叠加外层 TLS，绑定令牌与元数据依赖受信网络防护。详见 [ADR-0008](../adr/0008-separated-control-and-raw-data.md) 与 [ADR-0016](../adr/0016-optional-peer-traffic-encryption.md)。

## 2. 配置模型与身份管理

每个服务端客户端配置文件的增量字段如下（旧文件缺失字段时维持既有默认行为；普通通道参考 [客户端示例](../../config/examples/client.example.json)）：

```text
channels[].authorizedClientsOnly       : bool（默认 false）
channels[].endToEndEncryptionEnabled : bool（默认 true；仅授权模式生效）
channels[].accessSecret              : Base64 恰好 32 字节（仅授权模式必填）
channels[].peerRoutingPolicy         : "relayOnly"（默认）| "preferDirect"（仅授权 raw TCP/UDP）
e2eCertificateSha256                 : 客户端级 64 位十六进制指纹，由 Agent 首次认证注册后固定
outboundMappings[]:
  mappingId                          : 新入口由服务端按“<targetClientId>-<targetChannelId>”生成；旧 ID 保持兼容
  enabled                            : bool
  localAddress                       : 固定 127.0.0.1
  targetClientId                     : 已存在且启用的另一客户端
  targetChannelId                    : 对方已启用的授权通道
  accessSecret                       : 与目标通道密钥一致的 Base64 值
  targetCertificateSha256            : 固定的对方端到端证书指纹
```

### 身份固定与证书私钥边界

- **服务端生成与下发**：启用授权模式时服务端生成高熵 32 字节随机密钥；Agent 在认证注册时上报端到端证书指纹，服务端首次固定至客户端级配置（`e2eCertificateSha256`）。添加访问映射时，服务端复制目标通道密钥和目标固定指纹并下发至访问方 Agent。高安全部署应使用本机 CLI 输出进行带外核对（见 [ADR-0011](../adr/0011-client-level-e2e-identity.md)），禁止将真实密钥写入仓库示例。
- **Agent 本地身份状态**：Agent 本地配置文件仅保留自身连接所需的 Server 地址、控制/数据端口、客户端 ID、客户端密钥、控制 TLS CA 与重连参数，不本地存储映射或目标访问密钥。目标 Agent 端到端证书私钥自动生成并保存为本地 PFX（位于配置文件目录，受 Windows 当前用户 ACL 或 Unix `0600` 权限保护），不上传服务端或写入仓库。可执行 `RelayLink.Agent --config <配置路径> --show-e2e-fingerprint` 查看本机指纹并核对。新证书不得自动覆盖既有固定指纹；旧通道级指纹字段已废弃。多服务端模式按本机 `profileId` 隔离保存身份，详见[多服务端技术设计](multi-server-agent.md)。
- **平台私钥加载**：Windows Schannel 在运行时将文件私钥加载到当前用户密钥提供程序，无需预装到系统证书库；Linux 以进程内临时密钥方式加载同一 PFX，依靠目录与 `0600` 权限保护。

### 端口所有权与管理接口约束

- **本机端口分配**：`outboundPortRangeStart` / `outboundPortRangeEnd` 默认 `20000–59999`。首次在范围内选取空闲端口并按映射 ID 写入 `<clientId>.ports.json`；重启优先复用原端口，若被占用则扫描新端口并原子替换状态文件（Windows 上遇到短暂文件占用导致 `UnauthorizedAccessException` 或 `IOException` 时在有限次数内重试，仍失败则只放弃该入口）。服务端历史 `localPort` 字段仅为读取旧配置保留，不再下发。
- **校验与权限**：服务端验证目标引用、密钥一致、固定指纹一致，并阻止授权通道同时开放云端代理监听。密钥永不进入匿名 API、历史记录或日志；证书指纹可作为非秘密元数据展示于已登录管理页和客户端查询结果。受保护管理 API 支持生成/保存密钥但不回显明文。
- **映射不可变与只创建**：创建出站映射的 API 仅接收 `targetClientId` 与 `targetChannelId`（默认启用，不接受自定义 ID 或启停覆盖）；密钥与指纹取自同一写入锁内刚从磁盘重载的配置。不提供修改接口，调整时删除后重建（重建会撤销旧连接并可能变更本机端口）；旧自定义 ID 仍支持读取和删除。

## 3. 中继协议与握手状态

沿用 `NTP1` magic，线协议当前为 `5`：v3 加入 `endToEndEncryptionEnabled`，v4 加入 `transportProtocol` 确认与 UDP 快照字段，v5 加入 HTTP 上下文、`relayControlReady`、`mappingEncryptionStatus`，并在 `v0.1.0-rc.18` 扩展了 P2P 直连控制帧 `42–52`（见 [DES-011](peer-direct-and-relay.md)）。

新版 Server 兼容 v3 Agent 的 TCP 互访，各端响应与数据帧头锁定各自会话版本；v3 快照剔除 UDP 增量字段并按旧结构计算摘要。UDP 互访要求两端均为 v4 及以上，否则返回 `ChannelUnavailable`；未知版本与连接内切换版本被拒绝（见 [ADR-0025](../adr/0025-v3-client-compatibility.md)）。HTTP 互访仍要求 v5。

| 帧 | 发送方向 | 作用 |
|---|---|---|
| `PeerOpenRequest` | 访问 Agent→Server 控制连接 | `requestId`、`mappingId`（**不含业务字节或明文密钥**） |
| `PeerOpen` | Server→被访问 Agent 控制连接 | 一次性 `connectionId`、调用方 `clientId`、目标通道、加密模式、被访问方绑定令牌及 `setupTimeoutMilliseconds` |
| `PeerOpenGranted` | Server→访问 Agent 控制连接 | 本次连接 ID、加密模式、访问方绑定令牌及 `setupTimeoutMilliseconds` |
| `PeerOpenRejected` | Server→访问 Agent 控制连接 | 拒绝原因码 |
| `PeerBindData` | 两端 Agent→Server 数据连接 | 会话、连接、角色及一次性随机令牌（恰好消费一次） |
| `PeerBindAccepted` | Server→两端 Agent | 两条数据连接配对成功，进入帧中继状态 |
| `PeerRelayAuthenticated` / `PeerRelayPrepare` | 双方→Server / Server→目标（TLS 控制连接） | 新版 raw 互访双方认证回执一致且授权有效后，通知目标准备业务套接字 |
| `PeerRelayTargetReady` / `PeerRelayAborted` | 目标→Server→访问方 / 任一参与端与 Server（TLS 控制连接） | 确认同一次尝试的目标就绪或取消；访问方收到就绪后才发送 TCP 字节或取出 UDP 首包 |
| `PeerMappingStatus` | 访问 Agent→Server 控制连接 | 当前会话与配置版本、实际绑定的映射 ID 与 `127.0.0.1:端口`（不含密钥） |
| `Data` / `Fin` / `Reset` | 两端 Agent↔Server 数据连接 | 原样转发加密记录或明文业务字节及结束信号 |

### 认证与访问证明流程

1. 访问方通过独立客户端密钥认证；Server 从会话取调用方 ID，仅依据 Server 自身已确认映射解析目标，绝不信任请求中自带的目标 ID、端口或密钥。同一调用会话在最近两分钟内重复提交同一 `requestId` 时按协议错误拒绝，不额外占配额；窗口过期后可复用。中继异常记入错误日志并清理会话。Server 不在 `PeerOpen` 中传递访问密钥，目标 Agent 始终读取本地已确认快照校验密钥，并拒绝模式不一致的连接。
2. **加密模式**：先完成内层 TLS 1.3 握手并校验目标证书固定指纹，再在 TLS 流内交换访问证明。
3. **明文模式**：直接在帧化流上交换访问证明。两种模式均由目标生成每连接 32 字节随机挑战，基于通道访问密钥执行 HMAC-SHA256 校验。未协商控制面就绪的旧组合沿用数据流就绪字节（raw 为 `1`，HTTP 为 `2`）。
4. **控制面就绪绑定（v5 `relayControlReady`）**：双方协商 `relayControlReady=true` 的 raw TCP 与单播 UDP 使用新握手。Server 在 `PeerOpen` 与 `PeerOpenGranted` 下发一致的 `relayBinding`（含逻辑连接 ID、尝试 ID、双方身份与会话、映射、通道、传输协议及加密模式）。数据隧道配对并落盘起始审计后，访问方返回 32 字节随机数及覆盖用途前缀、绑定 JSON 与双方随机数的 32 字节 HMAC 证明。两端以证明的 SHA-256 大写十六进制作为 `handshakeId` 经原控制连接上报。
5. **目标拨号许可**：Server 校验发送会话与一致的 `handshakeId`，在授权仍有效时向目标下发含新随机 `preparationId` 的准备指令。目标完成 TCP 拨号或 UDP 套接字准备后经自身 TLS 控制会话回显许可，Server 核对后通知访问方并将连接从建立中转为活动态。建立期间持续占满全局与双侧待建立配额；数据流字节不推进握手状态，撤销、错证、换标识或超时均立即终止且不回退旧握手。

### 帧转发与业务半关闭

Server 仅校验帧类型、长度、配对关系与资源限额，原样转发 `Data`/`Fin`/`Reset`。每方向仅允许单一 reader 与单一 writer，保留 `32 KiB` `Data` 上限、写超时与取消传播。

- **加密模式半关闭**：在内层 TLS 应用数据中采用 **4 字节大端长度 + 至多 32 KiB 载荷**封装业务流，长度 `0` 表示单向 EOF；严禁提前发送 TLS `close_notify` 表示业务 EOF，因为 Windows Schannel 会过早中断对向回包。
- **明文模式半关闭**：直接将本机 socket 读取写为 `Data`，读到 EOF 发送 `Fin`；收到对端 `Fin` 时仅关闭本机 socket 发送方向，允许对端继续传回尾部数据。
- **UDP 互访**：沿用同一访问证明与可选内层 TLS，证明完成后的流承载 4 字节长度封装报文，详见[UDP 转发技术设计](udp-forwarding.md)；TCP 半关闭规则不适用于 UDP。

## 4. 执行顺序、本机接口与失效撤销

```text
本机应用 → 访问 Agent loopback Accept → Server 验证已认证会话及 mappingId
        → (preferDirect 可选: DES-011 P2P 直连探测或回退)
        → 目标 Agent 确认目标通道及容量 → 双 Agent 各自主动 BindData
        → Server 按目标通道通知 tls/plain 模式并配对帧管道
        → tls: 内层 TLS + 固定证书；plain: 跳过 TLS
        → 两种模式均完成带模式绑定的密钥证明 → 目标 Agent 才拨号业务目标
        → 双向 TLS 记录或明文业务字节转发
```

- **原子校验与状态上报**：Agent 先校验整份 `OutboundMappings`（地址、密钥格式与长度、协议组合、映射 ID 唯一性），全量通过后才停止旧入口并创建新入口；无效快照记为永久配置错误并维持旧监听。生效后绑定本机端口、落盘状态并在控制连接上报 `PeerMappingStatus`。Server 校验会话、配置版本、映射归属、端口范围与去重后，仅在该会话在线时展示地址；断线即清除上报状态。
- **本机网页与只读 API**：本机页面默认监听 `http://127.0.0.1:18081/`（`dashboardPort = 0` 关闭页面与本机 API），仅绑定 IPv4 loopback。稳定只读接口为 `GET /api/v1/status`、`GET /api/v1/channels` 与 `GET /api/v1/mappings`（保留旧 `GET /api/status` 兼容），写方法由框架返回 `405`，响应禁止缓存且不启用 CORS。数据直接源自不可变 `AgentStatusSnapshot`（离线返回空列表），绝不暴露密钥、私钥、指纹或令牌。声明 `mappingEncryptionStatus` 的 v5 会话会在出站映射中获得目标通道加密状态，连接旧 Server 时对 raw TCP/UDP 显示“加密状态未知”（HTTP 始终加密）。服务端匿名状态页同样按客户端表格展示入口状态与可复制地址，不含敏感凭据。多服务端页面操作另见[多服务端技术设计](multi-server-agent.md)。
- **超时与撤销**：服务端 Bind 建立受 `openTimeoutSeconds` 约束；`PeerOpen` / `PeerOpenGranted` 携带 `setupTimeoutMilliseconds = openTimeoutSeconds + targetConnectTimeoutSeconds`（旧端省略时访问方使用 20 秒、目标方取 `max(20 秒, targetConnectTimeoutSeconds)`）。目标拨号仍受通道 `targetConnectTimeoutSeconds` 限制。两端会话、映射或目标通道禁用时拒绝新请求；通道加密模式或有效运行配置变化、映射变更/删除时，Server 按归属主动撤销相关待建立及活动连接（无变化保存不撤销，其他通道不受影响），详见 [ADR-0009](../adr/0009-revoke-connections-on-channel-change.md)。监控统计互访转发字节（历史 API 保留 `peerCiphertext*` 字段名，界面统称“互访转发字节”）。

## 5. 验收矩阵

以 [A18–A22](../requirements/2026-09-17-agent-capabilities.md#新增验收) 与 [A51–A53](../requirements/2026-09-22-optional-peer-encryption.md#验收标准) 为准（P2P `preferDirect` 专项矩阵另见 [DES-011](peer-direct-and-relay.md)）：

- **连接与数据完整性**：双 Agent、多映射、多通道流量隔离；两种模式下 TCP 双向大流、半关闭与单播 UDP 边界正确。
- **拒绝与不可绕过**：错误/缺失访问密钥、未授权映射、重放请求与跨模式调用均在目标拨号前拒绝（目标零 Connect）。
- **加密与明文边界**：加密模式执行证书固定且服务端仅见密文；明文模式无 TLS 握手记录并执行原始字节复制。
- **切换、配额与兼容**：动态配置与加密模式切换触发撤销并按新版本生效；配额、取消、断线与重连清理完整；既有云端入口不回归。单机模拟不能代替真实跨主机与长期容量验收，未实测环境不标为通过。
