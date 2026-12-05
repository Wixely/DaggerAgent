using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Daggeragent.Configuration;
using Daggeragent.Mcp;
using Daggeragent.Persistence;
using Daggeragent.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Daggeragent.Server;

/// <summary>
/// HTML/JS/CSS shell for the embedded Web UI plus the read/write endpoints it depends on:
/// MCP server list, tool catalogue, slash-command catalogue, settings (runtime mutation
/// of <see cref="ToolsOptions"/>), per-job plan, pending writes (approve/discard).
///
/// All UI assets ship as <c>EmbeddedResource</c> entries in DaggerAgent.csproj
/// (Server\Ui\**) and are served via <see cref="EmbeddedAssets.TryGetUiAsset"/>.
/// </summary>
public static class AgentUiEndpoints
{
    public static IEndpointRouteBuilder MapAgentUi(this IEndpointRouteBuilder app, string basePath = "/agent")
    {
        var group = app.MapGroup(basePath);

        // ──────────────────────────── static assets ────────────────────────────

        // One shell for every viewport now. The HTML uses absolute hrefs
        // ("__BASE__/app.css") that are rewritten at serve time, so a configurable
        // basePath still works.
        //
        // No user-agent sniffing and so no Vary on it either, which means /agent/ui is
        // a plain cacheable response again rather than one that varies per device.
        var uiPrefix = $"{basePath}/ui";
        group.MapGet("/ui", () => ServeIndexHtml("index.html", uiPrefix));
        group.MapGet("/ui/{**path}", (string? path) =>
            string.IsNullOrEmpty(path) ? ServeIndexHtml("index.html", uiPrefix) : ServeAsset(path));

        // The separate mobile shell is gone, but this path outlived it: phones were
        // redirected here for months, so it is in bookmarks and home-screen shortcuts.
        // Kept as a redirect rather than removed. 302 and not 301 deliberately - a
        // permanent redirect would be cached by the browser and hard to take back.
        group.MapGet("/mobile", () => Results.Redirect(uiPrefix));

        // ──────────────────────────── endpoints (LLM) ────────────────────────────

        // Returns the configured endpoints + which one is currently active by default.
        group.MapGet("/endpoints", (IOptions<EndpointsOptions> endpoints) =>
        {
            var v = endpoints.Value;
            return Results.Json(new
            {
                defaultId = v.DefaultId,
                items = v.Items.Select(ToEndpointView).ToList(),
            }, JsonOpts.Default);
        });

        // Create or update by Id. API-key field is masked on GET but accepted as-typed on POST.
        // Sending an empty string clears the key; omitting the field keeps the existing value.
        group.MapPost("/endpoints", async (
            EndpointPatch patch,
            IOptions<EndpointsOptions> endpoints,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(patch.Id))
                return Results.BadRequest(new { error = "id required" });

            var view = await store.MutateAsync(() =>
            {
                var items = endpoints.Value.Items;
                var idx = items.FindIndex(e => string.Equals(e.Id, patch.Id, StringComparison.OrdinalIgnoreCase));
                // Copy-on-write: clone the target (or create new), patch the copy, then swap a new
                // Items list into place — never mutate an object/list a concurrent turn may be reading.
                var target = idx >= 0 ? items[idx].Clone() : new EndpointConfig { Id = patch.Id };

                if (patch.DisplayName is not null) target.DisplayName = patch.DisplayName;
                if (patch.Provider is not null) target.Provider = patch.Provider;
                if (patch.BaseUrl is not null) target.BaseUrl = patch.BaseUrl;
                if (patch.ApiKey is not null) target.ApiKey = patch.ApiKey;
                if (patch.DefaultModel is not null) target.DefaultModel = patch.DefaultModel;
                if (patch.RequestTimeoutSeconds is int t) target.RequestTimeoutSeconds = t;
                if (patch.Enabled is bool en) target.Enabled = en;
                if (patch.MaxContextTokens is int mct) target.MaxContextTokens = mct;
                if (patch.MaxOutputTokens is int mot) target.MaxOutputTokens = mot;
                if (patch.ClaudePermissionMode is not null) target.ClaudePermissionMode = patch.ClaudePermissionMode;
                if (patch.ClaudeAllowedTools is not null)
                    target.ClaudeAllowedTools = patch.ClaudeAllowedTools.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
                if (patch.ClaudeDangerouslySkipPermissions is bool skip) target.ClaudeDangerouslySkipPermissions = skip;
                if (patch.CodexSandbox is not null) target.CodexSandbox = patch.CodexSandbox;
                if (patch.CodexAskForApproval is not null) target.CodexAskForApproval = patch.CodexAskForApproval;
                if (patch.CodexSkipGitRepoCheck is bool cxSkipGit) target.CodexSkipGitRepoCheck = cxSkipGit;
                if (patch.CodexHome is not null) target.CodexHome = patch.CodexHome.Trim();
                if (patch.CopilotAllowAllTools is bool cpAllowAll) target.CopilotAllowAllTools = cpAllowAll;
                if (patch.CopilotAllowAllPaths is bool cpAllowPaths) target.CopilotAllowAllPaths = cpAllowPaths;
                if (patch.CopilotAllowAllUrls is bool cpAllowUrls) target.CopilotAllowAllUrls = cpAllowUrls;
                if (patch.CopilotAutopilot is bool cpAuto) target.CopilotAutopilot = cpAuto;
                if (patch.CopilotMaxAutopilotContinues is int cpMax) target.CopilotMaxAutopilotContinues = cpMax;
                if (patch.CopilotNoAskUser is bool cpNoAsk) target.CopilotNoAskUser = cpNoAsk;
                if (patch.CopilotAllowedTools is not null)
                    target.CopilotAllowedTools = patch.CopilotAllowedTools.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
                if (patch.CopilotDeniedTools is not null)
                    target.CopilotDeniedTools = patch.CopilotDeniedTools.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();

                var next = new List<EndpointConfig>(items);
                if (idx >= 0) next[idx] = target; else next.Add(target);
                endpoints.Value.Items = next;
                return ToEndpointView(target);
            }, ct).ConfigureAwait(false);
            return Results.Json(view, JsonOpts.Default);
        });

