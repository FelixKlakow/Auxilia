# Steering client ⇄ Auxilia Core — Steering Integration (Corrected Architecture)

> **Status:** For confirmation · 2026-07-26 · Felix Klakow
> **Single source of truth for steering.** Supersedes the earlier human-steering design and replaces the earlier overnight steering-server build, which put the steering server in the wrong place over the wrong transport.

---

## 1. The differentiation (read this first)

Three layers, and the Core is the **dumb** one:

| Layer | Knows about | Responsibilities |
|---|---|---|
| **Core** (Api + Runner) | containers, principals, connectors, policy, audit — **not workflows** | Configure & start/stop containers correctly (egress policy, mounts, capability clamps, JIT credential delivery). Administer slots/connectors and enable/disable them per user & group. Own identity, RBAC, **policy, audit**. **It never interprets a workflow's process and never influences it.** |
| **Core *API*** | the *connection* between a client and a running run | A **broker**: it lets an authorized client (a) deliver an **opaque** input to a running run and (b) subscribe to a run's **opaque** output stream. It carries payloads it does **not** understand. This is what "allows the steering scenario" without the Core knowing what steering is. |
| **Workflow** (a container) | its own domain + the steering **semantics** | Decides what's in-mandate, what to propose, when to block for a human. Emits proposals/output as opaque items; blocks awaiting an opaque decision. **The decision logic and the "hold" live here.** |
| **Steering client** (a desktop/CLI operator app) | the steering **UX** | A pure **`Auxilia.Core.Client`** consumer. It speaks to the Core *only* through that library; it uses a shared steering-protocol codec to encode/decode the opaque payloads Core.Client carries. |

**What the Core does NOT get:** no `/pending-actions` endpoint, no `/decide` endpoint, no decision store, no "mandate," no approval semantics. **Decisions are workflow-bound.** The Core moves opaque bytes between a client and a run, authorizes *who* may do so, and audits it.

So your Q2 instinct holds: the **hold is workflow-bound**. The Core needs only two generic primitives — *deliver-opaque-input* and *stream-opaque-output*.

---

## 2. Topology

```mermaid
graph TB
    subgraph Client["Steering client (WPF)"]
        UI["steering client UI: configure workflows, start run,<br/>live view, decision cards, guidance, halt"]
        CODEC1["steering-protocol codec (shared lib)"]
        CC["Auxilia.Core.Client"]
        UI --> CODEC1
        UI --> CC
    end

    subgraph Core["AUXILIA CORE — dumb pipe + kernel"]
        API["Core.Api: identity, RBAC, policy, AUDIT, connectors<br/>Run API + NEW deliver-input + NEW output-stream"]
        RUN["Core.Runner: container launch, egress policy,<br/>JIT credential delivery, bus routing, Resource Proxy"]
        API --> RUN
    end

    subgraph Sandbox["Workflow container (egress-limited, launched by Core.Runner)"]
        WF["steerable AI-agent workflow"]
        CODEC2["steering-protocol codec (same shared lib)"]
        WF --> CODEC2
    end

    CC -->|opaque input over REST| API
    API -->|opaque output stream over SSE| CC
    API -.->|routes opaque input as a signal| RUN
    RUN <-->|bus: signals in, view/status out| WF
    RUN -->|scoped credential at slot activation| WF

    Ext["external systems / git host"]
    WF -->|"egress-policy-limited (see §5)"| Ext
```

The **steering protocol** (proposal / decision / guidance / scope shapes) is a small **product-neutral library shared by the workflow and the steering client**, and it is **opaque to the Core**. The steering client reaches the Core *only* through `Auxilia.Core.Client`; the codec is what turns Core.Client's opaque payloads into cards and turns. This is where my overnight `Auxilia.Steering` message records belong — as the workflow⇄steering client contract, not as a server.

---

## 3. The flows (judge the split here)

Participants: **Steering client** · **Core.Api** · **Core.Runner** · **Workflow**. Watch the **opaque** notes — everywhere the Core touches a steering payload, it carries bytes it does not interpret.

