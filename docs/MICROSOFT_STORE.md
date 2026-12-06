# Request Microsoft Store publication

Use this guide to request central publication of an already validated Companion
release bundle. This repository builds the unsigned x64/ARM64 Store inputs and
records release evidence. The standalone
[`windows-store-publish.yml` publisher in `openclaw/releases`](https://github.com/openclaw/releases/actions/workflows/windows-store-publish.yml)
authorizes the exact source, obtains release-manager approval, and submits to
Partner Center. It never runs publisher code from this repository.

A successful native request is not approval, a Store commit, certification, or
public rollout. The existing stable-promotion approval, signing, GitHub release,
MSIX version reservation, and install/upgrade acceptance remain separate gates.

For the Companion-to-Gateway pairing and the separate GitHub-to-Store publishing
relationships, use the
[coordination matrix](RELEASING.md#companion-and-gateway-coordination-matrix).
GitHub Companion alphas feed the Windows app beta flight; Gateway packaging
betas feed the Gateway beta flight. Stable releases feed each product's public
listing. The publisher API names these Store destinations `development` and
`production`, respectively. GitHub publication alone does not establish that
the corresponding Store version is available.

## Required administrator cutover

Verify the central [administrator cutover](https://github.com/openclaw/releases/blob/main/docs/windows-store-publishing.md#administrator-cutover)
before using this request-only workflow. Merged code does not establish that
live settings or publication have been qualified:

1. Configure the central `microsoft-store-companion` environment to allow only
   `main`, require `@openclaw/release-managers-openclaw` approval, and disallow
   administrator deployment bypass. Verify the team's deployment-review access.
   The central templates allow an initiating release manager to approve;
   prevent self-review only if a separate initiator and approver is desired.
   An App-dispatched request does not itself prove two distinct upstream humans.
2. Move the dedicated Companion Store application's Entra federation to the
   approved central environment. Remove the old native-repository federated
   credential and every other publishing writer. Removing the old workflow from
   main does not revoke the identity available to historical workflow code.
   Keep Store identifiers and the short-lived OIDC exchange in the central
   publisher, not a native-repository environment. No new persistent Store
   secret is required.
3. Make the existing release GitHub App (ID `2729701`) and
   `GH_APP_PRIVATE_KEY` available to this workflow, with its installation able
   to request workflows in `openclaw/releases`. The minted installation token
   selects only `releases` and requests only Actions write permission. It has no
   Store authority. Verify the installation grant; do not assume the existing
   key alone grants access. The token restriction does not constrain the private
   key itself: audit the App's installation grants and key availability
   separately. No new PAT is required.
4. Leave existing branch rules, [CODEOWNERS](../.github/CODEOWNERS), and
   required-CI settings unchanged. The cutover does not require PR-only `main`
   or release-manager code review. Repository writers remain trusted to change
   publisher code; environment approval gates the credential-bearing job, not
   changes to its implementation. Migrating central release-evidence workflows
   to PRs is not a Store-publishing prerequisite.
5. Leave repository Actions variable `MSSTORE_ENABLED` unset or `false` until a
   manual central request, the protected approval path, and required Store
   install/upgrade acceptance have been verified. Do not re-enable the retired
   native publisher as a fallback.

The central publisher owns the fixed Companion product identity, Store policy,
OIDC trust checks, source validation, artifact download, and evidence. An
operator with write access here can request publication, but cannot approve the
central publishing environment merely by having that access.

## Request manually

Select the successful run ID for a stable/correction-tag **Build and Test** run
or an approved **Promote alpha to stable** run. The number follows
`/actions/runs/` in its URL. The source must retain its unexpired authorized
unsigned bundle and current-attempt release witness.

From **Actions > Request Microsoft Store publication > Run workflow**, select
`main` and enter `run_id`. The equivalent command is:

```powershell
gh workflow run submit-microsoft-store.yml `
  --repo openclaw/openclaw-windows-node --ref main `
  -f run_id=RELEASE_RUN_ID
```

For production, the main workflow sends exactly `product=companion` and the source `run_id` to
`windows-store-publish.yml` on central `main`. It neither rebuilds the package
nor republishes the GitHub release. Manual requests do not require
`MSSTORE_ENABLED`, but always require central source authorization and
release-manager publication approval.

Open the linked central Actions workflow, inspect the matching product and
source run, and review its source commit, release version, run attempt,
artifact identity, and bundle hash before approving publication. Approval of
stable promotion here does not substitute for central Store approval.

## Enable automatic requests

After the manual central path and release acceptance are verified, set the
**repository** Actions variable `MSSTORE_ENABLED` to `true`. Its retained name
now enables automatic requests, never automatic Store publishing. The main
workflow cheaply filters successful stable/correction-tag CI runs and stable
promotion runs with a current, unexpired release witness before minting the
request token. Preview-only promotion, PR, ordinary-main, failed, and
foreign-repository runs do not request publication. The central
publisher still makes the authoritative release and artifact decision.

Unset the variable or set it to `false` to pause future automatic requests.
This does not cancel an accepted central request or an active Store upload.
Native request concurrency does not replace central per-product publication
serialization or approval.

## Development flight

Companion alphas use the same central publisher, not a native Store identity.
The central publisher owns Companion Development source authorization and flight
selection; the native adapter only requests publication.
Select a published alpha's successful **Build and Test** run and request:

```powershell
gh workflow run submit-microsoft-store.yml `
  --repo openclaw/openclaw-windows-node --ref main `
  -f run_id=ALPHA_RUN_ID -f channel=development
```

Central repository variables `MSSTORE_COMPANION_DEVELOPMENT_FLIGHT_ID` and
`MSSTORE_COMPANION_DEVELOPMENT_ENABLED` own the destination and activation.
The former native `MSSTORE_DEVELOPMENT_FLIGHT_ID` is not consumed. Production
remains the default; stable releases and promotions cannot select the alpha flight.

Keep native repository `MSSTORE_DEVELOPMENT_ENABLED` and central activation off
until the configured flight, initial draft, protected approval, certification and
tester install/upgrade with retained data are qualified. Enroll tester Microsoft
accounts in the flight's known-user group. Leaving a flight does not downgrade an
installed package. The native flag enables only automatic alpha requests; central
approval and its independent activation check remain required. No settings change
or activation occurs merely by merging code.

## Verify and recover

The native workflow summary confirms only that GitHub accepted the central
request. Retain that workflow URL and the corresponding central run URL. The
central publisher owns the approval, submission receipt, exact bundle SHA-256,
Store product and submission IDs, metadata-preservation evidence, and commit
result. Partner Center's `CommitStarted` means commit accepted, not certification
or public rollout completed. Follow those states in Partner Center.

GitHub Actions status and Microsoft distribution status answer different
questions. Inspect the
[central publishing runs](https://github.com/openclaw/releases/actions/workflows/windows-store-publish.yml)
for request processing, approval, and submission evidence. Check Partner Center
for certification, publication, and rollout of the exact app or flight
submission. Do not treat a successful publishing workflow as proof that testers
or public users can install the package.

If request dispatch fails or its response is lost, inspect central Actions for
an existing request before retrying. If central source verification fails,
resolve the reported source, witness, or artifact issue rather than bypassing
it. If a bundle expired, produce and validate a new candidate through the
release process.

For Store draft or ambiguous-commit recovery, use the central publisher's
runbook and Partner Center state. Do not rerun a possibly accepted submission
or restore native Store credentials. A denied or waiting central approval is
not a failed build and must not cause the native release to be rebuilt.

## Source binding

The native release pipeline still records `store-release-source-<attempt>` only
after GitHub publication and bundle validation succeed. The central
publisher verifies that witness against the canonical source run, its current
attempt, the selected channel's published tag and commit, and the downloaded bundle hash.
Promotion keeps its product source separate from the main pipeline commit.
Releases predating the witness cannot be selected. This request adapter does
not duplicate that authorization policy or accept caller-supplied product
identities, artifact hashes, scripts, or publishing credentials.

## Future distribution-status dashboard

A read-only dashboard in GitHub Actions or `team.openclaw.ai` is a possible
follow-up, not a capability added by this documentation. It could show both
products' beta-flight and public channels with their GitHub source release,
package version, submission/flight identity, workflow and approval state,
Microsoft certification/publication state, rollout information, evidence links,
and last-checked time. Unknown or stale Microsoft state must remain distinct
from published or available.

Authoritative Microsoft status would require authenticated Partner Center
queries, such as the
[app submission status API](https://learn.microsoft.com/en-us/windows/uwp/monetize/get-status-for-an-app-submission)
and the
[flight submission status API](https://learn.microsoft.com/en-us/windows/uwp/monetize/get-status-for-a-flight-submission).
Any future collector should stay within the central publisher's approved
authentication boundary, perform read-only queries, and expose only sanitized
status data to the dashboard. It must not submit, approve, retry publication,
or expose publishing credentials merely to refresh status.
