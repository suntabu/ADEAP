"""Local development batches. Receives a manifest path, never a package-supplied command."""
import argparse
import json
from pathlib import Path
import sys
import uuid

from candidates import changed_sources, draft_info, load_pair, package_root, prepare, profile_for, storage
import publication
from common import follow, jcs, local, read, require, save, sha
from compare import compare
import development_runner


def inspect_pair(manifest, tag):
    pair = load_pair(manifest, tag)
    view = {}
    for arm, info in pair["arms"].items():
        root = Path(pair["directory"])/arm
        path, group = follow(root, info["snapshot"], root)
        settings = group["effectiveConfiguration"]["settings"]
        members = {}
        for slot in settings.get("members", []):
            agent = follow(path.parent, slot["snapshot"], root)[1]
            members[slot["memberId"]] = agent["effectiveConfiguration"]
            # Diff the expanded member behavior, not the per-build URI and timestamp-dependent hash.
            del slot["snapshot"]
        view[arm] = {"group": group["effectiveConfiguration"], "members": members}
    return view


def candidate_list(manifest):
    import starter
    profile = profile_for(read(manifest))
    root = package_root(manifest, profile)
    items = []
    cache = {}
    for path in (storage(manifest)/"candidates").glob("*/candidate.json"):
        record = read(path)
        if jcs(record)[7:] != path.parent.name:
            continue
        only = False
        if profile.get("single"):
            try:
                baseline, candidate = starter.choice_ids(path.parent, record)
                only = baseline != candidate
            except (OSError, ValueError, KeyError, TypeError) as error:
                # A damaged candidate must not take down history, or be offered for evaluation.
                print(f"Unreadable decision snapshot: {type(error).__name__}", file=sys.stderr)
                continue
        items.append(dict(id=path.parent.name, candidateOnly=only, created=record["createdAt"], presentation=record.get("presentation", {}),
                          changedSources=changed_sources(root, record, cache),
                          baseline=record["arms"]["baseline"]["label"],
                          candidate=record["arms"]["candidate"]["label"],
                          digest=record["arms"]["candidate"]["snapshot"]["digest"]))
    return sorted(items, key=lambda x:x["created"], reverse=True)


def batch_path(manifest, batch):
    require(uuid.UUID(hex=batch).hex == batch, "invalid_batch")
    return local(storage(manifest), "batches/"+batch, storage(manifest))


def score(folder, digest):
    lock = read(folder/"lock.json")
    require(sha(folder/"lock.json") == digest, "changed_lock")
    pair = lock["development"]
    frozen = folder/"frozen"
    cfg = read(local(frozen, lock["config"], frozen))
    checks = [r["eventId"] for r in cfg["assertions"]]
    results = {}
    for arm in ("baseline", "candidate"):
        group = read(frozen/("group-"+arm+".json"))
        record = dict(snapshot=jcs(group), label=group["snapshotId"], agreed=False,
                      cases={key:"unknown" for key in checks})
        results[arm] = record
        if not (folder/arm/"events.jsonl").exists():
            record["state"] = "not_started"
            continue
        try:
            verdict = compare(folder, digest, arm=arm)["python"][arm]
            observed = read(folder/arm/"outcomes.json")
            require(observed["withinBudget"], "over_budget")
            for key in ("modelRequests","inputTokens","outputTokens","toolCalls"):
                require(observed["usage"].get(key, 0) == verdict[key], "usage_mismatch")
            elapsed = observed["usage"]["elapsedMs"]
            require(0 <= elapsed <= cfg["budget"]["elapsedMs"], "over_budget")
            record.update(agreed=True, state="verified", cases={key:verdict[key] for key in checks},
                          elapsedMs=elapsed, modelRequests=verdict["modelRequests"], toolCalls=verdict["toolCalls"],
                          inputTokens=verdict["inputTokens"], outputTokens=verdict["outputTokens"],
                          rework=verdict.get("reworkRounds", 0), publicChecks=verdict.get("publicChecks", []))
        except (OSError, ValueError, KeyError, TypeError, IndexError) as exc:
            print(f"{arm}: {type(exc).__name__}: {exc}", file=sys.stderr)
            record["state"] = "unverified"
    # Do not combine different test inputs, trial budgets, host bindings or evaluator revisions.
    context = jcs(dict(profile=pair["profile"], physical=lock["physical"],
                       materials={k:v for k,v in lock["files"].items() if k.startswith(("project/", "core/", "adapters/")) or
                                  k in ("engine.py","resources.py","replay.py","Replay.dll","holdout.cs","check.ps1",
                                        "initial.txt","protocol.schema.json","router.templates.json","guard.py")}))
    return dict(id=folder.name, created=lock["registeredAt"], candidateId=pair["candidateId"],
                digest=digest, context=context, results=results)


def with_diagnostics(folder, report):
    # These labels explain the host's stop, never override either independent verdict.
    permitted = {"approved", "review_failed", "lead_stopped", "unchanged_work", "unchanged_artifact",
                 "reserve_exhausted", "missing_or_multiple_tool_calls", "maxReworkRounds"}
    for arm in ("baseline", "candidate"):
        path = folder/arm/"outcomes.json"
        label = "unavailable"
        if path.is_file():
            try:
                outcome = read(path)["events"]["audit"]
                if outcome.get("reason") in permitted:
                    label = outcome["reason"]
                elif outcome.get("status") == "error":
                    label = "host_error"
            except (OSError, ValueError, KeyError, AttributeError, TypeError) as exc:
                print(f"{arm} diagnostic: {type(exc).__name__}", file=sys.stderr)
        report["results"][arm]["termination"] = label
    return report


