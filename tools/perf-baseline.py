"""Measure read-only HTTP endpoints without touching the SQLite file."""
import argparse
import datetime as dt
import json
import math
import statistics
import time
import urllib.parse
import urllib.request
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("--base", default="http://127.0.0.1:17890")
parser.add_argument("--samples", type=int, default=20)
parser.add_argument("--only", default="", help="Comma-separated case names")
parser.add_argument("--rust", action="store_true", help="Measure Rust /api/stats routes")
parser.add_argument("--output", required=True)
args = parser.parse_args()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

def request(path, body=None):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(args.base + path, data=data,
                                 headers={"Content-Type": "application/json"} if data else {})
    started = time.perf_counter()
    with opener.open(req, timeout=120) as response:
        payload = response.read()
        elapsed = (time.perf_counter() - started) * 1000
        return elapsed, len(payload), json.loads(payload)

meta = request("/api/meta")[2]
settings = request("/api/settings")[2]
subject = next((s["name"] for s in settings.get("subjectDefinitions", [])), "")
today = (dt.datetime.now() - dt.timedelta(hours=4)).date()
previous = today - dt.timedelta(days=1)
start = today - dt.timedelta(days=29)

def url(path, **query):
    return path + "?" + urllib.parse.urlencode(query)

cases = [
    ("overview", url("/api/overview", date=str(previous)), None),
    ("overview_subject", url("/api/overview", date=str(previous), subject=subject), None),
    ("daily_30", "/api/daily?days=30", None),
    ("ranking_process", url("/api/ranking", date=str(previous), type="process", top=100), None),
    ("range_30", url("/api/range-summary", **{"from": str(start), "to": str(today)}), None),
    ("subject_tree", url("/api/subject-tree", date=str(previous)), None),
    ("search_day", url("/api/search", q="", skip=0, take=200, date=str(previous)), None),
    ("search_all", url("/api/search", q="", skip=0, take=50, date=str(previous), allHistory="true"), None),
    ("search_title", url("/api/search", q="WorkBuddy", skip=0, take=50, date=str(previous), allHistory="true"), None),
    ("delete_preview", "/api/subject-management/command", {"command": "subject-delete-preview", "args": {"names": [subject]}}),
]
report = {"time": dt.datetime.now().astimezone().isoformat(), "base": args.base,
          "session_count": meta.get("sessionCount"), "database_mb": meta.get("databaseSizeMb"),
          "note": "First request may hit a pre-existing server cache; repeated requests measure warm API latency, not cold SQL.",
          "cases": []}
for name, path, body in cases:
    if args.only and name not in args.only.split(","):
        continue
    if args.rust and body is None:
        path = path.replace("/api/", "/api/stats/", 1)
    samples = []
    result = {"name": name}
    n = min(args.samples, 3) if name == "delete_preview" else args.samples
    try:
        for _ in range(n):
            elapsed, size, payload = request(path, body)
            samples.append(round(elapsed, 3))
        ordered = sorted(samples)
        result.update(n=n, first_ms=samples[0], median_ms=round(statistics.median(samples), 3),
                      p95_ms=ordered[math.ceil(len(ordered) * 0.95) - 1], bytes=size, samples_ms=samples)
        if n > 1:
            warm = sorted(samples[1:])
            result.update(repeat_median_ms=round(statistics.median(warm), 3),
                          repeat_p95_ms=warm[math.ceil(len(warm) * 0.95) - 1])
        if isinstance(payload, dict) and "totalCount" in payload:
            result["total_count"] = payload["totalCount"]
            result["total_duration_seconds"] = payload.get("totalDurationSeconds")
            result["returned_items"] = len(payload.get("items", []))
    except Exception as exc:
        result.update(error=str(exc), samples_ms=samples)
    report["cases"].append(result)
    print(json.dumps(result, ensure_ascii=True), flush=True)
Path(args.output).write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
