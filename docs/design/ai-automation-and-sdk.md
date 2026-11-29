# AI 自动化与第三方 SDK 技术设计

文档 ID：DES-010\
状态：Draft\
版本：v0.2.2\
更新日期：2026-11-23\
调研日期：2026-11-05\
配套：[需求 REQ-001P](../requirements/2026-11-05-ai-automation-and-sdk.md)、[ADR-0035](../adr/0035-ai-automation-over-peer-channel.md)、[ADR-0036](../adr/0036-third-party-sdk-over-entries.md)

> **实现与验收说明**：本文原为拟议设计，首期实现已按本设计落地；实际进度与证据见[验证记录](../testing/ai-automation-verification.md)，未完成项在那里如实列出。文中端点、字段、错误码与退出码仍是实现约束，验收以需求的 A108–A119 为准——**已实现不等于已验收**。

实现过程中对设计做了三处收敛，均已写回正文：

1. **C 类的 `channel.security` 只覆盖端到端加密开关**：审计模式与授权形态在既有编辑器中不可修改，需删除通道重建；放开需单独设计并另立 ADR。
2. **SDK 管理面首期只承诺 C#/.NET**：且该管理面本身尚未接入 `RelayLink.Sdk`（数据面已实现）。其余五种语言受「仅标准库 / JDK / 内置模块」约束，无法读取系统凭据库，需自行实现设备签名。
3. **证明必须携带 `instanceId`**：取值来自 `/info` 返回的持久化 `automationInstanceId`。最初设计只在配对证明里提及它，令牌证明遗漏后会导致服务端无法把证明绑定到具体实例。

另有一处实现层面的细节：Kestrel 在 Windows 上无法直接用 `X509Certificate2.CreateFromPemFile` 返回的证书完成 TLS 握手（临时密钥标记），必须导出 PFX 再导入。

## 1. 调研结论

需要解决的问题不是“再加一个 API”，而是三件互相牵连的事：谁在调用、凭据怎么到达调用方，以及这条调用链路如何与浏览器管理页一样处在加密与审计之内。

既有约束直接决定了设计空间：

1. **浏览器会话不适合自动化**：管理 API 面向浏览器，`AdminSessionService` 为进程内字典，令牌是 `HttpOnly` + `SameSite=Strict` Cookie，写请求要求 `X-RelayLink-CSRF`。把 Cookie 交给自动化进程等于把管理员口令落盘，且无法按脚本独立撤销。
2. **管理监听刻意维持明文 HTTP**：`dashboard` 不提供 TLS，远程管理员需在 Server 本机跑 Agent，经授权互访的内层 TLS 打开管理页。为自动化单独开公网加密端口等于推翻既有取舍。
3. **既有加密可达路径是授权互访**：访问方 Agent 在本机 `127.0.0.1` 提供入口，经服务端中转、目标 Agent 拨号到目标（可以是 Server 自身的 loopback）。它已具备客户端身份、每通道访问密钥、内层 TLS 与访问证明。
4. **Agent 本机 API 职责边界固定**：只读端点（`/api/v1/*`、`/api/v2/status|channels|mappings`）仅支持 GET 且不含服务端配置；同一 Kestrel 上的 `/api/v2/admin/servers*` 写路由只管理本机 Agent 的 `servers[]` 连接项（[ADR-0022](../adr/0022-import-only-agent-profile-changes.md)、[ADR-0023](../adr/0023-persistent-agent-profile-disable.md)、[ADR-0034](../adr/0034-agent-local-write-session.md)），不涉服务端配置。

因此本设计不复用浏览器会话，也不新增公网端口，而是新增只绑 loopback 的自动化监听，配合独立设备身份与短时令牌，将“到得了”（既有授权互访通道）与“认得清”（设备密钥与令牌）拆开处理。

| 备选 | 判断 |
|---|---|
| 让 CLI 直接用管理员账号口令登录现有管理 API | 拒绝。等于把人的凭证长期落到机器上；无法按设备撤销；违背控制台授权原则 |
| 给管理页加 API Key 静态头 | 拒绝。静态密钥不绑定设备，复制即用，违背一次性人工批准目标 |
| 复用 Agent 本机 API 扩展为可写 | 拒绝。本机 API 是“同机单用户”模型，ADR-0034 已明确本机无口令，不能混入服务端配置 |
| 自动化监听直接绑公网 + 强制 TLS | 拒绝。扩大攻击面且违背仅经端到端加密通道的部署模型 |
| 新增一次性配对 + 设备绑定令牌 | **采用**。人工可核对用户码，令牌不可复制使用，撤销粒度到设备 |
| SDK 自建隧道 / 复用 `NTP1` 协议 | 拒绝。见 [ADR-0036](../adr/0036-third-party-sdk-over-entries.md)；协议不对外开放，SDK 只面向入口 |

## 2. 总体架构

```mermaid
flowchart LR
    subgraph ws[运维工作站或应用主机]
        hostapp[AI agent 宿主]
        skill[skill]
        cli[relaylink CLI]
        app[第三方应用 + SDK]
        hostapp --> skill --> cli
    end
    subgraph serverhost[服务端主机]
        caller[访问方 Agent]
        srv[RelayLink.Server]
        auto[automation 监听<br/>127.0.0.1:18082 TLS]
        dash[dashboard 监听<br/>127.0.0.1:18080]
        target[目标 Agent]
        target -->|拨号 127.0.0.1:18082| auto
        srv --- auto
        srv --- dash
    end
    cli -->|1 访问方 loopback 入口| caller
    caller -->|2 密文中继| srv
    srv -->|3 内层 TLS| target
    app -->|数据面：直接连业务入口| entry((业务入口))
    app -->|有限管理面：同一 automation API| auto
```

三个核心安全支柱：

