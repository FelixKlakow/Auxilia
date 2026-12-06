# Auxilia.Workflows.AiAgent

Slot-package that adds AI-agent vocabulary to the workflow SDK. Declares the model requirements a workflow needs (context window, modalities, output tokens). The runtime `IAiAgent` interface is injected after slot resolution by a separate provider package.

Note: `IAiAgent` and `IAiSession` are intentionally independent of `Auxilia.AI` (the SDK). A provider package bridges them.

`CodingAgent/TerminalSessionHost.cs` (`TmuxSessionHost`) delivers `TerminalSessionInfo.Environment` to ITS
session with `tmux new-session -e KEY=VALUE` (tmux ≥ 3.2; the workflow images ship Debian's 3.3+). Only the
first session forks the server and inherits the client environment, so a secondary session (the reviewer
console) would otherwise run on the author's credential — the client environment is not a delivery path.
Failure messages go through `DescribeForLog`, which redacts every `-e` value. `CodingAgent/CliProcess.cs`
(`ICliProcessFactory`/`ICliProcess`) is the child-process seam the headless CLI slot agents run behind.

Containment: `ProcessCliProcessFactory` and `TmuxSessionHost` start every agent process through
`AgentSandbox.Confine` (unprivileged `auxilia-agent` user, no platform secret) and hold an agent-session
lease for the process's lifetime (the last lease to end kills every leftover agent-user process).
`CodingAgent/AgentSessionActionApprover.cs` is a session's per-action policy at `ActionGate`: each action
kind maps to a policy (agents map `git.push` → push policy, everything else → permission mode);
auto-allow allows and records, ask-operator asks the operator with the action's concrete details, and
denies when the session has no operator. Slots register it for the session's lifetime; tool-permission
decisions never classify command strings as pushes (a reworded command must not change a decision).

Every steerable session runs the idle clock; a single-turn one never announces a turn's end, so it waits on
its questions only (an unanswered one is declined, every later one at once, and the session ends with its turn).
Multi-turn sessions end (`AgentSessionApplication`): when the operator sends `end`, or by themselves after
`AgentSessionContext.IdleTimeout` (the `idle-timeout` run input in minutes, capped by — and defaulting to —
`WorkflowLimits.MaxIdle`) without the operator writing. The engine opens the `OperatorChannel` with a
`SessionIdlePolicy`, reports every agent chat entry and plan revision as `NoteAgentActivity`, and turn ends
go through `PublishTurnEndedAsync` — keep all three, they are how the channel tells a running turn from a
session waiting for its operator. Providers must keep ending gracefully on `EndToken` (between turns at once,
mid-turn after the turn), and must treat an answer with no selection as a decline. The end reason
(`SessionEndReasons`) goes to `session-ended` and `IRunOutcome`.

## Architecture

Named AI slots are registered as keyed services by the provider's `ISlotHandler`:
```csharp
services.AddKeyedSingleton<IAiAgent>(slotName, implementation);
```

Workflow classes inject them with `[FromKeyedServices("slot-name")] IAiAgent agent`.

### Result-Sink Pattern

When an orchestrator needs structured output from the model, it creates a result-sink
`ICapabilityMcpTools`, starts it, registers it in `AiSessionOptions.CapabilityTools`, then reads the
accumulated results after `ExecuteAsync` returns. The model calls typed tools to report results;
the orchestrator **never** parses the `ExecuteAsync` return value for structured data.

Lifecycle shape:
```csharp
new XxxResultSinkMcpTools(...)
    .StartAsync(new HttpMcpTransportConfig("http://localhost:0/mcp", "sink-name"), ct);

var options = new AiSessionOptions { CapabilityTools = [sink, ...otherTools] };
await using var session = await agent.OpenSessionAsync(options, ct);
await session.ExecuteAsync(prompt, ct);   // model calls typed tools

var results = sink.DrainXxx();            // read accumulated results
await sink.StopAsync();                   // always in finally block
```

**Transport:** Always `HttpMcpTransportConfig("http://localhost:0/mcp", ...)`. Port 0 lets the OS
assign a free port; the base class resolves the actual port at start-up and stores it in `CurrentTransport`.

## File / Folder Map
```
Source/Libraries/Auxilia.Workflows.AiAgent/
├── IAiAgent.cs                            # Runtime interface for AI invocation inside a workflow
├── IAiSession.cs                          # Single conversation context; returned by IAiAgent.OpenSessionAsync
├── AiSessionOptions.cs                    # Configuration applied when opening an IAiSession. Key property: CapabilityTools: IReadOnlyList<ICapabilityMcpTools>? — already-started MCP tool servers to register with the session
├── AiCapabilities.cs                      # ICapability: MinContextWindow, SupportedModalities[], MaxOutputTokens?
├── Modality.cs                            # Enum: Text, Vision, Audio…
├── AiAgentWorkflowBuilderExtensions.cs    # RequiresAiAgent() — thin wrapper over builder.Requires<T>
└── Mcp/AiInferenceMcpTools.cs             # MCP tool server that exposes IAiAgent.OpenSessionAsync + IAiSession.ExecuteAsync as a single {slotName}.run_inference tool for the orchestrator AI session
```

## Special rules
- `IAiAgent` and `IAiSession` must not reference `Auxilia.AI`. The SDK bridge lives in provider packages only.
- Never embed JSON-format instructions (e.g. "Respond with JSON:", "Return a JSON array") in AI prompts. Register a result-sink `ICapabilityMcpTools` in `AiSessionOptions.CapabilityTools` instead. See the global copilot-instructions for the full pattern.
- Retry and resilience belong inside the provider's `IAiAgent` implementation, not in a decorator.