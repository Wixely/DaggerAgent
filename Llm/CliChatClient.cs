using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Daggeragent.Configuration;
using Daggeragent.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Daggeragent.Llm;

/// <summary>
/// <see cref="IChatClient"/> that uses an external CLI agent (Claude Code or Codex) as the
/// LLM backend. Each turn shells out to <c>claude -p</c> or <c>codex exec</c> with the latest
/// user message; the CLI does its own tool use against its own context. The session id the
/// CLI returns is cached in <see cref="CliSessionStore"/> keyed by job id, so follow-up turns
/// in the same conversation pass <c>--resume</c> and the spawned agent keeps continuity
/// rather than cold-starting every turn.
///
/// Each CLI runs in a line-per-event output mode (Claude <c>stream-json</c>, Codex
/// <c>--json</c>, Copilot <c>--output-format json</c>), so <see cref="GetStreamingResponseAsync"/>
/// yields the reply as it is written: token deltas for Claude and Copilot, whole messages for
/// Codex, whose JSON events carry no deltas.
///
/// DaggerAgent's own tools (built-in, MCP) are NOT forwarded — the CLI uses its native tool
/// surface. MCP servers configured with PassthroughToCli=true are written out to the CLI's
/// native config format for each invocation, same as the delegate_to_* tools.
/// </summary>
public sealed class CliChatClient : IChatClient
{
    public enum CliKind { Claude, Codex, Copilot }

    private readonly CliKind _kind;
    private readonly string _binary;
    private readonly string _sessionKey;
    private readonly string? _model;
    private readonly string? _jobId;
    private readonly TimeSpan _timeout;
    private readonly string _cwd;
    private readonly McpOptions _mcp;
    private readonly CliSessionStore _sessions;
    private readonly PermissionFlags _permission;
    private readonly string? _codexHome;
    private readonly ILogger _log;