- **可达性**：自动化监听仅绑定 `127.0.0.1`，外部访问必须经由 `authorizedClientsOnly=true` 且 `endToEndEncryptionEnabled=true` 的授权互访通道（且按 [DES-011](peer-direct-and-relay.md) 强制 `peerRoutingPolicy=relayOnly`），跨主机链路处于两端 Agent 之间的内层 TLS 保护中，服务端只中继密文。
- **身份**：CLI 用本地 EC P-256 设备密钥对证明身份；令牌绑定该公钥指纹，复制到另一台机器无效。
- **授权**：设备领令牌前必须在服务端管理页面经过管理员人工批准；批准时只能从申请范围中缩小 scope。

自动化监听自身叠一层 TLS，用途不是补充跨主机加密，而是让 CLI 能通过固定证书指纹确认连接的是真正的服务端自动化端点，防止服务端主机上的本地进程劫持或冒充 `127.0.0.1:18082`。这层 TLS 与 Agent 内层 TLS 信任来源独立，不合并。

**本方案不修改中继线协议**：不新增 `FrameType`、快照字段或协议版本号，自动化流量就是授权互访通道中的原始 TCP 字节（A119 兼容性基线）。SDK 数据面直接连接业务入口，不经过自动化监听或 CLI；仅有限管理面受配对与批准约束。

### 2.1 只经端到端加密通道的精确含义

需求写“仅允许通过端到端加密的通道”。完整链路有四跳，其中两跳是主机内 loopback，必须逐跳拆清，否则容易形成无法证伪的承诺：

| 跳 | 位置 | 是否加密 | 由谁保护 |
|---|---|---|---|
| 1 | CLI → 访问方 Agent 的本机入口（`127.0.0.1`） | 明文 TCP | 仅靠 loopback 边界 + 该通道的访问密钥；**没有**额外传输加密 |
| 2 | 访问方 Agent → 服务端 | 内层 TLS | 两端 Agent 之间的端到端加密，服务端只中继密文 |
| 3 | 服务端 → 目标 Agent | 内层 TLS | 同上 |
| 4 | 目标 Agent → 自动化监听（`127.0.0.1:18082`） | 明文 TCP | 之上再叠自动化监听自身的 TLS，可被 CLI 固定校验 |

精确结论：

- **跨主机链路（第 2、3 跳）全程密文**，复用既有授权互访内层 TLS，无明文管理流量。
- **两段主机内 loopback 均非端到端加密**：第 4 跳由自动化监听 TLS 提供主机内传输加密与固定校验；第 1 跳没有传输加密，仅依赖 loopback 边界与通道访问密钥。
- **对外口径**：自动化管理流量全程不存在跨主机明文；服务端侧 loopback 由自动化监听 TLS 保护，CLI 侧依赖 loopback 边界与访问密钥。任何文档、CLI 输出或材料均不得将任一段 loopback 称为端到端加密。

威胁边界因此清晰：服务端主机上的其他本地进程可尝试连接 `127.0.0.1:18082`，故依赖独立证书固定、设备绑定令牌与人工批准；CLI 主机上的其他本地进程可在第 1 跳观察或干扰（属残余风险），部署上要求运维工作站为单用户主机。

## 3. 配置模型

`server.json` 新增可选 `automation` 段，默认关闭：

```json
{
  "automation": {
    "enabled": false,
    "listenAddress": "127.0.0.1",
    "port": 18082,
    "certificatePemPath": "/etc/relaylink/tls/automation-fullchain.pem",
    "privateKeyPemPath": "/etc/relaylink/tls/automation-privkey.pem",
    "sessionLifetimeMinutes": 120,
    "maxPendingPairings": 8,
    "maxAuthorizations": 16
  }
}
```

配置校验与证书运维约束：

- **严格反序列化**：沿用 `ConfigurationLoader` 的 `UnmappedMemberHandling.Disallow`，未知字段直接报错。
- **强制回环绑定**：`listenAddress` 只接受 `127.0.0.1`；`0.0.0.0`、`::`、网卡 IP 或 `localhost` 在启动预检即拒绝，输出 `SECURITY` 诊断并按 `--check-config` 失败路径中止。
- **独立端口冲突校验**：覆盖 `tunnel.port`、`tunnel.dataPort`、`dashboard.port` 与所有已配置非授权通道端口（含禁用通道）。因既有 `ChannelPortSuggestion` 按协议分离且 UDP 时会清空保留集，自动化端口冲突检查必须独立执行。
- **证书容错与生命周期**：缺失、过期或私钥不匹配时只关闭自动化入口，不阻断 Server 其余功能。运维必须覆盖三项：(a) 推荐使用内部 CA 签发，或自签并带外核对 SPKI 摘要；(b) 建议有效期不少于 12 个月，到期前 30 天记 `SECURITY` 日志并在管理页显示剩余天数；(c) 证书轮换使所有 CLI 的 SPKI 固定失效，需逐台执行 `relaylink auth trust --reset` 重新核对（令牌绑定设备公钥，轮换后依然有效）。
- **重启激活与禁用语义**：开关与端口变更按重启生效，不做热更新。`automation.enabled=false` 只停止监听，**不吊销** `state.db` 中已有的授权与令牌；实质吊销必须在管理页显式撤销。
- **状态目录与示例同步**：自动化状态保存在配置目录 `automation/` 下，由 `SecretFilePermissions` 保证 `0600`/`0700` 或等价 ACL；`config/examples/server.example.json` 需与反序列化模型同步。

## 4. 通道与接入向导

管理页面在客户端与通道页签提供“为自动化创建接入通道”动作，避免管理员误关加密：

1. 管理员选择承载自动化的目标客户端（通常运行在服务端主机）。
2. 服务端生成通道草案：`targetHost=127.0.0.1`、`targetPort=automation.port`、`transportProtocol=tcp`、`applicationProtocol=raw`、`authorizedClientsOnly=true`、`endToEndEncryptionEnabled=true`、`securityGroupId=null`，不监听公网端口（同时受 `relayOnly` 约束）。
3. 管理员在**调用方客户端**（运维工作站 Agent）创建 `outboundMappings` 映射，`mappingId` 固定为 `<targetClientId>-<targetChannelId>`；创建前提是目标通道启用且为授权互访，且目标客户端已上线并登记 `E2eCertificateSha256` 指纹。

