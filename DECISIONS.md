# Architecture & Design Decisions

## 1. Deterministic Risk Boundary (LLM Never Does Math)
- **Decision**: Gemini extracts structured signals (`ResponseSchema`) and orchestrates analysis via function calling, while all PD, LGD, EAD, and Expected Loss calculations execute deterministically in `DeterministicRiskEngine.cs`.
- **Why**: Credit underwriting requires auditability, reproducibility, and zero hallucinated arithmetic. All extracted fields and stress overrides are clamped/sanitized before scoring or persistence.

## 2. Multi-Model Routing with Immediate 429 Failover
- **Decision**: Route each workload to the right cost/intelligence tier:
  - PDF Extraction: `gemini-helium` → `gemini-3.5-flash-lite`
  - Macro Brief (Search grounding): `gemini-3.5-flash-lite` → `gemini-helium`
  - Risk Copilot (Tool calling): `gemini-4-neon` → `gemini-helium`
- **Why**: Balances cost, latency, and reasoning quality while protecting demos and production traffic against per-model quota limits (`429` / `RESOURCE_EXHAUSTED`).

## 3. Free-Tier Neon PostgreSQL Instead of Cloud SQL
- **Decision**: Keep EF Core + Npgsql PostgreSQL (`ConnectionStrings:DefaultConnection` injected from Secret Manager) and host the database on **Neon Free Tier** instead of Cloud SQL.
- **Why**: Keeps the Google Cloud monthly budget strictly under **$5/month** (Cloud SQL runs 24/7 and exceeds the cap), while preserving relational semantics and avoiding a risky rewrite to Firestore.

## 4. Cloud Run Scale-to-Zero Single Container
- **Decision**: Multi-stage `Dockerfile` builds the Angular SPA and serves it as static files directly from the .NET 10 ASP.NET Core host on port `8080`, deployed to Cloud Run with `--min-instances=0`.
- **Why**: Zero idle hosting cost, single origin (no CORS complexity), one deployable artifact, and built-in `/health` readiness check.

## 5. Secrets & Observability
- **Decision**: Remove all hardcoded API keys from `appsettings.Development.json`, ignore dev config in `.gitignore`, use `dotnet user-secrets` locally and Secret Manager in Cloud Run, and emit structured Gemini telemetry logs (`model`, `fallbackUsed`, `attempt`, `latencyMs`, `promptTokens`, `outputTokens`, `totalTokens`).
- **Why**: Prevents credential leaks in public GitHub repos and provides concrete latency/token/failover metrics for Cloud Logging and evaluation decks.