def rechecked(folder, report, result=None):
    # A display cache only. Never pass it back to score() as the original registration or seals.
    try:
        path = publication.safe_path(folder, folder / "recheck.json")
        if result is not None:
            previous = sha(path) if path.is_file() else None
            publication.write_file(path, dict(original=jcs(report), result=result),
                                   replace=previous is not None, expected=previous)
            return result
        if path.is_file():
            cache = read(path)
            row = cache["result"]
            if (cache["original"] == jcs(report) and row["id"] == report["id"]
                    and row["digest"] == report["digest"] and row["context"] == report["context"]):
                return row
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(f"recheck cache: {type(error).__name__}: {error}", file=sys.stderr)
    return result if result is not None else report


def history(manifest):
    rows = []
    for file in (storage(manifest)/"batches").glob("*/report.json"):
        item = read(file)
        require(item["id"] == file.parent.name, "invalid_batch")
        rows.append(rechecked(file.parent, item) if item.get("format") == development_runner.FORMAT else with_diagnostics(file.parent, item))
    return sorted(rows, key=lambda x:x["created"], reverse=True)


def command(manifest, action, value):
    if action == "create":
        import starter
        return starter.create(manifest, json.loads(value))
    if action in ("cases", "save-cases"):
        import starter
        from candidates import catalog
        from common import parse
        import tempfile
        root, doc, _, _ = catalog(manifest)
        require(starter.family(doc) == "decision", "unsupported_package")
        path = root / "cases.json"
        require(not path.is_symlink() and path.resolve() == path, "publication_path")
        if action == "cases":
            current = path.read_bytes() if path.exists() else b""
            require(len(current) <= 1024 * 1024, "invalid_cases")
            return dict(source=current.decode("utf8"), revision=jcs(current.hex()), choiceIds=draft_info(manifest).get("choiceIds", []))
        payload = json.loads(value)
        require(len(payload["source"].encode()) <= 1024 * 1024, "invalid_cases")
        rows = parse(payload["source"])
        starter.cases(rows)
        with tempfile.TemporaryDirectory(dir=root) as staging:
            updated = Path(staging) / "cases.json"
            save(updated, rows)
            require(updated.stat().st_size <= 1024 * 1024, "invalid_cases")
            current = path.read_bytes() if path.exists() else b""
            require(jcs(current.hex()) == payload["revision"], "manifest_conflict")
            updated.replace(path)
        return dict(count=len(rows))
    if action == "compare-demo":
        import task_compare
        pins = json.loads(value)
        result = task_compare.compare(manifest, pins["lock"], pins["seal"])
        return {"verdict":result["verdict"]}
    if action == "list":
        return dict(**publication.status(manifest), **draft_info(manifest), suite=development_runner.describe(manifest), candidates=candidate_list(manifest),
                    history=history(manifest), root=str(storage(manifest)))
    if action in ("publish","switch","rollback"):
        request = json.loads(value)
        return publication.update(manifest, action, request["revision"], request["target"])
    if action == "prepare-named":
        data = json.loads(value)
        return {"id":prepare(manifest, data["baseline"], name=data["name"], note=data["note"])}
    if action == "prepare":
        return {"id":prepare(manifest, value)}
    if action == "inspect":
        return inspect_pair(manifest, value)
    if action in ("run", "run-snapshot"):
        return development_runner.evaluate(manifest, value, batch_path(manifest, uuid.uuid4().hex),
                                           allow_saved=action == "run-snapshot")
    if action == "deliveries":
        # Recompute from the original locks first. Never display cached plugin output as verified.
        report = command(manifest, "rescore", value)
        require(report.get("format") == development_runner.FORMAT, "invalid_batch")
        return development_runner.deliveries(batch_path(manifest, value), report)
    if action == "rescore":
        folder = batch_path(manifest, value)
        registration = read(folder/"registration.json")
        if registration.get("format") == development_runner.FORMAT:
            # Cached scores are never inputs to either verifier. Check the original registration and seals.
            cached = read(folder/"report.json")
            require(jcs(registration) == cached["digest"], "changed_lock")
            result = development_runner.score(folder, registration, anchors=cached["results"])
            return rechecked(folder, cached, result)
        return with_diagnostics(folder, score(folder, registration["digest"]))
    raise ValueError("unknown_operation")


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action", choices=["prepare-named","cases","save-cases","create","deliveries","compare-demo","list","prepare","inspect","run","run-snapshot","rescore","publish","switch","rollback"])
    cli.add_argument("manifest", type=Path)
    cli.add_argument("value", nargs="?")
    args = cli.parse_args()
    try:
        result = command(args.manifest.resolve(strict=True), args.action, sys.stdin.buffer.read().decode("utf8") if args.action == "save-cases" else args.value)
        print(json.dumps(result, ensure_ascii=True))
    except Exception as error:
        from jsonschema.exceptions import ValidationError
        if isinstance(error, ValidationError):
            detail = f"{error.json_path} ({error.validator})"
        elif isinstance(error, (OSError, ValueError, KeyError)):
            detail = str(error)[:300]
        else:
            detail = type(error).__name__
        print(json.dumps(dict(error=type(error).__name__, detail=detail)))
        sys.exit(1)
