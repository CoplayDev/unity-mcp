# Releasing (Maintainers)

Feature PRs land on `beta`. The manual **Release** workflow promotes one tested beta commit to `main`, creates the release tag and publishes the artifacts.

## Before starting

1. Confirm that `beta` contains the current `main` commit, including any fixes made directly on `main`. If needed, merge `main` into `beta` through a PR first.
2. Check that Unity licensing is available to trusted workflows. Both release pipelines require the Unity matrix and Python tests. Missing license secrets still produce a visible skip on ordinary fork PRs.
3. Finish pending beta merges and automated version bumps. Keep both branches stable while the release runs. The workflow creates its own promotion PR.

Workflow changes take effect on the branch that runs them. Ensure the release workflow and its reusable test workflows are available together on `main` before relying on a new gate.

## Choose the release version

In **Actions → Release → Run workflow**, select the **main** branch. The workflow removes the prerelease suffix from the Unity package version on `beta`, then applies your selection.

| Selection | Effect | From `10.4.2-beta.12` |
| --- | --- | --- |
| `none` | Release the existing version without the prerelease suffix | `10.4.2` |
| `patch` (default) | Increment the patch number | `10.4.3` |
| `minor` | Increment the minor number and reset the patch | `10.5.0` |
| `major` | Increment the major number and reset the minor and patch | `11.0.0` |

Check whether the desired tag already exists before dispatch. After a release the automated sync normally advances the beta package to the next patch with a `-beta.1` suffix, so select `none` to ship that patch.

## What the workflow verifies

1. GitHub records the `main` SHA at dispatch. When the candidate job runs, it reads the current `beta` SHA once. Both test suites check out that beta SHA.
2. The workflow checks that the branches still match and that the candidate includes the dispatch commit. It creates `release/vX.Y.Z-<run-id>-<attempt>` from the tested SHA. A new dispatch or rerun gets a new branch. The only permitted changes are version values in `MCPForUnity/package.json`, `manifest.json`, `Server/pyproject.toml`, `Server/uv.lock` and any existing server source URL pins in `Server/README.md`. Duplicate JSON keys in either manifest stop the release.
3. While GitHub reports `BLOCKED` or `UNKNOWN`, the workflow waits up to 30 minutes for checks and approvals. Only `CLEAN` or `HAS_HOOKS` allow promotion. An `UNSTABLE` result stops the run before any merge request.
4. The workflow rechecks both branches and requests one immediate merge of the verified PR head into `main`. It checks the returned commit's two parents and file tree before creating the annotated tag.
5. Docker, PyPI and MCPB jobs build from the verified merge SHA. The workflow also opens a PR to sync `main` back into `beta` and dispatches the release notes update.

## Verify the release

- Confirm that the candidate summary matches the expected beta commit and the Unity and Python matrices succeeded.
- Compare the release PR's merge SHA with the commit behind the annotated tag. For a local tag, use `git rev-parse 'vX.Y.Z^{commit}'`.
- Confirm the GitHub Release, the attached `unity-mcp-X.Y.Z.mcpb`, the Docker image tagged `vX.Y.Z` and the PyPI distribution at `X.Y.Z`.
- Check the beta sync and release notes jobs independently. These can finish after publication.

## Beta prereleases

A push to `beta` touching `Server/` or `MCPForUnity/` starts the beta release pipeline. Its Unity and Python gates, Unity version PR and PyPI build all use the push SHA. The Unity beta counter and the timestamped Python prerelease are generated separately. A bot merge of the version PR does not start another publication.

## Repository settings and recovery

Allow merge commits and configure branch protection so the automation can merge once required checks and approvals are satisfied. The promotion PR requires a direct merge after those checks. It never schedules auto-merge or joins a merge queue. The separate post-release sync PR can use auto-merge when enabled.

- **The run stopped before promotion.** Inspect the previous attempt's PR, branch, `main` and tag. If the PR merged or the tag exists, follow the recovery steps below. Otherwise, close any superseded promotion PR without merging it. Resolve blocking checks and review any branch changes before starting a fresh release from `main`. The new PR needs its own checks and approvals.
- **A temporary branch remains.** Failed attempts leave their branches for review, including when a push succeeded before PR creation. A retry can proceed without deleting them. To retire an obsolete branch, verify that no open PR uses it and its tip still matches the exact SHA logged by the original attempt. Delete only that ref with a lease on the reviewed SHA. If the SHA is missing or changed, leave the branch for manual review.
- **A check failed after the PR merged.** Inspect the actual merge, both branch tips and existing tags before retrying. Reconcile any unexpected changes through review and run the gates again. Avoid tagging a later `main` tip by hand.
- **A tag or artifact already exists.** Compare its commit and version to the intended release and recover the failed publication step. Preserve published versions and existing tags.
- **The sync PR conflicts.** Check the publication jobs separately. Resolve the sync PR into `beta` before starting the next release.
