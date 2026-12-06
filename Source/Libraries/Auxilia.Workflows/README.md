# Auxilia.Workflows

The [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow SDK: author the signed,
stateful workflow programs the platform runs in isolated containers.

Auxilia is a self-hosted platform for governed AI agent workflows: signed workflow
containers, just-in-time scoped credentials, live operator steering, and full REST + MCP
parity.

## What it gives you

- **`WorkflowBuilder`** — declare the workflow's whole contract in code: run inputs
  (rendered generically by every dispatch UI — see `WorkflowInputKinds`), outputs, views,
  triggers, events, repositories, network endpoints, companion containers, and the runtime
  pod-control envelope. `--emit-schema` prints the resulting schema for registration.
- **Typed run inputs** — the application reads its declared inputs through
  `IWorkflowInputs` (defaults, kind-aware parsing) instead of raw environment variables.
- **The runner handshake** — announcement, configuration, state reporting, slot
  activation, and the resource-proxy pattern (`IPodController`, steering, terminals) are
  all handled by `Run(args)`; your code is the application delegate.
- **Views in publish order** — `IViewPublisher` numbers the run's items across all its views
  (1, 2, 3, …); clients order, de-duplicate and resume by that number, and the SDK reports the
  count with the run's final state.
- **How the run ended** — `IRunOutcome.SetReason("…")` rides the final state; clients read it
  as `RunStatus.Reason`.
- **Files per run** — `RequiresInputFile("name")` declares a file the caller uploads for a run;
  `IRunInputFiles.RequirePath("name")` finds it in the container.
- **Saving while you run** — `DeclaresCheckpoint("session", "state/session")` declares a file or
  folder in the output directory; `IRunCheckpoints.SaveAsync("session")` hands its current state
  back to the run's principals (a folder as a `.tar.gz`) — the last save survives any ending.
- **Tool versions** — `ProvidesTools("tool@1.2.3")` (or `ProvidedTool.Versioned`, from a version
  the build recorded); a run that requires another version never starts on the image.
- **Credentials that outlive the start** — slots activate just-in-time at bootstrap; a slot
  handler (or the application) whose credential must stay current — a token that expires,
  one its owner replaces mid-run — fetches its slot again through `ISlotConfigurationSource`
  and gets what the bound connector holds now, delivered like the first activation.
- **Companions & pod control** — declare digest-pinned service containers and spawn more
  at runtime inside the signed envelope, on the run's private zero-egress pod network.
- **Containment built in** — under the platform, workload-controlled processes (agent CLIs,
  their terminals, workspace setup scripts and git) run as an unprivileged sandbox user
  without any platform secret (`AgentSandbox`); a push reaches its remote only through the
  SDK's loopback push gateway, where a per-action policy (`ActionGate`, kind `git.push`)
  decides it from the push's actual ref updates. The bus is reached with the run's own
  broker identity through the platform's ingress exchange. Workflow containers run on a
  read-only root filesystem, so a workflow image provisions the sandbox user at build time
  (`groupadd --gid 10001 auxilia-agent && useradd --uid 10001 --gid 10001 --create-home
  --home-dir /home/auxilia-agent --shell /bin/bash auxilia-agent`) — an SDK running as root
  that cannot establish it refuses to start rather than run agent code as root.
- **Tool-provision matching** — `ProvidesTools("claude", "copilot")` declares the CLIs the
  workflow's image bundles; slot handlers declare what they need (`RequiredTools` in their
  manifest) and match data-driven — no provider names in workflow source.

## Package family

| Package | Purpose |
| --- | --- |
| `Auxilia.Core.Contracts` | The wire contracts |
| `Auxilia.Core.Client` | Typed HTTP client for the full Core API |
| `Auxilia.Workflows.Client` | Workflow-domain client library (authoring, triggers, chaining) |
| `Auxilia.Workflows` | Workflow SDK for the programs themselves (this package) — capability contracts: `Auxilia.Workflows.AiAgent`, `.SourceControl`, `.TaskSource`, `.PullRequestAccess`, `.TestRunner` |
| `Auxilia.Messaging` | Message-bus abstraction + RabbitMQ implementation |
| `Auxilia.AI` | AI session abstraction for agentic workflow steps |
| `Auxilia.Steering.Codec` | Dependency-free steering wire protocol |

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