回环目标校验规则覆盖**三个入口**，防止把自动化端口暴露到非授权公网监听：

1. **通道保存时校验**：任何 `targetHost` 为回环地址且 `targetPort` 等于 `automation.port` 的通道，必须满足 `authorizedClientsOnly=true`、`endToEndEncryptionEnabled=true`、`applicationProtocol=raw`、`transportProtocol=tcp`。
2. **启动加载时校验**：与 `ConfigurationLoader` 组合校验并列执行，拒绝手工篡改后的配置文件。
3. **`automation.port` 变更时全量扫描**：修改 `automation.port` 时复查所有既有通道的回环目标，避免先建非授权通道再改端口绕过。

管理页面同时展示当前自动化入口端口、证书 SPKI 指纹与活动授权列表，便于带外核对。

## 5. 配对与令牌

### 5.1 设备键与标识

CLI 首次运行生成 EC P-256 密钥对，私钥只写入本机受保护存储。设备标识为公钥的 SHA-256 JWK thumbprint（RFC 7638 形状），服务端只保存指纹与公钥。同一主机不同用户目录视为不同设备。

### 5.2 配对流程

```mermaid
sequenceDiagram
    participant U as 操作员 / AI agent
    participant C as relaylink CLI
    participant A as automation 监听
    participant M as 管理页面
    U->>C: relaylink pair
    C->>A: POST /pairing/requests（主体、平台、scope、设备公钥）
    A-->>C: requestId + USER_CODE + 到期时间 + 证书指纹
    C-->>U: 显示 USER_CODE 与核对步骤（退出码 5）
    M->>M: 管理员核对 USER_CODE 与 scope
    M->>A: 批准（可缩小 scope 与有效期）
    U->>C: relaylink pair --wait
    C->>A: POST /pairing/requests/{id}/status（设备签名证明）
    A-->>C: approved
    C->>A: POST /pairing/requests/{id}/token（设备签名证明）
    A-->>C: 令牌 + scope + 到期时间
    C->>C: 固定证书指纹，令牌写入凭据库
```

核心规则：

- **一次性用户码**：8 位无歧义字符（显示为 `XXXX-XXXX`）、单次使用、缺省 10 分钟到期；用户码本身不构成凭据。错误输入 5 次锁定作废（`pairing_locked`）。
- **设备证明**：JWT 形状签名载荷，头含 `alg=ES256` 与 `jwk`，声明含 `requestId`、`instanceId`、`userCodeDigest`（SHA-256）、`iat`、`exp`、`jti`。采用 `X-RelayLink-Proof` 请求头（参照 RFC 9449 形状，但不使用 `DPoP` 头名，不宣称 RFC 9449 符合性）。`userCodeDigest` 参与签名确保拿到用户码的人无法代替设备领令牌。
- **单事务换令牌**：状态查询与换令牌均须设备证明，且 `jti` 进入有界重放缓存。换取在 `state.db` 单个写事务内完成「查状态 → 作废 → 签发」，防止不同 `jti` 并发换取签出多枚令牌；重复换取返回 `pairing_already_completed`。
- **配额与到期语义**：请求有效期自创建起 10 分钟（批准不延长），超时返回 `pairing_expired`。`approved` 但尚未换取的请求计入 `maxPendingPairings`，实际签发令牌后才转入 `maxAuthorizations`。拒绝后 CLI 收到终态 `pairing_denied`。
- **非源 IP 限流**：经授权互访到达的连接源地址恒为目标 Agent 拨号的 `127.0.0.1` 临时端口，故禁止按来源 IP 限流；改按「设备公钥指纹 + 主体名」限流，并对匿名 `/info` 与配对请求另设进程级全局上限，超限返回 `rate_limited` 与 `Retry-After`。
- **无刷新令牌**：令牌到期后须重新配对并人工批准（[ADR-0035](../adr/0035-ai-automation-over-peer-channel.md)），防止一次性授权变成永久授权。

### 5.3 令牌与逐请求证明

- **令牌存储**：32 字节随机值，只以明文返回一次；服务端只保存 `SHA-256` 摘要，scope 按令牌标识在服务端查表，支持即时撤销与收窄。
- **逐请求证明**：每次调用携带 `Authorization: Bearer <token>` 与 `X-RelayLink-Proof`。证明声明包含 `htm`（方法）、`htu`（路径与查询串，不含 scheme/host）、`ath`（令牌摘要的 base64url SHA-256）、`iat`、`exp`（不超过 60 秒）、`jti`、`instanceId` 与服务端证书指纹。
- **校验链**：TLS 完成 → 令牌存在且未过期未撤销 → 设备指纹绑定一致 → 证明签名有效 → `htm`/`htu`/`ath` 匹配 → `iat` 在 ±60 秒窗内 → `jti` 未重放 → scope 覆盖权限 → 审计放行。任一步失败立即拒绝，不降级。
- **有界重放缓存**：按令牌分桶（缺省每令牌 2048 条、90 秒 TTL），满时拒绝新请求而非淘汰旧记录。重启会清空进程内 `jti` 缓存（重启前后各 60 秒窗口内同一证明理论上存在有限重放可能）。
- **撤销持久化**：先在 `state.db` 落库成功再向管理员提示成功；撤销对下一次调用立即生效，且不中断已有通道业务连接。

### 5.4 状态持久化

配对请求、授权记录、变更申请与撤销标记存入 `automation/state.db`（SQLite WAL，`0600`），与只追加、按保留期裁剪的审计表分离。