        group.MapDelete("/endpoints/{id}", async (
            string id,
            IOptions<EndpointsOptions> endpoints,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            var removed = await store.MutateAsync(() =>
            {
                var v = endpoints.Value;
                var next = v.Items.Where(e => !string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (next.Count == v.Items.Count) return false;
                v.Items = next;
                if (string.Equals(v.DefaultId, id, StringComparison.OrdinalIgnoreCase)) v.DefaultId = null;
                return true;
            }, ct).ConfigureAwait(false);
            return removed ? Results.NoContent() : Results.NotFound();
        });

        // Set the global "active" endpoint that new jobs inherit.
        group.MapPost("/endpoints/{id}/activate", async (
            string id,
            IOptions<EndpointsOptions> endpoints,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            var result = await store.MutateAsync(() =>
            {
                var v = endpoints.Value;
                var match = v.Items.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
                if (match is null) return (object?)null;
                v.DefaultId = match.Id;
                return new { defaultId = v.DefaultId };
            }, ct).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result, JsonOpts.Default);
        });

        // ──────────────────────────── MCP servers (config CRUD) ────────────────────────────

        // Note: /mcp/servers (further down) returns runtime connection STATUS — useful for the
        // sidebar. This pair returns the CONFIG list with all editable fields so the UI can
        // surface add/edit/delete + the per-server PassthroughToCli flag.

        group.MapGet("/mcp-config", (IOptions<McpOptions> mcp) =>
        {
            return Results.Json(mcp.Value.Servers.Select(ToMcpServerView).ToList(), JsonOpts.Default);
        });

