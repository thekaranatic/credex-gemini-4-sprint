"""
Zero-dependency evaluator for Credex PDF extraction accuracy.

Usage (live against Credex.Api — consumes Gemini quota once per PDF):
    python scripts/eval_extraction.py --pdfs-dir ./test_pdfs --ground-truth ./test_pdfs/ground_truth.json --api-base http://localhost:5053

Usage (zero-quota replay from saved /api/ingest/pdf JSON responses):
    python scripts/eval_extraction.py --ground-truth ./test_pdfs/ground_truth.json --responses-dir ./saved_responses
"""

from __future__ import annotations

import argparse
import json
import mimetypes
import sys
import urllib.error
import urllib.request
import uuid
from pathlib import Path
from typing import Any

REQUIRED_FIELDS = [
    "borrowerName",
    "sector",
    "monthlyCashInflow",
    "monthlyDebtObligation",
    "overdueReceivablesRatio",
    "drawnBalance",
    "undrawnCreditLimit",
    "collateralValue",
    "collateralType",
]

NUMERIC_FIELDS = [
    "monthlyCashInflow",
    "monthlyDebtObligation",
    "overdueReceivablesRatio",
    "drawnBalance",
    "undrawnCreditLimit",
    "collateralValue",
]

VALID_COLLATERAL_TYPES = {"Property", "Machinery", "Receivables"}


def norm_text(value: Any) -> str:
    return " ".join(str(value or "").strip().lower().split())


def clamp(val: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, val))


def score_baseline_risk(signals: dict[str, Any]) -> dict[str, Any]:
    """Mirrors DeterministicRiskEngine baseline formula for read-only comparison (does not write to DB)."""
    drawn = max(0.0, float(signals.get("drawnBalance", 0.0)))
    undrawn = max(0.0, float(signals.get("undrawnCreditLimit", 0.0)))
    collateral = max(0.0, float(signals.get("collateralValue", 0.0)))
    inflow = max(0.0, float(signals.get("monthlyCashInflow", 0.0)))
    debt = max(0.0, float(signals.get("monthlyDebtObligation", 0.0)))
    overdue = clamp(float(signals.get("overdueReceivablesRatio", 0.0)), 0.0, 1.0)
    ctype = str(signals.get("collateralType", "")).strip().lower()

    haircut_map = {
        "property": 0.20,
        "real estate": 0.20,
        "machinery": 0.45,
        "equipment": 0.45,
        "receivables": 0.50,
        "inventory": 0.50,
    }
    base_haircut = haircut_map.get(ctype, 0.35)
    ead = drawn + (0.35 * undrawn)
    recoverable = max(0.0, collateral * (1.0 - base_haircut))
    lgd = clamp(1.0 - (recoverable / ead), 0.0, 1.0) if ead > 0 else 0.50
    debt_burden = (debt / inflow) if inflow > 0 else 1.25
    pd = clamp(0.03 + (debt_burden * 0.14) + (overdue * 0.25), 0.01, 0.85)
    el = pd * lgd * ead
    tier = "High" if (pd >= 0.30 or lgd >= 0.65) else ("Moderate" if pd >= 0.15 else "Low")

    return {
        "pd": round(pd, 4),
        "lgd": round(lgd, 4),
        "ead": round(ead, 2),
        "expectedLoss": round(el, 2),
        "riskTier": tier,
    }


