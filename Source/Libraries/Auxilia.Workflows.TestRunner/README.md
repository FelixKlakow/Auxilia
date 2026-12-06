# Auxilia.Workflows.TestRunner

The test-runner contracts of the [Auxilia](https://github.com/FelixKlakow/Auxilia) workflow SDK
(`Auxilia.Workflows`). Reference it from a workflow that runs a project's tests.

## What it gives you

- **`RequiresTestRunner(...)`** — declares a slot for running the project's test suite. The
  runner behind it is a slot provider delivered at run time.
- **`ITestRunner`** — run a test request and read its result, behind a policy guard, and as MCP
  tools for an agent the workflow hosts.

## License

Business Source License 1.1 — free for personal production use; commercial use requires a
license. See the packaged LICENSE file and the repository for terms.
