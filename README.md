<p align="center">
  <img src=".github/banner.png" alt="واجهة بلسم البرمجية · Balsm API" width="880">
</p>

# Balsm API

.NET 10 modular monolith backing the Balsm healthcare platform. Serves the patient
app (`balsm_app`), the admin panel, and public endpoints (emergency QR resolve, care
directory). The patient app keeps PHI on-device — this API stores only encrypted or
non-PHI data.

SDK pinned in `global.json` (10.0.x, `latestFeature` roll-forward).
`TreatWarningsAsErrors=true`; package versions centralized in `Directory.Packages.props`.

## Layout

| Path | Role |
|---|---|
| `src/Balsm.API/` | Host: DI, pipeline, OutputCache, rate limiting, admin SPA hosting. Binds `http://0.0.0.0:5050` in Cloud mode, `:5060` in Standalone (plus admin HTTPS `:5061`). |
| `src/Balsm.SharedKernel/` | Domain base types, MediatR plumbing, shared abstractions. |
| `src/Balsm.Infrastructure/` | Cross-module infrastructure (DB provider wiring, storage). |
| `src/Balsm.Supervisor/` | Process supervisor for standalone deployments. |
| `src/Modules/<Name>/` | Bounded contexts (14): Account, Auth, CareDirectory, Customer, Deletion, Disclosure, EmergencyQr, Entity, Geofence, Identity, Inventory, POS, Prescription, Sessions. Each splits `Domain / Application / Infrastructure / Api`. |
| `admin-ui/` | Admin panel (Vite + React 19 + TS), served by the API at `/admin` in Standalone mode. |
| `tunnel-registry/` | Cloudflare Worker (wrangler). |
| `tests/` | `Balsm.API.Tests` (unit), `Balsm.API.IntegrationTests`, `Balsm.Supervisor.Tests`, per-module tests under `tests/Modules/`. |

## Setup & run

```bash
dotnet restore Balsm.API.slnx
dotnet build   Balsm.API.slnx -c Release
dotnet run --project src/Balsm.API --launch-profile cloud        # http://localhost:5050
dotnet run --project src/Balsm.API --launch-profile standalone   # http://localhost:5060 + admin https://localhost:5061
```

Database: SQLite by default (`Database:Provider=Sqlite`) — zero setup. Postgres is
wired; switch with `Database:Provider` + `Database:ConnectionString`. Migrations live
per module; always pass both projects:

```bash
dotnet ef migrations add <Name> \
  --project src/Modules/<M>/Balsm.<M>.Infrastructure \
  --startup-project src/Balsm.API --context <M>DbContext
```

Every migration implements both `Up()` and `Down()`.

## Tests

```bash
dotnet test Balsm.API.slnx
dotnet test tests/Balsm.API.Tests --filter "FullyQualifiedName~Foo"
```

## API reference

- OpenAPI specs: `docs/api/openapi/`
- **Insomnia collections** — one per module in `docs/api/insomnia/{module}.yaml`.
  Binding rule: every endpoint/DTO/route/auth change updates the owning module's
  collection in the same commit. Out-of-sync collections fail review.
- Every module exposes `GET /{slug}/health`; a module without a passing health
  endpoint is incomplete.

## Architecture docs

- C4 diagrams: `docs/architecture/c4/` (per-context: care-directory, caching-rate-limit, …)
- Feature specs & plans: `docs/superpowers/specs/`, `docs/superpowers/plans/`
- Ops: `docs/ops/` (hosting), `docs/backup-and-restore.md`
- Repo-specific agent guidance: [CLAUDE.md](CLAUDE.md); org-wide rules in
  `../Balsm-Core/agents/rules/`

## Deployment

Self-contained bundles: `./scripts/publish-standalone.sh [rid]` (version from
`Directory.Build.props`). `DeploymentMode=Standalone` serves the admin SPA and
starts the self-signed HTTPS admin listener.

### Deploys

One branch per environment, deployed on push (`.github/workflows/`):

| Branch | Deploys | Workflow |
|---|---|---|
| `staging` | `api-stg.balsm.health` | `deploy-staging.yml` |
| `main` | `api.balsm.health` | `deploy-production.yml` |

Work branches deploy nothing; merge them into `staging` to try them, then into
`main` to release. A manual run of either workflow deploys that workflow's
branch, whichever ref it is started from.

### Environment hosts

One setting names an environment's hosts: `HOST_SUFFIX` (`stg` in
`.github/workflows/deploy-staging.yml`). Every host is the production name
with `-<suffix>` appended to its first label — `api-stg.balsm.health`, and
`app-stg.balsm.health` as the one web origin allowed to call it. No suffix
means production: `api.balsm.health`, `app.balsm.health`.
`scripts/bootstrap-staging-env.sh` derives `APP_DOMAIN`, `OTP_LINK_BASE_URL`
and `CORS_ALLOWED_ORIGINS` from it and writes them into the server's env file
on each deploy. `APP_DOMAIN_LEGACY` keeps one earlier host routed.

## Security conventions

- Never hardcode secrets or connection strings — environment variables only.
- Soft-delete for clinical/patient records — never hard-delete.
- No PHI in logs, commits, fixtures, or docs; synthetic data only.
- Browsers may call the API cross-origin only from the local admin panel
  (`localhost`, `*.local`) and from the origins in `Cors:AllowedOrigins`
  (`CORS_ALLOWED_ORIGINS` in `docker-compose.yml`): comma-separated, matched
  exactly, no wildcards. The deploy sets it to the environment's patient web
  app: `https://app.balsm.health`, or `https://app-stg.balsm.health` on staging. Add an origin there before serving a web client
  from a new host.