def upload_pdf(api_base: str, pdf_path: Path, timeout: int = 60) -> dict[str, Any]:
    boundary = f"----CredexEval{uuid.uuid4().hex}"
    content_type = mimetypes.guess_type(pdf_path.name)[0] or "application/pdf"
    file_bytes = pdf_path.read_bytes()

    body = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="file"; filename="{pdf_path.name}"\r\n'
        f"Content-Type: {content_type}\r\n\r\n"
    ).encode("utf-8") + file_bytes + f"\r\n--{boundary}--\r\n".encode("utf-8")

    url = api_base.rstrip("/") + "/api/ingest/pdf"
    req = urllib.request.Request(
        url,
        data=body,
        method="POST",
        headers={"Content-Type": f"multipart/form-data; boundary={boundary}"},
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def evaluate_entry(expected: dict[str, Any], extracted: dict[str, Any], scored_from_api: dict[str, Any] | None) -> dict[str, Any]:
    missing = [f for f in REQUIRED_FIELDS if f not in extracted or extracted[f] is None]
    valid_enum = str(extracted.get("collateralType", "")) in VALID_COLLATERAL_TYPES
    schema_valid = (len(missing) == 0) and valid_enum

    name_match = norm_text(extracted.get("borrowerName")) == norm_text(expected.get("borrowerName"))
    sector_match = norm_text(extracted.get("sector")) == norm_text(expected.get("sector"))
    collateral_match = str(extracted.get("collateralType", "")).strip() == str(expected.get("collateralType", "")).strip()

    field_errors: dict[str, dict[str, Any]] = {}
    rel_errors: list[float] = []
    for field in NUMERIC_FIELDS:
        exp_val = float(expected.get(field, 0.0))
        ext_val = float(extracted.get(field, 0.0)) if extracted.get(field) is not None else 0.0
        abs_err = abs(ext_val - exp_val)
        rel_err = (abs_err / abs(exp_val)) if exp_val != 0 else (0.0 if ext_val == 0 else None)
        if rel_err is not None and field != "overdueReceivablesRatio":
            rel_errors.append(rel_err)
        field_errors[field] = {
            "expected": exp_val,
            "extracted": ext_val,
            "absError": round(abs_err, 6),
            "relErrorPct": round(rel_err * 100.0, 2) if rel_err is not None else None,
        }

    expected_risk = score_baseline_risk(expected)
    actual_risk = scored_from_api if scored_from_api else score_baseline_risk(extracted)
    el_diff_pct = (
        abs(float(actual_risk["expectedLoss"]) - expected_risk["expectedLoss"]) / expected_risk["expectedLoss"] * 100.0
        if expected_risk["expectedLoss"] > 0
        else 0.0
    )

    return {
        "schemaValid": schema_valid,
        "missingFields": missing,
        "validCollateralEnum": valid_enum,
        "exactMatch": {
            "borrowerName": name_match,
            "sector": sector_match,
            "collateralType": collateral_match,
        },
        "numericErrors": field_errors,
        "avgCurrencyMapePct": round(sum(rel_errors) / len(rel_errors) * 100.0, 2) if rel_errors else 0.0,
        "overdueAbsError": field_errors["overdueReceivablesRatio"]["absError"],
        "riskImpact": {
            "expectedTier": expected_risk["riskTier"],
            "actualTier": actual_risk.get("riskTier"),
            "tierMatch": expected_risk["riskTier"] == actual_risk.get("riskTier"),
            "expectedEl": expected_risk["expectedLoss"],
            "actualEl": float(actual_risk.get("expectedLoss", 0.0)),
            "elErrorPct": round(el_diff_pct, 2),
        },
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Evaluate Credex PDF extraction against ground_truth.json")
    parser.add_argument("--ground-truth", required=True, type=Path, help="Path to ground_truth.json")
    parser.add_argument("--pdfs-dir", type=Path, help="Folder containing PDFs to upload to /api/ingest/pdf")
    parser.add_argument("--responses-dir", type=Path, help="Folder containing saved JSON responses (zero-quota mode)")
    parser.add_argument("--api-base", default="http://localhost:5053", help="Base URL for Credex.Api")
    parser.add_argument("--out", default="eval_report.json", type=Path, help="Output JSON report path")
    args = parser.parse_args()

    if not args.pdfs_dir and not args.responses_dir:
        parser.error("Provide either --pdfs-dir (live API) or --responses-dir (replay JSON).")

    entries = json.loads(args.ground_truth.read_text(encoding="utf-8"))
    if not isinstance(entries, list):
        print("Error: ground_truth.json must be a JSON array.", file=sys.stderr)
        return 1

    results: list[dict[str, Any]] = []
    for item in entries:
        fname = item["file"]
        expected = item["expected"]
        tier = item.get("tier", "unknown")

        try:
            if args.responses_dir:
                resp_path = args.responses_dir / f"{Path(fname).stem}.json"
                payload = json.loads(resp_path.read_text(encoding="utf-8"))
            else:
                pdf_path = args.pdfs_dir / fname
                payload = upload_pdf(args.api_base, pdf_path)

            extracted = payload.get("signals", payload)
            scored_api = payload.get("scored")
            metrics = evaluate_entry(expected, extracted, scored_api)
            results.append({"file": fname, "tier": tier, "status": "ok", **metrics})
            print(
                f"[OK] {fname:32s} | schema={metrics['schemaValid']} "
                f"| MAPE={metrics['avgCurrencyMapePct']:6.2f}% "
                f"| overdueErr={metrics['overdueAbsError']:.4f} "
                f"| tier={metrics['riskImpact']['actualTier']} (exp {metrics['riskImpact']['expectedTier']})"
            )
        except (urllib.error.URLError, FileNotFoundError, KeyError, json.JSONDecodeError) as exc:
            results.append({"file": fname, "tier": tier, "status": "error", "error": str(exc)})
            print(f"[ERR] {fname:32s} | {exc}")

    ok_rows = [r for r in results if r["status"] == "ok"]
    summary = {
        "total": len(results),
        "succeeded": len(ok_rows),
        "schemaValidityRatePct": round(sum(1 for r in ok_rows if r["schemaValid"]) / len(ok_rows) * 100.0, 2) if ok_rows else 0.0,
        "collateralTypeExactMatchPct": round(sum(1 for r in ok_rows if r["exactMatch"]["collateralType"]) / len(ok_rows) * 100.0, 2) if ok_rows else 0.0,
        "borrowerNameExactMatchPct": round(sum(1 for r in ok_rows if r["exactMatch"]["borrowerName"]) / len(ok_rows) * 100.0, 2) if ok_rows else 0.0,
        "sectorExactMatchPct": round(sum(1 for r in ok_rows if r["exactMatch"]["sector"]) / len(ok_rows) * 100.0, 2) if ok_rows else 0.0,
        "meanCurrencyMapePct": round(sum(r["avgCurrencyMapePct"] for r in ok_rows) / len(ok_rows), 2) if ok_rows else 0.0,
        "meanOverdueAbsError": round(sum(r["overdueAbsError"] for r in ok_rows) / len(ok_rows), 4) if ok_rows else 0.0,
        "riskTierMatchPct": round(sum(1 for r in ok_rows if r["riskImpact"]["tierMatch"]) / len(ok_rows) * 100.0, 2) if ok_rows else 0.0,
        "meanElErrorPct": round(sum(r["riskImpact"]["elErrorPct"] for r in ok_rows) / len(ok_rows), 2) if ok_rows else 0.0,
    }

    report = {"summary": summary, "results": results}
    args.out.write_text(json.dumps(report, indent=2), encoding="utf-8")

    print("\n=== SUMMARY ===")
    for k, v in summary.items():
        print(f"  {k}: {v}")
    print(f"\nReport written to: {args.out.resolve()}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
