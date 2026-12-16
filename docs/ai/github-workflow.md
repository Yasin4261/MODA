# GitHub development workflow

Follow the [CI/CD rules](ci-cd.md) for verification, deployment and recovery practices.

Use GitHub Issues to track feature scope, acceptance examples, and decisions. Keep implementation notes and test results on the linked pull request.

## Blocked issue handling

When a task cannot proceed, update its existing issue with the work completed, the exact missing input or dependency, who can provide it, and the next action once it arrives. Link related issues and create a new issue for a distinct problem without duplicating existing reports. Keep secrets and personal data out of issue comments.

Continue independent work while a task awaits input, review or CI. Commit and push each coherent change as it is ready. Record pending checks on the pull request and address failures when results become available. Pause only the dependent action. Report a goal-level blocker only when no authorized work can meaningfully proceed without external input.

Avoid changing the overall goal to blocked for routine delays or individual issue dependencies. Escalate critical risks with evidence and a recovery action. Keep unrelated work moving and respect the owner's request for minimal interruptions.

## Pull requests and releases

1. Start a short-lived branch from current `main`, such as `feat/123-catalog-persistence`, `fix/124-stock-reservation`, or `docs/125-setup`.
2. Commit cohesive changes. Include related tests, migration notes and documentation in the same pull request. Update the README for setup and operational changes, or the relevant plan for architecture and workflow changes.
3. Open a pull request against `main` and link the issue. Run available affected checks locally. Push ready commits without waiting for GitHub Actions, and record pending checks on the pull request. Require a pull request and the Compose build and smoke check on `main` when configuring repository rules.
4. Squash merge reviewed pull requests. Treat versioning as a required release step, not an optional cleanup task. Give every published candidate or release a unique, immutable, annotated Semantic Version tag on the exact commit being released. During initial development, use `v0.x.y-rc.N` for release candidates and increment `N` for every new candidate; use `v0.x.y` after the release gates pass, and reserve `v1.0.0` for the first stable release.
5. Create the release tag only after the candidate's checks pass and its commit is on `main`. If a preview was tagged on a feature branch, do not move or reuse that tag after squash merge: publish the merged commit under the next candidate number. Never force-push, delete, or retarget a published version tag. Record the intended version in the pull request before merging.
6. For a release, check that the tag does not already exist, tag the exact `main` commit, push the tag, and verify both the local tag target and remote ref. For example:

   ```sh
   git fetch origin main
   ! git rev-parse --verify refs/tags/v0.1.0-rc.5 >/dev/null 2>&1
   ! git ls-remote --exit-code --tags origin refs/tags/v0.1.0-rc.5 >/dev/null 2>&1
   git rev-parse origin/main
   git tag -a v0.1.0-rc.5 origin/main -m "MODA v0.1.0 release candidate 5"
   git push origin v0.1.0-rc.5
   git rev-parse 'v0.1.0-rc.5^{}'
   git ls-remote origin refs/tags/v0.1.0-rc.5 'refs/tags/v0.1.0-rc.5^{}'
   ```

   Create a GitHub Release for the tag; mark `-rc.N` tags as prereleases. Include user-visible changes, linked issues, migration instructions, verification evidence, and recovery notes. A release is incomplete until its tag and release notes are published.

The initial workflow builds the Compose stack, probes the storefront and catalog through Nginx, checks API health and lookup behavior, and connects to PostgreSQL. Add backend business-rule tests, database integration tests, and browser journey tests as those features land. Run targeted cross-seller authorization and checkout concurrency tests for changes in those areas.

## Automated candidate publication

Squash merge release pull requests so the candidate notes and changes land in the same commit. To publish a candidate, add one new `docs/releases/v0.x.y-rc.N.md` file in the release pull request. Start it with `# MODA v0.x.y-rc.N` and include the headings Changes, Verification, Migrations, and Recovery. Record linked issues, user-visible changes, checks, migration order, and recovery decisions. Do not add the file until the intended candidate is ready.

The release workflow validates notes in pull requests. After CI succeeds for the merged main commit, it creates an annotated tag and publishes the prerelease only when that commit adds exactly one candidate notes file. It verifies that main still points to the tested commit and that the remote peeled tag matches. Ordinary pushes do not publish.

If publication fails after the tag is pushed, rerun the workflow for the same successful CI event. It accepts only an existing annotated tag pointing to that exact commit and can create the missing release. Never delete, move, or reuse a published tag. If main moved before publication, prepare a new candidate on the new green main commit.
