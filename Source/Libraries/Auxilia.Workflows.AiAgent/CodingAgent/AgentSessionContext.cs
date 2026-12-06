using Auxilia.Workflows;

namespace Auxilia.Workflows.AiAgent.CodingAgent;

/// <summary>
/// Everything one run needs from its launch environment: the instruction assembled from the
/// dispatch context, the workspace the agent works in, and the output directory.
/// </summary>
public sealed record AgentSessionContext(
    string Instruction,
    string WorkspaceDirectory,
    string OutputDirectory)
{
    /// <summary>
    /// How permission requests are handled; see <see cref="AgentPermissionModes"/>. The absent-key
    /// default is auto-allow: operator UIs always dispatch their (preselected) choice, so a run
    /// without the key is unattended — it must never block on a question nobody will answer.
    /// </summary>
    public string PermissionMode { get; init; } = AgentPermissionModes.AutoAllow;

    /// <summary>The push-action policy, independent of <see cref="PermissionMode"/>; same unattended default.</summary>
    public string PushPolicy { get; init; } = AgentPermissionModes.AutoAllow;

    /// <summary>
    /// The session stays alive after each turn awaiting the operator's next instruction; the
    /// initial instruction is optional in this mode.
    /// </summary>
    public bool MultiTurn { get; init; }

    /// <summary>The run input naming a session's idle timeout, in minutes.</summary>
    public const string IdleTimeoutInput = "idle-timeout";

    /// <summary>
    /// How long a session waits for its operator — a multi-turn one for the next turn or an answer,
    /// a single-turn one for an answer — before it ends by itself as if the operator had sent
    /// <c>end</c>: the <see cref="IdleTimeoutInput"/> run input, capped by the platform's
    /// <see cref="WorkflowLimits.MaxIdle"/> — which is also the timeout of a run that sets none.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = WorkflowLimits.DefaultMaxIdle;

    /// <summary>How the operator experiences the session (see <see cref="AgentViewModes"/>).</summary>
    public string ViewMode { get; init; } = AgentViewModes.Advanced;

    /// <summary>Base instructions the agent always receives (per configuration/run); null = none.</summary>
    public string? BaseInstructions { get; init; }

    public bool IsConsole
        => string.Equals(ViewMode, AgentViewModes.Console, StringComparison.OrdinalIgnoreCase);

    public static AgentSessionContext FromEnvironment()
        => FromValues(
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__TITLE"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__BODY")
                ?? System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__INSTRUCTION"),
            // A single workspace mount's root is the authoritative working directory — it
            // includes the mount's declared working-directory subpath, which the plain
            // workspace root does not.
            WorkflowEnvironmentVariables.SingleMountRoot()
                ?? System.Environment.GetEnvironmentVariable(WorkflowEnvironmentVariables.WorkspaceDirectory),
            System.Environment.GetEnvironmentVariable(WorkflowEnvironmentVariables.OutputDirectory),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__PERMISSION-MODE"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__PUSH-POLICY"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__MULTI-TURN"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__VIEW-MODE"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__BASE-PROMPT"),
            System.Environment.GetEnvironmentVariable("WORKFLOW_CONTEXT__IDLE-TIMEOUT"),
            WorkflowLimits.MaxIdle);

    /// <summary>
    /// The instruction is Title + Body of the dispatch context — the mail subject/body for
    /// mail-triggered runs, the same shape for manual, scheduled, and rerun dispatches. A
    /// multi-turn session may start without one (the operator sends the first instruction live).
    /// </summary>
    public static AgentSessionContext FromValues(
        string? title, string? body, string? workspaceDirectory, string? outputDirectory,
        string? permissionMode = null, string? pushPolicy = null, string? multiTurn = null,
        string? viewMode = null, string? baseInstructions = null,
        string? idleTimeout = null, TimeSpan? maxIdle = null)
    {
        var cap = maxIdle ?? WorkflowLimits.DefaultMaxIdle;
        var requestedIdle = WorkflowLimits.ParseMinutes(idleTimeout);
        var isMultiTurn = IsTrue(multiTurn);
        var isConsole = string.Equals(
            viewMode?.Trim(), AgentViewModes.Console, StringComparison.OrdinalIgnoreCase);
        var instruction = string.Join(
            "\n\n",
            new[] { title, body }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (instruction.Length == 0 && !isMultiTurn && !isConsole)
            throw new InvalidOperationException(
                "The dispatch context carries no instruction — a single-turn agent session needs a "
                + "Title and/or Body context entry (only multi-turn and console sessions may start "
                + "without one).");

        return new AgentSessionContext(
            instruction,
            Fallback(workspaceDirectory, "agent-session-workspace"),
            Fallback(outputDirectory, "agent-session-output"))
        {
            // Absent = unattended dispatch (triggers, plain API calls): operator UIs always send
            // their preselected choice, and an unattended session must never block on a
            // permission card nobody will answer. The SCHEMA default stays ask-operator — that
            // is what every attended dispatch surface preselects.
            PermissionMode = string.IsNullOrWhiteSpace(permissionMode)
                ? AgentPermissionModes.AutoAllow
                : permissionMode.Trim(),
            PushPolicy = string.IsNullOrWhiteSpace(pushPolicy)
                ? AgentPermissionModes.AutoAllow
                : pushPolicy.Trim(),
            MultiTurn = isMultiTurn,
            IdleTimeout = requestedIdle is { } requested && requested < cap ? requested : cap,
            ViewMode = isConsole ? AgentViewModes.Console : AgentViewModes.Advanced,
            BaseInstructions = baseInstructions is { Length: > 0 } ? baseInstructions.Trim() : null,
        };

        static bool IsTrue(string? value)
            => value?.Trim() is { } trimmed
               && (bool.TryParse(trimmed, out var parsed) ? parsed : trimmed == "1");

        static string Fallback(string? configured, string tempName)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return configured;
            var fallback = Path.Combine(Path.GetTempPath(), $"{tempName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }
}
