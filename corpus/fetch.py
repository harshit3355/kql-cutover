"""Freezes the benchmark corpus: public GitHub files that read the legacy
Container Apps Log Analytics tables.

Search: GitHub code search for each legacy table name, split by file extension
(each query returns at most 1,000 hits). Every hit is pinned by its blob SHA,
so the corpus is content-addressed: re-running `download` fetches exactly the
same bytes, and forks with identical files collapse to one blob.

    python corpus/fetch.py search     # writes corpus/manifest.jsonl
    python corpus/fetch.py download   # fetches blobs into corpus/raw/ (gitignored)

Needs an authenticated `gh` CLI. Only public data is read.
"""
import base64
import json
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
MANIFEST = HERE / "manifest.jsonl"
RAW = HERE / "raw"
TABLES = ["ContainerAppConsoleLogs_CL", "ContainerAppSystemLogs_CL"]
EXTENSIONS = ["tf", "bicep", "json", "jsonc", "kql", "csl", "md", "yaml", "yml",
              "ps1", "py", "cs", "ts", "js", "sh", "txt", "workbook"]


def gh(*args):
    out = subprocess.run(["gh", *args], capture_output=True, text=True, encoding="utf-8")
    if out.returncode != 0:
        raise RuntimeError(out.stderr.strip())
    return out.stdout


def search(query):
    """All pages of one code-search query (max 1,000 hits)."""
    hits, page = [], 1
    while True:
        for attempt in range(5):
            try:
                res = json.loads(gh("api", "-X", "GET", "search/code", "-f", f"q={query}",
                                    "-f", "per_page=100", "-f", f"page={page}"))
                break
            except RuntimeError as e:  # secondary rate limit: back off
                print(f"  retry {attempt + 1} after: {str(e)[:120]}", file=sys.stderr)
                time.sleep(60)
        else:
            raise RuntimeError(f"search failed: {query} page {page}")
        time.sleep(7)  # code search allows 10 requests a minute
        items = res.get("items", [])
        hits += items
        print(f"  {query!r} page {page}: {len(items)} (total {res.get('total_count')})", file=sys.stderr)
        if len(items) < 100 or page == 10:
            return hits, res.get("total_count", 0)
        page += 1


def cmd_search():
    seen, totals = {}, {}
    for table in TABLES:
        queries = [f"{table} extension:{e}" for e in EXTENSIONS]
        queries.append(table + "".join(f" -extension:{e}" for e in EXTENSIONS))  # the rest
        for q in queries:
            hits, total = search(q)
            totals[q] = total
            for h in hits:
                key = (h["repository"]["full_name"], h["path"])
                rec = seen.setdefault(key, {
                    "repo": h["repository"]["full_name"], "path": h["path"], "blob": h["sha"],
                    "url": h["html_url"], "fork": h["repository"].get("fork", False), "tables": [],
                })
                if table not in rec["tables"]:
                    rec["tables"].append(table)
    with MANIFEST.open("w", encoding="utf-8", newline="\n") as f:
        for rec in sorted(seen.values(), key=lambda r: (r["repo"], r["path"])):
            f.write(json.dumps(rec, sort_keys=True) + "\n")
    (HERE / "search-totals.json").write_text(json.dumps(totals, indent=1) + "\n", encoding="utf-8")
    print(f"{len(seen)} files, {len({r['blob'] for r in seen.values()})} distinct blobs", file=sys.stderr)


def cmd_download():
    RAW.mkdir(exist_ok=True)
    recs = [json.loads(line) for line in MANIFEST.read_text(encoding="utf-8").splitlines()]
    blobs = {r["blob"]: r for r in recs}
    for i, (sha, r) in enumerate(sorted(blobs.items())):
        out = RAW / sha
        if out.exists():
            continue
        try:
            data = json.loads(gh("api", f"repos/{r['repo']}/git/blobs/{sha}"))
            out.write_bytes(base64.b64decode(data["content"]))
        except RuntimeError as e:
            print(f"  {r['repo']}/{r['path']}: {str(e)[:120]}", file=sys.stderr)
        if i % 100 == 0:
            print(f"  {i}/{len(blobs)}", file=sys.stderr)


if __name__ == "__main__":
    {"search": cmd_search, "download": cmd_download}[sys.argv[1]]()