        group.MapPost("/mcp-config", async (
            McpServerPatch patch,
            IOptions<McpOptions> mcp,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(patch.Name))
                return Results.BadRequest(new { error = "name required" });
            var view = await store.MutateAsync(() =>
            {
                var servers = mcp.Value.Servers;
                var idx = servers.FindIndex(s => string.Equals(s.Name, patch.Name, StringComparison.OrdinalIgnoreCase));
                var target = idx >= 0 ? servers[idx].Clone() : new McpServerConfig { Name = patch.Name };

                if (patch.Enabled is bool en) target.Enabled = en;
                if (patch.Url is not null) target.Url = patch.Url;
                if (patch.AuthHeader is not null) target.AuthHeader = patch.AuthHeader;
                if (patch.Command is not null) target.Command = patch.Command;
                if (patch.Arguments is not null) target.Arguments = patch.Arguments.ToList();
                if (patch.WorkingDirectory is not null) target.WorkingDirectory = patch.WorkingDirectory;
                if (patch.EnvironmentVariables is not null) target.EnvironmentVariables = new Dictionary<string, string>(patch.EnvironmentVariables);
                if (patch.PassthroughToCli is bool pt) target.PassthroughToCli = pt;

                var next = new List<McpServerConfig>(servers);
                if (idx >= 0) next[idx] = target; else next.Add(target);
                mcp.Value.Servers = next;
                return ToMcpServerView(target);
            }, ct).ConfigureAwait(false);
            return Results.Json(view, JsonOpts.Default);
        });

        group.MapDelete("/mcp-config/{name}", async (
            string name,
            IOptions<McpOptions> mcp,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            var removed = await store.MutateAsync(() =>
            {
                var v = mcp.Value;
                var next = v.Servers.Where(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (next.Count == v.Servers.Count) return false;
                v.Servers = next;
                return true;
            }, ct).ConfigureAwait(false);
            return removed ? Results.NoContent() : Results.NotFound();
        });

        // ──────────────────────────── MCP ────────────────────────────

        group.MapGet("/mcp/servers", (McpClientHost host) =>
        {
            var statuses = host.ConnectionStatuses;
            var clients = host.Clients;
            var views = new List<McpServerView>(statuses.Count);
            foreach (var s in statuses)
            {
                var toolViews = new List<McpToolView>();
                if (clients.TryGetValue(s.Name, out _))
                {
                    foreach (var t in host.AllTools)
                    {
                        if (t is AIFunction af &&
                            (af.Name.StartsWith($"mcp.{s.Name}.", StringComparison.OrdinalIgnoreCase) ||
                             af.Name.StartsWith($"{s.Name}.", StringComparison.OrdinalIgnoreCase)))
                        {
                            toolViews.Add(new McpToolView(af.Name, af.Description));
                        }
                    }
                }
                views.Add(new McpServerView(s.Name, s.Status, s.Transport, s.ToolCount, s.Detail, toolViews));
            }
            return Results.Json(views, JsonOpts.Default);
        });

        group.MapPost("/mcp/reload", async (McpClientHost host, CancellationToken ct) =>
        {
            await host.ReloadAsync(ct).ConfigureAwait(false);
            return Results.Json(new { reloaded = true, servers = host.ConnectionStatuses }, JsonOpts.Default);
        });

        // ──────────────────────────── triggers ────────────────────────────

        // Single GET returns the full trigger options plus the MCP server names so the UI's
        // McpServer dropdown can list valid choices. EndpointId dropdown is populated from the
        // already-existing /endpoints response on the client.
        group.MapGet("/triggers", (
            IOptions<TriggerOptions> triggers,
            IOptions<McpOptions> mcp) =>
        {
            var v = triggers.Value;
            return Results.Json(new
            {
                enabled = v.Enabled,
                pollIntervalSeconds = v.PollIntervalSeconds,
                phrase = v.Phrase,
                allowedAuthors = v.AllowedAuthors,
                maxJobsPerCycle = v.MaxJobsPerCycle,
                jobPreamble = v.JobPreamble,
                maxAutoResumeAttempts = v.MaxAutoResumeAttempts,
                maxConcurrentJobs = v.MaxConcurrentJobs,
                sources = v.Sources.Select(ToTriggerSourceView).ToList(),
                mcpServerNames = mcp.Value.Servers.Where(s => s.Enabled).Select(s => s.Name).ToList(),
            }, JsonOpts.Default);
        });

        // PATCH the top-level options (everything except the Sources list). Each field is
        // optional; only fields present in the body are touched, matching the endpoint/mcp
        // patch shape elsewhere.
        group.MapPost("/triggers", async (
            TriggerOptionsPatch patch,
            IOptions<TriggerOptions> triggers,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            await store.MutateAsync(() =>
            {
                var v = triggers.Value;
                if (patch.Enabled is bool en) v.Enabled = en;
                if (patch.PollIntervalSeconds is int p && p > 0) v.PollIntervalSeconds = p;
                if (patch.Phrase is not null) v.Phrase = patch.Phrase;
                if (patch.MaxJobsPerCycle is int m && m > 0) v.MaxJobsPerCycle = m;
                if (patch.JobPreamble is not null) v.JobPreamble = patch.JobPreamble;
                if (patch.MaxAutoResumeAttempts is int mar && mar >= 0) v.MaxAutoResumeAttempts = mar;
                if (patch.MaxConcurrentJobs is int mcj && mcj >= 1) v.MaxConcurrentJobs = mcj;
                if (patch.AllowedAuthors is not null)
                    v.AllowedAuthors = patch.AllowedAuthors.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
            }, ct).ConfigureAwait(false);
            return Results.Json(new { ok = true }, JsonOpts.Default);
        });

        // Upsert a single source by Id. Empty Id is rejected. Unknown McpServer is allowed
        // (the user might be configuring before connecting the server) — TriggerService logs
        // a warning at poll time if the named server isn't connected.
        group.MapPost("/triggers/sources", async (
            TriggerSourcePatch patch,
            IOptions<TriggerOptions> triggers,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(patch.Id))
                return Results.BadRequest(new { error = "id required" });

            var view = await store.MutateAsync(() =>
            {
                var sources = triggers.Value.Sources;
                var idx = sources.FindIndex(s => string.Equals(s.Id, patch.Id, StringComparison.OrdinalIgnoreCase));
                var target = idx >= 0 ? sources[idx].Clone() : new TriggerSource { Id = patch.Id };

                if (patch.Kind is not null) target.Kind = patch.Kind;
                if (patch.Mode is not null && Enum.TryParse<TriggerMode>(patch.Mode, ignoreCase: true, out var modeVal))
                    target.Mode = modeVal;
                if (patch.Filter is not null) target.Filter = patch.Filter;
                if (patch.McpServer is not null) target.McpServer = patch.McpServer;
                if (patch.Scope is not null) target.Scope = patch.Scope;
                if (patch.EndpointId is not null) target.EndpointId = patch.EndpointId;
                if (patch.Model is not null) target.Model = patch.Model;

                var next = new List<TriggerSource>(sources);
                if (idx >= 0) next[idx] = target; else next.Add(target);
                triggers.Value.Sources = next;
                return ToTriggerSourceView(target);
            }, ct).ConfigureAwait(false);
            return Results.Json(view, JsonOpts.Default);
        });

        group.MapDelete("/triggers/sources/{id}", async (
            string id,
            IOptions<TriggerOptions> triggers,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            var removed = await store.MutateAsync(() =>
            {
                var v = triggers.Value;
                var next = v.Sources.Where(s => !string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
                if (next.Count == v.Sources.Count) return false;
                v.Sources = next;
                return true;
            }, ct).ConfigureAwait(false);
            return removed ? Results.NoContent() : Results.NotFound();
        });

        // Manually run a single trigger source out-of-band. Behaves like one iteration of the
        // background loop's per-source poll — same MCP lookup, same per-match dedupe — so calling
        // it on an idle source spawns nothing, and calling it after new activity spawns jobs.
        group.MapPost("/triggers/sources/{id}/run", async (
            string id,
            Daggeragent.Triggers.TriggerService triggers,
            CancellationToken ct) =>
        {
            var result = await triggers.RunSourceOnceAsync(id, ct).ConfigureAwait(false);
            if (!result.Ok && result.Error is { } err && err.StartsWith("No trigger source"))
                return Results.NotFound(new { error = err });
            return Results.Json(new
            {
                ok = result.Ok,
                spawned = result.Spawned,
                error = result.Error,
            }, JsonOpts.Default);
        });

        // ──────────────────────────── banter ────────────────────────────

        // Config + live connection status in one GET, mirroring /triggers. The password never
        // leaves the server (only hasPassword) and neither does the key — only its path,
        // whether it is usable, and the public half's fingerprint.
        group.MapGet("/banter", async (
            IOptions<BanterOptions> banter,
            BanterConnectionService connection,
            CancellationToken ct) =>
        {
            var b = banter.Value;
            var fingerprint = await Modes.BanterSetup.TryFingerprintAsync(b.KeyFile, ct).ConfigureAwait(false);
            return Results.Json(new
            {
                config = new
                {
                    server = b.Server,
                    user = b.User,
                    hasPassword = b.Password.Length > 0,
                    keyFile = b.KeyFile,
                    keyPresent = File.Exists(b.KeyFile),
                    keyFingerprint = fingerprint,
                    rooms = b.Rooms,
                    respondToEveryMessage = b.RespondToEveryMessage,
                    locality = b.Locality,
                    clearance = b.Clearance,
                    skills = b.Skills,
                    description = b.Description,
                    persona = b.Persona,
                    costTier = b.CostTier,
                    wantsDelegator = b.WantsDelegator,
                    endpointId = b.EndpointId,
                    model = b.Model,
                    systemPrompt = b.SystemPrompt,
                    roomTools = b.RoomTools,
                    askTimeoutSeconds = b.AskTimeoutSeconds,
                    autoConnect = b.AutoConnect,
                },
                status = connection.Status,
            }, JsonOpts.Default);
        });

        // PATCH the config. Only fields present in the body are touched; password "" clears it
        // (switching to the key route), any other value sets it. Changes apply to the NEXT
        // connect — an existing connection keeps the options it was started with, which is why
        // the UI says "disconnect and reconnect to apply".
        group.MapPost("/banter/config", async (
            BanterOptionsPatch patch,
            IOptions<BanterOptions> banter,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            await store.MutateAsync(() =>
            {
                var b = banter.Value;
                if (patch.Server is not null) b.Server = patch.Server.Trim();
                if (patch.User is not null) b.User = patch.User.Trim();
                if (patch.Password is not null) b.Password = patch.Password;
                if (patch.KeyFile is not null) b.KeyFile = patch.KeyFile.Trim();
                if (patch.Rooms is not null)
                    b.Rooms = patch.Rooms.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).ToList();
                if (patch.RespondToEveryMessage is bool rem) b.RespondToEveryMessage = rem;
                if (patch.Locality is not null) b.Locality = patch.Locality;
                if (patch.Clearance is not null) b.Clearance = patch.Clearance;
                if (patch.Skills is not null)
                    b.Skills = patch.Skills.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
                if (patch.Description is not null) b.Description = patch.Description;
                if (patch.Persona is not null) b.Persona = patch.Persona.Trim();
                if (patch.CostTier is int ctier && ctier >= 0) b.CostTier = ctier;
                if (patch.WantsDelegator is bool wd) b.WantsDelegator = wd;
                if (patch.EndpointId is not null) b.EndpointId = patch.EndpointId.Trim();
                if (patch.Model is not null) b.Model = patch.Model.Trim();
                if (patch.SystemPrompt is not null) b.SystemPrompt = patch.SystemPrompt;
                if (patch.RoomTools is bool rt) b.RoomTools = rt;
                if (patch.AskTimeoutSeconds is int ats && ats >= 10) b.AskTimeoutSeconds = ats;
                if (patch.AutoConnect is bool ac) b.AutoConnect = ac;
            }, ct).ConfigureAwait(false);
            return Results.Json(new { ok = true }, JsonOpts.Default);
        });

        // Redeem a one-time enrolment code — the "field to paste the code into" from issue #9.
        // Refuses to overwrite an existing key (it would strand that identity). On success the
        // configured user is set to the enrolled nick and persisted, so Connect just works.
        group.MapPost("/banter/enrol", async (
            BanterEnrolBody body,
            IOptions<BanterOptions> banter,
            RuntimeConfigStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Code))
                return Results.BadRequest(new { error = "code required" });

            var b = banter.Value;
            var server = string.IsNullOrWhiteSpace(body.Server) ? b.Server : body.Server.Trim();
            var keyPath = string.IsNullOrWhiteSpace(body.KeyFile) ? b.KeyFile : body.KeyFile.Trim();

            try
            {
                var (identity, savedPath) = await Modes.BanterSetup
                    .EnrolAsync(server, body.Code.Trim(), keyPath, ct)
                    .ConfigureAwait(false);

                await store.MutateAsync(() =>
                {
                    b.User = identity.Nick;
                    b.KeyFile = keyPath;
                    b.Server = server;
                    // The enrolled key IS the credential now; a leftover password would be
                    // refused at the next connect, so clear it here rather than surprise later.
                    b.Password = "";
                }, ct).ConfigureAwait(false);

                return Results.Json(new
                {
                    nick = identity.Nick,
                    fingerprint = identity.KeyFingerprint,
                    rooms = identity.Rooms,
                    keyPath = savedPath,
                    dpapiProtected = OperatingSystem.IsWindows(),
                }, JsonOpts.Default);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException
                or System.Net.Sockets.SocketException or ArgumentException or UriFormatException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        group.MapPost("/banter/connect", async (BanterConnectionService connection, CancellationToken ct) =>
        {
            var error = await connection.ConnectAsync(ct).ConfigureAwait(false);
            return Results.Json(new { ok = error is null, error, status = connection.Status }, JsonOpts.Default);
        });

        group.MapPost("/banter/disconnect", async (BanterConnectionService connection, CancellationToken ct) =>
        {
            var was = await connection.DisconnectAsync(ct).ConfigureAwait(false);
            return Results.Json(new { ok = true, wasConnected = was, status = connection.Status }, JsonOpts.Default);
        });

        // ──────────────────────────── tools ────────────────────────────

        group.MapGet("/tools", (
            BuiltInToolRegistry builtIns,
            McpClientHost mcpHost,
            IOptions<ToolsOptions> toolsOpts) =>
        {
            var opts = toolsOpts.Value;
            var items = new List<ToolListItem>();

            foreach (var tool in builtIns.ForAgent(parentJobId: null, currentDepth: 0))
            {
                if (tool is not AIFunction af) continue;
                var category = ToolCategorizer.CategoryFor(af.Name).ToString();
                var (enabled, reason) = ClassifyBuiltInEnablement(af.Name, opts);
                items.Add(new ToolListItem(af.Name, af.Description, category, "built-in", enabled, reason));
            }

            foreach (var tool in mcpHost.AllTools)
            {
                if (tool is not AIFunction af) continue;
                items.Add(new ToolListItem(af.Name, af.Description, ToolCategorizer.CategoryFor(af.Name).ToString(), "mcp", true, null));
            }

            return Results.Json(items, JsonOpts.Default);
        });

        // ──────────────────────────── slash commands ────────────────────────────

        group.MapGet("/commands", () =>
        {
            // Mirrors the InteractiveRunner slash-command set so the UI can render the
            // same command palette the console has.
            var commands = new[]
            {
                new CommandView("/new", "Start a new job (resets the transcript)", null),
                new CommandView("/resume", "Switch to an existing job by id", "/resume <jobId>"),
                new CommandView("/jobs", "Show the recent-jobs picker", null),
                new CommandView("/mcpreload", "Reload all configured MCP servers", null),
                new CommandView("/compress", "Compact the conversation history to free context tokens", null),
                new CommandView("/help", "List the available slash commands", null),
            };
            return Results.Json(commands, JsonOpts.Default);
        });

        // ──────────────────────────── settings ────────────────────────────

        group.MapGet("/settings", (IOptions<ToolsOptions> toolsOpts) =>
        {
            var v = toolsOpts.Value;
            return Results.Json(new ToolsSettingsView(
                v.WorkingDirectory, v.AllowAnyPath, v.ReadOnly, v.AllowWrite, v.WritePreview,
                v.AllowShell, v.MaxFileBytes, v.MaxResults, v.ShellTimeoutSeconds,
                v.GranularTools, v.ForcePlan, v.ReadFileSummaryThresholdBytes, v.MaxToolResultChars,
                v.AllowCliDelegation, v.ClaudeCliPath, v.CodexCliPath, v.CopilotCliPath), JsonOpts.Default);
        });

        // Mutates the singleton IOptions<ToolsOptions> instance in place. Every code path
        // that reads ToolsOptions does so via IOptions<T> (verified by exploration); none
        // use IOptionsMonitor for change tracking, so the mutation is observed everywhere.
        group.MapPost("/settings", async (
            ToolsOptionsPatch patch,
            IOptions<ToolsOptions> toolsOpts,
            RuntimeConfigStore runtimeStore,
            CancellationToken ct) =>
        {
            var v = toolsOpts.Value;
            if (patch.WorkingDirectory is not null && patch.WorkingDirectory != v.WorkingDirectory)
                v.WorkingDirectory = patch.WorkingDirectory;
            if (patch.AllowAnyPath is bool ap) v.AllowAnyPath = ap;
            if (patch.ReadOnly is bool ro) v.ReadOnly = ro;
            if (patch.AllowWrite is bool aw) v.AllowWrite = aw;
            if (patch.WritePreview is bool wp) v.WritePreview = wp;
            if (patch.AllowShell is bool ash) v.AllowShell = ash;
            if (patch.MaxFileBytes is int mfb) v.MaxFileBytes = mfb;
            if (patch.MaxResults is int mr) v.MaxResults = mr;
            if (patch.ShellTimeoutSeconds is int sts) v.ShellTimeoutSeconds = sts;
            if (patch.GranularTools is bool gt) v.GranularTools = gt;
            if (patch.ForcePlan is bool fp) v.ForcePlan = fp;
            if (patch.ReadFileSummaryThresholdBytes is int rsb) v.ReadFileSummaryThresholdBytes = rsb;
            if (patch.MaxToolResultChars is int mtrc) v.MaxToolResultChars = mtrc;
            if (patch.AllowCliDelegation is bool acd) v.AllowCliDelegation = acd;
            if (patch.ClaudeCliPath is not null) v.ClaudeCliPath = patch.ClaudeCliPath;
            if (patch.CodexCliPath is not null) v.CodexCliPath = patch.CodexCliPath;
            if (patch.CopilotCliPath is not null) v.CopilotCliPath = patch.CopilotCliPath;
            // Persist on every save so the durable slice (cwd, CLI paths, delegation flag, and the
            // behaviour / limit knobs — see RuntimeConfigStore) survives restart. The security
            // permission toggles (AllowShell / AllowWrite / ReadOnly / AllowAnyPath / WritePreview)
            // are excluded from the persisted snapshot, so they stay session-scoped regardless.
            try { await runtimeStore.SaveAsync(ct).ConfigureAwait(false); }
            catch (Exception) { /* best-effort; in-memory mutation already applied */ }
            return Results.Json(new ToolsSettingsView(
                v.WorkingDirectory, v.AllowAnyPath, v.ReadOnly, v.AllowWrite, v.WritePreview,
                v.AllowShell, v.MaxFileBytes, v.MaxResults, v.ShellTimeoutSeconds,
                v.GranularTools, v.ForcePlan, v.ReadFileSummaryThresholdBytes, v.MaxToolResultChars,
                v.AllowCliDelegation, v.ClaudeCliPath, v.CodexCliPath, v.CopilotCliPath), JsonOpts.Default);
        });

        // ──────────────────────────── pending writes ────────────────────────────

        group.MapGet("/pending-writes", (PendingWriteStore store) =>
        {
            var rows = store.All().Select(c => new PendingWriteView(
                c.AbsolutePath,
                c.DisplayPath,
                c.OldContent.Length,
                c.NewContent.Length,
                c.StagedAt,
                PendingWriteStore.RenderUnifiedDiff(c.DisplayPath, c.OldContent, c.NewContent)));
            return Results.Json(rows, JsonOpts.Default);
        });

        group.MapPost("/pending-writes/confirm", async (
            ConfirmPathBody body,
            PendingWriteStore store,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Path)) return Results.BadRequest(new { error = "path required" });
            var result = await store.ConfirmAsync(body.Path, ct).ConfigureAwait(false);
            return Results.Json(new { applied = !result.StartsWith("Error:", StringComparison.Ordinal), result }, JsonOpts.Default);
        });

        group.MapPost("/pending-writes/discard", (ConfirmPathBody body, PendingWriteStore store) =>
        {
            if (string.IsNullOrWhiteSpace(body.Path)) return Results.BadRequest(new { error = "path required" });
            var removed = store.Remove(body.Path);
            return Results.Json(new { discarded = removed }, JsonOpts.Default);
        });

        // ──────────────────────────── plan ────────────────────────────

        group.MapGet("/plan/{jobId}", (string jobId, PlanStore store) =>
        {
            var plan = store.Get(jobId);
            if (plan is null) return Results.Json(new PlanView(jobId, DateTimeOffset.MinValue, DateTimeOffset.MinValue, Array.Empty<PlanStepView>()), JsonOpts.Default);
            var steps = plan.Steps.Select(s => new PlanStepView(s.Description, s.Status, s.Note)).ToList();
            return Results.Json(new PlanView(jobId, plan.CreatedAt, plan.UpdatedAt, steps), JsonOpts.Default);
        });

        // ──────────────────────────── folder browser ────────────────────────────

        // Lists subdirectories under a path so the UI's folder picker can let the user
        // navigate the SERVER's filesystem (we may be remote). Returns drives when given an
        // empty/null path on Windows; returns the root listing on Linux. Auth is required
        // (the /agent/browse JSON endpoint is not in BypassPaths) — but obviously anyone with
        // a key can enumerate folders the server's user can see, which is the whole point.
        group.MapGet("/browse", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                // Windows roots: list ready drives. Linux/macOS: jump straight to "/".
                if (OperatingSystem.IsWindows())
                {
                    var drives = DriveInfo.GetDrives()
                        .Where(d => d.IsReady)
                        .Select(d => new
                        {
                            name = d.RootDirectory.FullName,
                            path = d.RootDirectory.FullName,
                            isDirectory = true,
                        })
                        .ToList();
                    return Results.Json(new
                    {
                        path = "",
                        parent = (string?)null,
                        entries = drives,
                    }, JsonOpts.Default);
                }
                path = "/";
            }

            DirectoryInfo info;
            try { info = new DirectoryInfo(path); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }

            if (!info.Exists) return Results.NotFound(new { error = $"not a directory: {path}" });

            List<object> entries;
            try
            {
                entries = info.EnumerateDirectories()
                    .Where(d => (d.Attributes & FileAttributes.System) == 0)
                    .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(d => (object)new { name = d.Name, path = d.FullName, isDirectory = true })
                    .ToList();
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(new { path = info.FullName, parent = info.Parent?.FullName, entries = Array.Empty<object>(), error = "access denied" }, JsonOpts.Default);
            }

            return Results.Json(new
            {
                path = info.FullName,
                parent = info.Parent?.FullName,
                entries,
            }, JsonOpts.Default);
        });

        // ──────────────────────────── working dirs ────────────────────────────

        group.MapGet("/working-directories", async (IJobStore store, HostLaunchInfo launchInfo, IOptions<ToolsOptions> toolsOpts, CancellationToken ct) =>
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new List<string>();
            void Push(string? p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                if (seen.Add(p)) dirs.Add(p);
            }
            Push(toolsOpts.Value.WorkingDirectory);
            Push(launchInfo.OriginalWorkingDirectory);
            try
            {
                var recent = await store.ListAsync(50, ct).ConfigureAwait(false);
                foreach (var row in recent)
                {
                    var s = await store.LoadAsync(row.Id, ct).ConfigureAwait(false);
                    if (s is not null) Push(s.WorkingDirectory);
                    if (dirs.Count >= 12) break;
                }
            }
            catch { /* best-effort recent-dir scrape; not fatal for the UI */ }
            return Results.Json(dirs, JsonOpts.Default);
        });

        return app;
    }

    private static (bool enabled, string? reason) ClassifyBuiltInEnablement(string toolName, ToolsOptions opts)
    {
        var category = ToolCategorizer.CategoryFor(toolName);
        if (opts.ReadOnly && category is ToolCategorizer.Category.Edit or ToolCategorizer.Category.Shell)
            return (false, "ReadOnly is set — all mutating tools are disabled");
        if (category == ToolCategorizer.Category.Edit && !opts.AllowWrite)
            return (false, "AllowWrite is off");
        if (category == ToolCategorizer.Category.Shell && !opts.AllowShell)
            return (false, "AllowShell is off");
        if (category == ToolCategorizer.Category.Edit && opts.WritePreview && toolName is "write_file" or "edit_file")
            return (true, "WritePreview on — calls stage a diff instead of writing immediately");
        return (true, null);
    }

    private static object ToEndpointView(EndpointConfig e) => new
    {
        id = e.Id,
        displayName = e.DisplayName,
        provider = e.Provider,
        baseUrl = e.BaseUrl,
        // Mask the key on read so the Settings UI can show "set / unset" without leaking it.
        // The actual value is only sent back when the user types a new one into the PATCH.
        apiKeyMasked = string.IsNullOrEmpty(e.ApiKey) ? "" : "•••• " + e.ApiKey[^Math.Min(4, e.ApiKey.Length)..],
        hasApiKey = !string.IsNullOrEmpty(e.ApiKey),
        defaultModel = e.DefaultModel,
        requestTimeoutSeconds = e.RequestTimeoutSeconds,
        enabled = e.Enabled,
        maxContextTokens = e.MaxContextTokens,
        maxOutputTokens = e.MaxOutputTokens,
        // CLI-flavour fields — ignored by non-CLI providers but always emitted so the UI form
        // round-trips them without losing values when switching tabs.
        claudePermissionMode = e.ClaudePermissionMode,
        claudeAllowedTools = e.ClaudeAllowedTools,
        claudeDangerouslySkipPermissions = e.ClaudeDangerouslySkipPermissions,
        codexSandbox = e.CodexSandbox,
        codexAskForApproval = e.CodexAskForApproval,
        codexSkipGitRepoCheck = e.CodexSkipGitRepoCheck,
        codexHome = e.CodexHome,
        copilotAllowAllTools = e.CopilotAllowAllTools,
        copilotAllowAllPaths = e.CopilotAllowAllPaths,
        copilotAllowAllUrls = e.CopilotAllowAllUrls,
        copilotAutopilot = e.CopilotAutopilot,
        copilotMaxAutopilotContinues = e.CopilotMaxAutopilotContinues,
        copilotNoAskUser = e.CopilotNoAskUser,
        copilotAllowedTools = e.CopilotAllowedTools,
        copilotDeniedTools = e.CopilotDeniedTools,
    };

    private static object ToTriggerSourceView(TriggerSource s) => new
    {
        id = s.Id,
        kind = s.Kind,
        mode = s.Mode.ToString(),
        filter = s.Filter,
        mcpServer = s.McpServer,
        scope = s.Scope,
        endpointId = s.EndpointId,
        model = s.Model,
    };

    private static object ToMcpServerView(McpServerConfig s) => new
    {
        name = s.Name,
        enabled = s.Enabled,
        url = s.Url,
        // Auth header is sensitive too; mask on read.
        authHeaderMasked = string.IsNullOrEmpty(s.AuthHeader) ? "" : "•••• " + s.AuthHeader[^Math.Min(4, s.AuthHeader.Length)..],
        hasAuthHeader = !string.IsNullOrEmpty(s.AuthHeader),
        command = s.Command,
        arguments = s.Arguments,
        workingDirectory = s.WorkingDirectory,
        environmentVariables = s.EnvironmentVariables,
        passthroughToCli = s.PassthroughToCli,
    };

    private static IResult ServeAsset(string relativePath)
    {
        if (!EmbeddedAssets.TryGetUiAsset(relativePath, out var bytes, out var contentType))
            return Results.NotFound();
        return Results.File(bytes, contentType);
    }

    private static IResult ServeIndexHtml(string fileName, string uiPrefix)
    {
        if (!EmbeddedAssets.TryGetUiAsset(fileName, out var bytes, out _))
            return Results.NotFound();
        var html = System.Text.Encoding.UTF8.GetString(bytes).Replace("__BASE__", uiPrefix);
        return Results.Content(html, "text/html; charset=utf-8");
    }
}

