using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RelayLink.AutomationClient;
using RelayLink.Cli;
using RelayLink.Server.Automation;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using Xunit;

namespace RelayLink.UnitTests;

/// <summary>
/// 自动化管理面的单元测试：scope 语义、用户码、设备证明、配置校验与工具类。
/// 这些都是安全边界，必须独立于任何网络环境验证。
/// </summary>
public sealed class AutomationTests
{
    // ---------------- scope 语义 ----------------

    [Fact]
    public void Write_scope_implies_matching_read_scope()
    {
        // 写 scope 覆盖同名读 scope。
        Assert.True(AutomationScopes.Satisfies(["clients.write"], AutomationScopes.ClientsRead));
        Assert.True(AutomationScopes.Satisfies([AutomationScopes.ChannelsWrite], AutomationScopes.ChannelsRead));
        Assert.True(AutomationScopes.Satisfies([AutomationScopes.ChangesWrite], AutomationScopes.ChangesRead));
    }

    [Fact]
    public void Read_scope_does_not_imply_write_scope()
    {
        // 这是关键方向：只读令牌不得获得写能力。
        Assert.False(AutomationScopes.Satisfies([AutomationScopes.ChannelsRead], AutomationScopes.ChannelsWrite));
        Assert.False(AutomationScopes.Satisfies([AutomationScopes.ChangesRead], AutomationScopes.ChangesWrite));
    }

    [Fact]
    public void Unrelated_scope_does_not_satisfy()
    {
        Assert.False(AutomationScopes.Satisfies([AutomationScopes.ChangesRead], AutomationScopes.ClientsRead));
        Assert.False(AutomationScopes.Satisfies([], AutomationScopes.ServerRead));
    }

    [Fact]
    public void Normalize_drops_unknown_and_deduplicates()
    {
        var normalized = AutomationScopes.Normalize(["clients.read", "clients.read", "bogus.scope", "  changes.read  "]);
        Assert.Equal([AutomationScopes.ClientsRead, AutomationScopes.ChangesRead], normalized);
    }

    [Fact]
    public void Approval_cannot_expand_beyond_requested()
    {
        string[] requested = [AutomationScopes.ClientsRead, AutomationScopes.ChannelsRead];

        // 缩小批准：允许。
        Assert.True(AutomationScopes.IsSubsetOf([AutomationScopes.ClientsRead], requested));
        // 申请中未列出的 scope：拒绝。
        Assert.False(AutomationScopes.IsSubsetOf([AutomationScopes.ClientsRead, AutomationScopes.ChangesRead], requested));
    }

    // ---------------- 用户码 ----------------

