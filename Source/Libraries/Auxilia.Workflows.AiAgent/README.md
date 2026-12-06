# Auxilia.Workflows.AiAgent

The AI-agent contracts of the [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow SDK
(`Auxilia.Workflows`). Reference it from a workflow that hosts an agent.

## What it gives you

- **`RequiresAiAgent(...)`** — declares an agent slot with the model requirements the workflow
  needs (context window, modalities, output tokens). The agent behind it is a slot provider
  the platform delivers at run time, with the credential of the connector the run binds.
- **The coding-agent session** — `ICodingAgent` is what a provider implements;
  `AgentSessionApplication` runs one session over it: the instruction and every agent turn on
  the `agent-conversation` view, plan revisions on `plan`, the agent's questions as operator
  forms, operator guidance into the running session, halt, and the session report.
- **Sessions that end** — a multi-turn session ends on the operator's `end`, or by itself
  after the `idle-timeout` run input without the operator writing; a single-turn session
  declines a question nobody answers for that long and ends with its turn. The reason rides
  `session-ended` and the run's final status.
- **Per-action policy** — `AgentSessionActionApprover` decides each agent action (a push, a
  tool use) by the session's policy: allow and record, or ask the operator.

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
