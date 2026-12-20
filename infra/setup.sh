#!/usr/bin/env bash
set -euo pipefail

# CREDEX idempotent GCP bootstrap & Cloud Run deploy script (budget target: <= $5/mo)
# Required env vars: none (defaults to organiser project gdp-event-mnm7qs)
# Optional env vars: PROJECT_ID, REGION (default: asia-south1), SERVICE_NAME (default: credex-app), BILLING_ACCOUNT_ID

PROJECT_ID="${PROJECT_ID:-gdp-event-mnm7qs}"
REGION="${REGION:-asia-south1}"
SERVICE_NAME="${SERVICE_NAME:-credex-app}"
REPO_NAME="${REPO_NAME:-credex}"
SA_NAME="${SA_NAME:-credex-runner}"
SA_EMAIL="${SA_NAME}@${PROJECT_ID}.iam.gserviceaccount.com"
IMAGE="${REGION}-docker.pkg.dev/${PROJECT_ID}/${REPO_NAME}/${SERVICE_NAME}:latest"

# Set active GCP project and region
gcloud config set project "${PROJECT_ID}"
gcloud config set run/region "${REGION}"

# Enable required Google Cloud APIs
gcloud services enable \
  run.googleapis.com \
  cloudbuild.googleapis.com \
  artifactregistry.googleapis.com \
  secretmanager.googleapis.com \
  logging.googleapis.com \
  billingbudgets.googleapis.com

# Create Artifact Registry repository if missing
gcloud artifacts repositories describe "${REPO_NAME}" --location="${REGION}" >/dev/null 2>&1 || \
  gcloud artifacts repositories create "${REPO_NAME}" \
    --repository-format=docker \
    --location="${REGION}" \
    --description="CREDEX container images"

# Create dedicated least-privilege runtime service account
gcloud iam service-accounts describe "${SA_EMAIL}" >/dev/null 2>&1 || \
  gcloud iam service-accounts create "${SA_NAME}" \
    --display-name="CREDEX Cloud Run Runtime"

# Ensure Secret Manager secrets exist (populate versions separately with `gcloud secrets versions add`)
for SECRET in gemini-api-key credex-db-url; do
  gcloud secrets describe "${SECRET}" >/dev/null 2>&1 || \
    gcloud secrets create "${SECRET}" --replication-policy="automatic"
  # Grant least-privilege secret access to runtime service account
  gcloud secrets add-iam-policy-binding "${SECRET}" \
    --member="serviceAccount:${SA_EMAIL}" \
    --role="roles/secretmanager.secretAccessor" \
    --quiet >/dev/null
done

# Create $5 monthly budget alert at 50%, 90%, 100% if BILLING_ACCOUNT_ID is supplied
if [[ -n "${BILLING_ACCOUNT_ID:-}" ]]; then
  gcloud billing budgets create \
    --billing-account="${BILLING_ACCOUNT_ID}" \
    --display-name="CREDEX-$5-Monthly-Cap" \
    --budget-amount=5USD \
    --threshold-rule=percent=0.5 \
    --threshold-rule=percent=0.9 \
    --threshold-rule=percent=1.0 \
    --filter-projects="projects/${PROJECT_ID}" || true
fi

# Build container image in Cloud Build and push to Artifact Registry
gcloud builds submit --tag "${IMAGE}" .

# Deploy to Cloud Run with scale-to-zero and Secret Manager bindings
gcloud run deploy "${SERVICE_NAME}" \
  --image="${IMAGE}" \
  --region="${REGION}" \
  --service-account="${SA_EMAIL}" \
  --allow-unauthenticated \
  --min-instances=0 \
  --max-instances=2 \
  --memory=512Mi \
  --cpu=1 \
  --port=8080 \
  --set-env-vars="ASPNETCORE_ENVIRONMENT=Production" \
  --set-secrets="GEMINI_API_KEY=gemini-api-key:latest,ConnectionStrings__DefaultConnection=credex-db-url:latest"

# Print deployed service URL
SERVICE_URL="$(gcloud run services describe "${SERVICE_NAME}" --region="${REGION}" --format='value(status.url)')"
echo ""
echo "Deployed CREDEX at: ${SERVICE_URL}"
echo "Verify health check: curl ${SERVICE_URL}/health"
