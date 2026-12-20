"""
Automated Playwright demo recorder for CREDEX.
Records a smooth 1440x900 .webm walkthrough of the running app at http://localhost:4200/.

Usage:
    python scripts/record_demo.py
    python scripts/record_demo.py --pdf E:\\CREDEX\\data\\high_04_food_two_loans.pdf --sector "Food Processing"
    python scripts/record_demo.py --skip-ingest --skip-macro --skip-copilot   # zero Gemini quota run
"""

from __future__ import annotations

import argparse
import shutil
import time
from pathlib import Path

from playwright.sync_api import Page, TimeoutError as PlaywrightTimeout, sync_playwright


def pause(seconds: float) -> None:
    time.sleep(seconds)


def wait_for_text_gone(page: Page, selector: str, timeout_ms: int = 45000) -> None:
    try:
        page.wait_for_selector(selector, state="detached", timeout=timeout_ms)
    except PlaywrightTimeout:
        pass


def record_walkthrough(
    url: str,
    pdf_path: Path,
    sector: str,
    out_path: Path,
    skip_ingest: bool,
    skip_macro: bool,
    skip_copilot: bool,
) -> None:
    temp_video_dir = out_path.parent / ".playwright_videos"
    temp_video_dir.mkdir(parents=True, exist_ok=True)

    with sync_playwright() as p:
        browser = p.chromium.launch(headless=True)
        context = browser.new_context(
            viewport={"width": 1440, "height": 900},
            record_video_dir=str(temp_video_dir),
            record_video_size={"width": 1440, "height": 900},
        )
        page = context.new_page()

        print(f"[1/6] Opening {url} ...")
        page.goto(url, wait_until="networkidle", timeout=30000)
        pause(2.5)

        # 2. PDF Ingestion
        if not skip_ingest and pdf_path.exists():
            print(f"[2/6] Uploading PDF: {pdf_path.name} ...")
            page.get_by_role("button", name="Ingest Borrower PDF").click()
            pause(1.2)

            file_input = page.locator("input[type='file']")
            file_input.set_input_files(str(pdf_path))
            pause(0.8)

            # Wait for extraction loader to finish (up to 45s)
            wait_for_text_gone(page, "aside[aria-label='PDF Ingestion Drawer'] .chat-loading", timeout_ms=45000)
            pause(2.2)

            # Briefly showcase JSON view, then back to form
            json_btn = page.get_by_role("button", name="{ } JSON")
            if json_btn.is_visible():
                json_btn.click()
                pause(1.8)
                edit_btn = page.get_by_role("button", name="Edit Fields")
                if edit_btn.is_visible():
                    edit_btn.click()
                    pause(1.2)

            done_btn = page.get_by_role("button", name="Done (Saved to Portfolio)")
            if done_btn.is_visible():
                done_btn.click()
            else:
                page.get_by_role("button", name="Close").first.click()
            pause(1.8)
        else:
            print("[2/6] Skipping PDF upload.")

        # 3. Stress presets
        print("[3/6] Stepping through macro stress presets ...")
        for preset in ["+200 bps Hike", "Delay +20%", "Severe Shock"]:
            btn = page.get_by_role("button", name=preset)
            if btn.is_visible():
                btn.click()
                pause(1.8)

        page.get_by_role("button", name="Reset stress parameters").click()
        pause(1.4)

        # 4. Macro Search Grounding
        if not skip_macro:
            print(f"[4/6] Running Search Grounding for '{sector}' ...")
            sector_input = page.get_by_label("Sector for macro grounding")
            sector_input.fill(sector)
            pause(0.6)
            fetch_btn = page.get_by_role("button", name="Fetch Live Sector Headwinds")
            if fetch_btn.is_enabled():
                fetch_btn.click()
                try:
                    page.wait_for_selector(".macro-box", timeout=35000)
                    pause(2.4)
                    apply_btn = page.get_by_role("button", name="Apply Suggested Stress")
                    if apply_btn.is_visible():
                        apply_btn.click()
                        pause(2.2)
                except PlaywrightTimeout:
                    print("      Macro grounding timed out or unavailable; continuing.")
        else:
            print("[4/6] Skipping macro search grounding.")

        # 5. Exposure Ledger tab
        print("[5/6] Switching to EXPOSURE LEDGER ...")
        page.get_by_role("button", name="EXPOSURE LEDGER").click()
        pause(2.2)

        # Open top borrower row in Copilot drawer
        first_row_btn = page.locator("table.ledger tbody tr button").first
        if first_row_btn.is_visible():
            print("[6/6] Opening Borrower Drilldown & Copilot ...")
            first_row_btn.click()
            pause(2.0)

            if not skip_copilot:
                first_chip = page.locator(".chat-chips .chip-btn").first
                if first_chip.is_visible():
                    first_chip.click()
                    pause(0.8)
                    wait_for_text_gone(page, ".chat-col .chat-loading", timeout_ms=45000)
                    pause(3.5)

            page.get_by_role("button", name="Close drilldown drawer").click()
            pause(1.0)

        # Finish back on Overview & Stress
        page.get_by_role("button", name="OVERVIEW & STRESS").click()
        pause(2.2)

        video_path = Path(page.video.path()) if page.video else None
        context.close()
        browser.close()

    if video_path and video_path.exists():
        shutil.move(str(video_path), str(out_path))
        shutil.rmtree(temp_video_dir, ignore_errors=True)
        print(f"\nDemo video saved to: {out_path.resolve()} ({out_path.stat().st_size / 1024:.0f} KB)")
    else:
        print("\nWarning: Playwright did not produce a video file.")


def main() -> int:
    parser = argparse.ArgumentParser(description="Record automated CREDEX demo video (.webm)")
    parser.add_argument("--url", default="http://localhost:4200/", help="Running UI URL")
    parser.add_argument("--pdf", default=r"E:\CREDEX\data\small_03_high_risk.pdf", type=Path, help="PDF file to upload")
    parser.add_argument("--sector", default="Textiles", help="Sector for live search grounding")
    parser.add_argument("--out", default=r"E:\CREDEX\credex_demo.webm", type=Path, help="Output video path")
    parser.add_argument("--skip-ingest", action="store_true", help="Skip PDF upload (saves Gemini quota)")
    parser.add_argument("--skip-macro", action="store_true", help="Skip Search Grounding (saves Gemini quota)")
    parser.add_argument("--skip-copilot", action="store_true", help="Skip Copilot question (saves Gemini quota)")
    args = parser.parse_args()

    record_walkthrough(
        url=args.url,
        pdf_path=args.pdf,
        sector=args.sector,
        out_path=args.out,
        skip_ingest=args.skip_ingest,
        skip_macro=args.skip_macro,
        skip_copilot=args.skip_copilot,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
