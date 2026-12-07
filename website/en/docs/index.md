# Documentation Index

`docs/` is the single canonical source of maintained repository documentation. Below is the categorized index covering requirements, research and technical designs, Architecture Decision Records (ADRs), development and CI specifications, operations guides, release notes, and verification evidence.

## 1. Requirements (`REQ-001A`–`REQ-001R`)

See also the dedicated [Requirements Index](requirements/README.md).

| Document | ID | Status | Scope |
|---|---|---|---|
| [Core Requirements](requirements/2026-09-15-core-requirements.md) | REQ-001A | Accepted | Project goals, core capabilities, SQL access, non-functional requirements, and A01–A17 |
| [Agent Capabilities Requirements](requirements/2026-09-17-agent-capabilities.md) | REQ-001B | Accepted | Authorized peer access, local entries, Windows installer, and A18–A28 |
| [Runtime, Admin & Audit Requirements](requirements/2026-09-18-runtime-and-audit.md) | REQ-001C | Accepted | Control/data separation, traffic history, admin security, audit, and A28–A41 |
| [Cross-Platform Agent Requirements](requirements/2026-09-20-cross-platform-agents.md) | REQ-001D | Accepted | Linux and macOS Agents and A42–A45 |
| [Client Deletion & Tagging Requirements](requirements/2026-09-21-client-management.md) | REQ-001E | Accepted | Client deletion, client/channel multi-tags, list filtering, and A46–A48 |
| [Agent Local Read-Only HTTP API Requirements](requirements/2026-09-21-agent-local-http-api.md) | REQ-001F | Done | Loopback read-only HTTP API sharing the status-page port and A49–A50 |
| [Optional Peer Encryption Requirements](requirements/2026-09-22-optional-peer-encryption.md) | REQ-001G | Done | Default-encrypted peer channels, optional plaintext direct copy, and A51–A53 |
| [Windows Agent Installation & Dependency Requirements](requirements/2026-09-22-windows-agent-installation.md) | REQ-001H | Accepted | Server 2012 R2 baseline, dependency check wizard page, compatible service scripts, and A54–A57 |
| [Server Docker Compose Deployment](requirements/2026-09-23-server-docker-deployment.md) | REQ-001I | Accepted | Linux Server one-command Compose startup, persistence, security boundaries, and A58–A60 |
| [Multi-Server Agent Requirements](requirements/2026-09-28-multi-server-agent.md) | REQ-001J | Draft | Per-server profile isolation, pre-start migration, local UI management, and A61–A71 |
| [Logging & Diagnostics Requirements](requirements/2026-09-30-logging-and-diagnostics.md) | REQ-001K | Accepted | Server/Agent file logging, explicit rejection reasons, redaction boundaries, and A72–A74 |
| [UDP Forwarding Requirements](requirements/2026-10-05-udp-forwarding.md) | REQ-001L | Draft | Public/peer unicast UDP forwarding, resource bounds, and A75–A79 |
| [Website Multi-Page Refactor](requirements/2026-10-05-website-multipage.md) | REQ-001M | Accepted | Concise home page, guide/docs/release lists and detail pages, and A80–A84 |
| [HTTP/HTTPS Reverse Proxy](requirements/2026-10-12-http-reverse-proxy.md) | REQ-001N | Accepted | Public and encrypted-peer HTTP/HTTPS, target Agent Host/Origin policies, and A85–A91 |
| [AI Automation & Server Management SDK](requirements/2026-11-05-ai-automation-and-sdk.md) | REQ-001P | Draft | AI skill/CLI/API over encrypted peer channel with console approval, six-language data-plane SDKs, and A108–A119 |
| [Remove Agent Local UI "Connection Methods" Menu](requirements/2026-11-28-remove-agent-connection-menu.md) | REQ-001Q | Accepted | Remove quick-connect menu from raw TCP peer entries while preserving address copy and Web links, A120–A122 |
| [Server & Agent Update Notification and Controlled Download](requirements/2026-11-28-update-notification-and-distribution.md) | REQ-001R | Draft | GitHub release checks, controlled Agent download via Server, external upgrade command, top banner, and A123–A134 |