- **清理策略**：终结配对请求（`expired`/`denied`/`completed`）保留 7 天；终态变更申请（`applied`/`rejected`/`cancelled`/`expired`）保留 90 天；已撤销授权记录保留 180 天。启动时与每日定时清理，失败记告警不阻断服务。
- **成套备份与单机约束**：`server.json`、`clients/`、`credentials/`、`automation/` 与两套自动化 PEM 必须成套备份还原；还原旧快照可能使已撤销授权复活，还原后必须在管理页面复核。`state.db`、进程内 `jti` 缓存与配置写锁均为单机单进程语义，不支持多实例 HA 部署。

#### 自动化实例标识必须持久化

既有 `ServerRuntime.InstanceId` 是每次进程启动生成的 `Guid.NewGuid()`、不持久化。若直接用作自动化锚点，服务端重启后所有 CLI 的固定校验与令牌证明都会全部失效。因此规定：

- 自动化面引入独立持久化标识 `automationInstanceId`，首次启用时生成并存入 `automation/state.db`，后续重启永不改变。
- 设备证明、令牌证明、profile 固定与 `/info` 返回一律使用 `automationInstanceId`；`ServerRuntime.InstanceId` 保持仅用于审计与 `/overview`。
- 若 `state.db` 丢失并重新初始化，`automationInstanceId` 随之变更，CLI 固定校验失败并要求重新配对（授权状态本就一并丢失，属正确行为）。

## 6. 自动化 API

### 6.1 版本与通用契约

- **路径前缀与版本头**：`/api/v1/automation`，不复用面向页面拼装的 `/api/v1`；请求头 `X-RelayLink-Api-Version: 1`（缺省按 1，不支持返回 `unsupported_api_version`，CLI 退出码 `9`）。
- **配对前 TLS 策略**：`/info` 与 `POST /pairing/requests` 尚无固定 SPKI，按标准 CA 链校验（内部 CA 预置时直接通过）；使用自签证书时，CLI 打印 SPKI 摘要并要求操作员带外核对后 `--accept-spki` 写入 profile。`/info` 返回的版本只用于行为选择，不用于安全决策；一切安全决策都在固定 SPKI 后的连接上完成。
- **响应与错误契约**：成功响应含 `requestId`，写操作另含 `auditStatus`（`recorded`/`pending`）与 `operationId`。分页沿用 `page`/`pageSize`（`pageSize` 上限 100）。失败响应统一格式：

```json
{
  "error": {
    "code": "scope_insufficient",
    "message": "自动化令牌不具备 clients.write 权限。",
    "retryable": false,
    "requestId": "1f0f4b1c-...",
    "details": { "required": "clients.write", "granted": ["clients.read"] }
  }
}
```

- **稳定错误码（22 个 HTTP 自动化码 + `automation_disabled`）**：`unauthenticated`、`proof_invalid`、`proof_replayed`、`token_expired`、`token_revoked`、`scope_insufficient`、`pairing_not_found`、`pairing_denied`、`pairing_expired`、`pairing_locked`、`pairing_already_completed`、`pending_capacity_exceeded`、`rate_limited`、`validation_failed`、`unknown_field`、`not_found`、`conflict`、`requires_change_request`、`change_request_not_approved`、`audit_unavailable`、`storage_unavailable`、`unsupported_api_version`、`automation_disabled`（详见 `contract/errors.json`）。

### 6.2 端点清单

| 方法 | 路径 | 证明 | scope | 级别 |
|---|---|---|---|---|
| GET | `/info` | 无 | — | 匿名 |
| POST | `/pairing/requests` | 无（限流） | — | 匿名 |
| POST | `/pairing/requests/{id}/status` | 设备签名 | — | 配对 |
| POST | `/pairing/requests/{id}/token` | 设备签名 | — | 配对 |
| DELETE | `/pairing/requests/{id}` | 设备签名 | — | 配对（取消自己未换取的配对请求） |
| GET | `/whoami` | 令牌 | — | A |
| GET | `/health` | 令牌 | `server.read` | A |
| GET | `/version` | 令牌 | `server.read` | A |
| GET | `/overview` | 令牌 | `server.read` | A |
| GET | `/clients` | 令牌 | `clients.read` | A |
| GET | `/clients/{clientId}` | 令牌 | `clients.read` | A |
| PATCH | `/clients/{clientId}` | 令牌 | `clients.write` | B |
| GET | `/clients/{clientId}/channels` | 令牌 | `channels.read` | A |
| PATCH | `/clients/{clientId}/channels/{channelId}` | 令牌 | `channels.write` | B |
| GET | `/clients/{clientId}/mappings` | 令牌 | `mappings.read` | A |
| DELETE | `/clients/{clientId}/mappings/{mappingId}` | 令牌 | `mappings.write` | B |
| GET | `/security-groups` | 令牌 | `security.read` | A |
| POST | `/security-groups` | 令牌 | `security.write` | B |
| PUT | `/security-groups/{id}` | 令牌 | `security.write` | B |
| DELETE | `/security-groups/{id}` | 令牌 | `security.write` | B（被引用时 `conflict`） |
| GET | `/audit` | 令牌 | `audit.read` | A |
| GET | `/history` | 令牌 | `history.read` | A |
| POST | `/change-requests` | 令牌 | 按类型 | C |
| GET | `/change-requests` | 令牌 | `changes.read` | A |
| GET | `/change-requests/{id}` | 令牌 | `changes.read` | A |
| DELETE | `/change-requests/{id}` | 令牌 | `changes.write` | B（撤销自己待批申请） |

说明：

- `/version` 为新增端点（`/api/v1/overview` 不含服务端产品版本）；`/overview` 对应需求中的服务端运行快照；`POST /security-groups` 独立支持安全组创建；客户端整体 `enabled` 影响全部通道，不在 B 类白名单内。
- 固定 scope 集合（14 个）：`server.read`、`clients.read`、`clients.write`、`channels.read`、`channels.write`、`mappings.read`、`mappings.write`、`security.read`、`security.write`、`audit.read`、`history.read`、`changes.read`、`changes.write`、`credentials.delete`（写 scope 隐含同名读 scope；`credentials.delete` 当前无端点，仅作未来受控路径保留）。`whoami` 不要求 scope。

