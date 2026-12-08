# Jamuna Bank Loan Credit Score Engine

The eligibility endpoint calculates a maximum BDT offer using the organization's published scorecard. Each decision records the configuration version, hash, timestamp, input facts and explanation for replay.

## Quick start

The API loads `CreditScore.Api/appsettings.json` automatically. It contains safe defaults and leaves environment-specific values unset. For the local demo, use the environment variables in the quick-start command below. For SQL Server and bank deployment, supply the connection string, OIDC settings, encryption key and source settings through the environment or your secret store as described in the relevant sections.


Prerequisites are .NET SDK 8, Node.js 20+ and npm. For smoke tests, also install Python 3. SQL Server 2019 or later is required for persistent storage.

From the project root, run the API:

```bash
dotnet build CreditScore.sln
ASPNETCORE_ENVIRONMENT=Development DevelopmentFixtures__Enabled=true \
  ASPNETCORE_URLS=http://127.0.0.1:5180 dotnet run --project CreditScore.Api --no-launch-profile
```

Run the portal in a separate terminal and open http://localhost:3000.

```bash
cd portal
npm ci
VITE_DEMO=true npm run dev
```

In Evaluate, choose **Use sample**, then **Run eligibility check**. The synthetic Jamuna account yields a score of 72, grade B and a Tk. 20,000 offer. Its grade limit is Tk. 40,000, repayment-capacity cap is Tk. 30,000, and repayment-history cap is Tk. 20,000. The corrected descending search finds the offer on the seventh trial. Use a fresh store for this result after experimenting with approvals.

The development role selector offers Jamuna Operator, Designer, Approver and Auditor, plus a separate Padma Operator. Use Designer to create, edit, validate, simulate and submit a draft. Switch to Approver to review and publish or reject it. Auditor can access History, replay and the audit trail. In-memory development data resets when the API restarts.

## SQL Server development setup

Create an empty database, then apply scripts in order. Pass the password via `SQLCMDPASSWORD` and use a TLS option appropriate for your server.

```bash
sqlcmd -S localhost -U sa -d CreditScoreDev -b -f 65001 -i sql/01-schema.sql
sqlcmd -S localhost -U sa -d CreditScoreDev -b -f 65001 -i sql/02-development-seed.sql
```

Set `ConnectionStrings__CreditScore` to your SQL connection string and `Security__MasterKey` to a stable 32-byte base64 secret. Use the same secret on every API instance sharing the database. The `cs_app` role grants the SQL app principal read/insert access and narrowly scoped configuration updates. Run migration scripts as a separate principal. Keep the fixture flag enabled to use the development identity and source stubs against a local database.

### Connect to an existing database

Set `ConnectionStrings__CreditScore` in the API process environment. For a developer workstation, the API also loads the Git-ignored `CreditScore.Api/appsettings.Development.json` when `ASPNETCORE_ENVIRONMENT=Development`. Its connection string belongs at `ConnectionStrings:CreditScore`. Prefer a restricted SQL principal instead of `sa`. Supply a stable `Security__MasterKey` for the SQL-backed API and configure OIDC unless you are running the development fixtures.

Use the read-only query below from a machine that can reach SQL Server to retrieve the published scorecards. Supply authentication through your SQL client or `SQLCMDPASSWORD`. The query reads the live version for each organization. Keep its output within the environment where the scorecards are authorized for use.

```bash
sqlcmd -S '<sql-server>,1433' -d JamunaCreditScore -U '<sql-user>' -b -i sql/read-live-scorecards.sql
```

The schema uses the design's 22 names in `cs`. It uses tenant-code composite keys and versioned JSON projections for scorecard rows in place of the workbook's illustrative per-table columns and integer configuration IDs. Dapper reads the live snapshot and history. EF Core performs maker-checker writes and publishes the snapshot, projections, change state and audit entry in one transaction. Evaluation writes use a separate transaction and a unique tenant/request key. A duplicate transaction returns the committed result after checking the request fingerprint. Sensitive input facts are encrypted with AES-GCM and bound to the tenant, request and snapshot. Account lookups use a tenant-scoped HMAC. The master key also protects request fingerprints. Replay covers configuration changes within the current engine semantics. Preserve the engine build as part of operational retention if semantics change.

## API examples

