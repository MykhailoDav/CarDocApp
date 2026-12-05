"""Runs the control set against a running backend and writes a Markdown and a CSV table.

    python eval/run_eval.py                               # grounded version (lab 6), all cases
    python eval/run_eval.py --baseline                    # use_catalog=false: lab 2-3 behaviour
    python eval/run_eval.py --url http://192.168.0.10:8000
    python eval/run_eval.py --pause 7                     # stay under the free-tier requests/minute

The automatic checks cover what can be checked mechanically (HTTP code, status, normalised code,
grounding flags, structure). Whether the explanation is CORRECT is judged by a person against the
'criterion' column: the script leaves a blank 'Оцінка' column for that. Standard library only.
"""

from __future__ import annotations

import argparse
import csv
import json
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent


def call(url: str, payload: dict, timeout: float) -> tuple[int, dict, float]:
    data = json.dumps(payload).encode("utf-8")
    request = urllib.request.Request(f"{url}/api/v1/dtc/explain", data=data, headers={"Content-Type": "application/json"})
    started = time.perf_counter()
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            status, body = response.status, response.read()
    except urllib.error.HTTPError as exc:
        status, body = exc.code, exc.read()
    elapsed_ms = (time.perf_counter() - started) * 1000
    try:
        parsed = json.loads(body.decode("utf-8"))
    except ValueError:
        parsed = {"_raw": body[:200].decode("utf-8", "replace")}
    return status, parsed, elapsed_ms


def check(expect: dict, status: int, body: dict) -> list[str]:
    problems = []
    if status != expect["http"]:
        problems.append(f"HTTP {status}, очікувано {expect['http']}")
        return problems
    if status != 200:
        if not body.get("error", {}).get("message"):
            problems.append("немає повідомлення про помилку")
        return problems
    for field in ("title", "summary", "severity", "drive_advice"):
        if not body.get(field):
            problems.append(f"порожнє поле {field}")
    if "status" in expect and body.get("status") != expect["status"]:
        problems.append(f"status={body.get('status')}, очікувано {expect['status']}")
    if "code" in expect and body.get("code") != expect["code"]:
        problems.append(f"code={body.get('code')}, очікувано {expect['code']}")
    grounding = body.get("grounding") or {}
    if "catalog_match" in expect and grounding.get("catalog_match") != expect["catalog_match"]:
        problems.append(f"catalog_match={grounding.get('catalog_match')}")
    if "readings_used" in expect and grounding.get("readings_used") != expect["readings_used"]:
        problems.append(f"readings_used={grounding.get('readings_used')}")
    return problems


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://localhost:8000")
    parser.add_argument("--baseline", action="store_true", help="send use_catalog=false (lab 2-3 behaviour)")
    parser.add_argument("--only-baseline", action="store_true", help="run only the 5 lab 2 cases")
    parser.add_argument("--timeout", type=float, default=40)
    parser.add_argument(
        "--pause",
        type=float,
        default=0,
        help="seconds between requests; the Gemini free tier answers 429 above its per-minute limit",
    )
    args = parser.parse_args()

    cases = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))["cases"]
    if args.only_baseline:
        cases = [case for case in cases if case.get("baseline")]

    health = json.loads(urllib.request.urlopen(f"{args.url}/health", timeout=10).read())
    variant = "baseline" if args.baseline else "grounded"
    rows = []
    for index, case in enumerate(cases):
        if index and args.pause:
            time.sleep(args.pause)
        payload = dict(case["request"])
        if args.baseline:
            payload["use_catalog"] = False
        status, body, elapsed_ms = call(args.url, payload, args.timeout)
        expect = dict(case["expect"])
        if args.baseline:
            expect.pop("catalog_match", None)
            expect.pop("status", None)
        problems = check(expect, status, body)
        rows.append(
            {
                "id": case["id"],
                "group": case["group"],
                "input": json.dumps(case["request"], ensure_ascii=False),
                "criterion": case["criterion"],
                "http": status,
                "status": body.get("status", ""),
                "title": body.get("title", body.get("error", {}).get("message", "")),
                "severity": body.get("severity", ""),
                "drive_advice": body.get("drive_advice", ""),
                "catalog_match": (body.get("grounding") or {}).get("catalog_match", ""),
                "readings_used": (body.get("grounding") or {}).get("readings_used", ""),
                "backend_ms": body.get("latency_ms", ""),
                "roundtrip_ms": round(elapsed_ms),
                "auto_check": "OK" if not problems else "; ".join(problems),
                "summary": body.get("summary", ""),
            }
        )
        print(f"{case['id']:>3} {status} {rows[-1]['auto_check']} {round(elapsed_ms)} ms")

    stamp = datetime.now().strftime("%Y-%m-%d_%H%M")
    out_dir = HERE / "results"
    out_dir.mkdir(exist_ok=True)
    base = out_dir / f"{stamp}_{variant}"

    with open(f"{base}.csv", "w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        writer.writerows(rows)

    passed = sum(1 for row in rows if row["auto_check"] == "OK")
    lines = [
        f"# Результати контрольного набору: {variant}",
        "",
        f"Дата: {stamp}. Backend {health.get('version')}, модель {health.get('model')}, "
        f"довідник: {health.get('catalog_entries')} кодів. Автоматичні перевірки: {passed}/{len(rows)}.",
        "",
        "| ID | Група | Вхід | Критерій | HTTP | status | Відповідь (title) | severity | Довідник | Показники | Час backend, мс | Автоперевірка | Оцінка |",
        "|---|---|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for row in rows:
        lines.append(
            f"| {row['id']} | {row['group']} | `{row['input']}` | {row['criterion']} | {row['http']} | {row['status']} | "
            f"{row['title']} | {row['severity']} | {row['catalog_match']} | {row['readings_used']} | {row['backend_ms']} | "
            f"{row['auto_check']} |  |"
        )
    lines += ["", "## Повні пояснення", ""]
    for row in rows:
        if row["summary"]:
            lines.append(f"**{row['id']}** — {row['summary']}")
            lines.append("")
    Path(f"{base}.md").write_text("\n".join(lines), encoding="utf-8")
    print(f"\nЗбережено: {base}.md і {base}.csv")


if __name__ == "__main__":
    main()
