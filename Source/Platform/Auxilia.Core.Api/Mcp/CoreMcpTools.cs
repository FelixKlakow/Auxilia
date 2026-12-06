using System.ComponentModel;
using System.Text.Json;
using Auxilia.Core.Api;
using Auxilia.Core.Api.Auth;
using Auxilia.Core.Api.Services;
using Auxilia.Core.Contracts;
using Auxilia.Governance;
using Auxilia.Governance.IdentityImport;
using Auxilia.Governance.Policy;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Auxilia.Core.Api.Mcp;

/// <summary>
/// The Core's operations as MCP tools — AI/service parity with the REST API over the same
/// service layer. Every tool runs as the authenticated MCP principal and sensitive actions are
/// authorized through the Policy Engine (ARCHITECTURE §5): MCP is a first-class, authenticated
/// interface, not a hand-maintained mirror.
/// </summary>
[McpServerToolType]
public sealed class CoreMcpTools(
    IPolicyEngine policyEngine,
    RunService runs,
    RunConfigurationService configurations,
    RunReadService runView,
    AuditReadService audit,
    ConnectorService connectors,
    ProviderCatalogService providerCatalog,
    WorkflowSchemaReadService workflowSchemas,
    WorkflowTypeRegistryService workflowRegistry,
    WorkflowTypeApprovalPipeline approvalPipeline,
    GroupDirectory groups,
    WorkflowTypeAccessStore workflowTypeAccess,
    GroupMappingDirectory groupMappings,
    IdentityImportService identityImport,
    PrincipalDirectory principals,
    PrincipalAdminService principalAdmin,
    ElevationTicketService elevation,
    LoginAttemptThrottle stepUpThrottle,
    Auxilia.PlatformData.AuditLog auditLog,
    PlatformSettingsService platformSettings,
    EnvironmentBaseService environmentBases,
    RunnerLivenessTracker runnerLiveness,
    Microsoft.Extensions.Options.IOptions<CoreApiSettings> apiSettings,
    TimeProvider clock,
    Auxilia.UniversalDataAccess.IDataAccess<Data.CoreArtifactRecord> artifacts,
    Auxilia.UniversalDataAccess.IDataAccess<Data.CoreEventRecord> events,
    Auxilia.UniversalDataAccess.IDataAccess<Data.CoreRunRecord> runRecords,
    RunAccessService runAccess,
    RunInputFileService inputFiles,
    RunCheckpointService checkpoints,
    Auxilia.Governance.Identity.ExternalIdentityProvisioner externalIdentities,
    Microsoft.Extensions.Options.IOptions<Auth.OidcSettings> oidc)
{
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    [McpServerTool(Name = "run_workflow")]
    [Description("Dispatches a run of a registered (Active) workflow type, on the fly. The Core resolves " +
                 "the signed package from its workflow-type registry.")]
    public async Task<CallToolResult> RunWorkflowAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Registered workflow type name.")] string workflowType,
        [Description("Optional JSON object of run context key/values.")] string? contextJson = null,
        [Description("Optional comma-separated tools the image must provide (name or name@version); "
                     + "the run ends PreFlightFailed otherwise.")] string? requiredTools = null,
        [Description("Optional JSON object: declared input-file name → id of an upload_run_input_file upload.")]
        string? inputFilesJson = null,
        [Description("Optional hours this run's checkpoints are kept after their latest save — refused where "
                     + "the platform does not let runs set it, or above its maximum.")]
        double? checkpointLifetimeHours = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTrigger, workflowType, cancellationToken) is { } denial)
            return denial;

        try
        {
            var files = ParseObject(inputFilesJson).ToDictionary(
                kv => kv.Key,
                kv => Guid.TryParse(kv.Value, out var id)
                    ? id
                    : throw new InvalidOperationException($"input file '{kv.Key}': '{kv.Value}' is not an upload id"));
            var accepted = await runs.RunInlineAsync(
                new RunRequest(workflowType, ParseObject(contextJson))
                {
                    RequiredTools = requiredTools?.Split(',',
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    InputFiles = files.Count > 0 ? files : null,
                    CheckpointLifetimeHours = checkpointLifetimeHours,
                },
                principalId, cancellationToken);
            return JsonResult(new { runId = accepted.RunId, commandId = accepted.CommandId });
        }
        catch (RunAccessDeniedException ex)
        {
            return Error(ex.Message);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "upload_run_input_file")]
    [Description("Uploads a file (base64) for a run you are about to start; name the returned id in run_workflow's "
                 + "inputFilesJson under the input-file name the workflow declares. Held encrypted and yours alone "
                 + "until a run of yours takes it or it expires unused; deleted when that run ends.")]
    public async Task<CallToolResult> UploadRunInputFileAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The file content, base64-encoded.")] string contentBase64,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTrigger, null, cancellationToken) is { } denial)
            return denial;
        byte[] content;
        try
        {
            content = Convert.FromBase64String(contentBase64);
        }
        catch (FormatException)
        {
            return Error("contentBase64 is not base64");
        }
        try
        {
            using var stream = new MemoryStream(content);
            var file = await inputFiles.UploadAsync(principalId, stream, cancellationToken);
            await auditLog.AppendAsync(principalId.ToString(), "run.input-file.uploaded", file.Id.ToString(),
                $"{file.Length} bytes", JsonSerializer.Serialize(new { sha256 = file.Sha256 }), cancellationToken);
            return JsonResult(file);
        }
        catch (RunInputFileTooLargeException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "register_workflow_type")]
    [Description("Registers a workflow type into the Core registry (permanent until unregistered). A package " +
                 "signed by a trusted publisher activates immediately; anything else (or a docker:// image) " +
                 "enters Pending until the signing authority approves or denies it.")]
    public async Task<CallToolResult> RegisterWorkflowTypeAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name (must match the packaged schema's workflow name).")] string workflowType,
        [Description("Package coordinate: an image by its digest, docker://image[:tag]@sha256:<64 hex> " +
                     "(an approval vouches for that content — a tag alone is refused), or an https .workflow.zip URL.")]
        string? packageUri = null,
        [Description("Alternatively, the package ZIP transferred as base64 (stored and served by the Core).")]
        string? packageBase64 = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTypeManage, null, cancellationToken) is { } denial)
            return denial;
        var outcome = await workflowRegistry.RegisterAsync(
            new RegisterWorkflowTypeRequest(workflowType, packageUri, packageBase64), principalId, cancellationToken);
        if (outcome.Registration is not { } registration)
            return Error(outcome.Error!);
        if (registration.Status == WorkflowTypeStatus.Pending)
            approvalPipeline.KickOff(registration.WorkflowType);
        return JsonResult(registration);
    }

    [McpServerTool(Name = "approve_workflow_type")]
    [Description("Signing authority: approves a pending workflow-type registration (a Core-stored package is " +
                 "re-signed with the platform key when configured). The type becomes Active and runnable. " +
                 "Call get_workflow_schema FIRST and review its spawn summary — companions, runtime " +
                 "pod-control envelope, maxPodContainers — since approval permits exactly that topology. " +
                 "A type WITHOUT a readable schema (docker:// registered schemaless) is a blind trust " +
                 "decision — say so before approving.")]
    public async Task<CallToolResult> ApproveWorkflowTypeAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTypeSign, null, cancellationToken) is { } denial)
            return denial;
        var outcome = await workflowRegistry.ApproveAsync(workflowType, principalId.ToString("D"), cancellationToken);
        return outcome.Registration is { } registration ? JsonResult(registration) : Error(outcome.Error!);
    }

    [McpServerTool(Name = "deny_workflow_type")]
    [Description("Signing authority: denies a workflow-type registration with a recorded reason; the type is " +
                 "not runnable.")]
    public async Task<CallToolResult> DenyWorkflowTypeAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        [Description("Why the registration is refused.")] string reason,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTypeSign, null, cancellationToken) is { } denial)
            return denial;
        var outcome = await workflowRegistry.DenyAsync(
            workflowType, reason, principalId.ToString("D"), cancellationToken);
        return outcome.Registration is { } registration ? JsonResult(registration) : Error(outcome.Error!);
    }

    [McpServerTool(Name = "unregister_workflow_type")]
    [Description("Removes a workflow type from the registry (and its Core-stored package). It can no longer run.")]
    public async Task<CallToolResult> UnregisterWorkflowTypeAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowTypeManage, null, cancellationToken) is { } denial)
            return denial;
        return await workflowRegistry.UnregisterAsync(workflowType, principalId, cancellationToken)
            ? JsonResult(new { workflowType, unregistered = true })
            : Error("workflow type is not registered.");
    }

    [McpServerTool(Name = "run_configuration")]
    [Description("Dispatches a run from a stored configuration id.")]
    public async Task<CallToolResult> RunConfigurationAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Configuration id (GUID).")] string configurationId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(configurationId, out var id))
            return Error("configurationId must be a GUID.");

        var config = await configurations.GetAsync(id, ViewerOf(context), cancellationToken);
        if (config is null)
            return Error("configuration not found.");
        if (await DenyAsync(principalId, PermissionActions.WorkflowTrigger, config.WorkflowType, cancellationToken) is { } denial)
            return denial;

        try
        {
            var accepted = await runs.RunConfigurationAsync(id, principalId, null, cancellationToken);
            return JsonResult(new { runId = accepted.RunId, commandId = accepted.CommandId });
        }
        catch (RunAccessDeniedException ex)
        {
            return Error(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_configurations")]
    [Description("Lists stored run configurations visible to you: company-scoped ones plus personal " +
                 "ones you own or were granted.")]
    public async Task<CallToolResult> ListConfigurationsAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is null)
            return NoPrincipal();
        return JsonResult(await configurations.QueryAsync(
            new ConfigurationQuery(), ViewerOf(context), cancellationToken));
    }

    [McpServerTool(Name = "set_configuration_grants")]
    [Description("Replaces a personal configuration's access grants (owner or a configuration manager). " +
                 "Grants is a JSON array of {kind,id}, kind = Principal, Group (first-class platform group) " +
                 "or DirectoryGroup.")]
    public async Task<CallToolResult> SetConfigurationGrantsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Configuration id (GUID).")] string configurationId,
        [Description("JSON array, e.g. [{\"kind\":\"Group\",\"id\":\"<group-id>\"}].")] string grantsJson,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(configurationId, out var id))
            return Error("configurationId must be a GUID.");
        if (!await configurations.IsOwnerAsync(id, principalId, cancellationToken)
            && await DenyAsync(principalId, PermissionActions.WorkflowConfigurationManage, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            var grantList = JsonSerializer.Deserialize<List<AccessGrant>>(grantsJson, JsonOptions) ?? [];
            return await configurations.SetGrantsAsync(id, grantList, cancellationToken) is { } updated
                ? JsonResult(updated)
                : Error("configuration not found.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_roles")]
    [Description("Lists the built-in roles and the permission actions each grants.")]
    public Task<CallToolResult> ListRolesAsync(RequestContext<CallToolRequestParams> context)
        => Task.FromResult(CoreClaims.PrincipalIdOf(context.User) is null
            ? NoPrincipal()
            : JsonResult(Governance.BuiltInRoles.AllRoleNames
                .Select(r => new RoleDto(r, Governance.BuiltInRoles.PermissionsOf(r).Order().ToList()))
                .ToList()));

    [McpServerTool(Name = "list_workflow_type_access")]
    [Description("Lists a workflow type's access-list entries. When entries exist for an action, they are " +
                 "the EXCLUSIVE grant source for that (type, action).")]
    public async Task<CallToolResult> ListWorkflowTypeAccessAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PolicyAdminister, workflowType, cancellationToken) is { } denial)
            return denial;
        return JsonResult((await workflowTypeAccess.ListAsync(workflowType, cancellationToken))
            .Select(e => new { e.Action, e.RoleName, e.PrincipalId, e.GroupId }).ToList());
    }

    [McpServerTool(Name = "grant_workflow_type_access")]
    [Description("Adds a workflow-type access-list entry granting an action to EXACTLY ONE subject: a role " +
                 "name, a principal id, or a first-class group id. The first entry for a (type, action) makes " +
                 "the list exclusive for that action.")]
    public Task<CallToolResult> GrantWorkflowTypeAccessAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        [Description("Permission action, e.g. \"workflow.trigger\".")] string action,
        [Description("Role name (Administrator/Operator/User/Auditor).")] string? roleName = null,
        [Description("Principal id (GUID).")] string? principalId = null,
        [Description("First-class group id (GUID).")] string? groupId = null,
        CancellationToken cancellationToken = default)
        => MutateWorkflowTypeAccessAsync(context, workflowType, action, roleName, principalId, groupId,
            revoke: false, cancellationToken);

    [McpServerTool(Name = "revoke_workflow_type_access")]
    [Description("Removes a workflow-type access-list entry (same subject addressing as the grant).")]
    public Task<CallToolResult> RevokeWorkflowTypeAccessAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        [Description("Permission action, e.g. \"workflow.trigger\".")] string action,
        [Description("Role name.")] string? roleName = null,
        [Description("Principal id (GUID).")] string? principalId = null,
        [Description("First-class group id (GUID).")] string? groupId = null,
        CancellationToken cancellationToken = default)
        => MutateWorkflowTypeAccessAsync(context, workflowType, action, roleName, principalId, groupId,
            revoke: true, cancellationToken);

    private async Task<CallToolResult> MutateWorkflowTypeAccessAsync(
        RequestContext<CallToolRequestParams> context, string workflowType, string action,
        string? roleName, string? principalId, string? groupId, bool revoke, CancellationToken ct)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } caller)
            return NoPrincipal();
        if (await DenyAsync(caller, PermissionActions.PolicyAdminister, workflowType, ct) is { } denial)
            return denial;
        var subjects = new[] { roleName, principalId, groupId }.Count(s => !string.IsNullOrWhiteSpace(s));
        if (subjects != 1)
            return Error("provide exactly one subject: roleName, principalId, or groupId.");
        if (roleName is { Length: > 0 })
        {
            if (!Governance.BuiltInRoles.Exists(roleName))
                return Error($"unknown role '{roleName}'.");
            if (revoke) await workflowTypeAccess.RevokeRoleAsync(workflowType, action, roleName, ct);
            else await workflowTypeAccess.GrantRoleAsync(workflowType, action, roleName, ct);
        }
        else if (principalId is { Length: > 0 })
        {
            if (!Guid.TryParse(principalId, out var pid))
                return Error("principalId must be a GUID.");
            if (revoke) await workflowTypeAccess.RevokePrincipalAsync(workflowType, action, pid, ct);
            else await workflowTypeAccess.GrantPrincipalAsync(workflowType, action, pid, ct);
        }
        else
        {
            if (!Guid.TryParse(groupId, out var gid))
                return Error("groupId must be a GUID.");
            if (revoke) await workflowTypeAccess.RevokeGroupAsync(workflowType, action, gid, ct);
            else await workflowTypeAccess.GrantGroupAsync(workflowType, action, gid, ct);
        }
        return JsonResult(new { workflowType, action, changed = true, revoked = revoke });
    }

    /// <summary>The visibility filter for the calling MCP principal (managers see everything).</summary>
    private static ConfigurationViewer ViewerOf(RequestContext<CallToolRequestParams> context) => new(
        CoreClaims.PrincipalIdOf(context.User),
        context.User is { } user && CoreClaims.HasRolePermission(user, PermissionActions.WorkflowConfigurationManage));

    /// <summary>The connector twin of <see cref="ViewerOf"/>: connector managers see every connector.</summary>
    private static ConnectorViewer ConnectorViewerOf(RequestContext<CallToolRequestParams> context) => new(
        CoreClaims.PrincipalIdOf(context.User),
        context.User is { } user && CoreClaims.HasRolePermission(user, PermissionActions.SlotConfigWrite));

    [McpServerTool(Name = "list_runs")]
    [Description("Lists the runs you may see, newest first: runs that run for you, that you started on " +
                 "someone's behalf, or that were shared with you (administrators see all).")]
    public async Task<CallToolResult> ListRunsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Maximum runs to return (default 50, max 500).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        return JsonResult(await runView.QueryAsync(new RunQuery(Take: Math.Clamp(limit, 1, 500)), viewer, cancellationToken));
    }

    [McpServerTool(Name = "get_run")]
    [Description("Returns a run's status by id (a run you may see).")]
    public async Task<CallToolResult> GetRunAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Run id (GUID).")] string runId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(runId, out var id))
            return Error("runId must be a GUID.");
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        var run = await runAccess.FindAsync(viewer, id, surface: null, cancellationToken);
        return run is null ? Error("run not found.") : JsonResult(RunReadService.ToStatus(run));
    }

    [McpServerTool(Name = "cancel_run")]
    [Description("Requests cancellation of a running workflow by run id (a run you may see).")]
    public async Task<CallToolResult> CancelRunAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Run id (GUID).")] string runId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(runId, out var id))
            return Error("runId must be a GUID.");
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        if (await runAccess.FindAsync(viewer, id, "cancel", cancellationToken) is not { } run)
            return Error("run not found.");
        if (await DenyAsync(principalId, PermissionActions.WorkflowCancel, run.WorkflowType, cancellationToken) is { } denial)
            return denial;
        // Callers may hold the DISPATCH id; cancel by the resolved run's id like the REST endpoint.
        await runs.CancelAsync(run.Id, cancellationToken);
        return JsonResult(new { runId = run.Id, cancelRequested = true });
    }

    [McpServerTool(Name = "set_run_grants")]
    [Description("Shares a run (or stops sharing it): replaces who else may observe and steer it. Allowed for " +
                 "the principal it runs for, the one that started it on their behalf, and administrators. " +
                 "An empty list makes the run private again.")]
    public async Task<CallToolResult> SetRunGrantsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Run id (GUID).")] string runId,
        [Description("JSON array of grants, each {\"kind\": \"Principal\"|\"Group\"|\"DirectoryGroup\", \"id\": \"...\"}.")]
        string grantsJson,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(runId, out var id))
            return Error("runId must be a GUID.");
        List<AccessGrant>? grants;
        try
        {
            grants = JsonSerializer.Deserialize<List<AccessGrant>>(grantsJson, JsonOptions);
        }
        catch (JsonException)
        {
            return Error("grantsJson must be a JSON array of {kind, id} grants.");
        }
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        if (await runAccess.FindAsync(viewer, id, "grants", cancellationToken) is not { } run)
            return Error("run not found.");
        if (!viewer.MayShare(run))
            return Error("only the principal the run runs for, its starter, or an administrator may share it.");
        try
        {
            var updated = await runAccess.SetGrantsAsync(run.Id, grants ?? [], cancellationToken);
            if (updated is null)
                return Error("run not found.");
            await auditLog.AppendAsync(principalId.ToString("D"), "run.grants-set", run.Id.ToString(),
                JsonSerializer.Serialize(grants ?? []), ct: cancellationToken);
            return JsonResult(RunReadService.ToStatus(updated));
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_artifacts")]
    [Description("Lists persisted-artifact metadata, newest first. Optional exact-match filters on " +
                 "artifact type, work item id, and run id (dispatch or instance id — both resolve) — " +
                 "chaining decisions read this, payloads come via REST.")]
    public async Task<CallToolResult> ListArtifactsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Exact artifact type, e.g. \"code-review-result\".")] string? artifactType = null,
        [Description("Exact work item id.")] string? workItemId = null,
        [Description("Run id (GUID) — the dispatch id from run_workflow works here too.")] string? runId = null,
        [Description("Maximum artifacts to return (default 50, max 500).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ArtifactConsume, artifactType, cancellationToken) is { } denial)
            return denial;
        // Artifacts of runs the caller may not reach stay invisible, exactly like the REST surface.
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        var visibleRuns = (await runRecords.ReadAsync(cancellationToken)).Where(viewer.CanSee).Select(r => r.Id).ToHashSet();
        var all = (await artifacts.ReadAsync(cancellationToken)).AsEnumerable()
            .Where(a => viewer.IsAdministrator || visibleRuns.Contains(a.RunInstanceId));
        if (!string.IsNullOrWhiteSpace(artifactType))
            all = all.Where(a => string.Equals(a.ArtifactType, artifactType, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(workItemId))
            all = all.Where(a => string.Equals(a.WorkItemId, workItemId, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(runId))
        {
            if (!Guid.TryParse(runId, out var run))
                return Error("runId must be a GUID.");
            // Callers hold the dispatch id; artifacts are recorded under the runner's instance
            // id — resolve through the run record like the REST surface.
            var effectiveRunId = (await runView.GetRecordAsync(run, cancellationToken))?.Id ?? run;
            all = all.Where(a => a.RunInstanceId == effectiveRunId);
        }
        var page = all.OrderByDescending(a => a.CreatedUtc).Take(Math.Clamp(limit, 1, 500))
            .Select(a => a.ToDto()).ToList();
        return JsonResult(page);
    }

    [McpServerTool(Name = "delete_artifact")]
    [Description("Deletes a run checkpoint (an artifact of kind \"checkpoint\"), e.g. once it was downloaded. " +
                 "Only the principal the run runs for, its starter, and administrators may; every other artifact is kept.")]
    public async Task<CallToolResult> DeleteArtifactAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Artifact id (GUID).")] string artifactId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(artifactId, out var id))
            return Error("artifactId must be a GUID.");
        if (await DenyAsync(principalId, PermissionActions.ArtifactConsume, artifactId, cancellationToken) is { } denial)
            return denial;
        var artifact = await artifacts.ReadAsync(id, cancellationToken);
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        switch (await runAccess.MayDeleteAsync(viewer, artifact, cancellationToken))
        {
            case ArtifactDeletion.Hidden:
                return Error("artifact not found.");
            case ArtifactDeletion.Forbidden:
                return Error("only the run's own principals and administrators delete its checkpoints.");
            case ArtifactDeletion.Kept:
                return Error("only run checkpoints can be deleted — the platform keeps every other artifact.");
        }
        var checkpoint = artifact!;
        if (!await checkpoints.DeleteAsync(checkpoint, cancellationToken))
            return Error("artifact not found.");
        await auditLog.AppendAsync(principalId.ToString(), "artifact.checkpoint-deleted", id.ToString(),
            $"{checkpoint.ArtifactType} v{checkpoint.Version} of run {checkpoint.RunInstanceId}", ct: cancellationToken);
        return JsonResult(new { deleted = id });
    }

    [McpServerTool(Name = "get_artifact")]
    [Description("Returns one persisted artifact's metadata by id.")]
    public async Task<CallToolResult> GetArtifactAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Artifact id (GUID).")] string artifactId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(artifactId, out var id))
            return Error("artifactId must be a GUID.");
        if (await DenyAsync(principalId, PermissionActions.ArtifactConsume, artifactId, cancellationToken) is { } denial)
            return denial;
        var a = await artifacts.ReadAsync(id, cancellationToken);
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        return a is null || !await runAccess.CanSeeRunAsync(viewer, a.RunInstanceId, cancellationToken)
            ? Error("artifact not found.")
            : JsonResult(a.ToDto());
    }

    [McpServerTool(Name = "query_events")]
    [Description("Queries platform events, newest first: events workflows declare and publish plus the " +
                 "platform's run.* lifecycle vocabulary (run.succeeded / run.failed / run.cancelled). " +
                 "Optional exact-match filters on event type, work item id, and source run.")]
    public async Task<CallToolResult> QueryEventsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Exact event type, e.g. \"review-ready\" or \"run.succeeded\".")] string? eventType = null,
        [Description("Exact work item id.")] string? workItemId = null,
        [Description("Source run id (GUID).")] string? sourceRunId = null,
        [Description("Maximum events to return (default 50, max 500).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.EventConsume, eventType, cancellationToken) is { } denial)
            return denial;
        Guid? runFilter = null;
        if (!string.IsNullOrWhiteSpace(sourceRunId))
        {
            if (!Guid.TryParse(sourceRunId, out var run))
                return Error("sourceRunId must be a GUID.");
            runFilter = run;
        }
        // Events a run published belong to that run — visible only with access to it (REST parity).
        var viewer = await runAccess.ViewerForAsync(principalId, cancellationToken);
        var visibleRuns = (await runRecords.ReadAsync(cancellationToken)).Where(viewer.CanSee).Select(r => r.Id).ToHashSet();
        var all = (await events.ReadAsync(cancellationToken)).AsEnumerable()
            .Where(e => e.SourceRunId is not { } source || viewer.IsAdministrator || visibleRuns.Contains(source));
        if (!string.IsNullOrWhiteSpace(eventType))
            all = all.Where(e => string.Equals(e.EventType, eventType, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(workItemId))
            all = all.Where(e => string.Equals(e.WorkItemId, workItemId, StringComparison.Ordinal));
        if (runFilter is { } sourceRun)
            all = all.Where(e => e.SourceRunId == sourceRun);
        var page = all.OrderByDescending(e => e.CreatedUtc).Take(Math.Clamp(limit, 1, 500))
            .Select(e => new EventDto(
                e.Id, e.EventType, e.WorkflowType, e.WorkItemId, e.SourceRunId, e.PayloadJson, e.CreatedUtc))
            .ToList();
        return JsonResult(page);
    }

    [McpServerTool(Name = "read_audit")]
    [Description("Reads the Core's centralized audit log, newest first. Optional exact-match filters on " +
                 "actor, action, and subject, plus an inclusive-from/exclusive-to UTC time range.")]
    public async Task<CallToolResult> ReadAuditAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Maximum entries to return (default 100, max 500).")] int limit = 100,
        [Description("Optional exact match on the actor (principal id or service name).")] string? actor = null,
        [Description("Optional exact match on the action, e.g. workflow.trigger.")] string? action = null,
        [Description("Optional exact match on the subject (the resource acted on).")] string? subject = null,
        [Description("Optional inclusive lower bound on the UTC timestamp (ISO 8601).")] DateTimeOffset? fromUtc = null,
        [Description("Optional exclusive upper bound on the UTC timestamp (ISO 8601).")] DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.AuditRead, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await audit.QueryAsync(
            new AuditQuery(actor, action, subject, fromUtc, toUtc, Take: Math.Clamp(limit, 1, 500)),
            cancellationToken));
    }

    [McpServerTool(Name = "verify_audit")]
    [Description("Re-verifies the integrity of the Core's audit trail: every writer chain's sequence, " +
                 "links and keyed hashes. Reports whether the trail is intact and every break found.")]
    public async Task<CallToolResult> VerifyAuditAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.AuditRead, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await audit.VerifyAsync(cancellationToken));
    }

    [McpServerTool(Name = "list_connectors")]
    [Description("Lists the connectors visible to you: company connectors plus personal ones you own " +
                 "or were granted (connector managers see all). Setting keys only — secret values are " +
                 "never returned.")]
    public async Task<CallToolResult> ListConnectorsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Optional provider type to list only that provider's connectors.")] string? providerType = null,
        [Description("True lists only the personal connectors you own yourself.")] bool mine = false,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is null)
            return NoPrincipal();
        return JsonResult(await connectors.QueryAsync(
            new ConnectorQuery(providerType) { OwnedByCaller = mine }, ConnectorViewerOf(context), cancellationToken));
    }

    [McpServerTool(Name = "create_connector")]
    [Description("Creates a connector. Settings are a JSON object; values are stored encrypted. " +
                 "Scope Personal makes it an identity-linked connector owned by you.")]
    public async Task<CallToolResult> CreateConnectorAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Connector name.")] string name,
        [Description("Provider type.")] string providerType,
        [Description("JSON object of settings.")] string settingsJson,
        [Description("Scope: Personal (identity-linked, owned by you — the default) or Company (shared platform-wide; requires the connector-management permission).")]
        string scope = ResourceScope.Personal,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        // Company connectors require the connector-management permission; personal ones are self-owned.
        if (scope != ResourceScope.Personal
            && await DenyAsync(principalId, PermissionActions.SlotConfigWrite, null, cancellationToken) is { } denial)
            return denial;
        var connector = await connectors.CreateAsync(
            new CreateConnector(name, providerType, ParseObject(settingsJson), scope), principalId, cancellationToken);
        return JsonResult(connector);
    }

    [McpServerTool(Name = "set_connector_grants")]
    [Description("Replaces a personal connector's access grants (owner or a connector manager only). " +
                 "Grants is a JSON array of {kind,id}, kind = Principal, Group (first-class platform group) or DirectoryGroup.")]
    public async Task<CallToolResult> SetConnectorGrantsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Connector id (GUID).")] string connectorId,
        [Description("JSON array, e.g. [{\"kind\":\"DirectoryGroup\",\"id\":\"<group-object-id>\"}].")] string grantsJson,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (!Guid.TryParse(connectorId, out var id))
            return Error("connectorId must be a GUID.");
        if (await connectors.GetAsync(id, cancellationToken) is not { } connector)
            return Error("connector not found.");
        if (connector.OwnerPrincipalId != principalId
            && await DenyAsync(principalId, PermissionActions.SlotConfigWrite, null, cancellationToken) is { } denial)
            return denial;

        List<AccessGrant>? grants;
        try
        {
            grants = JsonSerializer.Deserialize<List<AccessGrant>>(grantsJson);
        }
        catch (JsonException)
        {
            return Error("grants must be a JSON array of {kind,id} objects.");
        }
        return await connectors.SetGrantsAsync(id, grants ?? [], cancellationToken)
            ? JsonResult(new { connectorId = id, grants = grants ?? [] })
            : Error("connector not found.");
    }

    [McpServerTool(Name = "list_provider_catalog")]
    [Description("Lists the slot-provider catalog: which registered providers are available (deny-by-default) " +
                 "for workflow configuration, their category, and curated setting descriptors.")]
    public async Task<CallToolResult> ListProviderCatalogAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Maximum entries to return (default 200, max 500).")] int limit = 200,
        [Description("Optional filter: true = only available providers, false = only hidden.")] bool? available = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await providerCatalog.QueryAsync(
            new ProviderCatalogQuery(available, Take: Math.Clamp(limit, 1, 500)), cancellationToken));
    }

    [McpServerTool(Name = "set_provider_availability")]
    [Description("Enables or disables a slot provider (deny-by-default): only available providers are " +
                 "offered when configuring workflows.")]
    public async Task<CallToolResult> SetProviderAvailabilityAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Provider type name.")] string providerType,
        [Description("True to make the provider available; false to hide it.")] bool available,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            return JsonResult(await providerCatalog.SetAvailabilityAsync(
                principalId.ToString("D"), providerType, available, cancellationToken));
        }
        catch (KeyNotFoundException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "set_provider_setting")]
    [Description("Disables or re-enables one manifest-declared setting of a provider: a disabled setting " +
                 "disappears from every editor and is no longer required.")]
    public async Task<CallToolResult> SetProviderSettingAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Provider type name.")] string providerType,
        [Description("Setting key declared by the provider manifest.")] string settingKey,
        [Description("True to disable the setting; false to re-enable it.")] bool disabled,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            return JsonResult(await providerCatalog.SetSettingDisabledAsync(
                principalId.ToString("D"), providerType, settingKey, disabled, cancellationToken));
        }
        catch (KeyNotFoundException ex)
        {
            return Error(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "set_provider_grants")]
    [Description("Replaces who may BIND a catalog entry — a slot provider or an environment layer — into a " +
                 "run. Grants is a JSON array of {kind,id}, kind = Principal, Group, or DirectoryGroup. An " +
                 "EMPTY array defers to the platform default access (restricted: administrators only); " +
                 "non-empty admits only the listed subjects. Administrators always pass.")]
    public async Task<CallToolResult> SetProviderGrantsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Provider type name (slot provider or environment layer).")] string providerType,
        [Description("JSON array, e.g. [{\"kind\":\"Principal\",\"id\":\"<principal-id>\"}]; [] to clear.")] string grantsJson,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, providerType, cancellationToken) is { } denial)
            return denial;
        try
        {
            var grantList = JsonSerializer.Deserialize<List<AccessGrant>>(grantsJson, JsonOptions) ?? [];
            return JsonResult(await providerCatalog.SetGrantsAsync(
                principalId.ToString("D"), providerType, grantList, cancellationToken));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_platform_settings")]
    [Description("Lists the stored runtime platform settings (security knobs). An unset key falls back to " +
                 "its deployment default — notably security.default-resource-access, which reads as " +
                 "\"restricted\" (ungranted resources are administrators-only) when unset.")]
    public async Task<CallToolResult> ListPlatformSettingsAsync(
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PolicyAdminister, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await platformSettings.ListAsync(cancellationToken));
    }

    [McpServerTool(Name = "set_platform_setting")]
    [Description("Sets one runtime platform setting — e.g. security.default-resource-access to " +
                 "\"restricted\" or \"open\", or auth.login-token-lifetime-minutes. Settings shape the " +
                 "security posture, so a step-up elevation token is REQUIRED (like the REST surface).")]
    public async Task<CallToolResult> SetPlatformSettingAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Setting key, e.g. \"security.default-resource-access\".")] string key,
        [Description("The new value, e.g. \"restricted\" or \"open\".")] string value,
        [Description("Step-up elevation token (from step_up).")] string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PolicyAdminister, key, cancellationToken) is { } denial)
            return denial;
        if (DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        try
        {
            return JsonResult(await platformSettings.SetAsync(principalId, key, value, cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_environment_bases")]
    [Description("Lists the environment-base catalog: the (name, version) pairs environment layers may pin " +
                 "to, e.g. linux / ubuntu-24.04.")]
    public async Task<CallToolResult> ListEnvironmentBasesAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Optional case-insensitive filter over name, version, and description.")] string? search = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await environmentBases.ListAsync(search, cancellationToken));
    }

    [McpServerTool(Name = "upsert_environment_base")]
    [Description("Registers (or updates) one base version of the environment-base catalog, " +
                 "e.g. name \"linux\", version \"ubuntu-24.04\".")]
    public async Task<CallToolResult> UpsertEnvironmentBaseAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Base name, e.g. \"linux\" or \"windows\".")] string name,
        [Description("Base version, e.g. \"ubuntu-24.04\".")] string version,
        [Description("Optional description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            return JsonResult(await environmentBases.UpsertAsync(
                principalId, new UpsertEnvironmentBase(name, version, description), cancellationToken));
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_environment_base")]
    [Description("Removes one base version from the environment-base catalog.")]
    public async Task<CallToolResult> DeleteEnvironmentBaseAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Base name.")] string name,
        [Description("Base version.")] string version,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, cancellationToken) is { } denial)
            return denial;
        return await environmentBases.DeleteAsync(principalId, name, version, cancellationToken)
            ? JsonResult(new { name, version, deleted = true })
            : Error("base version not found.");
    }

    [McpServerTool(Name = "list_runners")]
    [Description("Lists the runner fleet as the Core knows it from bus heartbeats: liveness plus the host " +
                 "platform each runner's Docker daemon advertises (which base names the fleet can host).")]
    public Task<CallToolResult> ListRunnersAsync(
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => ListRunnersCoreAsync(context, cancellationToken);

    private async Task<CallToolResult> ListRunnersCoreAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken ct)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.ProviderCatalogManage, null, ct) is { } denial)
            return denial;
        var cutoff = clock.GetUtcNow()
                     - TimeSpan.FromSeconds(apiSettings.Value.HeartbeatTimeoutSeconds);
        return JsonResult(runnerLiveness.Snapshot()
            .Select(r => new RunnerDto(
                r.ServiceId, r.ServiceName, r.LastSeen, r.LastSeen >= cutoff,
                r.HostPlatform, r.HostArchitecture))
            .ToList());
    }

    [McpServerTool(Name = "list_workflow_types")]
    [Description("Lists the registered workflow types (id, version, lifecycle, tags) the Core has cataloged " +
                 "from the runner. Used to pick a workflow to configure.")]
    public async Task<CallToolResult> ListWorkflowTypesAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Maximum types to return (default 100, max 500).")] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowConfigurationManage, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await workflowSchemas.QueryTypesAsync(
            new WorkflowTypeQuery(Take: Math.Clamp(limit, 1, 500)), cancellationToken));
    }

    [McpServerTool(Name = "get_workflow_schema")]
    [Description("Returns a registered workflow type's full schema: declared slots and their capability " +
                 "requirements, run inputs, views, trigger kinds, and environment requirements — plus the " +
                 "pod spawn summary (declared companions, the runtime pod-control envelope, and " +
                 "maxPodContainers, the hard per-run container cap). Review that summary before approving " +
                 "a pending type: it is exactly what the approval permits to run.")]
    public async Task<CallToolResult> GetWorkflowSchemaAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Workflow type name.")] string workflowType,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.WorkflowConfigurationManage, null, cancellationToken) is { } denial)
            return denial;
        var schema = await workflowSchemas.GetSchemaAsync(workflowType, cancellationToken);
        return schema is null ? Error("workflow type not found.") : JsonResult(schema);
    }

    [McpServerTool(Name = "list_principals")]
    [Description("Lists principals (humans and services) with their resolved roles and tags. Optional filters: " +
                 "kind (Human/Service), enabled, a name/subject substring search, and an exact tag.")]
    public async Task<CallToolResult> ListPrincipalsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Maximum principals to return (default 50, max 500).")] int limit = 50,
        [Description("Optional filter on kind: Human or Service.")] string? kind = null,
        [Description("Optional filter: true = only enabled, false = only disabled.")] bool? enabled = null,
        [Description("Optional case-insensitive substring match on display name or external subject.")] string? search = null,
        [Description("Optional exact (case-insensitive) tag the principal must carry.")] string? tag = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(await principalAdmin.QueryAsync(
            new PrincipalQuery(kind, enabled, search, Take: Math.Clamp(limit, 1, 500), Tag: tag), cancellationToken));
    }

    [McpServerTool(Name = "create_principal")]
    [Description("Creates a local human principal that signs in with a username and password. New principals " +
                 "hold only the roles later assigned to them (deny-by-default).")]
    public async Task<CallToolResult> CreatePrincipalAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Display name.")] string displayName,
        [Description("Sign-in username.")] string username,
        [Description("Initial password.")] string password,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            var principal = await principals.CreateHumanAsync(displayName, username, password, cancellationToken);
            return JsonResult(PrincipalAdminService.ToDto(principal, []));
        }
        catch (PrincipalConflictException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "create_external_principal")]
    [Description("Registers a person of the external directory before their first sign-in, by the subject " +
                 "the directory names them with (Entra: the object id), so roles and memberships can be " +
                 "given in advance. Idempotent — a person already known is returned unchanged.")]
    public async Task<CallToolResult> CreateExternalPrincipalAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The directory's subject for the person (Entra: object id).")] string subject,
        [Description("Display name.")] string displayName,
        [Description("Directory provider name; omit for the configured one.")] string? provider = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(displayName))
            return Error("subject and displayName are required.");
        var principal = await externalIdentities.EnsureAsync(
            string.IsNullOrWhiteSpace(provider) ? oidc.Value.ProviderName : provider.Trim(),
            subject.Trim(), displayName.Trim(), actor.ToString(), cancellationToken);
        return JsonResult(await principalAdmin.GetAsync(principal.Id, cancellationToken));
    }

    [McpServerTool(Name = "create_ai_principal")]
    [Description("Creates a service principal (classify it further with tags, e.g. \"ai-agent\") that " +
                 "authenticates with an API key. The API key is returned exactly once here and is never " +
                 "retrievable again — capture it now.")]
    public async Task<CallToolResult> CreateAiPrincipalAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Display name.")] string displayName,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        var (principal, apiKey) = await principals.CreateApiKeyPrincipalAsync(displayName, cancellationToken);
        return JsonResult(new CreatedApiKeyPrincipal(PrincipalAdminService.ToDto(principal, []), apiKey));
    }

    [McpServerTool(Name = "step_up")]
    [Description("Re-proves YOUR OWN credential (API key) and returns a short-lived elevation token " +
                 "required by security-sensitive administration: assigning/revoking the Administrator " +
                 "role (directly, or to a group), adding members to an Administrator-holding group, " +
                 "and disabling principals. Pass the token as elevationToken to those tools.")]
    public async Task<CallToolResult> StepUpAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Your own credential (the API key this session authenticates with).")] string secret,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        // Same per-principal failure throttle as POST /auth/step-up: a leaked bearer must not be
        // brute-forced into an elevation over MCP either. Refused before the secret is checked.
        if (stepUpThrottle.IsBlocked(actor))
        {
            await auditLog.AppendAsync(actor.ToString(), "auth.step-up", actor.ToString(), "rate-limited", ct: cancellationToken);
            return Error("too many failed attempts; try again later.");
        }
        if (!await principals.VerifySecretAsync(actor, secret, cancellationToken))
        {
            stepUpThrottle.RecordFailure(actor);
            await auditLog.AppendAsync(actor.ToString(), "auth.step-up", actor.ToString(), "denied", ct: cancellationToken);
            return Error("the credential was not accepted.");
        }
        stepUpThrottle.RecordSuccess(actor);
        var (token, expiresUtc) = elevation.Issue(actor);
        await auditLog.AppendAsync(actor.ToString(), "auth.step-up", actor.ToString(), "granted", ct: cancellationToken);
        return JsonResult(new ElevationTicket(token, expiresUtc));
    }

    /// <summary>Elevation gate for the security-sensitive principal mutations.</summary>
    private CallToolResult? DenyWithoutElevation(System.Security.Claims.ClaimsPrincipal user, string? elevationToken)
        => CoreClaims.PrincipalIdOf(user) is { } caller && elevation.Validate(elevationToken, caller)
            ? null
            : Error(ElevationTicketService.RequiredError
                    + " — call step_up with your own credential first and pass the returned token.");

    [McpServerTool(Name = "set_principal_tags")]
    [Description("Replaces a principal's free-form tags — the admin-managed classification axis " +
                 "(e.g. \"ai-agent\", a team, an environment). An empty list clears them.")]
    public async Task<CallToolResult> SetPrincipalTagsAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Principal id (GUID).")] string principalId,
        [Description("The complete new tag list (replaces the existing tags).")] string[] tags,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(principalId, out var id))
            return Error("principalId must be a GUID.");
        return await principals.SetTagsAsync(id, tags, cancellationToken)
            ? JsonResult(new { ok = true })
            : Error("principal not found.");
    }

    [McpServerTool(Name = "assign_principal_role")]
    [Description("Assigns a Direct built-in role to a principal (idempotent). Never affects roles held " +
                 "through group membership.")]
    public async Task<CallToolResult> AssignPrincipalRoleAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Principal id (GUID).")] string principalId,
        [Description("Role name (Administrator, Operator, User, Auditor).")] string roleName,
        [Description("Step-up elevation token (from step_up) — required when assigning Administrator.")] string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (roleName == Governance.BuiltInRoles.Administrator
            && DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        if (!Guid.TryParse(principalId, out var pid))
            return Error("principalId must be a GUID.");
        try
        {
            await principals.AssignRoleAsync(pid, roleName, cancellationToken);
            return JsonResult(new { principalId = pid, roleName, assigned = true });
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "revoke_principal_role")]
    [Description("Revokes a Direct role from a principal (idempotent). A role held only through a group is " +
                 "left untouched.")]
    public async Task<CallToolResult> RevokePrincipalRoleAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Principal id (GUID).")] string principalId,
        [Description("Role name to revoke.")] string roleName,
        [Description("Step-up elevation token (from step_up) — required when revoking Administrator.")] string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (roleName == Governance.BuiltInRoles.Administrator
            && DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        if (!Guid.TryParse(principalId, out var pid))
            return Error("principalId must be a GUID.");
        try
        {
            var removed = await principals.RevokeRoleAsync(pid, roleName, cancellationToken);
            return JsonResult(new { principalId = pid, roleName, revoked = removed });
        }
        catch (InvalidOperationException ex)
        {
            // The last-administrator lock-out guard.
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "set_principal_enabled")]
    [Description("Enables or disables a principal. A disabled principal can no longer authenticate.")]
    public async Task<CallToolResult> SetPrincipalEnabledAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Principal id (GUID).")] string principalId,
        [Description("True to enable, false to disable.")] bool enabled,
        [Description("Step-up elevation token (from step_up) — required when disabling.")] string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (!enabled && DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        if (!Guid.TryParse(principalId, out var pid))
            return Error("principalId must be a GUID.");
        try
        {
            return await principals.SetEnabledAsync(pid, enabled, cancellationToken)
                ? JsonResult(new { principalId = pid, enabled })
                : Error("principal not found.");
        }
        catch (InvalidOperationException ex)
        {
            // The last-administrator lock-out guard.
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "create_group")]
    [Description("Creates a first-class group (identity administration).")]
    public async Task<CallToolResult> CreateGroupAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Group name.")] string name,
        [Description("Optional description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        var group = await groups.CreateAsync(name, description, cancellationToken);
        return JsonResult(new { id = group.Id, name = group.Name });
    }

    [McpServerTool(Name = "list_groups")]
    [Description("Lists groups with their members and roles.")]
    public async Task<CallToolResult> ListGroupsAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        var result = new List<object>();
        foreach (var g in await groups.ListAsync(cancellationToken))
            result.Add(new
            {
                id = g.Id,
                name = g.Name,
                members = await groups.MembersAsync(g.Id, cancellationToken),
                roles = await groups.RolesAsync(g.Id, cancellationToken)
            });
        return JsonResult(new { groups = result });
    }

    [McpServerTool(Name = "add_group_member")]
    [Description("Adds a principal to a group. Admitting a member into a group that holds the " +
                 "Administrator role grants that member admin rights, so it requires a step-up " +
                 "elevation exactly like a direct Administrator grant.")]
    public async Task<CallToolResult> AddGroupMemberAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Group id (GUID).")] string groupId,
        [Description("Principal id (GUID).")] string principalId,
        [Description("Step-up elevation token (from step_up) — required when the group holds Administrator.")]
        string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(groupId, out var gid) || !Guid.TryParse(principalId, out var pid))
            return Error("groupId and principalId must be GUIDs.");
        if ((await groups.RolesAsync(gid, cancellationToken)).Contains(Governance.BuiltInRoles.Administrator)
            && DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        await groups.AddMemberAsync(gid, pid, cancellationToken);
        return JsonResult(new { groupId = gid, principalId = pid, added = true });
    }

    [McpServerTool(Name = "assign_group_role")]
    [Description("Grants a built-in role to every member of a group. Assigning Administrator requires " +
                 "a step-up elevation exactly like a direct Administrator grant.")]
    public async Task<CallToolResult> AssignGroupRoleAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Group id (GUID).")] string groupId,
        [Description("Role name (Administrator, Operator, User, Auditor).")] string roleName,
        [Description("Step-up elevation token (from step_up) — required when assigning Administrator.")]
        string? elevationToken = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } actor)
            return NoPrincipal();
        if (await DenyAsync(actor, PermissionActions.PrincipalAdminister, null, cancellationToken) is { } denial)
            return denial;
        if (roleName == Governance.BuiltInRoles.Administrator
            && DenyWithoutElevation(context.User, elevationToken) is { } unelevated)
            return unelevated;
        if (!Guid.TryParse(groupId, out var gid))
            return Error("groupId must be a GUID.");
        try
        {
            await groups.AssignRoleAsync(gid, roleName, cancellationToken);
            return JsonResult(new { groupId = gid, roleName, assigned = true });
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "list_group_mappings")]
    [Description("Lists directory group→role mappings applied to federated (Entra) sign-ins.")]
    public async Task<CallToolResult> ListGroupMappingsAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        var mappings = (await groupMappings.ListAsync(cancellationToken))
            .Select(m => new { id = m.Id, identityProvider = m.IdentityProvider, groupClaim = m.GroupClaim, roleName = m.RoleName });
        return JsonResult(new { groupMappings = mappings });
    }

    [McpServerTool(Name = "create_group_mapping")]
    [Description("Maps an identity-provider group claim to a built-in role granted at sign-in. The claim " +
                 "\"*\" maps every person of that provider (their default role from the first sign-in " +
                 "on); it cannot map to Administrator.")]
    public async Task<CallToolResult> CreateGroupMappingAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Identity provider name (e.g. entra).")] string identityProvider,
        [Description("Group claim value (the directory group's object id), or \"*\" for everyone.")] string groupClaim,
        [Description("Role name (Administrator, Operator, User, Auditor).")] string roleName,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        try
        {
            var mapping = await groupMappings.CreateAsync(identityProvider, groupClaim, roleName, cancellationToken);
            return JsonResult(new { id = mapping.Id, identityProvider, groupClaim, roleName });
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "remove_group_mapping")]
    [Description("Removes a directory group→role mapping by id.")]
    public async Task<CallToolResult> RemoveGroupMappingAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Group-mapping id (GUID).")] string mappingId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(mappingId, out var id))
            return Error("mappingId must be a GUID.");
        return await groupMappings.RemoveAsync(id, cancellationToken)
            ? JsonResult(new { id, removed = true })
            : Error("group mapping not found.");
    }

    [McpServerTool(Name = "list_identity_connectors")]
    [Description("Lists the available identity-import connector types (e.g. ldap, csv) and the settings each accepts.")]
    public async Task<CallToolResult> ListIdentityConnectorsAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(new { connectors = identityImport.Connectors.Select(c => c.ToDescriptorDto()) });
    }

    [McpServerTool(Name = "list_identity_sources")]
    [Description("Lists configured identity sources (bulk user provisioning from LDAP/AD or CSV). Secret setting values are never returned.")]
    public async Task<CallToolResult> ListIdentitySourcesAsync(
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        return JsonResult(new { sources = (await identityImport.ListAsync(cancellationToken)).Select(s => s.ToDto()) });
    }

    [McpServerTool(Name = "save_identity_source")]
    [Description("Creates or updates an identity source. settingsJson and groupRoleMappingsJson are JSON objects. " +
                 "To edit an existing source, pass its current name as existingName (the name is immutable). " +
                 "Secret settings are write-only; send an empty value to keep the stored secret.")]
    public async Task<CallToolResult> SaveIdentitySourceAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Source name (immutable natural key).")] string name,
        [Description("Connector type, e.g. ldap or csv.")] string connectorType,
        [Description("JSON object of connector settings.")] string settingsJson,
        [Description("Default role granted to every imported user (empty for none).")] string defaultRole = "",
        [Description("JSON object mapping external group → role name.")] string? groupRoleMappingsJson = null,
        [Description("Disable users that disappear from the source (never deletes).")] bool disableMissing = false,
        [Description("When editing, the current source name; null to create.")] string? existingName = null,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        var request = new SaveIdentitySourceRequest(
            name, connectorType, ParseObject(settingsJson), defaultRole,
            ParseObject(groupRoleMappingsJson), disableMissing, existingName);
        try
        {
            var saved = await identityImport.SaveAsync(principalId.ToString("D"), request.ToDraft(), cancellationToken);
            return JsonResult(saved.ToDto());
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "test_identity_source")]
    [Description("Verifies a configured identity source is reachable and reports how many users it would import.")]
    public async Task<CallToolResult> TestIdentitySourceAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Identity source id (GUID).")] string sourceId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(sourceId, out var id))
            return Error("sourceId must be a GUID.");
        try
        {
            return JsonResult((await identityImport.TestConnectionAsync(id, cancellationToken)).ToDto());
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "import_identity_source")]
    [Description("Runs the import for a source: an idempotent upsert of principals into the Core identity store " +
                 "(re-import updates in place, never duplicates; missing users are at most disabled). Returns the run summary.")]
    public async Task<CallToolResult> ImportIdentitySourceAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Identity source id (GUID).")] string sourceId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(sourceId, out var id))
            return Error("sourceId must be a GUID.");
        try
        {
            var summary = await identityImport.ImportAsync(principalId.ToString("D"), id, cancellationToken);
            return JsonResult(summary.ToDto());
        }
        catch (InvalidOperationException ex)
        {
            return Error(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_identity_source")]
    [Description("Deletes an identity source configuration by id; principals it imported stay untouched.")]
    public async Task<CallToolResult> DeleteIdentitySourceAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Identity source id (GUID).")] string sourceId,
        CancellationToken cancellationToken = default)
    {
        if (CoreClaims.PrincipalIdOf(context.User) is not { } principalId)
            return NoPrincipal();
        if (await DenyAsync(principalId, PermissionActions.IdentitySourceManage, null, cancellationToken) is { } denial)
            return denial;
        if (!Guid.TryParse(sourceId, out var id))
            return Error("sourceId must be a GUID.");
        return await identityImport.DeleteAsync(principalId.ToString("D"), id, cancellationToken)
            ? JsonResult(new { id, removed = true })
            : Error("identity source not found.");
    }

    private async Task<CallToolResult?> DenyAsync(
        Guid principalId, string action, string? workflowType, CancellationToken ct)
    {
        var decision = await policyEngine.EvaluateAsync(
            new PolicyContext(principalId, action, workflowType ?? action) { WorkflowType = workflowType }, ct);
        return decision.Allowed ? null : Error($"{action} denied by policy: {decision.Reason}");
    }

    private static Dictionary<string, string> ParseObject(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, string>()
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();

    private static CallToolResult JsonResult(object payload) => new()
    {
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, JsonOptions) }]
    };

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }]
    };

    private static CallToolResult NoPrincipal()
        => Error("No authenticated platform principal on this MCP session.");
}
