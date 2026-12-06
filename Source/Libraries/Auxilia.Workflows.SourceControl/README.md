# Auxilia.Workflows.SourceControl

The source-control contracts of the [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow
SDK (`Auxilia.Workflows`). Reference it from a workflow that works on a repository.

## What it gives you

- **`RequiresSourceControl(...)`** — declares a source-control slot with the permissions the
  workflow needs. The provider behind it is delivered at run time with the credential of the
  connector the run binds.
- **`ISourceControlAccess`** (read) and **`ISourceControlWriteAccess`** (branch, commit, write,
  push) — the capabilities the workflow resolves, each behind a policy guard, and as MCP tools
  for an agent the workflow hosts. Write access is declared here; whether a provider backs it
  is the provider's statement.
- **`ProcessGitRunner`** — the workflow's own git, run as the unprivileged agent identity; a
  push reaches the remote only through the SDK's push gateway, which holds the credential and
  checks every push against the run's per-action policy.

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
