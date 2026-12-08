# GitHub development workflow

Use GitHub Issues to track feature scope, acceptance examples, and decisions. Keep implementation notes and test results on the linked pull request.

1. Start a short-lived branch from current `main`, such as `feat/123-catalog-persistence`, `fix/124-stock-reservation`, or `docs/125-setup`.
2. Commit cohesive changes. Include related tests, migration notes and documentation in the same pull request. Update the README for setup and operational changes, or the relevant plan for architecture and workflow changes.
3. Open a pull request against `main` and link the issue. Run the affected checks locally and wait for GitHub Actions. Require a pull request and the Compose build and smoke check on `main` when configuring repository rules.
4. Squash merge reviewed pull requests. Tag releasable commits using Semantic Versioning and GitHub Releases. Use `v0.x.y` during initial development and reserve `v1.0.0` for the first stable release. Include user-visible changes, migration instructions, and recovery notes in release notes.

The initial workflow builds the Compose stack, probes the storefront and catalog through Nginx, checks API health and lookup behavior, and connects to PostgreSQL. Add backend business-rule tests, database integration tests, and browser journey tests as those features land. Run targeted cross-seller authorization and checkout concurrency tests for changes in those areas.