internal sealed record ConfirmPathBody(string Path);

internal sealed record EndpointPatch(
    string Id,
    string? DisplayName = null,
    string? Provider = null,
    string? BaseUrl = null,
    string? ApiKey = null,
    string? DefaultModel = null,
    int? RequestTimeoutSeconds = null,
    bool? Enabled = null,
    int? MaxContextTokens = null,
    int? MaxOutputTokens = null,
    // CLI-flavour fields — only meaningful when Provider=ClaudeCli / CodexCli / CopilotCli;
    // round-tripped verbatim otherwise so a tab-flip in the UI doesn't lose configured values.
    string? ClaudePermissionMode = null,
    IReadOnlyList<string>? ClaudeAllowedTools = null,
    bool? ClaudeDangerouslySkipPermissions = null,
    string? CodexSandbox = null,
    string? CodexAskForApproval = null,
    bool? CodexSkipGitRepoCheck = null,
    string? CodexHome = null,
    bool? CopilotAllowAllTools = null,
    bool? CopilotAllowAllPaths = null,
    bool? CopilotAllowAllUrls = null,
    bool? CopilotAutopilot = null,
    int? CopilotMaxAutopilotContinues = null,
    bool? CopilotNoAskUser = null,
    IReadOnlyList<string>? CopilotAllowedTools = null,
    IReadOnlyList<string>? CopilotDeniedTools = null);