```bash
curl -fsS http://127.0.0.1:5180/api/v1/scoring/evaluate \
  -H 'Authorization: Bearer dev-operator' \
  -H 'Content-Type: application/json' \
  --data-binary @examples/evaluate-request.json
```

See [request](examples/evaluate-request.json) and [response](examples/evaluate-response.json). A UUID identifies the request within an organization. Repeating the request returns the stored decision. Reusing the UUID with a different payload returns 409. Set a new UUID for another evaluation of the same account. The endpoint rejects `requestedAmount` even with a JSON null. Organization-defined fields are configured as facts with no source or expression. Presence of either other-bank aggregate at the top level or in `fields` is supported. Sending the same aggregate in both places returns 400.

`GET /api/v1/scoring/evaluations?org=JBPLC&account=0345512008` lists up to 100 decisions. `GET /api/v1/scoring/evaluations/{id}?org=JBPLC` retrieves a decision by its tenant-scoped request UUID. An Auditor can use `POST /api/v1/scoring/evaluations/{id}/replay?org=JBPLC` to compare a recalculation with the stored decision. Admin endpoints for live configuration, snapshots, change requests, validation, simulation and audit are documented in OpenAPI.

The API serves the contract at `/swagger/v1/swagger.json`. Regenerate the checked-in portal contract with the API running:

```bash
curl -fsS http://127.0.0.1:5180/swagger/v1/swagger.json -o portal/openapi.json
cd portal
npm run generate
npm run build
```

## Tests

```bash
dotnet build CreditScore.sln
dotnet run --project CreditScore.Tests --no-build
python scripts/test-api.py
(cd portal && npm ci && npm run build)
```

Run the HTTP suite once against a fresh memory API and once against a fresh seeded SQL API. It publishes a new version during the test. Override its base URL with `CREDIT_SCORE_API`. The suite covers concurrent duplicates, conflicting retries, tenant isolation, strict request validation, maker-checker separation, approval and rejection, audit and historical replay. The engine suite covers the cap example, a nonmonotonic cap, exact band boundaries, missing facts, independent and dependent source ordering, configured retries and referral.

## Fixture scope

No pre-existing checkout or companion SQL scripts were available. The PDF and workbook supplied the trial grid, grade bands and limits, category weights and example caps. The fixtures use synthetic salaries, histories, dates, account metrics, parameter bands and a reduced set of gates and parameters to reproduce the illustrated scenario. The Padma configuration is a synthetic tenant-isolation fixture. Any account accepted by the development adapter gets synthetic data. Accounts `0000000001` through `0000000004` exercise missing HRIS data, HRIS timeout, KYC decline and adverse-liability referral, respectively.

Numeric bands are lower-inclusive and upper-exclusive, and grade bounds are inclusive integers. Durations use calendar months or years as of the recorded UTC decision date. Expressions are stored as JSON trees with a bounded operation whitelist. Optional inputs may define a default. Optional facts used by a rule still need a usable value or an applicability condition that excludes the rule. The engine searches the full descending grid and reevaluates all derived facts for each trial. It can use only fetched or supplied base facts and the trial amount. The example's EMI uses a synthetic 12-period term and 1% period rate.

## Bank deployment checks

Configure `Oidc__Authority` and `Oidc__Audience` for the API. Tokens carry a stable `sub`, one or more `role` claims and one or more `organization` claims. Build the portal with `VITE_OIDC_AUTHORITY`, `VITE_OIDC_CLIENT_ID` and the approved `VITE_OIDC_SCOPE`; serve it with a same-origin reverse proxy to the API. Register its origin as an OIDC redirect URI for Authorization Code with PKCE. Leave the demo flags disabled.

Production sources use externally configured HTTPS endpoints under `SourceEndpoints__<ORG>__<SOURCE>`. Map a published `vault://` reference to a read-only mounted bearer credential using `Vault__Mounts__0__Organization`, `Vault__Mounts__0__Source`, `Vault__Mounts__0__Reference` and `Vault__Mounts__0__Path`. The bank vault sidecar or integration gateway must handle credential rotation and any OAuth client exchange or API-key translation required by the real CBS, HRIS and statement systems. The engine has no Redis cache. It reuses fetched facts within each evaluation.

Bank integration still needs the approved production scorecard and fixtures, real endpoint contracts and credentials, a production OIDC tenant and claim mapping, vault/key lifecycle verification, and checks against the bank-managed SQL Server under the deployed principal. Local tests use synthetic inputs and are suitable for development.