## 2. Research & Technical Design (`RES-001` / `DES-001`–`DES-012`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [Update Notification & Distribution Research](research/update-notification-and-distribution.md) | RES-001 | Draft | Version injection gaps, default public upstream `LazyWorkshopCreate/RelayLink`, GitHub API rules, and distribution selection |
| [Technical Design](design/technical-design.md) | DES-001 | Draft | Overall architecture, wire protocol, configuration, state machines, and failure handling |
| [Agent-to-Agent Security Design](design/agent-to-agent.md) | DES-002 | Draft | Authorized peering, inner TLS, and protocol increments |
| [Audit & Traffic Design](design/audit-and-traffic.md) | DES-003 | Draft | SQLite audit admission gate, minute traffic aggregation, migration, and acceptance |
| [Multi-Server Agent Design](design/multi-server-agent.md) | DES-004 | Draft | Multi-server runtime isolation, pre-start config migration, and local UI management |
| [Logging & Diagnostics Design](design/logging-and-diagnostics.md) | DES-005 | Accepted | Shared Serilog library, rotation/retention, error frame compatibility, and diagnostic correlation |
| [UDP Forwarding Design](design/udp-forwarding.md) | DES-006 | Draft | Datagram framing, per-source session isolation, protocol v4, and deployment boundaries |
| [Website Multi-Page Design](design/website-multipage.md) | DES-007 | Draft | Static page generation, content catalog, routing, and bilingual handling |
| [HTTP Reverse Proxy Design & YARP Evaluation](design/http-reverse-proxy.md) | DES-008 | Draft | Target Agent YARP/Kestrel virtual hosts, Host/Origin policy, and status reporting |
| [AI Automation & Third-Party SDK Design](design/ai-automation-and-sdk.md) | DES-010 | Draft | Loopback HTTPS automation surface, pairing & device-bound tokens, CLI/Skill contract, and six-language SDK baselines |
| [Peer Direct P2P & Relay Fallback](design/peer-direct-and-relay.md) | DES-011 | Implemented | Encrypted QUIC direct, plaintext ICE-TCP direct, STUN/probe budgets, lease restart recovery, and same-mode relay fallback |
| [Update Notification & Controlled Download Design](design/update-notification-and-distribution.md) | DES-012 | Draft | SemVer injection, v5 incremental protocol compatibility, single-flight cache, port-7444 atomic lease transfer, and banner UX |