internal sealed record TriggerOptionsPatch(
    bool? Enabled = null,
    int? PollIntervalSeconds = null,
    string? Phrase = null,
    int? MaxJobsPerCycle = null,
    string? JobPreamble = null,
    int? MaxAutoResumeAttempts = null,
    int? MaxConcurrentJobs = null,
    IReadOnlyList<string>? AllowedAuthors = null);

internal sealed record TriggerSourcePatch(
    string Id,
    string? Kind = null,
    string? Mode = null,
    string? Filter = null,
    string? McpServer = null,
    string? Scope = null,
    string? EndpointId = null,
    string? Model = null);

internal sealed record McpServerPatch(
    string Name,
    bool? Enabled = null,
    string? Url = null,
    string? AuthHeader = null,
    string? Command = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    bool? PassthroughToCli = null);

internal sealed record BanterOptionsPatch(
    string? Server = null,
    string? User = null,
    string? Password = null,
    string? KeyFile = null,
    IReadOnlyList<string>? Rooms = null,
    bool? RespondToEveryMessage = null,
    string? Locality = null,
    string? Clearance = null,
    IReadOnlyList<string>? Skills = null,
    string? Description = null,
    string? Persona = null,
    int? CostTier = null,
    bool? WantsDelegator = null,
    string? EndpointId = null,
    string? Model = null,
    string? SystemPrompt = null,
    bool? RoomTools = null,
    int? AskTimeoutSeconds = null,
    bool? AutoConnect = null);

