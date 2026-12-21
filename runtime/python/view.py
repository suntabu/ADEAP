"""Show only unverified totals from one outcomes.json. Uses only the standard library."""
import argparse
import json
from pathlib import Path


def view(path):
    with path.open("rb") as handle:
        raw = handle.read(1_048_577)
    if len(raw) > 1_048_576:
        raise ValueError("Report too large")
    report = json.loads(raw)
    totals = {k: v for k, v in report["usage"].items() if type(v) is int and v >= 0
              and k in ("modelRequests", "toolCalls", "elapsedMs", "inputTokens", "outputTokens")}
    events = list(report["events"].values())
    counts = {key: sum(row.get("status") == key for row in events)
              for key in ("submitted", "reply", "not_handled", "blocked", "error")}
    counts["other"] = len(events) - sum(counts.values())
    return {"verified": False, "usage": totals, "eventCounts": counts}


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("path", type=Path)
    print(json.dumps(view(cli.parse_args().path), indent=2))
