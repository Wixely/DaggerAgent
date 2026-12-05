using System.Text;
using System.Text.Json;
using Daggeragent.Configuration;

namespace Daggeragent.Tools;

/// <summary>
/// Translates a list of <see cref="McpServerConfig"/> entries into the on-disk config
/// formats expected by Claude Code CLI (JSON) and Codex CLI (TOML <c>-c</c> overrides), so a spawned CLI can
/// be handed the same MCP servers DaggerAgent has configured. Only servers with
/// <see cref="McpServerConfig.PassthroughToCli"/>=true should be passed in here — the
/// caller is responsible for filtering; this helper renders whatever it's given.
/// </summary>
internal static class CliMcpConfigBuilder
{
    private static readonly JsonSerializerOptions ClaudeJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Claude CLI mcp config (--mcp-config &lt;file&gt;): JSON with <c>mcpServers</c> keyed by name.
    /// Each entry is either <c>{type:"http", url, headers?}</c> or <c>{type:"stdio", command, args?, env?}</c>.
    /// </summary>
    public static string BuildClaudeConfig(IEnumerable<McpServerConfig> servers)
    {
        var mcp = new Dictionary<string, object>();
        foreach (var s in servers)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            if (!string.IsNullOrWhiteSpace(s.Url))
            {
                var entry = new Dictionary<string, object?>
                {
                    ["type"] = "http",
                    ["url"] = s.Url,
                };
                if (!string.IsNullOrWhiteSpace(s.AuthHeader))
                    entry["headers"] = new Dictionary<string, string> { ["Authorization"] = s.AuthHeader };
                mcp[s.Name] = entry;
            }
            else if (!string.IsNullOrWhiteSpace(s.Command))
            {
                var entry = new Dictionary<string, object?>
                {
                    ["type"] = "stdio",
                    ["command"] = s.Command,
                };
                if (s.Arguments.Count > 0) entry["args"] = s.Arguments;
                if (s.EnvironmentVariables.Count > 0) entry["env"] = s.EnvironmentVariables;
                mcp[s.Name] = entry;
            }
            // else: misconfigured server — skip
        }
        return JsonSerializer.Serialize(new { mcpServers = mcp }, ClaudeJson);
    }

    /// <summary>
    /// GitHub Copilot CLI mcp config: same JSON shape as Claude — a top-level
    /// <c>mcpServers</c> map keyed by server name with <c>{type:"http", url, headers?}</c> or
    /// <c>{type:"stdio", command, args?, env?}</c> entries. Copilot accepts this either via
    /// the persistent <c>~/.copilot/mcp-config.json</c> or per-invocation via
    /// <c>--additional-mcp-config @&lt;path&gt;</c>. We use the latter so a per-call temp file
    /// keeps the generated servers scoped to one run and cleans up on exit.
    /// </summary>
    public static string BuildCopilotConfig(IEnumerable<McpServerConfig> servers) =>
        BuildClaudeConfig(servers);

    /// <summary>
    /// Codex MCP servers as <c>-c</c> config overrides, so they apply on top of the user's own
    /// <c>CODEX_HOME</c> (auth, sessions, config) instead of replacing it with a temp home.
    /// <see cref="CodexMcpOverrides.ConfigOverrides"/> are the values that each follow a
    /// <c>-c</c> flag; <see cref="CodexMcpOverrides.Environment"/> holds the servers' environment
    /// values, which go into the Codex process environment and are forwarded by name through
    /// <c>env_vars</c> — so secrets stay off the command line. A variable two servers set to
    /// different values can't be shared that way, so the later server gets it inline in <c>env</c>.
    /// Codex's config only takes stdio servers, so HTTP ones are skipped, as are names Codex
    /// can't take as a key; <see cref="CodexMcpOverrides.Skipped"/> says which and why.
    /// </summary>
    public static CodexMcpOverrides BuildCodexConfigOverrides(IEnumerable<McpServerConfig> servers)
    {
        var overrides = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var skipped = new List<string>();

        foreach (var s in servers)
        {
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            if (!string.IsNullOrWhiteSpace(s.Url) && string.IsNullOrWhiteSpace(s.Command))
            {
                skipped.Add($"{s.Name} (HTTP MCP servers aren't supported by the Codex CLI config; only stdio)");
                continue;
            }
            if (string.IsNullOrWhiteSpace(s.Command)) continue;
            // The override key is a dotted path, so a name with '.' or other punctuation would
            // land somewhere else in the config. Codex itself only accepts [A-Za-z0-9_-] names.
            if (!IsBareTomlKey(s.Name))
            {
                skipped.Add($"{s.Name} (Codex MCP server names may only contain letters, digits, '_' and '-')");
                continue;
            }

            var sb = new StringBuilder();
            sb.Append("mcp_servers.").Append(s.Name).Append("={command = ").Append(TomlString(s.Command));
            if (s.Arguments.Count > 0)
                sb.Append(", args = [").Append(string.Join(", ", s.Arguments.Select(TomlString))).Append(']');

            var forwarded = new List<string>();
            var inline = new List<string>();
            foreach (var (k, v) in s.EnvironmentVariables)
            {
                if (string.IsNullOrEmpty(k)) continue;
                if (!env.TryGetValue(k, out var existing))
                {
                    env[k] = v;
                    forwarded.Add(k);
                }
                else if (existing == v) forwarded.Add(k);
                else inline.Add((IsBareTomlKey(k) ? k : TomlString(k)) + " = " + TomlString(v));
            }
            if (forwarded.Count > 0)
                sb.Append(", env_vars = [").Append(string.Join(", ", forwarded.Select(TomlString))).Append(']');
            if (inline.Count > 0)
                sb.Append(", env = { ").Append(string.Join(", ", inline)).Append(" }");
            sb.Append('}');
            overrides.Add(sb.ToString());
        }
        return new CodexMcpOverrides(overrides, env, skipped);
    }

    /// <summary>Result of <see cref="BuildCodexConfigOverrides"/>.</summary>
    public sealed record CodexMcpOverrides(
        IReadOnlyList<string> ConfigOverrides,
        IReadOnlyDictionary<string, string> Environment,
        IReadOnlyList<string> Skipped);

    private static string TomlString(string s)
    {
        // TOML basic-string escaping: \\, \", \n, \r, \t.
        var sb = new StringBuilder(s.Length + 4);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static bool IsBareTomlKey(string k)
    {
        if (string.IsNullOrEmpty(k)) return false;
        foreach (var c in k)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-')) return false;
        }
        return true;
    }
}