internal sealed record BanterEnrolBody(
    string Code,
    string? Server = null,
    string? KeyFile = null);

internal static class JsonOpts
{
    /// <summary>
    /// Shared serializer options for the UI endpoints. Frozen at construction, and that
    /// matters: seventeen endpoints hand this same instance to <c>Results.Json</c>, whose
    /// <c>JsonHttpResult</c> constructor mutates any options it is given that are not yet
    /// read-only — it assigns a <c>TypeInfoResolver</c> and then calls
    /// <c>MakeReadOnly()</c>. On a cold server two concurrent requests can both pass that
    /// read-only check; whichever freezes the instance first leaves the other assigning a
    /// resolver to a frozen instance, which throws and turns that request into a 500.
    /// Supplying the resolver here and freezing up front means the check is already true
    /// on the very first request, so the mutation never runs.
    /// </summary>
    public static readonly JsonSerializerOptions Default = CreateFrozen();

    private static JsonSerializerOptions CreateFrozen()
    {
        var options = new JsonSerializerOptions
        {
            // camelCase matches the rest of the API surface (ASP.NET's default Results.Json output)
            // and lets the JS UI use natural property names like `cmd.command`, `s.workingDirectory`.
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
            // The same resolver JsonHttpResult would have installed, just installed before
            // anything can race to do it.
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }
}