## 3. Architecture Decision Records (`ADR-0001`–`ADR-0044`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [Independent TCP Tunnels](adr/0001-independent-tcp-tunnels.md) | ADR-0001 | Proposed | Initial independent data-tunnel trade-offs |
| [Runtime Channel Configuration](adr/0002-runtime-channel-configuration.md) | ADR-0002 | Superseded | Historical listener updates and config push decision (superseded by ADR-0009) |
| [Traffic History Persistence](adr/0003-traffic-history-persistence.md) | ADR-0003 | Superseded | Historical JSONL traffic snapshot approach (superseded by ADR-0010) |
| [Standalone Admin Web](adr/0004-standalone-admin-web.md) | ADR-0004 | Accepted | React/Vite AdminWeb project hosted by Server |
| [Agent-to-Agent TLS](adr/0005-agent-to-agent-tls.md) | ADR-0005 | Superseded | Server-coordinated peering (cert registration and mandatory inner TLS superseded by ADR-0011 and ADR-0016) |
| [Agent-Owned Access Ports](adr/0006-agent-owned-access-ports.md) | ADR-0006 | Accepted | Local port selection, persistence, status reporting, and read-only page |
| [Embedded Agent Trust CA](adr/0007-embedded-agent-trust-ca.md) | ADR-0007 | Accepted | Embedded Base64 CA trust material in downloaded Agent configs and legacy compatibility |
| [Separated Control & Raw Data](adr/0008-separated-control-and-raw-data.md) | ADR-0008 | Accepted | Dedicated data port, single-use bind, raw public TCP copy, and security trade-offs |
| [Revoke Connections on Channel Change](adr/0009-revoke-connections-on-channel-change.md) | ADR-0009 | Accepted | Revoke pending and active connections per channel or mapping on actual config change |
| [SQLite Minute Traffic History](adr/0010-sqlite-minute-traffic-history.md) | ADR-0010 | Accepted | Per-minute aggregation, peer traffic accounting, and 90-day retention |
| [Client-Level E2E Identity](adr/0011-client-level-e2e-identity.md) | ADR-0011 | Accepted | Automatic Agent reporting, TOFU pinning, and rejection of legacy per-channel fingerprint fields |
| [Application Security Groups](adr/0012-application-security-groups.md) | ADR-0012 | Accepted | Source IP/CIDR filtering on public channels and revocation on rule changes |
| [SQLite Audit Gate](adr/0013-sqlite-audit-gate.md) | ADR-0013 | Accepted | Durable audit persistence before admitting logins or connections, query API, and fail-closed behavior |
| [Linux Agent](adr/0014-linux-agent.md) | ADR-0014 | Accepted | Self-contained Linux release, systemd hosting, and peering to access AdminWeb |
| [macOS Agent](adr/0015-macos-agent.md) | ADR-0015 | Accepted | Intel/Apple Silicon self-contained builds and `launchd` hosting |
| [Optional Peer Traffic Encryption](adr/0016-optional-peer-traffic-encryption.md) | ADR-0016 | Accepted | Per-channel choice of inner TLS or authenticated plaintext copy |
| [Windows Agent Framework-Dependent Distribution](adr/0017-windows-agent-framework-dependent.md) | ADR-0017 | Superseded | Original framework-dependent-only distribution decision (superseded by ADR-0019) |
| [Agent Multi-Server Isolation](adr/0018-agent-multi-server-isolation.md) | ADR-0018 | Proposed | Per-profile isolation of sessions, state, and local management |
| [Dual Windows Agent Distribution](adr/0019-dual-windows-agent-distribution.md) | ADR-0019 | Superseded | Dual self-contained/framework-dependent builds (install directory layout superseded by ADR-0020) |
| [Flat Windows Agent Installation Layout](adr/0020-flat-windows-agent-installation.md) | ADR-0020 | Accepted | Root install folder cleanup, legacy subdir migration, and `ProgramData` separation |
| [Standalone Agent Web](adr/0021-standalone-agent-web.md) | ADR-0021 | Accepted | React/Vite Agent local UI and static asset hosting |
| [Import-Only Agent Profile Changes](adr/0022-import-only-agent-profile-changes.md) | ADR-0022 | Accepted | JSON import for adding/updating server profiles, identity preservation, and per-profile reconnect |
| [Persistent Agent Profile Disable](adr/0023-persistent-agent-profile-disable.md) | ADR-0023 | Accepted | Persisting disabled server profiles across restarts and re-enabling |
| [UDP Over Independent Tunnels](adr/0024-udp-over-independent-tunnels.md) | ADR-0024 | Proposed | UDP-over-TCP trade-offs and compatibility |
| [v3 Client Compatibility](adr/0025-v3-client-compatibility.md) | ADR-0025 | Accepted | Non-breaking incremental retention of v3 TCP with per-session UDP version isolation |
| [HTTP Proxy Over TCP Tunnels](adr/0026-http-proxy-over-tcp-tunnels.md) | ADR-0026 | Accepted | Target-Agent HTTP handling with public TLS passthrough and encrypted peer tunneling |
| [Agent Local Management Token](adr/0027-agent-local-management-token.md) | ADR-0027 | Superseded | Former local write token requirement (superseded by ADR-0034) |
| [Agent Local Write Session](adr/0034-agent-local-write-session.md) | ADR-0034 | Accepted | Removed local token in favor of Host/Origin checks, `HttpOnly` `SameSite=Strict` session, and CSRF |
| [AI Automation Over Peer Channel](adr/0035-ai-automation-over-peer-channel.md) | ADR-0035 | Proposed | No new public admin endpoint; one-time pairing + AdminWeb approval + short-lived device-bound tokens |
| [Third-Party SDK Over Entries](adr/0036-third-party-sdk-over-entries.md) | ADR-0036 | Proposed | Keep `NTP1` internal; SDKs connect to entries and reuse automation APIs for management |
| [Agent Native Tool Links](adr/0042-agent-native-tool-links.md) | ADR-0042 | Accepted | Browser links, system SSH, and `.rdp` connection files in Agent local UI |
| [Peer Direct With Relay Fallback](adr/0043-peer-direct-with-relay-fallback.md) | ADR-0043 | Accepted | Per-channel `preferDirect` (default `relayOnly`) with automatic same-mode relay fallback |
| [Assisted Update Without Self-Updater](adr/0044-assisted-update-without-self-updater.md) | ADR-0044 | Proposed | No in-process self-update; reuse control/data ports, admin staging, and non-dismissible top banner |