### Flow 0 — Start a steering run (already exists in the Core)

```mermaid
sequenceDiagram
    participant steering client
    participant CoreApi as Core.Api
    participant Runner as Core.Runner
    participant Workflow
    steering client->>CoreApi: RunAsync - workflowType, packageUri, repos, slots
    CoreApi->>Runner: enqueue run over the bus
    Runner->>Workflow: launch egress-limited container, creds at slot activation
    CoreApi-->>steering client: RunAccepted - runId
    Note over CoreApi,Runner: Core knows a container of some type runs. Nothing about steering.
```

### Flow 1 — Live output (S3-out / S5) · opaque stream

```mermaid
sequenceDiagram
    participant steering client
    participant CoreApi as Core.Api
    participant Runner as Core.Runner
    participant Workflow
    steering client->>CoreApi: subscribe to run stream over SSE - authz run.observe + run access
    Workflow->>Runner: publish view item - opaque
    Runner->>CoreApi: view event over the bus
    CoreApi-->>steering client: SSE - opaque item
    Note over CoreApi: Core relays verbatim. steering client codec decodes a turn or a proposal card.
```

**Late and returning clients (2026-11-08):** the stream resumes. Every frame carries its position
(`RunStreamEvent.Cursor`, the SSE `id`); a client that connects with the last one it got
(`Last-Event-ID`, or `?after=` / `StreamRunAsync(runId, after:)` with a kept one) gets everything
after it exactly once, in order — no reading the stored views first, no dropping what then
arrives again. A client connecting without one gets the run from its start: its state, every
stored item, then the live ones. View items carry one sequence across all of a run's views (their
publish order); status frames are the run's state as the Core holds it; the run's verdict is the
last frame.

### Flow 2 — Guidance (S3-in) · opaque input

```mermaid
sequenceDiagram
    participant steering client
    participant CoreApi as Core.Api
    participant Runner as Core.Runner
    participant Workflow
    steering client->>CoreApi: deliver-input - opaque payload - authz run.provide-input
    Note over CoreApi: authorize, then AUDIT who / which run / when
    CoreApi->>Runner: publish signal - opaque
    Runner->>Workflow: deliver signal
    Note over Workflow: codec decodes to guidance, folds into context
    Note over CoreApi: Core authorized and audited an input. It does not know it was guidance.
```

### Flow 3 — Gate / approval (S4) · the hold is inside the Workflow

```mermaid
sequenceDiagram
    participant steering client
    participant CoreApi as Core.Api
    participant Runner as Core.Runner
    participant Workflow
    Note over Workflow: agent calls sink tool propose_action. In-mandate proceeds. Else HOLD and block the agent - workflow-bound.
    Workflow->>Runner: publish opaque proposal carrying an actionId
    Runner->>CoreApi: view event over the bus
    CoreApi-->>steering client: SSE - opaque proposal
    Note over steering client: codec decodes a card. Operator approves, edits, or rejects.
    steering client->>CoreApi: deliver-input - opaque decision carrying the actionId
    Note over CoreApi: authorize, optional SoD provider-not-equal-triggerer, then AUDIT
    CoreApi->>Runner: publish signal - opaque
    Runner->>Workflow: deliver signal
    Note over Workflow: codec matches actionId, UNBLOCK, proceed with edited action or abort
    Note over CoreApi,Runner: Core never had a pending action. The workflow held. Core carried two opaque messages and audited them.
```

**Judgement points:** the only Core-steering surface is **deliver-opaque-input** (Flow 2/3) + **opaque output-stream** (Flow 1); both are generic. The **hold, the mandate, the what-needs-approval** all live in the **workflow**. The Core has no decision concept.

---

## 4. Correction: credentials and the sandbox (your Flow 4 question)

