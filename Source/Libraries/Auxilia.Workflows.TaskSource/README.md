# Auxilia.Workflows.TaskSource

The work-item contracts of the [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow SDK
(`Auxilia.Workflows`). Reference it from a workflow that reads or updates work items.

## What it gives you

- **`RequiresTaskSource(...)` / `RequiresWorkItems(...)`** — declare a slot for an issue or
  task tracker and the work-item types the workflow consumes. The provider behind it is
  delivered at run time with the credential of the connector the run binds.
- **`IWorkItemAccess`** (read, comment, attachments) and **`ITaskSourceAccess`** (read, comment,
  status update) — the capabilities the workflow resolves, each behind a policy guard, and as
  MCP tools for an agent the workflow hosts.

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