### 6.3 B 类受控写入

- **字段白名单**：使用 `PATCH`，未列入字段一律 `unknown_field` 拒绝，避免既有整包 `PUT` 的隐式覆盖风险。可改字段仅限：`displayName`、`tags`、通道级 `enabled`、`maxConnections`、`maxPendingConnections`、`targetConnectTimeoutSeconds`、`udpIdleTimeoutSeconds`、安全组 `name` 与 `entries`。
- **锁定字段与自保护**：加密开关、`authorizedClientsOnly`、`transportProtocol`、`applicationProtocol`、`targetHost`、`targetPort`、`accessSecret`、`securityGroupId` 绑定不得经 B 类修改。且禁止通过自动化接口停用或删除承载自动化自身的接入通道或其映射（返回 `conflict` 要求改走管理页面），避免 CLI 自断链路。
- **锁、幂等与无变化跳过**：写入在 `ConfigurationWriteLock` 内执行；必须携带非空 UUID `Idempotency-Key`（同键不同载荷返回 `conflict`，同键重放返回首次结果），响应头带 `X-RelayLink-Operation-Id` 与 `X-RelayLink-Audit-Status`。若 `PATCH` 未实际改动任何字段，直接返回成功且跳过快照下发与连接撤销。

### 6.4 C 类结构性变更申请

```json
{
  "type": "channel.create",
  "target": { "clientId": "shanghai-01", "channelId": "sql-1433" },
  "payload": {
    "displayName": "上海 SQL",
    "listenAddress": "0.0.0.0",
    "listenPort": 21433,
    "targetHost": "127.0.0.1",
    "targetPort": 1433,
    "maxConnections": 50,
    "targetConnectTimeoutSeconds": 20,
    "authorizedClientsOnly": false,
    "endToEndEncryptionEnabled": true
  },
  "reason": "为上海节点新增 SQL 通道"
}
```

- **首期支持类型**：`client.create`、`client.delete`、`channel.create`、`channel.delete`、`mapping.create`、`channel.security`（仅覆盖既有 `PUT` 允许的 `EndToEndEncryptionEnabled`，修改 `AuthorizedClientsOnly` 仍需删通道重建）。`credential.delete` 已移除——凭据写入与删除永不经自动化接口，载荷含秘密字段即以 `validation_failed` 拒绝并写审计。
- **状态机与执行模型**：提交时立即复用编辑器校验但不落盘，通过后置 `pending`。状态流转：`pending → approved`、`approved → applying → applied`、`pending → rejected`、`approved → rejected`（允许放弃持续失败的申请）、`pending → cancelled`、`pending/approved → expired`（缺省 24 小时）。批准与拒绝只在管理页面进行，并展示“变更前 → 变更后”差异与不可回滚提示。
- **两段提交与启动对账**：配置与 `state.db` 分属不同存储，执行先置 `applying` 落库 → 写锁内写配置 → 置 `applied` 落库。若执行中崩溃，启动时扫描 `applying` 记录按 `(type, target)` 对账：目标已达期望则补落 `applied`，未达期望则回退 `approved` 并记失败原因由管理员决定重试或拒绝（不自动重试）。同一 `(type, target)` 存在未终结申请时新提交返回 `conflict`；`Idempotency-Key` 保证提交阶段幂等。

### 6.5 审计接入

新增事件类型复用 `AuditEvent` 与 SQLite 存储，`AuditEvent` 增加可空列 `AutomationGrantId` 与 `DeviceKeyThumbprint`（`ALTER TABLE` 增量迁移），`Actor` 记为 `automation:<主体名>`：

| 事件 | 时机 |
|---|---|
| `automation_pairing_requested` | 配对请求受理 |
| `automation_pairing_approved` / `automation_pairing_denied` | 管理页面决定 |
| `automation_pairing_expired` / `automation_pairing_locked` | 到期或错误次数超限 |
| `automation_token_issued` | 换取令牌成功 |
| `automation_token_revoked` | 管理页面撤销 |
| `automation_request` | 每次令牌调用（含只读），带 `outcome` 与 `reasonCode` |
| `automation_change_requested` / `_approved` / `_rejected` / `_applying` / `_applied` / `_failed` | C 类全生命周期 |

- **写操作审计门槛**：B 类写入与 C 类申请首次将 [ADR-0013](../adr/0013-sqlite-audit-gate.md) 的放行门槛扩展到配置写入——审计存储不可用时拒绝执行并返回 `audit_unavailable`（HTTP `503`）；只读请求放行并记文件日志告警。
- **只读审计合并**：同一令牌、同一「方法 + 路径」在 60 秒窗口内的重复读取合并为一条记录（含端点、计数与首末时间）；每令牌默认读上限 600 次/分钟，超限返回 `rate_limited`。

## 7. 命令行程序（`relaylink` CLI）

### 7.1 结构与子命令

单一自包含可执行程序 `relaylink`（`src/RelayLink.Cli`，发布覆盖 Windows/Linux/macOS × x64/arm64）：

```text
relaylink pair [--wait] [--scope <s>]... [--subject <name>]
relaylink pair status|cancel
relaylink auth whoami|logout|profiles|trust --reset
relaylink doctor
relaylink server health|overview|version
relaylink clients ls|get
relaylink clients set <clientId> --display-name <v> --tag <v>...
relaylink channels ls|get|set
relaylink mappings ls|rm
relaylink security-groups ls|create|set|rm
relaylink audit ls
relaylink history show
relaylink changes submit|ls|get|cancel
relaylink skill install --host <host> [--force]
```

### 7.2 入口发现与 Profile