**You were right.** My earlier "credentials never enter the sandbox" was wrong for Auxilia. Auxilia's actual, shipped security posture (`docs/ARCHITECTURE.md:218`) is: a workflow is **signature-trusted**, so it **is** allowed to hold **scoped** credentials — the protection is *who gets a credential and when* (JIT, per-slot, per-instance-encrypted, egress-limited), **not** hiding it from the workflow. The only credential kept out of the container is the initial **clone** token (Workspace Manager clones Core-side and strips it before mounting). There is **no** Workspace-Manager push-back, and **no real git-push path exists yet** — the write/PR interfaces are present but backed by fakes.

So for "push my commits," a credential **must** reach whatever pushes. Two models, and choosing one for the *AI agent* is a real security decision (an LLM agent is less trustworthy than a deterministic signed workflow):

### Model A — topological (Resource Proxy): the token stays Core-side

```mermaid
sequenceDiagram
    participant Workflow
    participant Runner as Core.Runner
    participant Ext as external system
    Note over Workflow: only after Flow 3 approved the action
    Workflow->>Runner: resource-proxy call push - instance token, no secret
    Note over Runner: validate token, AUDIT, connector holds the credential
    Runner->>Ext: execute git push with the connector credential
    Ext-->>Runner: result
    Runner-->>Workflow: result only
    Note over Runner: the secret stays in Core.Runner, never in the sandbox
```
Safest for an LLM agent. **Cost:** needs real `IResourceConnector` implementations built (today the proxy path is scaffolding — no production connector).

### Model B — Auxilia-native (slot): a scoped token is injected into the sandbox

```mermaid
sequenceDiagram
    participant CoreApi as Core.Api
    participant Runner as Core.Runner
    participant Workflow
    participant Ext as external system
    Note over CoreApi: at slot activation, encrypt a scoped token for this instance ephemeral key
    CoreApi->>Runner: relay ciphertext - plaintext never on the runner
    Runner->>Workflow: deliver ciphertext
    Note over Workflow: decrypt in-container, hold the scoped token
    Workflow->>Ext: git push directly, egress-policy limited
    Note over Workflow: signature-trusted workflow holds a scoped token - Auxilia's shipped model
```
Matches what's shipped and needs no new proxy connectors. **Cost:** the LLM-driven container holds a (scoped, short-lived) token.

**My lean:** Model A for the *AI-agent* steering workflow specifically — the whole point of the gate is that we don't fully trust the agent, so keeping the credential Core-side and executing the approved action through the proxy is the coherent choice. Building one real `IResourceConnector` (git push) is the price. **Your call — this is the key security decision.**

> **SUPERSEDED 2026-10-15** (ARCHITECTURE §7 *Workload containment*): the push credential no
> longer enters the sandbox at all — the SDK's loopback push gateway holds it and decides every
> push from its actual ref updates through the per-action policy point (`ActionGate`), the
> same per-action-policy model, now enforced where a reworded command cannot get around it.
>
> **DECIDED 2026-07-27: Model B — scoped JIT push token — plus interception.** The
> token is injected like every other slot credential, but a `git push` is INTERCEPTED through
> the agent's permission loop (the same `can_use_tool` gate that covers every tool): the
> operator approves or denies it as a decision card. Per-action permission modes govern how
> often the operator is asked — like the edit modes, a session can run "ask me for pushes,
> auto-approve edits" or fully auto. This per-action-policy model is the template for future
> consequential actions (deploys, mail, ticket writes). Prerequisite either way: the workspace
> clone preconfigures the git commit identity so agents stop stalling on it.

---

## 5. What must actually be built

