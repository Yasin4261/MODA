# AI development task template

Copy the sections that apply into a new task. Fill in marketplace behavior and expected results before naming implementation details.

## Outcome

Describe what a customer, seller, or administrator needs to accomplish. Identify the existing screen, endpoint, or workflow the change starts from.

## Business rules

Describe seller ownership, price or stock rules, and relevant order states. Include what should happen when a request is repeated or when only part of an order can be fulfilled.

## Acceptance examples

Provide an example of the intended behavior and an edge case. For a change spanning sellers, specify which rows each seller can read or update. For a schema change, identify existing data that must continue to work.

## Verification

Name the Compose service, browser route, API call, or database behavior that demonstrates the outcome. Record any checks that need sample data or provider credentials.

## Version and release

State whether this change is included in a release candidate or stable release. If it is, name the next unused tag and the commit that must receive it after merge. List release notes, migrations, and recovery instructions that need to ship with the tag. Follow the immutable tag procedure in [GitHub workflow](github-workflow.md); do not reuse a tag after a commit changes.