## 4. Development & CI Specifications (`DEV-001`–`DEV-006`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [Repository Layout](development/repository-layout.md) | DEV-001 | Active | File ownership, module dependency boundaries, and naming conventions |
| [Documentation Policy](development/documentation-policy.md) | DEV-002 | Active | Naming, status lifecycle, sync updates, redaction, and link rules |
| [GitHub Actions CI Pipeline](development/ci.md) | DEV-003 | Active | CI checks, release artifacts, GitHub Pages deployment, and security boundaries |
| [Website Maintenance](development/website.md) | DEV-004 | Active | Static site build, preview, content catalog, translations, and deployment |
| [HTTP Proxy Implementation Plan](development/http-proxy-implementation-plan.md) | DEV-005 | Active | Phased commit and local verification workflow for HTTP/HTTPS reverse proxy |
| [Update Notification Implementation Plan](development/update-notification-implementation-plan.md) | DEV-006 | Active | Slices 1–6 scope, test isolation gates, and multi-agent review loop rules |

## 5. Operations & Deployment Guides (`OPS-001`–`OPS-003`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [Installation & Usage Guide](operations/installation-and-usage.md) | OPS-001 | Active | Docker/native Server deployment, Agent installation, channel setup, and troubleshooting |
| [UDP Forwarding Guide](operations/udp-forwarding.md) | OPS-002 | Active | UDP version requirements, public/peer entries, firewall rules, datagram limits, and troubleshooting |
| [HTTP Reverse Proxy Deployment](operations/http-reverse-proxy.md) | OPS-003 | Active | Protocol v5 upgrade, centralized config, target resources, restart activation, and URL rules |

## 6. Releases & External Materials (`DOC-001`–`DOC-002`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [External Intro Materials](intro/README.md) | DOC-001 | Active | Presentation decks, article sources, illustrations, and rebuild scripts |
| [Release Notes](releases/README.md) | DOC-002 | Active | Single repository source for GitHub Release bodies across versions |

## 7. Verification, Acceptance & Code Reviews (`TST-*`)

| Document | ID | Status | Scope |
|---|---|---|---|
| [Verification Status](testing/verification-status.md) | TST-001 | Active | Executed unit, integration, and cross-host tests plus remaining acceptance evidence |
| [Local Multi-Scenario Acceptance Plan](testing/local-acceptance-plan.md) | TST-002 | Active | Isolated local startup, scenario criteria, run tracking, and safe shutdown |
| [Multi-Server Agent Verification](testing/multi-server-agent-verification.md) | TST-003 | Active | Automated tests and Windows Sandbox installer verification for REQ-001J |
| [Website Multi-Page Verification](testing/website-multipage-verification.md) | TST-004 | Active | Site-wide static checks, content completeness, and browser verification |
| [HTTP Reverse Proxy Verification](testing/http-reverse-proxy-verification.md) | TST-005 | Active | Real-process runs across all four entries, TLS/WS/streaming, origin, legacy agents, and boundaries |
| [Code Review (2026-10-23)](testing/code-review-2026-10-23.md) | TST-006 | Active | Static code review findings, severities, and recommendations |
| [AI Automation & SDK Verification](testing/ai-automation-verification.md) | TST-014 | Active | Automation management plane, CLI, skill, and six-language SDK verification plus gaps |
| [Code Review (2026-11-25)](testing/code-review-2026-11-25.md) | TST-015 | Active | Full-repo code review, 38 findings, and remediation verification records |
| [RDP Peer Idle Freeze Diagnosis & Fix](testing/rdp-peer-idle-freeze-diagnosis.md) | TST-016 | Active | Field investigation, root cause analysis, fix, and verification for macOS RDP idle freezes |
| [Code Review (2026-12-06)](testing/code-review-2026-12-06.md) | TST-017 | Active | Full rc.18 review, 25 findings, and remediation verification records |

---

The initial requirements and technical design originated on 2026-09-15, were migrated into RelayLink under unified naming on 2026-09-16, and expanded with peer design and local verification on 2026-09-17. Files in this directory are the ongoing maintenance entry points; original delivery copies remain historical records and are no longer maintained in sync.

## Status Legend

- **Draft**: Under review (requirement or technical design); not yet approved or fully implemented.
- **Proposed**: Proposed Architecture Decision Record (ADR) awaiting adoption.
- **Accepted**: Requirement, design, or ADR formally adopted; requirement scope is frozen, though acceptance items may still be in progress.
- **Implemented**: Core capabilities of a technical design are implemented in mainline and verified by automated/hardware tests; remaining scope and boundaries are tracked in verification docs.
- **Done**: Requirement implementation and all acceptance criteria have complete verification evidence.
- **Active**: Currently active development policy, operations guide, release index, or verification record.
- **Superseded**: Historical decision replaced by a newer ADR or approach.