**Core (generic, semantics-blind):**
| # | Addition | Where |
|---|---|---|
| 1 | ✅ **Delivered 2026-07-26.** Deliver-input: `POST /api/runs/{id}/inputs` — authorizes `run.provide-input`, audits, publishes `WorkflowInputMessage` to the instance's response queue. `ICoreClient.ProvideInputAsync`; contract `ProvideRunInput` in `RunContracts`. (SoD still open.) | Core.Api + Client + Contracts |
| 2 | Output-stream: `GET /api/runs/{id}/stream` (SSE) relaying view/status events. `ICoreClient.StreamRunAsync` → `IAsyncEnumerable`. | Core.Api + Client |
| 3 | ✅ **Delivered 2026-07-26.** `IWorkflowInputs.ReceiveAsync` — channel-fed from the instance's response-queue subscription, DI-registered by the WorkflowBuilder. Demo: `echo-decision-workflow` (propose → hold → decide → echo) speaking the raw wire protocol. | `Auxilia.Workflows` |
| 4 | *(Model A only)* one real `IResourceConnector` for git push. | Core.Runner + a connector |

**No** decision store/endpoint/mandate in the Core.

**Steering protocol library** (product-neutral, shared, opaque to Core): the message shapes with `actionId` correlation — salvaged from the overnight build; referenced by the workflow and the steering client.

**Steering workflow** (ordinary Auxilia workflow, packaged `docker://`): `RequiresAiAgent`, egress policy, `DeclaresView("steering")`; result-sink tools `propose_action`/`request_scope` that publish a proposal and **block on P2-receive** (the hold); mandate check in-workflow; first behavior = gather-repo-info.

**steering client** (pure Core client): reference `Auxilia.Core.Client` + the protocol lib; configure workflows, start run, consume the SSE stream, send guidance/decisions via `ProvideInputAsync`. **Delete** the Kestrel host, websocket, `SteeringService` Docker orchestration, in-app session/mandate/authorizer, agent Dockerfile/entrypoint, the `steering-agent:dev` image + its test.

---

## 6. Plan (Core-first)

1. Core primitives — §5 items 1–3 (input endpoint, stream endpoint, SDK receive). *Tests: unit + component (`WebApplicationFactory`) + system (real bus/Docker).*
2. Steering protocol lib — the shared opaque contract.
3. Steering workflow — propose/hold/stream; (Model A) the git-push connector.
4. steering client — rebind to `ICoreClient`; delete the old server stack.

---

## 7. Open items for you

- **Q1 — Streaming:** confirmed — Core.Api SSE endpoint (§5.2). ✅
- **Q2 — Hold:** resolved — **workflow-bound** (Flow 3). Confirm it matches your intent.
- **Credential model (§4):** **Model A** (proxy, token Core-side, build one connector) or **Model B** (scoped token in-sandbox, no new connector)? *My lean: A for the AI agent.* ← the key decision.
- **SoD:** should the Core optionally enforce *input-provider ≠ run-triggerer* on `run.provide-input`? Generic authorization, off by default. *My lean: yes.*
- **Protocol-lib home:** shared across repos — standalone package both consume, or define-in-Auxilia + vendor a copy into the steering client?

---

## 8. Multi-turn sessions (delivered 2026-07-27)

The `claude-code` **and `github-copilot`** workflows support **long-living multi-turn sessions** on top of the steer loop — no new Core surface; everything rides the existing opaque channels:

