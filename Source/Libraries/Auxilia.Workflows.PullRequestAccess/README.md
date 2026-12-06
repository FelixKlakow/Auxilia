# Auxilia.Workflows.PullRequestAccess

The pull-request contracts of the [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow
SDK (`Auxilia.Workflows`). Reference it from a workflow that reads or reviews pull requests.

## What it gives you

- **`RequiresPullRequestAccess(...)`** — declares a slot for a pull-request host and the
  permissions the workflow needs. The provider behind it is delivered at run time with the
  credential of the connector the run binds.
- **`IPullRequestAccess`** — changed files, diff hunks, linked work items and review comments,
  behind a policy guard, and as MCP tools for an agent the workflow hosts.

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