1. 显式 `--entry` 或 profile 中的 `entry.tcp=host:port` 优先；
2. 否则查询本机 Agent `http://127.0.0.1:<dashboardPort>/api/v2/mappings`（缺省 `dashboardPort=18081`），按 `targetClientId` + `targetChannelId` 匹配自动化通道的 `localAddress`；
3. 均不可用时以退出码 `8` 失败。

Profile 字段固定：`name`、`entry`（可选）、`dashboardPort`、`automationInstanceId`（持久化实例标识）、`spkiSha256`、`grantId` 与令牌指针。存在多个 profile 且未传 `--profile` 时直接报错，不自动猜测。

### 7.3 全局选项、退出码与安全性

- **全局选项**：`--profile`、`--json`、`--dry-run`、`--yes`、`--timeout`、`--verbose`、`--api-version`。
- **JSON 契约**：`--json` 输出固定为 `{"schemaVersion":1,"requestId":"...","data":{...}}` 或 `{"schemaVersion":1,"error":{...}}`。
- **退出码**：`0` 成功、`2` 用法错误、`3` 未授权或未配对、`4` scope 不足、`5` 需要人工批准、`6` 服务端业务拒绝、`7` 审计或存储不可用、`8` 网络或证书固定失败、`9` 版本不兼容。
- **凭据存储**：优先系统凭据库（Windows DPAPI/凭据管理器、macOS Keychain、Linux libsecret），回退受保护文件（Windows ACL / Unix `0600`，目录 `0700`）并在 `--json` 的 `warnings` 数组告警。
- **证书固定与重试**：配对时固定 SPKI SHA-256 与 `automationInstanceId`；不匹配硬失败退出 `8` 并提示 `relaylink auth trust --reset`。非 TTY 不阻塞确认（退出 `5`，除非 `--wait`）。`--dry-run` 只做校验与计划展示。仅对 GET 与幂等写重试（上限 3 次、指数退避）。
- **输出编码与秘密保护**：重定向标准输出/错误使用无 BOM UTF-8。人读输出不得含令牌、设备私钥或秘密；`USER_CODE` 仅在配对发起时在固定标记行和 `--json` `data.userCode` 显示一次，不落盘日志。

## 8. Skill 合约

目录 `skills/relaylink-admin/` 随 CLI 分发：

```text
skills/relaylink-admin/
├── SKILL.md
├── reference/commands.md
├── reference/scopes.md
├── reference/change-requests.md
└── scripts/relaylink.mjs        # 仅转发参数并读取 --json 输出（依赖 Node.js）
```

`SKILL.md` 元数据声明 `name`、`description`、允许的 CLI 版本区间与自动化 API 版本，并约定六条提示层约束：

1. 只能调用 `relaylink`，不得直连 HTTP 或自行实现 TLS/固定证书/令牌/配对。
2. 只解析 `--json` 输出，不读取凭据库、设备私钥、服务端配置或日志原件。
3. 版本不匹配时停止并提示升级，不降级、不改用手工 HTTP。
4. 收到退出码 `4` 时停止并说明如何申请 scope，不得改参数重试。
5. C 类变更先 `--dry-run` 展示计划并经人工确认后再提交，批准前只报告 `changeRequestId` 与待批准状态。
6. 输出出现疑似秘密字段立即停止并报告异常，不写文件。

**提示层边界声明**：这六条约束无法在操作系统层面阻止宿主 agent 绕过 skill；验收覆盖交付物内容审查与至少两种具名宿主中的受控示范执行，残余风险保留在 §12 威胁矩阵中。`scripts/relaylink.mjs` 要求宿主机安装 Node.js；`relaylink skill install --host <host>` 仅做目录复制并提示重启宿主。

## 9. SDK 分层与多语言基线

### 9.1 分层

```mermaid
flowchart TB
    app[第三方应用] --> dp[数据面]
    app --> mp[有限管理面]
    dp --> entry[入口解析]
    entry --> api[Agent v2 只读 API<br/>127.0.0.1]
    dp --> tcp[TCP / UDP 业务连接]
    mp --> auto[自动化 API]
    auto --> approval[人工批准队列<br/>管理页面]
```

两层独立使用：仅需要数据面的应用无需配对、令牌或接触自动化 API。

### 9.2 契约来源

仓库 `contract/` 提供语言无关的单一真相源：

- `contract/automation-api.openapi.json` — 自动化 API OpenAPI 3.1 描述
- `contract/entry-descriptor.schema.json` — 入口描述与 Agent 状态视图定义
- `contract/errors.json` — 错误码与退出码映射
- `contract/conformance/` — 语言无关行为用例，各语言直接读取同一批 JSON 运行校验

数据面全部手写（轻量 socket 语义，避免生成层体积与漂移）；管理面客户端可基于 OpenAPI 生成骨架并包薄封装。

### 9.3 数据面设计

- **入口解析**：显式配置优先；否则读本机 Agent `http://127.0.0.1:<dashboardPort>/api/v2/mappings`（缺省 `18081`）按 `targetClientId`/`targetChannelId` 匹配**授权互访入口**，多 profile 命中时要求显式指定 `profileId`。**普通代理入口无法自动发现，必须显式配置**（Agent 视图不含通道 `ListenAddress`/`ListenPort`）。
- **TCP / UDP / HTTP 语义**：TCP 支持单连接、`connectTimeout`、`idleTimeout`、单向半关闭与取消，不内置隐藏连接池或自动重连；UDP 单 socket 绑定收发，保留报文边界并在超出 `maxDatagramBytes`（`65507`）时明确报错；HTTP 只提供入口基址、scheme 与预期 Host/Origin 约束，由应用自备 HTTP 客户端发起请求。
- **统一错误码**：`entry_unavailable`、`entry_not_found`、`tunnel_rejected`、`target_connect_failed`、`timeout`、`configuration_drift`、`invalid_usage`（对应 `EntryUnavailable` 等语言惯用异常，见 [SDK 说明](../../sdk/README.md)）。
- **明确不做**：协议帧（`NTP1`）、多路复用、打洞、VPN、密钥缓存、自动重连循环。

