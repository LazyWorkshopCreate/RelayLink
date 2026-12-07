namespace RelayLink.Cli;

/// <summary>
/// 解析全局选项，定位命令，并验证子命令参数的取值边界。
/// </summary>
public sealed class CliOptions
{
    public string? Profile { get; private set; }
    public string? Entry { get; private set; }
    public int? DashboardPort { get; private set; }
    public bool Json { get; private set; }
    public bool DryRun { get; private set; }
    public bool Yes { get; private set; }
    public bool Wait { get; private set; }
    public bool Verbose { get; private set; }
    public bool Help { get; private set; }
    public int? TimeoutSeconds { get; private set; }
    public string? Spki { get; private set; }
    public bool AcceptSpki { get; private set; }
    public bool Force { get; private set; }
    public string? ResumeRequestId { get; private set; }
    public string? ResumeUserCode { get; private set; }
    public int? ApiVersion { get; private set; }

    public string? Subject { get; private set; }
    public List<string> Scopes { get; } = [];
    public List<string> Positional { get; } = [];

    /// <summary>第一个非选项 token 的索引（即子命令），由 TryParse 记录。</summary>
    public int CommandIndex { get; private set; } = -1;

    /// <summary>全局选项及其值占用的参数索引。子命令 rest 构造时排除它们。</summary>
    public HashSet<int> GlobalOptionIndices { get; } = [];

    /// <summary>全局选项的「名 → 是否带值」表。带值的选项会吞掉下一个 token。</summary>
    private static readonly Dictionary<string, bool> GlobalOptions = new(StringComparer.Ordinal)
    {
        ["--profile"] = true,
        ["--entry"] = true,
        ["--dashboard-port"] = true,
        ["--json"] = false,
        ["--dry-run"] = false,
        ["--yes"] = false,
        ["-y"] = false,
        ["--wait"] = false,
        ["--verbose"] = false,
        ["--help"] = false,
        ["-h"] = false,
        ["--timeout"] = true,
        ["--scope"] = true,
        ["--subject"] = true,
        ["--spki"] = true,
        ["--accept-spki"] = false,
        ["--request"] = true,
        ["--code"] = true,
        ["--force"] = false,
        ["--api-version"] = true
    };

    private static readonly HashSet<string> SubValueOptions = new(StringComparer.Ordinal)
    {
        "--target", "--channel", "--display-name", "--enabled", "--max-connections", "--target-connect-timeout",
        "--udp-idle-timeout", "--tag", "--tags", "--idempotency-key", "--type", "--payload", "--reason", "--host"
    };

    private static readonly HashSet<string> SubFlags = new(StringComparer.Ordinal) { "--reset" };

    private static string OptionName(string token)
    {
        var separator = token.IndexOf('=');
        return separator >= 0 ? token[..separator] : token;
    }

    private static bool TryReadValue(string[] args, string name, ref int index, out string? value)
    {
        var token = args[index];
        if (token.Length > name.Length)
        {
            value = token[(name.Length + 1)..];
            return true;
        }
        if (index + 1 < args.Length)
        {
            var next = OptionName(args[index + 1]);
            if (!GlobalOptions.ContainsKey(next) && !SubValueOptions.Contains(next) && !SubFlags.Contains(next))
            {
                value = args[++index];
                return true;
            }
        }
        value = null;
        return false;
    }

    public static IReadOnlyList<KeyValuePair<string, string>> ReadSubOptions(string[] args)
    {
        var options = new List<KeyValuePair<string, string>>();
        for (var index = 0; index < args.Length; index++)
        {
            var token = args[index];
            if (!token.StartsWith('-') || token.Length <= 1) continue;
            var name = OptionName(token);
            if (SubValueOptions.Contains(name))
            {
                if (!TryReadValue(args, name, ref index, out var value))
                    throw new ArgumentException($"选项 {name} 缺少值。");
                options.Add(new(name.TrimStart('-'), value!));
            }
            else if (SubFlags.Contains(name))
            {
                if (name != token) throw new ArgumentException($"选项 {name} 不接受值。");
                options.Add(new(name.TrimStart('-'), "true"));
            }
        }
        return options;
    }

    public static bool TryParse(string[] args, out CliOptions options, out string? error)
    {
        options = new CliOptions();
        error = null;
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];

            if (!argument.StartsWith('-') || argument.Length <= 1)
            {
                // 子命令与其余位置参数：只把第一个记为命令名。
                if (options.CommandIndex < 0) options.CommandIndex = index;
                options.Positional.Add(argument);
                continue;
            }

            var name = OptionName(argument);
            var optionIndex = index;
            if (!GlobalOptions.TryGetValue(name, out var takesValue))
            {
                if (SubFlags.Contains(name) && name != argument)
                {
                    error = $"选项 {name} 不接受值。";
                    return false;
                }
                if (options.CommandIndex < 0) options.CommandIndex = index;
                options.Positional.Add(argument);
                if (SubValueOptions.Contains(name))
                {
                    if (!TryReadValue(args, name, ref index, out var subValue))
                    {
                        error = $"选项 {name} 缺少值。";
                        return false;
                    }
                    if (index != optionIndex) options.Positional.Add(subValue!);
                }
                continue;
            }

            string? value = null;
            if (takesValue && !TryReadValue(args, name, ref index, out value))
            {
                error = $"选项 {name} 缺少值。";
                return false;
            }
            if (!takesValue && name != argument)
            {
                error = $"选项 {name} 不接受值。";
                return false;
            }
            options.GlobalOptionIndices.Add(optionIndex);
            options.GlobalOptionIndices.Add(index);

            switch (name)
            {
                case "--profile": options.Profile = value; break;
                case "--entry": options.Entry = value; break;
                case "--dashboard-port":
                    if (!int.TryParse(value, out var parsed)) { error = "--dashboard-port 必须是整数。"; return false; }
                    options.DashboardPort = parsed;
                    break;
                case "--json": options.Json = true; break;
                case "--dry-run": options.DryRun = true; break;
                case "--yes" or "-y": options.Yes = true; break;
                case "--wait": options.Wait = true; break;
                case "--verbose": options.Verbose = true; break;
                case "--help" or "-h": options.Help = true; break;
                case "--timeout":
                    if (!int.TryParse(value, out var seconds) || seconds <= 0) { error = "--timeout 必须是正整数秒。"; return false; }
                    options.TimeoutSeconds = seconds;
                    break;
                case "--scope":
                    if (value is not null) options.Scopes.Add(value);
                    break;
                case "--subject": options.Subject = value; break;
                case "--spki": options.Spki = value; break;
                case "--accept-spki": options.AcceptSpki = true; break;
                case "--request": options.ResumeRequestId = value; break;
                case "--code": options.ResumeUserCode = value; break;
                case "--force": options.Force = true; break;
                case "--api-version":
                    if (!int.TryParse(value, out var apiVersion) || apiVersion <= 0) { error = "--api-version 必须是正整数。"; return false; }
                    options.ApiVersion = apiVersion;
                    break;
            }
        }

        return true;
    }

    /// <summary>非 TTY 时不阻塞等待交互确认；这是 agent 环境的基本要求。</summary>
    public static bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;
}
