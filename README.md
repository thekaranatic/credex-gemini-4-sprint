# CREDEX — Deterministic SME Credit Risk Engine with Gemini AI

CREDEX pairs **Gemini multimodal extraction, Google Search grounding, and function calling** with a **deterministic C# credit-risk engine** (PD, LGD, EAD, and Expected Loss). The LLM never performs credit arithmetic — it extracts schema-constrained borrower signals from PDFs, gathers sector macro headwinds, and invokes C# tools for exact portfolio math.

## Architecture

```mermaid
flowchart LR
  User["Credit Analyst (Browser)"] --> UI["Angular SPA (served by .NET)"]
  UI --> API["Credex.Api (.NET 10 on Cloud Run, min-instances=0)"]
  API --> Risk["DeterministicRiskEngine (PD / LGD / EAD / EL)"]
  API --> Gemini["GeminiRiskService (retry + 429 failover + telemetry)"]
  Risk --> DB[("PostgreSQL (Neon Free Tier)")]
  Gemini --> G1["PDF Extraction: gemini-helium -> gemini-3.5-flash-lite"]
  Gemini --> G2["Macro Brief + Search: gemini-3.5-flash-lite -> gemini-helium"]
  Gemini --> G3["Risk Copilot + Tools: gemini-4-neon -> gemini-helium"]
  API --> SM["Secret Manager (GEMINI_API_KEY, DATABASE_URL)"]
  API --> Logs["Cloud Logging (structured Gemini telemetry)"]
```

## Multi-Model Routing & Resilience

| Workload | Primary Model | Fallback Model | Key Controls |
|---|---|---|---|
| PDF Signal Extraction | `gemini-helium` | `gemini-3.5-flash-lite` | Strict `ResponseSchema`, JSON MIME, `temperature: 0.1`, `%PDF` magic-byte & 25 MB limit |
| Macro Stress Briefing | `gemini-3.5-flash-lite` | `gemini-helium` | Google Search grounding, clamped stress parameter parsing |
| Risk Copilot | `gemini-4-neon` | `gemini-helium` | Function calling to deterministic C# tools (`get_portfolio_summary`, `inspect_borrower_risk`) |

Every call runs with a linked timeout (`Gemini:TimeoutSeconds`, default `25s`), exponential backoff retry (`Gemini:MaxRetries`, default `1`), **immediate failover to the fallback model's quota bucket on `429` / `RESOURCE_EXHAUSTED`**, and structured telemetry logging (`model`, `fallbackUsed`, `attempt`, `latencyMs`, `promptTokens`, `outputTokens`, `totalTokens`).

## Local Setup

### Prerequisites
- .NET 10 SDK
- Node.js 22+
- PostgreSQL 17 (local Docker via `docker-compose.yml`, or a free-tier **Neon** database)
- Gemini API key

### Configure Secrets (never commit keys)
```bash
cd src/Credex.Api
dotnet user-secrets init
dotnet user-secrets set "Gemini:ApiKey" "<YOUR_GEMINI_API_KEY>"
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<YOUR_NEON_OR_LOCAL_POSTGRES_CONN_STRING>"
```

### Run Backend & Frontend
```bash
# Terminal 1 — API
cd src/Credex.Api
dotnet run

# Terminal 2 — Angular UI
cd src/credex-ui
npm install
npm start
```

Or run the full stack with Docker Compose:
```bash
GEMINI_API_KEY="<YOUR_GEMINI_API_KEY>" docker compose up --build
```

### Health Check
```bash
curl http://localhost:5053/health
```

## Cloud Run Deployment ($5/mo Budget)

1. Provision a free-tier **Neon** PostgreSQL database and copy its Npgsql-compatible connection string (`Host=...;Database=...;Username=...;Password=...;Ssl Mode=Require;Trust Server Certificate=true`).
2. Store credentials in Secret Manager and deploy with the idempotent script:
```bash
PROJECT_ID="<YOUR_GCP_PROJECT_ID>" \
REGION="asia-south1" \
BILLING_ACCOUNT_ID="<YOUR_BILLING_ACCOUNT_ID>" \
./infra/setup.sh
```
3. Populate secrets when prompted (or beforehand):
```bash
printf '%s' "$GEMINI_API_KEY" | gcloud secrets versions add gemini-api-key --data-file=-
printf '%s' "$NEON_CONN_STRING" | gcloud secrets versions add credex-db-url --data-file=-
```

## Evaluation Harness

Measure PDF extraction accuracy (schema validity, exact match, currency MAPE, overdue MAE, risk tier match, Expected Loss error %):

```bash
# Live run against local or deployed API
python scripts/eval_extraction.py \
  --pdfs-dir ./data \
  --ground-truth ./data/ground_truth.json \
  --api-base http://localhost:5053 \
  --out eval_report.json

# Zero-quota replay from saved JSON responses
python scripts/eval_extraction.py \
  --ground-truth ./data/ground_truth.json \
  --responses-dir ./saved_responses \
  --out eval_report.json
```

## Demo Steps
1. Open the deployed Cloud Run URL and inspect the baseline portfolio risk dashboard.
2. Upload a borrower PDF from `data/` (e.g., `high_01_precision_cam.pdf`) to extract structured signals and score PD / LGD / EAD / Expected Loss deterministically.
3. Run a **Macro Stress Brief** for an Indian SME sector (e.g., Textiles or Auto Components) with Google Search grounding and apply the suggested stress parameters.
4. Ask the **Risk Copilot** which borrowers drive stressed Expected Loss and verify the invoked C# deterministic tools.