- **Dispatch flag:** Boolean input `multi-turn` (context `WORKFLOW_CONTEXT__MULTI-TURN`). With it set, `instruction` is **optional** — the operator may send the first turn live as guidance. Single-turn runs still fail loudly without an instruction.
- **Turn loop:** the CLI's per-turn `result` event no longer closes stdin in multi-turn; the next operator **guidance** becomes the next user turn. The last result event's summary/turn-count/cost feed the session report.
- **Turn boundary (out):** new steering wire item `{"$type":"turn-ended","turn":n,"summary":…}` published on the `steering` view after each turn (plus a System chat entry) — the steering client's notification cue (the steering client raises a Windows notification).
- **Detail-tag contract (generic, 2026-07-28):** the WORKFLOW tags additional chat entries via `AgentChatEntry.DetailTag` (open vocabulary, e.g. `permissions`, `bookkeeping`) and thereby declares them DEFAULT-HIDDEN; clients render one generic per-tag show toggle from the tags they see and never hardcode tag semantics. Currently tagged: permission narration (both agents) and plan/task bookkeeping tool calls (`TaskCreate`/`TaskUpdate`/`TodoWrite`/`ExitPlanMode` — whose approved plan also feeds the plan view as a checklist snapshot).
- **Copilot specifics:** the SDK session protocol is required (`UseSdkSession`; the headless CLI mode refuses multi-turn). Between turns the next guidance IS the next turn's prompt; guidance sent mid-turn queues for the following turn.
- **Session vocabulary (out):** `{"$type":"session-vocabulary","models":[{id,label,efforts,defaultEffort}]}` — the agent announces its LIVE model/reasoning vocabulary (Copilot: SDK `ListModelsAsync`); steering client dropdowns feed from it, never from static lists. New session setting `reasoning-effort` rides `SetModelAsync` (Copilot); Claude sessions announce no efforts, so the control hides. Model lists for runs without a vocabulary come from the provider's registered `ProviderModelCatalog` (data-driven browse kind `models` — the Core executes registration data, no vendor logic).
- **Graceful end (in):** new hub command `{"$type":"end"}`; announced via the extra capability `"end"`. The workflow closes the agent's stdin, the CLI finishes and exits, the run completes **successfully** (unlike `halt`). The steering client shows an "End session" button when announced. With a question open, `end` answers it with no answer (a decline) and the session ends once the running turn finished.
- **Sessions that end by themselves (2026-11-08):** run input `idle-timeout` (minutes, context `WORKFLOW_CONTEXT__IDLE-TIMEOUT`, decimals allowed). When nobody writes for that long — no next instruction after a turn ended (or after the start of a session without an instruction), no answer to an open question — the session ends **exactly as if `end` had been sent**. Every input of the operator (guidance, an answer, a setting, …) restarts the clock; a running turn is never idle. A **single-turn** session waits for its operator only on a question (2026-12-06): one nobody answers for that long is declined — every later one at once — and the session ends with its turn, reason `idle-timeout`. The platform caps it: the runner's `WorkflowLauncher:MaxIdleMinutes` (default 60) is the maximum and the timeout of a run that sets none — no run holds a container forever.
- **Turn-ended contract:** `turn-ended` (`{"$type":"turn-ended","turn":n,"summary":…}`) is published after **every** finished turn of a multi-turn session and never after the last one of a session that is ending; `turn` counts the session's turns so far, `summary` is the turn's closing message. From that frame on the session waits for the operator and its idle timeout runs — the client's cue to notify.
- **Continuing a session the client started (2026-11-08):** a client that runs a conversation in its own agent session and moves it into a repository hands it to a CUSTOM workflow (it must rebuild the session exactly as the client built it — client-specific, so not the shipped `github-copilot` workflow). The client uploads the session's state as a run input file (`UploadRunInputFileAsync`, then `RunRequest.InputFiles` under the name the workflow declares — it reaches that run's container only and is deleted with the run), requires the runtime version it built the session with (`RunRequest.RequiredTools: ["copilot@<version>"]` — another version ends the run `PreFlightFailed`), passes the session id and configuration as run inputs, and sends its next message as the first guidance turn of the multi-turn session.
- **Handing the session back (2026-11-08):** the same custom workflow keeps the session's state folder inside its output directory, declares it as a checkpoint (`DeclaresCheckpoint("session", "<folder>", …)`) and saves it after every turn and at the end (`IRunCheckpoints.SaveAsync` — the turn-ended hook is the natural place). Whatever way the run ends, the last save stays: the client finds it among the run's artifacts (`QueryArtifactsAsync(new ArtifactQuery(RunId: …))`, `Kind == "checkpoint"`, the folder as a `.tar.gz`, `MediaType` `application/gzip`), downloads it (`OpenArtifactContentAsync`) — only the run's principals and administrators can — resumes it in its own runtime, and deletes it (`DeleteArtifactAsync`). Until then it is kept encrypted for its lifetime (thirty days at most unless the platform says otherwise): the client may ask for one in the run request (`RunRequest.CheckpointLifetimeHours`) where the platform allows it. Clearing the run history keeps a run that still holds checkpoints. The workflow need not delete the folder in the container — the run's output directory goes with the run.
- **Why it ended (out):** `session-ended` carries `reason` — `completed` (the agent finished a single-turn instruction), `ended` (the operator ended it), `idle-timeout`, `halted`, `failed` (open vocabulary, `SessionEndReasons` in the codec). The run's final status carries the same as `RunStatus.Reason` (and on the stream's last status frame), so a client that missed the steering frame still knows.

