# 贡献指南

欢迎参与 RelayLink 开发与文档维护。提交变更前请先阅读项目介绍与协作规范，确保实现、文档与验证口径保持一致。

## 1. 开始之前

- 阅读 [README.zh-CN.md](README.zh-CN.md)（或英文版 [README.md](README.md)）与 [文档索引](docs/README.md)，了解当前已实现能力与明确边界。
- 根据任务阅读对应的需求、技术设计与架构决策记录（ADR）。
- 遵循 [目录规划](docs/development/repository-layout.md)（DEV-001）与 [文档管理规则](docs/development/documentation-policy.md)（DEV-002）。

## 2. 分支与提交规范

- 使用短期主题分支（如 `feat/tcp-relay`、`fix/session-cleanup`、`docs/protocol`），保持 `main` 分支可审阅。
- 提交信息建议使用约定式前缀：`feat:`、`fix:`、`docs:`、`test:`、`chore:`，清晰说明具体变更。
- 每个提交或 PR 聚焦一个完整、内聚的问题；涉及关键架构取舍时，在文档中链接对应 ADR 或新增 ADR。

## 3. 本地构建与全量校验

提交前应按改动范围运行完整本地校验。PowerShell 环境可直接执行 `pwsh ./scripts/test.ps1`（参见 [scripts/test.ps1](scripts/test.ps1)），也可在 Linux / macOS / Windows 终端按 [GitHub Actions 流水线](docs/development/ci.md)（[ci.yml](.github/workflows/ci.yml)）分段执行：

### .NET 10 服务端、Agent 与 SDK

```bash
dotnet restore RelayLink.slnx --configfile NuGet.Config
dotnet build src/RelayLink.Sdk/RelayLink.Sdk.csproj --configuration Release --no-restore
dotnet test tests/RelayLink.UnitTests/RelayLink.UnitTests.csproj --configuration Release --no-restore -p:SkipAdminWebBuild=true
dotnet test tests/RelayLink.IntegrationTests/RelayLink.IntegrationTests.csproj --configuration Release --no-restore -p:EnablePeerTlsTests=true -p:SkipAdminWebBuild=true
```

### 前端（AdminWeb 与 AgentWeb）

```bash
pnpm --dir src/RelayLink.AdminWeb install --frozen-lockfile
pnpm --dir src/RelayLink.AdminWeb typecheck
pnpm --dir src/RelayLink.AdminWeb test
pnpm --dir src/RelayLink.AdminWeb build
pnpm --dir src/RelayLink.AdminWeb format:check

pnpm --dir src/RelayLink.AgentWeb install --frozen-lockfile
pnpm --dir src/RelayLink.AgentWeb build
pnpm --dir src/RelayLink.AgentWeb test
pnpm --dir src/RelayLink.AgentWeb format:check
```

### 产品网站与多语言 SDK / Skill

```bash
npm --prefix website ci
node scripts/build-website.mjs
npm --prefix website test

node --check skills/relaylink-admin/scripts/relaylink.mjs

npm --prefix sdk/typescript ci
npm --prefix sdk/typescript test
python3 -m unittest discover -s sdk/python/tests -v
(cd sdk/go && go vet ./... && go test -v ./...)
cargo test --manifest-path sdk/rust/Cargo.toml
```

Java SDK 一致性校验可编译并运行 `sdk/java/src/main/java/com/relaylink/sdk/*.java` 与 `sdk/java/src/test/java/com/relaylink/sdk/ConformanceRunner.java`。最后执行空白与换行检查：

```bash
git diff --check
```

## 4. 文档、编码与同步要求

- **文件编码与换行**：仓库内所有 Markdown 与源码文件均采用 **UTF-8（无 BOM）** 与 **LF** 换行；文件名使用稳定的英文小写短横线格式（kebab-case）。
- **中英文文档同步**：仓库权威设计、需求与规则文档位于 `docs/`，正文使用简体中文；站点英文原生翻译位于 `website/en/`，不得包含未翻译的中文字符，且相对路径须与对应中文源文件所在目录一致。
- **行为与示例同步**：协议、配置 schema、默认值、超时、统计口径或部署行为发生变化时，应在同一个提交或 PR 中同步更新相关文档、[config/examples](config/examples/) 脱敏示例与测试。
- **事实口径边界**：不得将 `Draft` / `Proposed` 规划项或“计划支持”写成“已经支持”，不得将未实际执行的测试或目标环境验收写成已通过。

## 5. 安全与脱敏规则

- 严禁向代码、文档、示例配置、测试夹具或截图中提交任何真实密钥、证书私钥、数据库密码、客户端凭据、真实部署配置、真实公网/内网部署 IP、云主机实例 ID 或业务/SQL 载荷。
- 本地手工联调与临时验收生成的配置、密钥和状态文件应保存在已被 `.gitignore` 忽略的 `.local/` 目录中，切勿提交到版本库。

## 6. Pull Request 提交要求

- 说明要解决的问题、最终实现行为、实际运行的验证命令与覆盖范围，以及明确的已知限制或未验证环境。
- 涉及模块职责调整、跨端协议兼容或安全边界变化时，附上对应需求、技术设计与 ADR 链接。
- 参考：[目录规划](docs/development/repository-layout.md)、[文档管理规则](docs/development/documentation-policy.md)、[CI 说明](docs/development/ci.md)。