    [Fact]
    public void User_code_is_eight_unambiguous_characters()
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var code = UserCode.Generate();
            Assert.Equal(8, code.Length);
            // 必须排除易混淆字符。
            Assert.DoesNotContain('0', code);
            Assert.DoesNotContain('O', code);
            Assert.DoesNotContain('1', code);
            Assert.DoesNotContain('I', code);
            Assert.DoesNotContain('L', code);
        }
    }

    [Fact]
    public void User_code_display_has_separator_and_normalizes_back()
    {
        var code = UserCode.Generate();
        var display = UserCode.Format(code);
        Assert.Equal(9, display.Length);
        Assert.Equal('-', display[4]);
        Assert.Equal(code, UserCode.Normalize(display));
        // 用户输入带空格与小写也能归一化。
        Assert.Equal(code, UserCode.Normalize(display.ToLowerInvariant().Replace("-", " - ")));
    }

    [Fact]
    public void User_code_digest_is_stable_and_code_specific()
    {
        Assert.Equal(UserCode.Digest("ABCDEFGH"), UserCode.Digest("ABCDEFGH"));
        Assert.NotEqual(UserCode.Digest("ABCDEFGH"), UserCode.Digest("ABCDEFGI"));
    }

    [Fact]
    public void Fixed_time_comparison_rejects_different_inputs()
    {
        Assert.True(UserCode.FixedTimeEquals("ABC", "ABC"));
        Assert.False(UserCode.FixedTimeEquals("ABC", "ABD"));
        Assert.False(UserCode.FixedTimeEquals("ABC", "ABCD"));
        Assert.False(UserCode.FixedTimeEquals(null, "ABC"));
    }

    // ---------------- 设备证明 ----------------

    [Fact]
    public void Device_proof_round_trips_and_verifies()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?>
        {
            ["htm"] = "GET",
            ["htu"] = "/api/v1/automation/whoami",
            ["jti"] = Guid.NewGuid().ToString()
        });

        Assert.True(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out var proof, out var error), error?.Message);
        Assert.Equal("GET", proof!.Method);
        Assert.Equal("/api/v1/automation/whoami", proof.Uri);
    }

    [Fact]
    public void Device_proof_rejects_tampered_signature()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x", ["jti"] = Guid.NewGuid().ToString() });
        var parts = header.Split('.');
        // 篡改载荷，签名即失效。
        var tampered = parts[0] + "." + Base64Url(Encoding.UTF8.GetBytes("{\"iat\":1,\"exp\":2,\"jti\":\"x\",\"htm\":\"POST\",\"htu\":\"/x\"}")) + "." + parts[2];

        Assert.False(DeviceProof.TryParse(tampered, key, DateTimeOffset.UtcNow, null, out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    [Fact]
    public void Device_proof_rejects_wrong_public_key()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(signer, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x", ["jti"] = Guid.NewGuid().ToString() });

        Assert.False(DeviceProof.TryParse(header, other, DateTimeOffset.UtcNow, null, out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    [Fact]
    public void Device_proof_rejects_expired_window()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var old = DateTimeOffset.UtcNow.AddMinutes(-10);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x", ["jti"] = Guid.NewGuid().ToString() }, old);

        Assert.False(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    [Fact]
    public void Device_proof_rejects_thumbprint_mismatch()
    {
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(signer, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x", ["jti"] = Guid.NewGuid().ToString() });

        // 令牌绑定的是另一个设备的指纹：必须拒绝。
        Assert.False(DeviceProof.TryParse(header, signer, DateTimeOffset.UtcNow, "deadbeef", out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    // ---------------- 证明窗口边界（修复 A 的回归护栏） ----------------
    // 这组用例锁死「exp-iat ≤60s + iat 超前 ≤60s + skew 60s」的联动数值：
    // 任何人单独调整其一（例如把 60 改回 65）而不同步 jti 保留期，测试就会失败。

    [Fact]
    public void Proof_with_lifetime_of_61_seconds_is_rejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x" },
            lifetimeSeconds: 61);

        Assert.False(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    [Fact]
    public void Proof_with_lifetime_of_exactly_60_seconds_is_accepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x" },
            lifetimeSeconds: 60);

        Assert.True(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out _, out var error), error?.Message);
    }

    [Fact]
    public void Proof_with_issued_at_61_seconds_in_future_is_rejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x" },
            issuedAtOffsetSeconds: 61);

        Assert.False(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out _, out var error));
        Assert.Equal("proof_invalid", error!.Code);
    }

    [Fact]
    public void Proof_with_issued_at_exactly_60_seconds_in_future_is_accepted()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?> { ["htm"] = "GET", ["htu"] = "/x" },
            issuedAtOffsetSeconds: 60);

        Assert.True(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out _, out var error), error?.Message);
    }

    [Fact]
    public void Uri_match_requires_method_path_and_query()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var header = CreateProof(key, new Dictionary<string, object?>
        {
            ["htm"] = "POST",
            ["htu"] = "/api/v1/automation/change-requests?x=1",
            ["jti"] = Guid.NewGuid().ToString()
        });
        Assert.True(DeviceProof.TryParse(header, key, DateTimeOffset.UtcNow, null, out var proof, out _));

        Assert.True(DeviceProof.UriMatches(proof!, "POST", "/api/v1/automation/change-requests", "x=1"));
        Assert.False(DeviceProof.UriMatches(proof!, "GET", "/api/v1/automation/change-requests", "x=1"));
        Assert.False(DeviceProof.UriMatches(proof!, "POST", "/api/v1/automation/change-requests", null));
    }

    private static string CreateProof(ECDsa key, IReadOnlyDictionary<string, object?> claims, DateTimeOffset? at = null, int? lifetimeSeconds = null, int? issuedAtOffsetSeconds = null)
    {
        var parameters = key.ExportParameters(false);
        var jwk = "{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"" + Base64Url(parameters.Q.X!) + "\",\"y\":\"" + Base64Url(parameters.Q.Y!) + "\"}";
        var header = "{\"alg\":\"ES256\",\"jwk\":" + jwk + "}";
        var now = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        // issuedAtOffsetSeconds 模拟 iat 超前/滞后（窗口边界负例）；lifetimeSeconds 覆盖 exp-iat 上限负例。
        var issuedAt = now + (issuedAtOffsetSeconds ?? 0);
        var expiresAt = issuedAt + (lifetimeSeconds ?? 60);
        var payload = "{\"iat\":" + issuedAt + ",\"exp\":" + expiresAt + ",\"jti\":\"" +
                      (claims.TryGetValue("jti", out var jti) ? jti : Guid.NewGuid().ToString()) + "\",\"htm\":\"" +
                      claims["htm"] + "\",\"htu\":\"" + claims["htu"] + "\"}";
        var signingInput = Base64Url(Encoding.UTF8.GetBytes(header)) + "." + Base64Url(Encoding.UTF8.GetBytes(payload));
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);

    // ---------------- 配置校验 ----------------

    // 这些用例只验证自动化配置的校验逻辑，因此关闭 tunnel TLS，
    // 避免加载器先去读取不存在的隧道证书文件而提前失败。
    private static ServerConfiguration ServerWith(AutomationConfiguration automation) => new(
        1,
        new TunnelConfiguration("0.0.0.0", 7443, false, string.Empty, string.Empty, 10, 15, 45),
        new DashboardConfiguration("127.0.0.1", 18080, 5, new DashboardAdminConfiguration("admin", "PBKDF2-SHA256$210000$x$y", 60)),
        "/tmp/clients",
        new LimitsConfiguration(2000, 200, 100, 100, 20, 120, 300),
        null)
    {
        Automation = automation
    };

    [Fact]
    public void Automation_must_bind_loopback_only()
    {
        var loader = new ConfigurationLoader();

        // 通过文件加载来验证：这样 Resolved* 路径由加载器填充，测的是真实启动路径。
        using var directory = new TestDirectory();
        foreach (var address in new[] { "0.0.0.0", "::", "192.168.1.10", "localhost" })
        {
            var path = WriteServerConfiguration(directory, address);
            var exception = Assert.Throws<ConfigurationException>(() => loader.Load(path));
            Assert.Contains("listenAddress", exception.Message);
        }

        var loopbackPath = WriteServerConfiguration(directory, "127.0.0.1");
        var loaded = loader.Load(loopbackPath);
        Assert.NotNull(loaded.Server.Automation);
        Assert.Equal("127.0.0.1", loaded.Server.Automation!.ListenAddress);
    }

    /// <summary>写一份最小可用 server.json，并生成自签证书供自动化入口使用。</summary>
    private static string WriteServerConfiguration(TestDirectory directory, string automationListenAddress)
    {
        var clients = Path.Combine(directory.Path, "clients");
        Directory.CreateDirectory(clients);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=relaylink-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var certificatePath = Path.Combine(directory.Path, "automation.pem");
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
        var keyPath = Path.Combine(directory.Path, "automation.key");
        File.WriteAllText(keyPath, rsa.ExportPkcs8PrivateKeyPem());

        var path = Path.Combine(directory.Path, "server.json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": 1,
              "update": { "enabled": false },
              "tunnel": {
                "listenAddress": "0.0.0.0", "port": 7443, "dataPort": 7444, "tlsEnabled": false,
                "certificatePemPath": "", "privateKeyPemPath": "",
                "handshakeTimeoutSeconds": 10, "heartbeatIntervalSeconds": 15, "heartbeatTimeoutSeconds": 45
              },
              "dashboard": {
                "listenAddress": "127.0.0.1", "port": 18080, "refreshSeconds": 5,
                "admin": { "username": "admin", "passwordHash": "PBKDF2-SHA256$210000$c2FsdA==$aGFzaA==", "sessionLifetimeMinutes": 60 }
              },
              "clientsDirectory": "clients",
              "limits": {
                "maxConnections": 2000, "maxPendingConnections": 200, "maxUnauthenticatedConnections": 100,
                "maxChannelsPerClient": 100, "openTimeoutSeconds": 20, "blockedWriteTimeoutSeconds": 120,
                "halfCloseDrainTimeoutSeconds": 300, "tcpIdleTimeoutSeconds": 900
              },
              "automation": {
                "enabled": true, "listenAddress": "{{automationListenAddress}}", "port": 18082,
                "certificatePemPath": "automation.pem", "privateKeyPemPath": "automation.key"
              }
            }
            """);
        return path;
    }

    [Fact]
    public void Automation_port_must_not_conflict_with_server_endpoints()
    {
        var loader = new ConfigurationLoader();
        // tunnel 7443 / data 7444 / dashboard 18080
        foreach (var port in new[] { 7443, 7444, 18080 })
        {
            var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", port, "/tmp/a.pem", "/tmp/ak.pem"));
            var exception = Assert.Throws<ConfigurationException>(() =>
                loader.ValidateServerUpdate(new LoadedConfiguration(server, new Dictionary<string, ClientConfiguration>())));
            Assert.Contains("conflicts", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Automation_rejects_out_of_range_limits()
    {
        var loader = new ConfigurationLoader();

        var shortLifetime = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem") { SessionLifetimeMinutes = 5 });
        Assert.Throws<ConfigurationException>(() => loader.ValidateServerUpdate(new LoadedConfiguration(shortLifetime, new Dictionary<string, ClientConfiguration>())));

        var badAuthorizations = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem") { MaxAuthorizations = 2, MaxPendingPairings = 8 });
        Assert.Throws<ConfigurationException>(() => loader.ValidateServerUpdate(new LoadedConfiguration(badAuthorizations, new Dictionary<string, ClientConfiguration>())));
    }

    /// <summary>
    /// A109 端口变更路径：通道原本指向一个普通回环端口，管理员把 automation.port
    /// 改成该端口时，ValidateServerUpdate 必须通过全量扫描拒绝，不能让已存在的
    /// 非授权互访通道借用新的自动化端口。
    /// </summary>
    [Fact]
    public void Automation_port_change_revalidates_existing_loopback_channels()
    {
        var loader = new ConfigurationLoader();
        var accessSecret = Convert.ToBase64String(new byte[32]);
        const int targetPort = 19000;
        // ValidateAutomation 检查的是「已解析」的证书路径，单测里直接给出非空值。
        AutomationConfiguration Automation(int port) => new(true, "127.0.0.1", port, "cert.pem", "key.pem")
        {
            ResolvedCertificatePath = "/tmp/automation.pem",
            ResolvedPrivateKeyPath = "/tmp/automation.key"
        };

        // 现有通道：指向 127.0.0.1:19000，非授权互访形态（会在服务端监听公网端口）。
        var publicChannel = new ChannelConfiguration("exposed", "exposed", true, "0.0.0.0", 21433, "127.0.0.1", targetPort, 10, 20)
        {
            AuthorizedClientsOnly = false
        };
        var client = new ClientConfiguration(1, "node-01", "node", true, accessSecret, 100, 20, [publicChannel]);

        // 变更前：automation.port=18082，与通道目标 19000 不冲突，配置合法。
        var before = ServerWith(Automation(18082));
        loader.ValidateServerUpdate(new LoadedConfiguration(before, new Dictionary<string, ClientConfiguration> { ["node-01"] = client }));

        // 变更后：把 automation.port 改成通道已指向的 19000，必须被拒绝。
        var after = ServerWith(Automation(targetPort));
        var exception = Assert.Throws<ConfigurationException>(() =>
            loader.ValidateServerUpdate(new LoadedConfiguration(after, new Dictionary<string, ClientConfiguration> { ["node-01"] = client })));
        Assert.Contains("not an authorized-peer channel", exception.Message);
        Assert.Contains("19000", exception.Message);
    }

    [Fact]
    public void Automation_enabled_requires_certificate_paths()
    {
        var loader = new ConfigurationLoader();
        var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, string.Empty, string.Empty));
        var exception = Assert.Throws<ConfigurationException>(() =>
            loader.ValidateServerUpdate(new LoadedConfiguration(server, new Dictionary<string, ClientConfiguration>())));
        Assert.Contains("certificatePemPath", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Loopback_target_reaching_automation_port_must_be_authorized_peer()
    {
        var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem"));
        var accessSecret = Convert.ToBase64String(new byte[32]);

        // 非授权互访形态：会在服务端监听公网端口，必须拒绝。
        var publicChannel = new ChannelConfiguration("exposed", "exposed", true, "0.0.0.0", 21433, "127.0.0.1", 18082, 10, 20)
        {
            AuthorizedClientsOnly = false
        };

        var client = new ClientConfiguration(1, "node-01", "node", true, accessSecret, 100, 20, [publicChannel]);
        var exception = Assert.Throws<ConfigurationException>(() =>
            ConfigurationLoader.ValidateAutomationLoopbackTargets(server, new[] { client }, "test"));
        Assert.Contains("not an authorized-peer channel", exception.Message);
    }

    [Fact]
    public void Authorized_peer_target_reaching_automation_port_is_allowed()
    {
        var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem"));
        var accessSecret = Convert.ToBase64String(new byte[32]);

        var authorizedChannel = new ChannelConfiguration("auto", "auto", true, "127.0.0.1", 0, "127.0.0.1", 18082, 10, 20)
        {
            AuthorizedClientsOnly = true,
            EndToEndEncryptionEnabled = true,
            ApplicationProtocol = "raw",
            AccessSecret = accessSecret
        };

        var client = new ClientConfiguration(1, "node-01", "node", true, accessSecret, 100, 20, [authorizedChannel]);
        // 不应抛出：这正是接入向导生成的形态。
        ConfigurationLoader.ValidateAutomationLoopbackTargets(server, new[] { client }, "test");
    }

    [Fact]
    public void Loopback_target_with_encryption_disabled_is_rejected()
    {
        var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem"));
        var accessSecret = Convert.ToBase64String(new byte[32]);

        // 授权互访形态但关闭了内层 TLS：不得通向自动化端口。
        var channel = new ChannelConfiguration("auto", "auto", true, "127.0.0.1", 0, "127.0.0.1", 18082, 10, 20)
        {
            AuthorizedClientsOnly = true,
            EndToEndEncryptionEnabled = false,
            ApplicationProtocol = "raw",
            AccessSecret = accessSecret
        };

        var client = new ClientConfiguration(1, "node-01", "node", true, accessSecret, 100, 20, [channel]);
        Assert.Throws<ConfigurationException>(() =>
            ConfigurationLoader.ValidateAutomationLoopbackTargets(server, new[] { client }, "test"));
    }

    [Fact]
    public void Non_loopback_target_at_automation_port_is_not_restricted()
    {
        var server = ServerWith(new AutomationConfiguration(true, "127.0.0.1", 18082, "/tmp/a.pem", "/tmp/ak.pem"));
        var accessSecret = Convert.ToBase64String(new byte[32]);

        // 目标不是回环，即使端口巧合相同也不受限。
        var channel = new ChannelConfiguration("other", "other", true, "0.0.0.0", 21434, "10.1.2.3", 18082, 10, 20);
        var client = new ClientConfiguration(1, "node-01", "node", true, accessSecret, 100, 20, [channel]);
        ConfigurationLoader.ValidateAutomationLoopbackTargets(server, new[] { client }, "test");
    }
}

public sealed class IdempotencyCacheTests
{
    [Fact]
    public async Task Same_grant_and_key_wait_for_the_original_terminal_failure()
    {
        var cache = new RelayLink.Server.IdempotencyCache();
        var grant = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var terminal = new TaskCompletionSource<RelayLink.Server.IdempotencyCache.Response>(TaskCreationOptions.RunContinuationsAsynchronously);

        var original = cache.ExecuteAsync(grant, key, "same", () => terminal.Task, token);
        var duplicate = cache.ExecuteAsync(grant, key, "same", () => throw new InvalidOperationException("Duplicate execution"), token);
        Assert.False(duplicate.IsCompleted);

        var different = await cache.ExecuteAsync(grant, key, "different", () => throw new InvalidOperationException(), token);
        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(different.Result).StatusCode);
        var otherGrant = await cache.ExecuteAsync(Guid.NewGuid(), key, "different",
            () => Task.FromResult(new RelayLink.Server.IdempotencyCache.Response(AutomationJson.Ok(new { }), "recorded")), token);
        Assert.Equal("recorded", otherGrant.AuditStatus);

        var failure = new RelayLink.Server.IdempotencyCache.Response(
            AutomationJson.Error(AutomationErrors.AuditUnavailable, "audit unavailable", 503));
        terminal.SetResult(failure);
        Assert.Same(failure, await original);
        Assert.Same(failure, await duplicate);
    }
}

/// <summary>
/// A114 审计故障注入：审计存储不可用时写操作必须失败关闭。
/// 把审计库路径指向一个目录，SecretFilePermissions 会拒绝它，
/// AuditService.RecordAsync 抛 AuditUnavailableException；写前闸门
/// RequireAuditAsync 必须原样传播该异常（不得像 TryAuditAsync 那样吞掉）。
/// </summary>
public sealed class AuditUnavailableTests
{
    [Fact]
    public async Task Audit_service_throws_when_storage_path_is_a_directory()
    {
        using var directory = new TestDirectory("relaylink-audit-fail-");
        var auditPath = Path.Combine(directory.Path, "audit.db");
        Directory.CreateDirectory(auditPath); // 同名目录而非文件：审计存储不可用

        var server = ServerConfigurationForAudit(auditPath);
        var runtime = new ServerRuntime(new LoadedConfiguration(server, new Dictionary<string, ClientConfiguration>()), new SessionRegistry());
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);

        await Assert.ThrowsAsync<AuditUnavailableException>(() =>
            audit.RecordAsync(new AuditEvent("automation_change_applied", "accepted")));
    }

    [Fact]
    public async Task RequireAuditAsync_propagates_audit_failure_instead_of_swallowing_it()
    {
        using var directory = new TestDirectory("relaylink-audit-fail-");
        var auditPath = Path.Combine(directory.Path, "audit.db");
        Directory.CreateDirectory(auditPath);

        var server = ServerConfigurationForAudit(auditPath);
        var runtime = new ServerRuntime(new LoadedConfiguration(server, new Dictionary<string, ClientConfiguration>()), new SessionRegistry());
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
        // store/pairing 在 RequireAuditAsync 路径上不会被触碰，用 null! 隔离依赖。
        var tokens = new AutomationTokenService(null!, null!, audit, NullLogger<AutomationTokenService>.Instance);
        var grant = new AutomationGrant(Guid.NewGuid(), "subject", "test", "thumb",
            ["clients.read"], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), null, null);

        await Assert.ThrowsAsync<AuditUnavailableException>(() =>
            tokens.RequireAuditAsync(grant, "automation_change_applied", CancellationToken.None));
    }

    private static ServerConfiguration ServerConfigurationForAudit(string auditPath) => new(
        1,
        new TunnelConfiguration("0.0.0.0", 7443, false, string.Empty, string.Empty, 10, 15, 45),
        new DashboardConfiguration("127.0.0.1", 18080, 5, new DashboardAdminConfiguration("admin", "PBKDF2-SHA256$210000$x$y", 60)),
        "/tmp/clients",
        new LimitsConfiguration(2000, 200, 100, 100, 20, 120, 300),
        null)
    {
        Audit = new AuditConfiguration(auditPath, 90)
    };
}

public sealed class Wave3AutomationRegressionTests
{
    [Fact]
    public void AutomationScopes_TryNormalize_reports_unknown_and_IsSubsetOf_allows_write_to_read_narrowing()
    {
        Assert.False(AutomationScopes.TryNormalize(["channels.write", "bogus.scope", "audit.read"], out var normalized, out var unknown));
        Assert.Equal([AutomationScopes.ChannelsWrite], normalized);
        Assert.Equal(["bogus.scope", "audit.read"], unknown);
        Assert.True(AutomationScopes.IsSubsetOf([AutomationScopes.ChannelsRead], [AutomationScopes.ChannelsWrite]));
        Assert.False(AutomationScopes.IsSubsetOf([AutomationScopes.ChannelsWrite], [AutomationScopes.ChannelsRead]));
    }

    [Fact]
    public void AutomationClient_computes_spki_sha256_and_rejects_http_scheme()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=127.0.0.1", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

        var expected = System.Buffers.Text.Base64Url.EncodeToString(
            SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));
        Assert.Equal(expected, AutomationClient.AutomationClient.ComputeSpkiSha256(cert));
        Assert.Throws<ArgumentException>(() => new AutomationClient.AutomationClient("http://127.0.0.1:18082", acceptAny: true));
    }

    [Fact]
    public void CliStorage_rejects_traversal_profile_names_and_roundtrips_credentials()
    {
        Assert.False(CliStorage.IsValidProfileName("../escape"));
        Assert.False(CliStorage.IsValidProfileName("a/b"));
        Assert.False(CliStorage.IsValidProfileName(".hidden"));
        Assert.False(CliStorage.IsValidProfileName(""));
        Assert.True(CliStorage.IsValidProfileName("prod.east_1-ok"));

        using var home = new TestDirectory("relaylink-cli-storage-");
        var previous = Environment.GetEnvironmentVariable("RELAYLINK_HOME");
        Environment.SetEnvironmentVariable("RELAYLINK_HOME", home.Path);
        try
        {
            Assert.True(CliStorage.TrySaveCredential("prod-1", "private-key-jwk", "bearer-token-value", out _));
            var loaded = CliStorage.LoadCredential("prod-1");
            Assert.Equal("private-key-jwk", loaded.DevicePrivateKey);
            Assert.Equal("bearer-token-value", loaded.Token);
            CliStorage.DeleteCredential("prod-1");
            var deleted = CliStorage.LoadCredential("prod-1");
            Assert.Null(deleted.DevicePrivateKey);
            Assert.Null(deleted.Token);
            Assert.Throws<ArgumentException>(() => CliStorage.CredentialPathFor("../escape"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("RELAYLINK_HOME", previous);
        }
    }

    [Fact]
    public async Task AutomationChangeService_covers_rollback_expiry_mismatch_tags_default_host_and_reconcile()
    {
        using var directory = new TestDirectory("relaylink-change-svc-");
        var clientsDir = Path.Combine(directory.Path, "clients");
        Directory.CreateDirectory(clientsDir);
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var echoPort = FreeTcpPort();
        var clientPath = Path.Combine(clientsDir, "agent.json");
        await File.WriteAllTextAsync(clientPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            clientId = "agent",
            displayName = "Agent",
            enabled = true,
            secret,
            maxConnections = 10,
            maxPendingConnections = 5,
            channels = new[]
            {
                new
                {
                    channelId = "echo",
                    displayName = "Echo",
                    enabled = true,
                    listenAddress = "127.0.0.1",
                    listenPort = echoPort,
                    targetHost = "127.0.0.1",
                    targetPort = 9,
                    maxConnections = 2,
                    targetConnectTimeoutSeconds = 5,
                    authorizedClientsOnly = false,
                    endToEndEncryptionEnabled = false,
                    tags = new[] { "prod", "db" }
                }
            }
        }));

        var serverPath = Path.Combine(directory.Path, "server.json");
        await File.WriteAllTextAsync(serverPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            update = new { enabled = false },
            tunnel = new
            {
                listenAddress = "127.0.0.1",
                port = FreeTcpPort(),
                dataPort = FreeTcpPort(),
                tlsEnabled = false,
                certificatePemPath = "",
                privateKeyPemPath = "",
                agentServerHost = "relay.example.com",
                handshakeTimeoutSeconds = 10,
                heartbeatIntervalSeconds = 15,
                heartbeatTimeoutSeconds = 45
            },
            dashboard = new
            {
                listenAddress = "127.0.0.1",
                port = FreeTcpPort(),
                refreshSeconds = 5,
                admin = new { username = "admin", passwordHash = "PBKDF2-SHA256$100000$AA==$AA==", sessionLifetimeMinutes = 60 }
            },
            clientsDirectory = clientsDir,
            limits = new { maxConnections = 200, maxPendingConnections = 20, maxUnauthenticatedConnections = 10, maxChannelsPerClient = 20, openTimeoutSeconds = 10, blockedWriteTimeoutSeconds = 120, halfCloseDrainTimeoutSeconds = 30 }
        }));

        var loader = new ConfigurationLoader();
        var loaded = loader.Load(serverPath);
        var runtime = new ServerRuntime(loaded, new SessionRegistry());
        var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
        await audit.StartAsync(CancellationToken.None);
        var metrics = new MetricsRegistry(loaded);
        var proxy = new ProxyListenerService(runtime, new PendingConnectionRegistry(), metrics, audit, NullLogger<ProxyListenerService>.Instance);
        await proxy.ApplyConfigurationAsync(loaded, CancellationToken.None);
        var relays = new PeerRelayRegistry(runtime, metrics, audit, NullLogger<PeerRelayRegistry>.Instance);
        var writeLock = new ConfigurationWriteLock();
        var channelEditor = new ChannelConfigurationEditor(serverPath, loader, runtime, proxy, relays, runtime.Sessions, writeLock);
        var invalidPatch = JsonSerializer.Deserialize<ChannelPatch>("""{"tags":["ok",null]}""", AutomationJson.Options)!;
        Assert.True(invalidPatch.HasNullTags());
        await Assert.ThrowsAsync<ChannelUpdateException>(() => channelEditor.PatchChannelAsync("agent", "echo", invalidPatch, CancellationToken.None));
        var clientEditor = new ClientConfigurationEditor(serverPath, loader, runtime, proxy, relays, runtime.Sessions, writeLock);
        await using var store = new AutomationStore(serverPath);
        var service = new AutomationChangeService(store, channelEditor, clientEditor, runtime, writeLock, audit, NullLogger<AutomationChangeService>.Instance);

        try
        {
            // 1. target vs payload ID mismatch rejected.
            using var mismatchTarget = JsonDocument.Parse("""{"clientId":"agent","channelId":"ch1"}""");
            using var mismatchPayload = JsonDocument.Parse("""{"channelId":"ch2","listenPort":19111,"targetHost":"127.0.0.1","targetPort":9}""");
            var mismatch = await service.SubmitAsync("channel.create", mismatchTarget.RootElement, mismatchPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.False(mismatch.Ok);
            Assert.Equal(AutomationErrors.ValidationFailed, mismatch.ErrorCode);

            // 2. ClientUpdateException inside ExecuteAsync rolls Applying back to Approved (no stuck Applying).
            using var dupTarget = JsonDocument.Parse("""{"clientId":"agent"}""");
            using var dupPayload = JsonDocument.Parse("""{"clientId":"agent","displayName":"Dup"}""");
            var dupSub = await service.SubmitAsync("client.create", dupTarget.RootElement, dupPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(dupSub.Ok);
            Assert.True((await service.ApproveAsync(dupSub.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
            var dupExec = await service.ExecuteAsync(dupSub.Request.ChangeRequestId, "admin", CancellationToken.None);
            Assert.False(dupExec.Ok);
            Assert.Equal(ChangeState.Failed, dupExec.State);
            var storedDup = await store.GetChangeAsync(dupSub.Request.ChangeRequestId, CancellationToken.None);
            Assert.Equal(ChangeState.Failed, storedDup!.State);
            Assert.False(string.IsNullOrWhiteSpace(storedDup.FailureReason));

            // 3. Expired (>24h) approval is rejected.
            using var expTarget = JsonDocument.Parse("""{"clientId":"exp-client"}""");
            using var expPayload = JsonDocument.Parse("""{"clientId":"exp-client","displayName":"Exp"}""");
            var expSub = await service.SubmitAsync("client.create", expTarget.RootElement, expPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(expSub.Ok);
            await using (var conn = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE change_request SET expires_at_utc = $past WHERE change_request_id = $id";
                cmd.Parameters.AddWithValue("$past", DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds());
                cmd.Parameters.AddWithValue("$id", expSub.Request!.ChangeRequestId.ToString());
                await cmd.ExecuteNonQueryAsync();
            }
            var expApprove = await service.ApproveAsync(expSub.Request.ChangeRequestId, "admin", CancellationToken.None);
            Assert.False(expApprove.Ok);
            Assert.Equal(AutomationErrors.Conflict, expApprove.ErrorCode);

            using var secTarget = JsonDocument.Parse("""{"clientId":"agent","channelId":"echo"}""");
            using var disablePayload = JsonDocument.Parse("""{"channelId":"echo","endToEndEncryptionEnabled":false}""");
            var disable = await service.SubmitAsync("channel.security", secTarget.RootElement, disablePayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(disable.Ok);
            Assert.True((await service.ApproveAsync(disable.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
            var rejectedDisable = await service.ExecuteAsync(disable.Request.ChangeRequestId, "admin", CancellationToken.None);
            Assert.Equal(ChangeState.Failed, rejectedDisable.State);
            Assert.Contains("授权互访", (await store.GetChangeAsync(disable.Request.ChangeRequestId, CancellationToken.None))!.FailureReason);

            // 4. channel.security preserves Tags.
            using var secPayload = JsonDocument.Parse("""{"channelId":"echo","endToEndEncryptionEnabled":true}""");
            var secSub = await service.SubmitAsync("channel.security", secTarget.RootElement, secPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(secSub.Ok);
            Assert.True((await service.ApproveAsync(secSub.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
            await writeLock.Gate.WaitAsync();
            Task<AutomationChangeService.Execution> execution;
            try
            {
                execution = service.ExecuteAsync(secSub.Request.ChangeRequestId, "admin", CancellationToken.None);
                using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while ((await store.GetChangeAsync(secSub.Request.ChangeRequestId, testDeadline.Token))!.State != ChangeState.Applying)
                    await Task.Delay(10, testDeadline.Token);
                // Model a configuration writer holding the gate after saving, before publishing to the runtime.
                var disk = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(clientPath, testDeadline.Token))!;
                disk["channels"]![0]!["displayName"] = "Saved while applying";
                disk["channels"]![0]!["tags"] = new System.Text.Json.Nodes.JsonArray("new-tag");
                await File.WriteAllTextAsync(clientPath, disk.ToJsonString(), testDeadline.Token);
            }
            finally { writeLock.Gate.Release(); }
            Assert.True((await execution).Ok);
            var savedChannel = runtime.Configuration.Clients["agent"].Channels.Single(c => c.ChannelId == "echo");
            Assert.Equal("Saved while applying", savedChannel.DisplayName);
            Assert.Equal(["new-tag"], savedChannel.Tags);

            var savedServerJson = await File.ReadAllTextAsync(serverPath);
            var savedClientJson = await File.ReadAllTextAsync(clientPath);
            try
            {
                var ingress = await service.SubmitAsync("channel.security", secTarget.RootElement, secPayload.RootElement, null,
                    "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
                Assert.True(ingress.Ok);
                Assert.True((await service.ApproveAsync(ingress.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
                using var key = System.Security.Cryptography.RSA.Create(2048);
                var certificateRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=fixture", key,
                    System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                using var cert = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                var certificatePath = Path.Combine(directory.Path, "certificate.pem");
                var keyPath = Path.Combine(directory.Path, "key.pem");
                await File.WriteAllTextAsync(certificatePath, cert.ExportCertificatePem());
                await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem());
                using var testDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task<AutomationChangeService.Execution> action;
                await writeLock.Gate.WaitAsync(testDeadline.Token);
                try
                {
                    action = service.ExecuteAsync(ingress.Request.ChangeRequestId, "admin", testDeadline.Token);
                    while ((await store.GetChangeAsync(ingress.Request.ChangeRequestId, testDeadline.Token))!.State != ChangeState.Applying)
                        await Task.Delay(10, testDeadline.Token);
                    var server = System.Text.Json.Nodes.JsonNode.Parse(savedServerJson)!;
                    var ingressPort = FreeTcpPort();
                    server["automation"] = JsonSerializer.SerializeToNode(new
                    {
                        enabled = true, listenAddress = "127.0.0.1", port = ingressPort,
                        certificatePemPath = certificatePath, privateKeyPemPath = keyPath
                    });
                    server["tunnel"]!["tlsEnabled"] = true;
                    server["tunnel"]!["certificatePemPath"] = certificatePath;
                    server["tunnel"]!["privateKeyPemPath"] = keyPath;
                    var client = System.Text.Json.Nodes.JsonNode.Parse(savedClientJson)!;
                    var channel = client["channels"]![0]!;
                    channel["authorizedClientsOnly"] = true;
                    channel["accessSecret"] = secret;
                    channel["targetPort"] = ingressPort;
                    await File.WriteAllTextAsync(serverPath, server.ToJsonString(), testDeadline.Token);
                    await File.WriteAllTextAsync(clientPath, client.ToJsonString(), testDeadline.Token);
                }
                finally { writeLock.Gate.Release(); }
                Assert.Equal(ChangeState.Failed, (await action).State);
                Assert.Contains("当前自动化接入通道", (await store.GetChangeAsync(ingress.Request.ChangeRequestId, testDeadline.Token))!.FailureReason);

                var httpServer = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(serverPath, testDeadline.Token))!.AsObject();
                httpServer.Remove("automation");
                var httpClient = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(clientPath, testDeadline.Token))!;
                var httpChannel = httpClient["channels"]![0]!;
                httpChannel["applicationProtocol"] = "http";
                httpChannel["http"] = JsonSerializer.SerializeToNode(new { upstreamAuthority = $"127.0.0.1:{httpChannel["targetPort"]}" });
                await File.WriteAllTextAsync(serverPath, httpServer.ToJsonString(), testDeadline.Token);
                await File.WriteAllTextAsync(clientPath, httpClient.ToJsonString(), testDeadline.Token);
                var httpError = await Assert.ThrowsAsync<ChannelUpdateException>(() =>
                    channelEditor.SetChannelEncryptionAsync("agent", "echo", false, testDeadline.Token));
                Assert.Contains("原始协议", httpError.Message);
            }
            finally
            {
                await File.WriteAllTextAsync(serverPath, savedServerJson);
                await File.WriteAllTextAsync(clientPath, savedClientJson);
            }

            // 5. client.create defaults agentServerHost to DefaultAgentServerHost.
            using var newTarget = JsonDocument.Parse("""{"clientId":"new-agent"}""");
            using var newPayload = JsonDocument.Parse("""{"clientId":"new-agent","displayName":"New Agent"}""");
            var newSub = await service.SubmitAsync("client.create", newTarget.RootElement, newPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(newSub.Ok);
            Assert.True((await service.ApproveAsync(newSub.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
            await using (var conn = new SqliteConnection($"Data Source={store.DatabasePath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TRIGGER fail_terminal_once BEFORE UPDATE OF state ON change_request
                    WHEN NEW.state = 'Applied'
                    BEGIN SELECT RAISE(ABORT, 'simulated terminal state failure'); END;
                    """;
                await cmd.ExecuteNonQueryAsync();
                var deferred = await service.ExecuteAsync(newSub.Request.ChangeRequestId, "admin", CancellationToken.None);
                Assert.Equal(ChangeState.Applying, deferred.State);
                Assert.Equal(AutomationErrors.StorageUnavailable, deferred.ErrorCode);
                Assert.Equal("relay.example.com", runtime.Configuration.Clients["new-agent"].AgentServerHost);
                await clientEditor.DeleteAsync("new-agent", CancellationToken.None);
                Assert.False(runtime.Configuration.Clients.ContainsKey("new-agent"));
                cmd.CommandText = "DROP TRIGGER fail_terminal_once";
                await cmd.ExecuteNonQueryAsync();
            }
            using (var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                while ((await store.GetChangeAsync(newSub.Request.ChangeRequestId, settlement.Token))!.State != ChangeState.Applied)
                    await Task.Delay(30, settlement.Token);
            }

            // 6. Recovery requires an outcome associated with the exact change request.
            using var delTarget = JsonDocument.Parse("""{"clientId":"gone-client","channelId":"echo"}""");
            using var delPayload = JsonDocument.Parse("""{"channelId":"echo"}""");
            var delSub = await service.SubmitAsync("channel.delete", delTarget.RootElement, delPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(delSub.Ok);
            Assert.True(await store.TransitionChangeAsync(delSub.Request!.ChangeRequestId, ChangeState.Approved, [ChangeState.Pending],
                "admin", null, DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.True(await store.TransitionChangeAsync(delSub.Request.ChangeRequestId, ChangeState.Applying, [ChangeState.Approved],
                "admin", null, DateTimeOffset.UtcNow, CancellationToken.None));
            await service.ReconcileAsync(CancellationToken.None);
            var delStored = await store.GetChangeAsync(delSub.Request.ChangeRequestId, CancellationToken.None);
            Assert.Equal(ChangeState.Approved, delStored!.State);

            Assert.True(await store.TransitionChangeAsync(delSub.Request.ChangeRequestId, ChangeState.Applying, [ChangeState.Approved],
                "admin", null, DateTimeOffset.UtcNow, CancellationToken.None));
            await store.RecordExecutionOutcomeAsync(delSub.Request.ChangeRequestId, ChangeState.Applied, null, CancellationToken.None);
            await service.ReconcileAsync(CancellationToken.None);
            Assert.Equal(ChangeState.Applied, (await store.GetChangeAsync(delSub.Request.ChangeRequestId, CancellationToken.None))!.State);

            var existingClient = await service.SubmitAsync("client.create", dupTarget.RootElement, dupPayload.RootElement, null,
                "device-a", Guid.NewGuid().ToString(), CancellationToken.None, "thumb-a");
            Assert.True(existingClient.Ok);
            Assert.True((await service.ApproveAsync(existingClient.Request!.ChangeRequestId, "admin", CancellationToken.None)).Ok);
            Assert.True(await store.TransitionChangeAsync(existingClient.Request.ChangeRequestId, ChangeState.Applying, [ChangeState.Approved],
                "admin", null, DateTimeOffset.UtcNow, CancellationToken.None));
            await service.ReconcileAsync(CancellationToken.None);
            Assert.Equal(ChangeState.Approved, (await store.GetChangeAsync(existingClient.Request.ChangeRequestId, CancellationToken.None))!.State);
        }
        finally
        {
            await proxy.StopAsync(CancellationToken.None);
            proxy.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    private static int FreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