## 9. A product calling as its people (2026-12-06)

A product with its own sign-in (Entra ID) does not have to start runs as one service principal:
it can call the Core **as the person** who is signed in to it, with that person's directory
access token. The run then belongs to the person, their own connectors bind, and the audit names
them.

```mermaid
sequenceDiagram
    participant P as Person
    participant X as Product (its own Entra app)
    participant E as Entra ID
    participant C as Core API
    P->>X: signed in (token for the product)
    X->>E: on-behalf-of exchange — scope api://<core-app>/access_as_user
    E-->>X: access token for the Core, issued for the person
    X->>C: Authorization: Bearer <that token>
    C->>C: validate (signature, issuer, audience, lifetime, scope, client) → the person's principal
    C-->>X: the call runs as the person
```

- **Core configuration** (`Oidc:Api`, independent of the interactive sign-in `Oidc:Enabled`):
  `Oidc:Authority` (the tenant's v2.0 authority — signing keys and issuer come from its metadata),
  `Oidc:ClientId` (the Core's app registration), `Oidc:Api:Enabled=true`, and — recommended —
  `Oidc:Api:RequiredScope` (e.g. `access_as_user`) and `Oidc:Api:AllowedClients` (the client ids
  of the products allowed to call). `Oidc:Api:Audiences` overrides the accepted `aud` values
  (default: the client id and `api://<client id>`); `Oidc:Api:ValidIssuers` adds issuers (the
  tenant's v1 issuer, when the registration issues v1 access tokens). In `compose.yaml`:
  `AUXILIA_OIDC_AUTHORITY`, `AUXILIA_OIDC_CLIENT_ID`, `AUXILIA_OIDC_API_ENABLED`,
  `AUXILIA_OIDC_API_SCOPE`, `AUXILIA_OIDC_API_CLIENT`.
- **App registrations:** the Core's registration exposes an API (Application ID URI
  `api://<client id>`, a delegated scope such as `access_as_user`) and lists the product's client
  id as an authorized client application; the product requests that scope on behalf of its user.
  A token must be a person's **delegated** token: one an application obtained for itself (no
  scope claim) is refused — a service keeps using its API key.
- **Client:** `AddCoreClient(options, sp => tokenProvider)` with an `ICoreCallerTokenProvider`
  that returns the current person's access token per request (the product caches and renews it
  — tokens last about an hour). There is no fallback to an API key: without a token the call is
  anonymous.
- **Who the person is:** the token's `oid` under the configured provider name — the same
  principal an interactive sign-in of that person resolves to, created on first sight. Roles
  come from **directory group → role mappings** (`/api/identity/group-mappings`), exactly as at
  sign-in: map the group of the people who may start runs to `User`. A person nobody mapped a
  role for authenticates but may do nothing. Configure the `groups` claim for access tokens in
  the registration and set `Oidc:Api:TokensCarryGroups=true` — a token without the claim then
  means "in no group"; without the setting such a token leaves the person's groups as their
  last sign-in or token reported them. More than about 200 groups (the directory then sends an
  overage marker instead) are read from Microsoft Graph on the person's behalf — that needs
  `Oidc:ClientSecret`, `Oidc:EnableDelegation=true` and Graph `GroupMember.Read.All` consented.