    public CliChatClient(
        CliKind kind,
        string? model,
        string? jobId,
        TimeSpan timeout,
        string cwd,
        McpOptions mcp,
        CliSessionStore sessions,
        ILogger logger,
        string? binaryPathOverride = null,
        PermissionFlags? permission = null,
        string? codexHome = null)
    {
        _codexHome = codexHome;
        _kind = kind;
        var defaultBinary = kind switch
        {
            CliKind.Claude => "claude",
            CliKind.Codex => "codex",
            CliKind.Copilot => "copilot",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        _binary = string.IsNullOrWhiteSpace(binaryPathOverride) ? defaultBinary : binaryPathOverride.Trim();
        _sessionKey = defaultBinary;
        _model = model;
        _jobId = jobId;
        _timeout = timeout;
        _cwd = cwd;
        _mcp = mcp;
        _sessions = sessions;
        _permission = permission ?? PermissionFlags.None;
        _log = logger;
    }

    /// <summary>
    /// Per-endpoint permission configuration. Maps to <c>--permission-mode</c> / <c>--allowedTools</c>
    /// / <c>--dangerously-skip-permissions</c> for Claude, <c>--sandbox</c> / <c>--ask-for-approval</c>
    /// / <c>--skip-git-repo-check</c> for Codex, and <c>--allow-all-tools</c> / <c>--allow-all-paths</c> / <c>--allow-all-urls</c>
    /// / <c>--autopilot</c> / <c>--allow-tool</c> / <c>--deny-tool</c> / <c>--no-ask-user</c> for
    /// Copilot. Empty / default values mean "don't emit the flag at all" — the CLI's own default
    /// applies in that case.
    /// </summary>
    public sealed record PermissionFlags(
        string ClaudePermissionMode = "",
        IReadOnlyList<string>? ClaudeAllowedTools = null,
        bool ClaudeDangerouslySkipPermissions = false,
        string CodexSandbox = "",
        string CodexAskForApproval = "",
        bool CodexSkipGitRepoCheck = false,
        bool CopilotAllowAllTools = false,
        bool CopilotAllowAllPaths = false,
        bool CopilotAllowAllUrls = false,
        bool CopilotAutopilot = false,
        int CopilotMaxAutopilotContinues = 0,
        IReadOnlyList<string>? CopilotAllowedTools = null,
        IReadOnlyList<string>? CopilotDeniedTools = null,
        bool CopilotNoAskUser = false)
    {
        public static readonly PermissionFlags None = new();
    }

    /// <summary>
    /// Argument list for one Codex turn:
    /// <c>codex [-c …] [--ask-for-approval X] exec --json [--sandbox X] [--skip-git-repo-check] [resume ID] PROMPT</c>.
    /// <c>--ask-for-approval</c> is a top-level Codex option that <c>exec</c> rejects, so it goes
    /// before the subcommand; the rest are <c>exec</c> options and go after it, ahead of the
    /// <c>resume</c> subcommand so new and resumed turns get the same flags.
    /// </summary>
    internal static List<string> BuildCodexArguments(
        PermissionFlags permission, IReadOnlyList<string> configOverrides, string? resumeSession, string prompt)
    {
        var args = new List<string>();
        foreach (var o in configOverrides)
        {
            args.Add("-c");
            args.Add(o);
        }
        if (!string.IsNullOrWhiteSpace(permission.CodexAskForApproval))
        {
            args.Add("--ask-for-approval");
            args.Add(permission.CodexAskForApproval.Trim());
        }
        args.Add("exec");
        // --json prints one event per line (thread.started, item.completed, …) so each
        // agent message streams as it completes and the thread id arrives as data.
        args.Add("--json");
        if (!string.IsNullOrWhiteSpace(permission.CodexSandbox))
        {
            args.Add("--sandbox");
            args.Add(permission.CodexSandbox.Trim());
        }
        // Codex refuses to run exec outside a Git repository unless told otherwise. Opt-in
        // per endpoint so a repo working directory keeps the check.
        if (permission.CodexSkipGitRepoCheck) args.Add("--skip-git-repo-check");
        if (!string.IsNullOrWhiteSpace(resumeSession))
        {
            args.Add("resume");
            args.Add(resumeSession);
        }
        args.Add(prompt);
        return args;
    }

    public void Dispose() { }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType?.IsInstanceOfType(this) == true ? this : null;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var msgList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var prompt = BuildPrompt(msgList);
        if (string.IsNullOrWhiteSpace(prompt))
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "(no user prompt to forward to CLI)"))
            {
                ModelId = options?.ModelId ?? _model,
            };

        var run = await RunAsync(prompt, new DeltaSink(null), cancellationToken).ConfigureAwait(false);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, run.Text))
        {
            ModelId = options?.ModelId ?? _model,
            FinishReason = ChatFinishReason.Stop,
        };
    }

    /// <summary>
    /// Pick the prompt shape based on whether a CLI session is available to resume against.
    /// With a session: only the latest user message goes over the wire — Claude's own session
    /// store rehydrates the prior context via <c>--resume</c>. Without a session: the prior
    /// conversation is folded inline so context isn't lost (e.g. when the cwd changed mid-job
    /// invalidated the session, or turn 1 errored before stashing one).
    /// </summary>
    private string BuildPrompt(IReadOnlyList<ChatMessage> messages)
    {
        var latestUser = FindLatestUser(messages);
        var latest = latestUser is null ? "" : ExtractText(latestUser);
        if (string.IsNullOrWhiteSpace(latest)) return latest;

        if (_jobId is not null && _sessions.Get(_jobId, _sessionKey, _cwd) is not null)
            return latest;

        // No usable session — see if there's prior conversation to fold in. A brand-new job
        // only has [system, user(first prompt)] so prior is empty and we send just the latest
        // (current behaviour). A continuation has assistant turns in between — include those.
        var transcript = BuildTranscript(messages, exclude: latestUser);
        if (string.IsNullOrEmpty(transcript)) return latest;

        _log.LogInformation(
            "CLI {Binary} job {JobId}: no resumable session — including {PriorChars} chars of prior conversation in the prompt",
            _binary, _jobId ?? "(none)", transcript.Length);

        return
            "[DaggerAgent: this conversation is being resumed without an active CLI session. " +
            "The prior turns are included below as context — treat them as established history " +
            "and continue from where they left off, then answer the latest user message.]\n\n" +
            "--- Prior conversation ---\n" +
            transcript +
            "\n--- Latest user message ---\n" +
            latest;
    }

    private static ChatMessage? FindLatestUser(IReadOnlyList<ChatMessage> messages)
    {
        ChatMessage? last = null;
        foreach (var m in messages)
        {
            if (m.Role == ChatRole.User) last = m;
        }
        return last;
    }

    private static string BuildTranscript(IReadOnlyList<ChatMessage> messages, ChatMessage? exclude)
    {
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            if (ReferenceEquals(m, exclude)) continue;
            // System (persona / preamble) is intentionally skipped — Claude's own system prompt
            // would clash with ours. Only User and Assistant turns are folded in as context.
            if (m.Role != ChatRole.User && m.Role != ChatRole.Assistant) continue;
            var text = ExtractText(m);
            if (string.IsNullOrEmpty(text)) continue;
            var label = m.Role == ChatRole.User ? "User" : "Assistant";
            if (sb.Length > 0) sb.AppendLine();
            sb.Append('[').Append(label).Append("]:\n").AppendLine(text);
        }
        return sb.ToString();
    }

    private static string ExtractText(ChatMessage msg)
    {
        // Concatenate any text content parts; ignore images/tool results — the CLI's -p mode
        // takes plain text input only. Multimodal turns will lose attachments.
        if (!string.IsNullOrEmpty(msg.Text)) return msg.Text;
        var sb = new StringBuilder();
        foreach (var c in msg.Contents)
        {
            if (c is TextContent tc && !string.IsNullOrEmpty(tc.Text))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(tc.Text);
            }
        }
        return sb.ToString();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var msgList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var prompt = BuildPrompt(msgList);
        var modelId = options?.ModelId ?? _model;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "(no user prompt to forward to CLI)")
            {
                ModelId = modelId,
                FinishReason = ChatFinishReason.Stop,
            };
            yield break;
        }

        // The CLI runs on a background task; each text fragment it prints is handed over a
        // channel and yielded as its own update, so callers see the reply as it is written.
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var sink = new DeltaSink(channel.Writer);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runTask = RunAndCompleteAsync();

        async Task<CliRunResult> RunAndCompleteAsync()
        {
            try { return await RunAsync(prompt, sink, runCts.Token).ConfigureAwait(false); }
            finally { channel.Writer.TryComplete(); }
        }

        var finished = false;
        try
        {
            await foreach (var delta in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return new ChatResponseUpdate(ChatRole.Assistant, delta) { ModelId = modelId };

            var run = await runTask.ConfigureAwait(false);
            // Nothing streamed (an error before any output, or a CLI that printed no deltas):
            // the final text is the whole reply. A failure after text streamed still has to
            // reach the caller, so it follows what was already sent.
            if (!sink.EmittedAny)
                yield return new ChatResponseUpdate(ChatRole.Assistant, run.Text) { ModelId = modelId };
            else if (!run.Succeeded)
                yield return new ChatResponseUpdate(ChatRole.Assistant, "\n\n" + run.Text) { ModelId = modelId };

            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, ModelId = modelId, FinishReason = ChatFinishReason.Stop };
            finished = true;
        }
        finally
        {
            // The caller stopped reading early — kill the CLI rather than leave it running.
            if (!finished)
            {
                runCts.Cancel();
                try { await runTask.ConfigureAwait(false); }
                catch { /* cancelled or failed; the caller has already moved on */ }
            }
        }
    }

    /// <summary>Outcome of one CLI turn. <see cref="Text"/> is the reply, or an error message when <see cref="Succeeded"/> is false.</summary>
    private sealed record CliRunResult(string Text, bool Succeeded, bool PartialMessagesUnsupported = false);

    /// <summary>
    /// Collects the reply text a CLI streams and forwards each fragment to an optional channel.
    /// <see cref="Break"/> marks the end of one text block (an assistant message, or the text
    /// before a tool call), so the next block starts on a new paragraph instead of running on.
    /// Only the stdout reader writes to it; the totals are read once the run has finished.
    /// </summary>
    private sealed class DeltaSink(ChannelWriter<string>? writer)
    {
        private readonly StringBuilder _text = new();
        private bool _break;

        public bool EmittedAny => _text.Length > 0;
        public string Text => _text.ToString();

        public void Break() => _break = true;

        public void Append(string? delta)
        {
            if (string.IsNullOrEmpty(delta)) return;
            if (_break && _text.Length > 0) delta = "\n\n" + delta;
            _break = false;
            _text.Append(delta);
            writer?.TryWrite(delta);
        }
    }

    /// <summary>
    /// Claude binaries that rejected <c>--include-partial-messages</c> (older CLI builds). They
    /// still get <c>stream-json</c>, which streams whole assistant messages rather than deltas.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_noPartialMessages = new(StringComparer.OrdinalIgnoreCase);

    private async Task<CliRunResult> RunAsync(string prompt, DeltaSink sink, CancellationToken ct)
    {
        var result = await RunOnceAsync(prompt, sink, ct).ConfigureAwait(false);
        if (!result.PartialMessagesUnsupported) return result;

        _log.LogWarning(
            "CLI {Binary} does not support --include-partial-messages; streaming whole messages instead. Update the Claude CLI for token-level streaming.",
            _binary);
        s_noPartialMessages[_binary] = true;
        return await RunOnceAsync(prompt, sink, ct).ConfigureAwait(false);
    }

    private async Task<CliRunResult> RunOnceAsync(string prompt, DeltaSink sink, CancellationToken ct)
    {
        var partialMessages = _kind == CliKind.Claude && !s_noPartialMessages.ContainsKey(_binary);
        var passthrough = _mcp.Servers.Where(s => s.Enabled && s.PassthroughToCli).ToList();
        string? resumeSession = null;
        if (_jobId is not null)
        {
            // Cwd is part of the resume key because Claude stores sessions per project dir —
            // handing it an id from a different cwd makes it bail with "No conversation found".
            resumeSession = _sessions.Get(_jobId, _sessionKey, _cwd);
            if (resumeSession is null)
            {
                var staleCwd = _sessions.GetStoredCwd(_jobId, _sessionKey);
                if (staleCwd is not null && !string.Equals(staleCwd, _cwd, StringComparison.OrdinalIgnoreCase))
                {
                    _log.LogInformation(
                        "CLI {Binary} job {JobId}: dropping resume session (was for cwd={OldCwd}, now cwd={NewCwd}) — starting fresh session",
                        _binary, _jobId, staleCwd, _cwd);
                    _sessions.Clear(_jobId, _sessionKey);
                }
            }
        }

        var tempDir = Path.Combine(Path.GetTempPath(),
            "dagger-cli-" + Guid.NewGuid().ToString("N")[..16]);
        Directory.CreateDirectory(tempDir);
        var wallClock = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _binary,
                WorkingDirectory = _cwd,
                // Redirect stdin so we can close it immediately — Claude Code CLI waits ~3s
                // for piped input on a non-TTY stdin (which an inherited server stdin is),
                // then exits with code 1. Closing signals EOF up-front.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            if (_kind == CliKind.Claude)
            {
                var configPath = Path.Combine(tempDir, "claude-mcp.json");
                await File.WriteAllTextAsync(configPath, CliMcpConfigBuilder.BuildClaudeConfig(passthrough), ct).ConfigureAwait(false);
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add(prompt);
                // stream-json writes one event per line as the run goes (text deltas with
                // --include-partial-messages) and ends with the same result envelope that
                // --output-format json prints. --verbose is required to combine it with -p.
                psi.ArgumentList.Add("--output-format");
                psi.ArgumentList.Add("stream-json");
                psi.ArgumentList.Add("--verbose");
                if (partialMessages) psi.ArgumentList.Add("--include-partial-messages");
                psi.ArgumentList.Add("--mcp-config");
                psi.ArgumentList.Add(configPath);
                if (!string.IsNullOrWhiteSpace(_model))
                {
                    psi.ArgumentList.Add("--model");
                    psi.ArgumentList.Add(_model);
                }
                if (!string.IsNullOrWhiteSpace(resumeSession))
                {
                    psi.ArgumentList.Add("--resume");
                    psi.ArgumentList.Add(resumeSession!);
                }
                // Per-endpoint permission posture. Dangerously-skip wins over permission-mode
                // (passing both is redundant; Claude accepts either). Allowed-tools is additive
                // and useful even when a mode is set.
                if (_permission.ClaudeDangerouslySkipPermissions)
                {
                    psi.ArgumentList.Add("--dangerously-skip-permissions");
                }
                else if (!string.IsNullOrWhiteSpace(_permission.ClaudePermissionMode))
                {
                    psi.ArgumentList.Add("--permission-mode");
                    psi.ArgumentList.Add(_permission.ClaudePermissionMode.Trim());
                }
                if (_permission.ClaudeAllowedTools is { Count: > 0 } allow)
                {
                    psi.ArgumentList.Add("--allowedTools");
                    psi.ArgumentList.Add(string.Join(' ', allow.Where(s => !string.IsNullOrWhiteSpace(s))));
                }
            }
            else if (_kind == CliKind.Codex)
            {
                // MCP servers go in as -c overrides on top of the user's own CODEX_HOME, which
                // holds their login, config and the sessions `exec resume` looks up. Replacing
                // it with a temp home would hide all three. CodexHome on the endpoint points it
                // somewhere else explicitly; otherwise Codex's normal lookup applies.
                var mcp = CliMcpConfigBuilder.BuildCodexConfigOverrides(passthrough);
                foreach (var skipped in mcp.Skipped)
                    _log.LogWarning("CLI {Binary}: MCP server {Server} not passed to Codex", _binary, skipped);
                foreach (var (k, v) in mcp.Environment) psi.Environment[k] = v;
                if (!string.IsNullOrWhiteSpace(_codexHome))
                    psi.Environment["CODEX_HOME"] = _codexHome.Trim();
                foreach (var arg in BuildCodexArguments(_permission, mcp.ConfigOverrides, resumeSession, prompt))
                    psi.ArgumentList.Add(arg);
            }
            else // Copilot
            {
                // Same mcpServers JSON shape as Claude — supplied per-invocation via
                // --additional-mcp-config @<path>. Copilot supports both HTTP and stdio MCP
                // servers (unlike Codex which is stdio-only), so nothing is skipped.
                var configPath = Path.Combine(tempDir, "copilot-mcp.json");
                await File.WriteAllTextAsync(configPath, CliMcpConfigBuilder.BuildCopilotConfig(passthrough), ct).ConfigureAwait(false);
                // Deliberately DO NOT override COPILOT_HOME: the subprocess must inherit the
                // user's auth (~/.copilot/auth) and built-in skills. Pointing COPILOT_HOME at
                // an empty temp dir isolates state, but the price is losing the /login token
                // — every subprocess would fail with "No authentication information found."
                psi.ArgumentList.Add("-p");
                psi.ArgumentList.Add(prompt);
                psi.ArgumentList.Add("--output-format");
                psi.ArgumentList.Add("json");
                // --silent drops the human-readable header/usage block so JSONL parsing sees
                // only the model's structured events.
                psi.ArgumentList.Add("--silent");
                psi.ArgumentList.Add("--additional-mcp-config");
                psi.ArgumentList.Add("@" + configPath);
                if (!string.IsNullOrWhiteSpace(_model))
                {
                    psi.ArgumentList.Add("--model");
                    psi.ArgumentList.Add(_model);
                }
                if (!string.IsNullOrWhiteSpace(resumeSession))
                {
                    // --session-id is exact match (vs --resume which does fuzzy/prefix matching).
                    // We stored the id ourselves so we always want an exact match.
                    psi.ArgumentList.Add("--session-id");
                    psi.ArgumentList.Add(resumeSession!);
                }
                // Non-interactive mode requires --allow-all-tools (per `copilot --help`:
                // "required for non-interactive mode"). --no-ask-user is enforced for the
                // same reason — the ask_user tool would deadlock a subprocess. Both are
                // always-on regardless of endpoint config; the AllowAllTools/NoAskUser
                // fields on the endpoint stay in the DTO for round-trip compat but do not
                // gate emission of these flags.
                psi.ArgumentList.Add("--allow-all-tools");
                psi.ArgumentList.Add("--no-ask-user");
                if (_permission.CopilotAllowAllPaths) psi.ArgumentList.Add("--allow-all-paths");
                if (_permission.CopilotAllowAllUrls) psi.ArgumentList.Add("--allow-all-urls");
                if (_permission.CopilotAutopilot)
                {
                    psi.ArgumentList.Add("--autopilot");
                    if (_permission.CopilotMaxAutopilotContinues > 0)
                    {
                        psi.ArgumentList.Add("--max-autopilot-continues");
                        psi.ArgumentList.Add(_permission.CopilotMaxAutopilotContinues.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
                if (_permission.CopilotAllowedTools is { Count: > 0 } cAllow)
                {
                    // Copilot takes --allow-tool as a repeatable single-value flag (one tool per flag).
                    foreach (var t in cAllow.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        psi.ArgumentList.Add("--allow-tool");
                        psi.ArgumentList.Add(t);
                    }
                }
                if (_permission.CopilotDeniedTools is { Count: > 0 } cDeny)
                {
                    foreach (var t in cDeny.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        psi.ArgumentList.Add("--deny-tool");
                        psi.ArgumentList.Add(t);
                    }
                }
            }

            _log.LogInformation(
                "CLI endpoint turn: binary={Binary} job={JobId} resume={Resume} passthrough={Count} cwd={Cwd} model={Model} promptChars={PromptChars}",
                _binary, _jobId ?? "(none)", resumeSession is not null, passthrough.Count, _cwd, _model ?? "(default)", prompt.Length);
            _log.LogDebug(
                "CLI endpoint args: {Args}",
                FormatArgsForLog(psi.ArgumentList));

            Process proc;
            try { proc = Process.Start(psi)!; }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
            {
                _log.LogError(ex, "Failed to start CLI binary {Binary}", _binary);
                return Failed($"Error: failed to start '{_binary}' — is it installed and on PATH? ({ex.Message})");
            }

            try { proc.StandardInput.Close(); }
            catch (Exception ex) { _log.LogDebug(ex, "Closing stdin for {Binary} failed (likely already closed)", _binary); }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);
            await using var killReg = timeoutCts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { /* race with exit */ }
            });

            // Read the pipes WITHOUT passing the timeout token — on timeout the kill registration
            // closes the pipes naturally and these tasks complete with whatever Claude had buffered.
            // Passing the token would race the kill: the reader could cancel before the pipes drain,
            // leaving us with empty stdout/stderr and no diagnostic data on timeout.
            // Stdout is read line by line so each event's text reaches the sink as it is printed.
            var stdoutBuffer = new StringBuilder();
            var stdoutTask = ReadLinesAsync(proc.StandardOutput, stdoutBuffer, line => OnStdoutLine(line, sink, partialMessages));
            var stderrTask = proc.StandardError.ReadToEndAsync();
            try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                // Capture whatever Claude managed to write before we killed it — a hung run is
                // useless to debug without knowing what it printed. Use a short bounded wait
                // because the pipes should already be closing as the kill propagates.
                wallClock.Stop();
                // The buffer holds every line read so far, even if a grandchild keeps the pipe open.
                await ProcessOutput.ReadPartialAsync(stdoutTask).ConfigureAwait(false);
                string partialStdout;
                lock (stdoutBuffer) partialStdout = stdoutBuffer.ToString();
                var partialStderr = await ProcessOutput.ReadPartialAsync(stderrTask).ConfigureAwait(false);
                _log.LogError(
                    "CLI {Binary} job {JobId} timed out after {TimeoutSec}s (wallMs={WallMs}). partialStdoutChars={StdoutChars} partialStderrChars={StderrChars} partialStderr={Stderr} partialStdout={Stdout}",
                    _binary, _jobId ?? "(none)", _timeout.TotalSeconds, wallClock.ElapsedMilliseconds,
                    partialStdout.Length, partialStderr.Length,
                    Truncate(partialStderr, 2000), Truncate(partialStdout, 2000));
                var bits = new List<string>();
                var trimmedErr = partialStderr.Trim();
                if (trimmedErr.Length > 0) bits.Add($"stderr: {Truncate(trimmedErr, 600)}");
                var trimmedOut = partialStdout.Trim();
                if (trimmedOut.Length > 0) bits.Add($"stdout: {Truncate(trimmedOut, 600)}");
                if (bits.Count == 0) bits.Add("(no stdout / stderr captured — claude.exe was idle or stuck before printing anything; check auth / network / MCP transport)");
                return Failed($"Error: '{_binary}' timed out after {_timeout.TotalSeconds:F0}s.\n{string.Join("\n", bits)}");
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
            {
                // An older Claude CLI rejects the flag before doing anything; the caller retries
                // without it. Nothing has streamed, so the retry starts from a clean sink.
                if (partialMessages && (stderr + stdout).Contains("include-partial-messages", StringComparison.OrdinalIgnoreCase))
                    return new CliRunResult("", Succeeded: false, PartialMessagesUnsupported: true);

                // Claude often writes diagnostics to stdout (even on failure, in --output-format json
                // mode it sometimes prints a JSON error there). Log both streams so we don't lose
                // whichever one carries the real signal.
                _log.LogError(
                    "CLI {Binary} exited with code {ExitCode}. stderr={Stderr} stdout={Stdout}",
                    _binary, proc.ExitCode,
                    Truncate(stderr, 2000),
                    Truncate(stdout, 2000));
                var trimmedErr = stderr.Trim();
                if (trimmedErr.Length > 800) trimmedErr = trimmedErr[..800] + "…";
                var trimmedOut = stdout.Trim();
                if (trimmedOut.Length > 400) trimmedOut = trimmedOut[..400] + "…";
                var detail = trimmedErr.Length > 0
                    ? trimmedErr
                    : (trimmedOut.Length > 0 ? $"(no stderr; stdout was: {trimmedOut})" : "(no stderr or stdout)");
                // Codex's repository check names the flag that skips it; point at the endpoint
                // setting rather than leaving the user to map the flag back to config.
                if (_kind == CliKind.Codex && !_permission.CodexSkipGitRepoCheck
                    && (stderr + stdout).Contains("skip-git-repo-check", StringComparison.OrdinalIgnoreCase))
                    detail += $"\nThe working directory ({_cwd}) is not a trusted Git repository. Enable CodexSkipGitRepoCheck on this endpoint to run Codex outside a Git repository.";
                return Failed($"Error: {_binary} exited with code {proc.ExitCode}.\n{detail}");
            }

            if (!string.IsNullOrEmpty(stderr))
                _log.LogDebug("CLI {Binary} stderr (exit 0): {Stderr}", _binary, Truncate(stderr, 1000));

            wallClock.Stop();
            if (_kind == CliKind.Claude)
            {
                var text = ParseClaudeStreamJson(stdout, sink, out var outcome);
                _log.LogInformation(
                    "CLI endpoint done: binary={Binary} job={JobId} exit=0 wallMs={WallMs} stdoutChars={StdoutChars} resultChars={ResultChars} sessionId={SessionId} isError={IsError} apiStatus={ApiStatus} cliDurationMs={CliMs} cliApiMs={CliApiMs} costUsd={Cost} turns={Turns} inTok={InTok} outTok={OutTok} cacheReadTok={CacheReadTok} cacheCreateTok={CacheCreateTok}",
                    _binary, _jobId ?? "(none)",
                    wallClock.ElapsedMilliseconds, stdout.Length, text.Length,
                    outcome.SessionId ?? "(none)", outcome.IsError, outcome.ApiErrorStatus?.ToString() ?? "(none)",
                    outcome.DurationMs?.ToString() ?? "(none)", outcome.DurationApiMs?.ToString() ?? "(none)",
                    outcome.TotalCostUsd?.ToString() ?? "(none)", outcome.NumTurns?.ToString() ?? "(none)",
                    outcome.InputTokens?.ToString() ?? "(none)", outcome.OutputTokens?.ToString() ?? "(none)",
                    outcome.CacheReadTokens?.ToString() ?? "(none)", outcome.CacheCreationTokens?.ToString() ?? "(none)");
                if (outcome.IsError)
                {
                    // Claude can return is_error=true with exit code 0 (e.g. 404 model not found
                    // landed as JSON on stdout). Surface that loudly so it doesn't look like a
                    // silent success when the model never actually answered.
                    _log.LogWarning(
                        "CLI {Binary} job {JobId} returned is_error=true (apiStatus={ApiStatus}, result={Snippet})",
                        _binary, _jobId ?? "(none)", outcome.ApiErrorStatus?.ToString() ?? "(none)", Truncate(text, 400));
                }
                return new CliRunResult(text, !outcome.IsError);
            }
            else if (_kind == CliKind.Codex)
            {
                var text = ParseCodexJsonl(stdout, out var isError);
                _log.LogInformation(
                    "CLI endpoint done: binary={Binary} job={JobId} exit=0 wallMs={WallMs} stdoutChars={StdoutChars} resultChars={ResultChars} isError={IsError}",
                    _binary, _jobId ?? "(none)", wallClock.ElapsedMilliseconds, stdout.Length, text.Length, isError);
                return new CliRunResult(text, !isError);
            }
            else // Copilot
            {
                var text = ParseCopilotJsonl(stdout, out var outcome);
                _log.LogInformation(
                    "CLI endpoint done: binary={Binary} job={JobId} exit={CliExit} wallMs={WallMs} stdoutChars={StdoutChars} resultChars={ResultChars} sessionId={SessionId} events={Events} model={Model} outTok={OutTok} premiumReq={PremiumReq} apiMs={ApiMs} sessionMs={SessionMs}",
                    _binary, _jobId ?? "(none)", outcome.ExitCode?.ToString() ?? "0",
                    wallClock.ElapsedMilliseconds, stdout.Length, text.Length,
                    outcome.SessionId ?? "(none)", outcome.EventCount,
                    outcome.Model ?? "(none)",
                    outcome.OutputTokens?.ToString() ?? "(none)",
                    outcome.PremiumRequests?.ToString() ?? "(none)",
                    outcome.TotalApiDurationMs?.ToString() ?? "(none)",
                    outcome.SessionDurationMs?.ToString() ?? "(none)");
                if (outcome.IsError)
                {
                    _log.LogWarning(
                        "CLI {Binary} job {JobId} returned a non-zero result (exit={Exit}, result={Snippet})",
                        _binary, _jobId ?? "(none)", outcome.ExitCode?.ToString() ?? "?", Truncate(text, 400));
                }
                return new CliRunResult(text, !outcome.IsError);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch { /* best-effort */ }
        }

        static CliRunResult Failed(string message) => new(message, Succeeded: false);
    }

    /// <summary>
    /// Drains a pipe line by line into <paramref name="buffer"/> (locked, so a timeout can read
    /// what arrived so far), handing each line to <paramref name="onLine"/>. A parser that throws
    /// must not lose the rest of the output, so its exceptions are swallowed.
    /// </summary>
    private async Task<string> ReadLinesAsync(StreamReader reader, StringBuilder buffer, Action<string> onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (buffer) buffer.Append(line).Append('\n');
            try { onLine(line); }
            catch (Exception ex) { _log.LogDebug(ex, "CLI {Binary}: failed to read a streamed line", _binary); }
        }
        lock (buffer) return buffer.ToString();
    }

    private void OnStdoutLine(string line, DeltaSink sink, bool partialMessages)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{') return;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(trimmed); }
        catch (JsonException) { return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            switch (_kind)
            {
                case CliKind.Claude: OnClaudeEvent(root, sink, partialMessages); break;
                case CliKind.Codex: OnCodexEvent(root, sink); break;
                default: OnCopilotEvent(root, sink); break;
            }
        }
    }

    /// <summary>
    /// Claude <c>stream-json</c>: with partial messages, text arrives as
    /// <c>stream_event</c> / <c>content_block_delta</c> / <c>text_delta</c>, and each
    /// <c>content_block_start</c> begins a new block. Without them, each <c>assistant</c> event
    /// carries a finished message. Events from subagents (Task tool) carry the parent tool
    /// call's id and are not part of the reply.
    /// </summary>
    private static void OnClaudeEvent(JsonElement root, DeltaSink sink, bool partialMessages)
    {
        if (root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind != JsonValueKind.Null) return;
        var type = TryReadString(root, "type");

        if (partialMessages)
        {
            if (type != "stream_event" || !root.TryGetProperty("event", out var ev) || ev.ValueKind != JsonValueKind.Object) return;
            switch (TryReadString(ev, "type"))
            {
                case "content_block_start":
                    sink.Break();
                    break;
                case "content_block_delta":
                    if (ev.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object
                        && TryReadString(delta, "type") == "text_delta")
                        sink.Append(TryReadString(delta, "text"));
                    break;
            }
            return;
        }

        if (type != "assistant" || !root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object
            || !msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || TryReadString(block, "type") != "text") continue;
            sink.Break();
            sink.Append(TryReadString(block, "text"));
        }
    }

    /// <summary>Codex <c>exec --json</c>: each finished agent message is an <c>item.completed</c> event.</summary>
    private static void OnCodexEvent(JsonElement root, DeltaSink sink)
    {
        if (TryReadString(root, "type") != "item.completed"
            || !root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object
            || TryReadString(item, "type") != "agent_message") return;
        sink.Break();
        sink.Append(TryReadString(item, "text"));
    }

    /// <summary>Copilot JSONL: <c>assistant.message_delta</c> carries each fragment; <c>assistant.message_start</c> begins a message.</summary>
    private static void OnCopilotEvent(JsonElement root, DeltaSink sink)
    {
        switch (TryReadString(root, "type"))
        {
            case "assistant.message_start":
                sink.Break();
                break;
            case "assistant.message_delta":
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    sink.Append(TryReadString(data, "deltaContent"));
                break;
        }
    }

    /// <summary>
    /// Finds the terminal <c>result</c> event in <c>stream-json</c> output — the envelope
    /// <c>--output-format json</c> prints — and parses it as before. With no result event (the
    /// run crashed mid-way), the streamed text is returned rather than raw NDJSON.
    /// </summary>
    private string ParseClaudeStreamJson(string stdout, DeltaSink sink, out ClaudeOutcome outcome)
    {
        var lines = stdout.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && TryReadString(doc.RootElement, "type") == "result")
                    return ParseClaudeJson(line, out outcome);
            }
            catch (JsonException) { /* diagnostics interleaved with events — keep scanning */ }
        }

        outcome = default;
        if (sink.EmittedAny) return sink.Text;
        outcome.IsError = true;
        var trimmed = stdout.Trim();
        return trimmed.Length == 0 ? "(claude returned no output)" : $"Error: claude returned no result.\n{Truncate(trimmed, 600)}";
    }

    private string ParseClaudeJson(string stdout, out ClaudeOutcome outcome)
    {
        outcome = default;
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0) return "(claude returned no output)";
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return trimmed;
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                var msg = err.ValueKind == JsonValueKind.String ? err.GetString() : err.GetRawText();
                outcome.IsError = true;
                return $"Error from claude: {msg}";
            }

            outcome.SessionId = TryReadString(doc.RootElement, "session_id");
            outcome.IsError = TryReadBool(doc.RootElement, "is_error") ?? false;
            outcome.ApiErrorStatus = TryReadInt(doc.RootElement, "api_error_status");
            outcome.DurationMs = TryReadLong(doc.RootElement, "duration_ms");
            outcome.DurationApiMs = TryReadLong(doc.RootElement, "duration_api_ms");
            outcome.TotalCostUsd = TryReadDecimal(doc.RootElement, "total_cost_usd");
            outcome.NumTurns = TryReadInt(doc.RootElement, "num_turns");
            if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                outcome.InputTokens = TryReadLong(usage, "input_tokens");
                outcome.OutputTokens = TryReadLong(usage, "output_tokens");
                outcome.CacheReadTokens = TryReadLong(usage, "cache_read_input_tokens");
                outcome.CacheCreationTokens = TryReadLong(usage, "cache_creation_input_tokens");
            }

            if (_jobId is not null && !string.IsNullOrWhiteSpace(outcome.SessionId))
                _sessions.Set(_jobId, _sessionKey, _cwd, outcome.SessionId);

            if (doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
                return result.GetString() ?? "";
        }
        catch (JsonException) { /* fall through to raw */ }
        return trimmed;
    }

    private static string? TryReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool? TryReadBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
    private static int? TryReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    private static long? TryReadLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    private static decimal? TryReadDecimal(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? n : null;

    private struct ClaudeOutcome
    {
        public string? SessionId;
        public bool IsError;
        public int? ApiErrorStatus;
        public long? DurationMs;
        public long? DurationApiMs;
        public decimal? TotalCostUsd;
        public int? NumTurns;
        public long? InputTokens;
        public long? OutputTokens;
        public long? CacheReadTokens;
        public long? CacheCreationTokens;
    }

    /// <summary>
    /// Parses Codex <c>exec --json</c> output: <c>thread.started</c> carries the thread id that
    /// <c>exec resume</c> takes, each <c>item.completed</c> of type <c>agent_message</c> carries a
    /// finished message (the last one is the reply), and <c>turn.failed</c> / <c>error</c> report
    /// failures. Output with no JSON events at all is treated as plain text.
    /// </summary>
    private string ParseCodexJsonl(string stdout, out bool isError)
    {
        isError = false;
        string? lastMessage = null;
        string? error = null;
        var sawEvent = false;

        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = TryReadString(root, "type");
                if (type is null) continue;
                sawEvent = true;
                switch (type)
                {
                    case "thread.started":
                        var threadId = TryReadString(root, "thread_id");
                        if (_jobId is not null && !string.IsNullOrWhiteSpace(threadId))
                            _sessions.Set(_jobId, _sessionKey, _cwd, threadId);
                        break;
                    case "item.completed":
                        if (root.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
                            && TryReadString(item, "type") == "agent_message")
                            lastMessage = TryReadString(item, "text") ?? lastMessage;
                        break;
                    case "turn.failed":
                        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                            error = TryReadString(err, "message") ?? error;
                        break;
                    case "error":
                        error = TryReadString(root, "message") ?? error;
                        break;
                }
            }
        }

        if (!sawEvent) return ParseCodex(stdout);
        if (!string.IsNullOrEmpty(lastMessage)) return lastMessage;
        if (error is not null)
        {
            isError = true;
            return $"Error from codex: {error}";
        }
        return "(codex returned no output)";
    }

    private string ParseCodex(string stdout)
    {
        var trimmed = stdout.TrimEnd();
        if (trimmed.Length == 0) return "(codex returned no output)";

        // Heuristic 1: trailing JSON line with session_id.
        var lastNewline = trimmed.LastIndexOf('\n');
        var lastLine = lastNewline >= 0 ? trimmed[(lastNewline + 1)..] : trimmed;
        if (_jobId is not null && lastLine.StartsWith('{') && lastLine.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(lastLine);
                if (doc.RootElement.TryGetProperty("session_id", out var sid))
                {
                    var sessionId = sid.GetString();
                    if (!string.IsNullOrWhiteSpace(sessionId))
                        _sessions.Set(_jobId, _sessionKey, _cwd, sessionId);
                }
            }
            catch (JsonException) { /* ignore */ }
        }

        // Heuristic 2: a `Session: <id>` line anywhere in the output.
        if (_jobId is not null)
        {
            var sessionLineIdx = trimmed.IndexOf("Session:", StringComparison.OrdinalIgnoreCase);
            if (sessionLineIdx >= 0)
            {
                var nl = trimmed.IndexOf('\n', sessionLineIdx);
                var line = nl >= 0 ? trimmed[sessionLineIdx..nl] : trimmed[sessionLineIdx..];
                var parts = line.Split(':', 2);
                if (parts.Length == 2)
                {
                    var sessionId = parts[1].Trim();
                    if (!string.IsNullOrWhiteSpace(sessionId))
                        _sessions.Set(_jobId, _sessionKey, _cwd, sessionId);
                }
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Parses Copilot CLI's <c>--output-format json</c> output. Copilot emits JSONL — one JSON
    /// object per line, each shaped as
    /// <c>{ type, data: {…}, id, timestamp, parentId }</c>, EXCEPT <c>type:"result"</c> which
    /// places its fields (<c>sessionId</c>, <c>exitCode</c>, <c>usage</c>) at the top level.
    ///
    /// Event types we care about (schema verified against Copilot CLI 1.0.67):
    /// <list type="bullet">
    ///   <item><c>assistant.message</c> — canonical final assistant text at <c>data.content</c></item>
    ///   <item><c>assistant.message_delta</c> — streamed fragment at <c>data.deltaContent</c></item>
    ///   <item><c>result</c> — terminal event with <c>sessionId</c>, <c>exitCode</c>, <c>usage.*</c></item>
    ///   <item><c>session.warning</c> — non-fatal notice with <c>data.warningType</c> / <c>data.message</c></item>
    /// </list>
    /// </summary>
    private string ParseCopilotJsonl(string stdout, out CopilotOutcome outcome)
    {
        outcome = default;
        var trimmed = stdout.Trim();
        if (trimmed.Length == 0) return "(copilot returned no output)";

        var assistantMessage = new StringBuilder();       // preferred — from assistant.message.data.content
        var assistantDeltas = new StringBuilder();        // fallback — assembled from assistant.message_delta chunks
        var warnings = new StringBuilder();               // surfaced when there's no assistant text
        string? lastModel = null;

        foreach (var raw in trimmed.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            outcome.EventCount++;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                var root = doc.RootElement;
                var type = TryReadString(root, "type");
                if (type is null) continue;

                switch (type)
                {
                    case "result":
                        // Terminal event — fields sit at the top level, not under `data`.
                        outcome.SessionId = TryReadString(root, "sessionId") ?? outcome.SessionId;
                        outcome.ExitCode = TryReadInt(root, "exitCode");
                        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        {
                            outcome.PremiumRequests = TryReadInt(usage, "premiumRequests");
                            outcome.TotalApiDurationMs = TryReadLong(usage, "totalApiDurationMs");
                            outcome.SessionDurationMs = TryReadLong(usage, "sessionDurationMs");
                        }
                        if (outcome.ExitCode is int ec && ec != 0) outcome.IsError = true;
                        break;

                    case "assistant.message":
                        // Canonical final text of one assistant turn.
                        if (root.TryGetProperty("data", out var msgData) && msgData.ValueKind == JsonValueKind.Object)
                        {
                            var content = TryReadString(msgData, "content");
                            if (!string.IsNullOrEmpty(content))
                            {
                                if (assistantMessage.Length > 0) assistantMessage.Append('\n');
                                assistantMessage.Append(content);
                            }
                            lastModel = TryReadString(msgData, "model") ?? lastModel;
                            outcome.OutputTokens = TryReadLong(msgData, "outputTokens") ?? outcome.OutputTokens;
                        }
                        break;

                    case "assistant.message_delta":
                        // Streaming fragment — used as a fallback if no assistant.message lands
                        // (which would be unusual, but the delta stream carries the same text).
                        if (root.TryGetProperty("data", out var deltaData) && deltaData.ValueKind == JsonValueKind.Object)
                        {
                            var delta = TryReadString(deltaData, "deltaContent");
                            if (!string.IsNullOrEmpty(delta)) assistantDeltas.Append(delta);
                        }
                        break;

                    case "session.warning":
                        // Non-fatal — logged and surfaced when there's no assistant text at all.
                        if (root.TryGetProperty("data", out var warnData) && warnData.ValueKind == JsonValueKind.Object)
                        {
                            var msg = TryReadString(warnData, "message");
                            if (!string.IsNullOrEmpty(msg))
                            {
                                if (warnings.Length > 0) warnings.AppendLine();
                                warnings.Append("[copilot warning] ").Append(msg);
                            }
                        }
                        break;
                }
            }
        }

        outcome.Model = lastModel;

        // Copilot's session.warning events carry policy/config notices (e.g. "third-party MCP
        // servers disabled by org policy" — meaning our --additional-mcp-config is silently
        // ignored). Log those even when assistant text landed, otherwise the caller has no
        // signal that a passthrough server didn't actually make it to the CLI.
        if (warnings.Length > 0)
            _log.LogWarning("CLI {Binary} job {JobId} session warnings: {Warnings}",
                _binary, _jobId ?? "(none)", warnings.ToString());

        if (_jobId is not null && !string.IsNullOrWhiteSpace(outcome.SessionId))
            _sessions.Set(_jobId, _sessionKey, _cwd, outcome.SessionId!);

        // Prefer the fully-formed assistant.message content; fall back to concatenated deltas
        // if the run somehow didn't emit a final message event; then to warnings-only; then raw.
        if (assistantMessage.Length > 0) return assistantMessage.ToString();
        if (assistantDeltas.Length > 0) return assistantDeltas.ToString();
        if (warnings.Length > 0) return warnings.ToString();
        return trimmed;
    }

    private struct CopilotOutcome
    {
        public string? SessionId;
        public bool IsError;
        public int EventCount;
        public int? ExitCode;
        public int? PremiumRequests;
        public long? TotalApiDurationMs;
        public long? SessionDurationMs;
        public long? OutputTokens;
        public string? Model;
    }

    private static string FormatArgsForLog(System.Collections.ObjectModel.Collection<string> args)
    {
        // Surface the full launch arg list at Debug, but cap any single arg (the prompt can be
        // huge) so the log line stays readable. Quote args that contain whitespace.
        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            var a = Truncate(args[i], 400);
            if (a.Contains(' ') || a.Contains('\t') || a.Length == 0)
            {
                sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
            else sb.Append(a);
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";

}