### 9.4 语言与版本基线

| 语言 | 最低版本 / 目标 | 依赖策略 |
|---|---|---|
| C#/.NET | `netstandard2.0` + `net8.0`（及 `net10.0`） | 仅 BCL，**不得引用 `RelayLink.Protocol`** |
| Java | 17 (LTS) | 仅 JDK，不引入 Netty |
| Python | 3.9 | 仅标准库 |
| TypeScript/Node | Node 20 | 仅内置模块，随包附类型声明 |
| Go | 1.22 | 仅标准库 |
| Rust | 1.75 (edition 2021) | 不引入 async 运行时，同步 `std::net` |

### 9.5 有限管理面

- **三个动作**：`registerClient`、`registerChannel`、`requestAccess`（均属 C 类变更申请；通道更新属 CLI `channels set` B 类直写）。
- **首期语言边界**：由于每次调用须使用设备私钥做 ES256 签名，且其余五种语言受零外部依赖约束无法直接读取系统凭据库（DPAPI/Keychain/libsecret），**首期仅承诺 C#/.NET 提供管理面**（复用 `RelayLink.AutomationClient`），其余五种语言首期仅提供数据面；二期扩展路径（跨语言凭据格式、调用 `relaylink` 子进程或本机 sidecar）需另立 ADR。
- **无密钥分发**：配对仍在 CLI（`relaylink pair`）完成；批准后只返回客户端 ID、通道 ID 与申请 ID，**绝不返回客户端密钥**。完整上线仍需管理员下载配置 → 安装启动 Agent → 登记指纹 → 建映射。SDK 申请列表只返回本设备提交的记录。

### 9.6 平台矩阵

| 平台 | 支持 | 备注 |
|---|---|---|
| Windows x64 / arm64 | 是 | Windows 10 1809+、Server 2019+ |
| Linux x64（glibc） | 是 | Ubuntu 22.04+、Debian 12+、RHEL 9+ |
| Linux x64 / arm64（musl） | 是 | Alpine 3.18+；Rust 需 `*-musl` 目标 |
| macOS x64 / arm64 | 是 | macOS 12+ |

## 10. 代码归属

| 内容 | 位置 |
|---|---|
| 自动化配置段、监听、配对、令牌、证明校验、C 类状态机 | `src/RelayLink.Server/Automation/` 与 `AutomationEndpoints.cs` |
| CLI | `src/RelayLink.Cli/` |
| 自动化客户端库（CLI 与 .NET SDK 管理面共用） | `src/RelayLink.AutomationClient/` |
| .NET SDK 数据面 | `src/RelayLink.Sdk/` |
| 其它五语言 SDK 数据面 | `sdk/java`、`sdk/python`、`sdk/typescript`、`sdk/go`、`sdk/rust` |
| 契约与一致性用例 | `contract/` |
| agent skill | `skills/relaylink-admin/` |
| 管理页面授权面板与变更审批面板 | `src/RelayLink.AdminWeb/src` |

仓库 `Directory.Build.props` 全局将 `TargetFramework` 设为 `net10.0`，而 `RelayLink.Protocol` 未多目标化，因此多目标面向 `netstandard2.0` 的 `RelayLink.Sdk` 不得引用 `RelayLink.Protocol`，仅依赖 BCL 并自带轻量入口描述类型。

## 11. 故障与失效

| 情形 | 行为 |
|---|---|
| 自动化未启用（新服务端、开关关闭） | 端口无监听，CLI 无法在 TCP 层区分开关关闭与服务未启，统一退出码 `8` 并提示排查两类原因 |
| 旧服务端（无 automation 端口） | TCP 连接被拒，同样退出码 `8`（`9` 仅用于连得上且 `/info` 版本不兼容） |
| 证书缺失、过期或私钥不匹配 | 自动化入口失败关闭并记 `SECURITY` 日志，Server 其余功能正常；CLI 退出码 `8` |
| 配对请求过期 | CLI 收到 `pairing_expired` 终态，退出码 `5`，提示重新发起 |
| 待批准容量满 | 新请求 `pending_capacity_exceeded`；不影响已有授权与连接 |
| 令牌到期或撤销 | 下一次调用 `token_expired` / `token_revoked`，退出码 `3`；已有业务连接不受影响 |
| 设备时间漂移 | 证明 `iat` 超窗拒绝，错误信息返回服务端当前时间 |
| 证明重放 | `proof_replayed`，写审计，不计入限流额度 |
| 审计存储不可用 | 写与申请 `audit_unavailable`（退出码 `7`），只读取数据并告警 |
| 配置写锁被占用 | 请求排队，受 `--timeout` 约束；超时返回 `retryable: true` |
| 服务端在 C 类 `applying` 中崩溃 | 启动时按 `(type, target)` 对账：已达期望补落 `applied`，否则回退 `approved` 并记失败原因（不自动重试） |
| 服务端重启 | 授权、令牌摘要与撤销从 `state.db` 恢复；进程内 `jti` 缓存与限流计数清空 |
| 手工还原旧备份 | `state.db` 回退可能使已撤销授权复活；还原后必须在管理页面复核撤销 |
| 自动化 TLS 证书轮换 | 所有 CLI 须执行 `auth trust --reset` 重新固定 SPKI；令牌本身不受影响 |
| 客户端离线 | 沿用既有语义：返回成功并标注“客户端离线，将在下次连接时下发” |
| CLI 与本机 Agent 均不可用 | 数据面返回 `entry_unavailable`，应用自行决定重试 |

匿名 `/info` 不要求证明，是让 CLI 在配对前探测版本与 `automationInstanceId` 的必要折中（仅暴露非敏感元信息）。

## 12. 安全后果