- **Nobody has to create accounts.** A person's first sign-in — interactive with their Microsoft
  account, or their first token — creates their principal. What they may do from that moment is
  what the administrator set up ONCE: a group → role mapping for an Entra group ("members of
  this group are Users"), or the mapping of `*` (`GroupMappingClaims.Everyone`) — every person of
  the directory gets that role, with no group at all (any role but Administrator). A person
  covered by neither still gets a principal, but one that may do nothing. A changed mapping
  reaches a person with their next sign-in or token (a token lasts about an hour); directly
  assigned roles and platform-group roles apply at once. Which people can sign
  in at all is the directory's decision (the app registration's "assignment required").
- **Roles and access, per person and per group** — a person identified by their token is an
  ordinary principal, so every source applies and they add up: roles mapped from their
  **directory groups** (any built-in role), roles assigned to **them directly**
  (`AssignPrincipalRoleAsync` — never touched by what their groups become), roles of the
  **platform groups** they are a member of, **per-workflow-type access lists** naming them, a
  platform group or a role, and resource grants (connectors, configurations, workspaces, runs)
  to them, a platform group or a directory group. To prepare all of that before a person first
  arrives, register them by their directory object id:
  `CreateExternalPrincipalAsync(new CreateExternalPrincipalRequest("<oid>", "<name>"))`
  (`POST /api/principals/external`, MCP `create_external_principal`; needs
  `principal.administer`, idempotent) returns the principal their first token resolves to.
  Not role sources: the token's `roles` claim (Entra app roles) is ignored, and people brought
  in by an LDAP identity import are separate principals from the same people's Entra identity.
- **A disabled account stops at once** — every request re-resolves the principal; a fresh token
  does not re-enable it. A validated token is otherwise remembered until it expires, so only its
  first request pays for validation.
- **Runs belong to the person:** `RunStatus.RunsFor` is them; nobody else reaches the run (404)
  until they share it. To let the product show a run to other project members, the person
  shares it with the product's own principal —
  `SetRunGrantsAsync(runId, new SetRunGrants([new AccessGrant(AccessGrantKind.Principal, productPrincipalId)]))`
  — and the product reads it with its API key (its principal id: `GetCurrentPrincipalAsync` with
  that key). A platform or directory group works the same way.
- **The person's own agent account:**
  `QueryConnectorsAsync(new ConnectorQuery("<provider type>") { OwnedByCaller = true })` lists
  only the personal connectors the caller created — one call finds the account a person connected
  for a provider (`GET /api/connectors?providerType=…&mine=true`; MCP `list_connectors`). Empty
  = they have not connected one yet: create it as them (`CreateConnectorAsync`, scope Personal),
  then bind it in the run's `SlotBindings`. Another person's personal connector never binds (403).
- **A repository account for a group:** one connector holding the repository credential, shared
  with the people who may use it — `SetConnectorGrantsAsync(id, new SetConnectorGrants([...]))`
  with `AccessGrantKind.DirectoryGroup` (an Entra group object id), `Group` (a platform group) or
  `Principal`. Its members see it in `QueryConnectorsAsync` and may bind it into their runs;
  nobody else does. The connector carries only the credential — which repository a run clones is
  the run's own input, so a group's connector reaches whatever that credential can.
- **Until a product adopts this**, it starts runs as its own principal, or for a person with
  `RunRequest.RequestedBy` (needs `run.on-behalf-of`). Such a run runs for the person, so a
  personal connector of theirs may bind — but the product cannot list another principal's
  connectors, so it has to know the id.
- Proven by `AccessTokenAuthTests` (really signed and validated tokens; same principal as the
  interactive sign-in; personal connector found and bound; a run shared with the product's
  principal; a directory group's repository connector; every refusal), `AccessTokenRolesTests`
  (each built-in role from a directory group, direct roles, platform-group roles, access lists,
  a person registered in advance) and `AccessTokenPublishedKeysTests` (the published key set
  parsed for real; a key rollover picked up without a restart). Not proven here: a real
  tenant — the registration settings above are verified against Microsoft's documentation only.