| 威胁 | 对策 | 残余风险 |
|---|---|---|
| 服务端主机本地进程冒充自动化端点 | automation 监听独立 TLS + SPKI 固定 + 配对时人工核对指纹 | 管理员不核对指纹时仍可能被误导 |
| 服务端主机本地进程抢占端口 | 仅绑 loopback + 独占绑定 + 启动记录占用者 | 端点停机期间同主机进程可占位；依赖 SPKI 固定使冒名失败 |
| 同主机进程对配对面 DoS | 按「设备指纹 + 主体名」限流 + 进程级全局上限 + 管理页告警 | 容量占满时合法配对同样失败，需管理员清理 |
| CLI 主机本地进程观察第 1 跳 loopback | 无传输层保护；依赖 loopback 边界与访问密钥 | 明文可见可干扰；要求运维工作站为单用户主机 |
| 令牌复制到另一台机器 | 令牌绑定设备公钥，逐请求需设备签名证明 | 设备私钥失窃等同设备失陷，依赖本机凭据库与及时撤销 |
| AI agent 越权写配置 | scope 白名单 + C 类强制人工批准 + 全量审计 | 获批 B 类写入无二次确认，依赖审计与撤销 |
| 宿主 agent 无视 `SKILL.md` 约束 | 交付物审查 + 受控宿主示范验收 | 提示层约束不能强制拦截；价值在于降低误用概率 |
| 自动化通道误配成公网监听 | 创建向导强制组合 + 保存/启动/改端口三处校验 | 停机手工篡改并跳过启动校验时靠审计与 `SECURITY` 日志兜底 |
| 禁用入口后旧授权仍有效 | 文档明确“禁用不吊销授权” | 误将禁用当吊销；重新启用后未过期令牌立即可用 |
| 令牌或用户码进日志/历史 | 令牌仅响应一次，用户码仅配对发起显示一次 | 用户自行保存 `--json` 输出属操作责任 |
| 只读调用放大审计体积 | 60 秒窗口按「方法 + 路径」合并 + 每令牌 600 次/分上限 | 高频跨端点读取仍较多；窗口内崩溃丢计数以文件日志补记 |
| 第三方 SDK 泄露通道凭据 | SDK 不持有任何中继密钥，只连入口 | 入口可达性仍需网络与通道授权边界保护 |

本设计不改变 RelayLink 既有信任模型：普通代理仍无传输加密，端到端互访由两端 Agent 内层 TLS 保护；自动化通道只是额外受控管理面。

## 13. 兼容性

- 不修改 `NTP1` 帧、`ProtocolConstants.Version`、快照字段与既有管理 API。
- 旧服务端没有 automation 端口，CLI 收到连接拒绝统一返回退出码 `8`（诊断中列为可能版本过旧），`9` 仅用于 `/info` 返回不兼容版本。数据面 SDK 仅依赖 Agent v2 API，不受影响。
- `automation` 配置段默认关闭，`AuditEvent` 两列通过 `ALTER TABLE` 增量迁移；自动化 API 承诺同主版本向后兼容，新增字段不改语义。
- `schemaVersion`、文档版本、线协议版本、SDK 版本各自独立递增。

## 14. 建议实现顺序

每一步均可独立构建、测试与合入：

1. 配置段、启动预检、审计列迁移、端口冲突校验、三处回环校验与管理页面只读展示。
2. 配对全链路（设备键、用户码、管理页批准、单事务换令牌、设备指纹限流与锁定、审计事件）。
3. 令牌与逐请求证明、`whoami`、只读端点（含 `/version`）、scope 模型与只读审计合并。
4. B 类 `PATCH` 写入、幂等键、审计门禁与自动化通道自保护。
5. C 类变更申请状态机（含 `applying` 与启动对账）及审批面板。
6. `relaylink` CLI（入口发现、profile、凭据库、SPKI 固定、全部子命令、退出码、`--json`、`--dry-run`）。
7. `skills/relaylink-admin/` 目录、包装脚本与两种具名宿主全链路示范。
8. `contract/` 契约、一致性用例与 `.NET` SDK 数据面。
9. Python、TypeScript、Java、Go、Rust SDK 数据面与各语言 CI 接入。
10. `.NET` SDK 管理面（复用 `RelayLink.AutomationClient`）、发布流水线与校验和。

## 15. 验证要点

按需求 A108–A119 取证，核心边界包括：

- 传输边界：`listenAddress` 仅 `127.0.0.1`、拒绝非回环与明文 HTTP。
- 端到端前提三类负例：新建非授权通道指回环端口、手工改配置重启、先建通道再改 `automation.port`。
- 配对计时与并发：用户码到期、5 次错码锁定、批准后超时换取被拒、重复换取被拒、双 `jti` 并发换取只签一枚、批准扩 scope 被拒。
- 令牌与重启：令牌跨机复制被拒、时间漂移拒、`jti` 重放拒、撤销即时生效与落库失败不假成功、重启状态恢复。
- 审计与脱敏：导出落库核对，逐值扫描服务端与 CLI 日志确认零泄漏（令牌、用户码、设备私钥）。
- SDK 一致性与跨平台：六语言运行同一批 `contract/conformance/` 用例并确认零 `NTP1` 帧；Linux/macOS/musl 结论来自对应平台实际运行。

## 16. 关联

- [需求 REQ-001P](../requirements/2026-11-05-ai-automation-and-sdk.md)
- [ADR-0035：自动化接入经既有加密互访通道并强制控制台授权](../adr/0035-ai-automation-over-peer-channel.md)
- [ADR-0036：第三方 SDK 只面向入口，不开放中继协议](../adr/0036-third-party-sdk-over-entries.md)
- [技术实现文档](technical-design.md)、[Agent 安全互访设计](agent-to-agent.md)、[审计与流量设计](audit-and-traffic.md)
- [SQLite 审计与放行门槛 ADR-0013](../adr/0013-sqlite-audit-gate.md)、[本机写会话 ADR-0034](../adr/0034-agent-local-write-session.md)
