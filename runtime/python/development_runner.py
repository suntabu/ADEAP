"""Editor integration for registered local task suites. Re-scoring never imports a plugin."""

import hashlib
import os
import shutil
import contextlib
import json
import sys
import traceback
import subprocess
import task_compare
from http.client import HTTPConnection, HTTPException
from pathlib import Path
from urllib.parse import urlsplit

import runner
import starter
from candidates import REPO, changed_sources, load_pair, package_root, profile_digest, profile_for
from common import follow, jcs, local, now, parse, read, require, save, sha
from core.providers import local_provider
from core.registry import Registry

FORMAT = "task-suite/1"
ARMS = ("baseline", "candidate")


def describe(manifest):
    profile = profile_for(read(manifest))
    if profile.get("single"):
        suite = dict(model=starter.live_model(), cases=[])
    else:
        suite = read(REPO / profile["suite"])
    model = suite["model"]
    return dict(
        title=profile["title"],
        brief=suite["cases"][0]["input"]["brief"] if profile.get("brief") else None,
        resources=profile["resources"],
        model=model["alias"],
        version=model["version"],
        endpoint=model["endpoint"],
        cases=[c["id"] for c in suite["cases"]],
    )


def check_model(model):
    require(model["provider"] == "loopback", "unsupported_model")
    local_provider(model["endpoint"])
    url = urlsplit(model["endpoint"])
    connection = HTTPConnection(url.hostname, url.port, timeout=5)
    try:
        connection.request("GET", "/v1/models")
        response = connection.getresponse()
        require(
            response.status == 200
            and model["alias"] in {m["id"] for m in json.loads(response.read(262144))["data"]},
            "endpoint_unavailable",
        )
    except (OSError, HTTPException, ValueError, KeyError, TypeError) as exc:
        raise ValueError("endpoint_unavailable") from exc
    finally:
        connection.close()


def selected_model(default):
    # Only host UI fields can supply physical bindings, never an editable agent.
    model = default.copy()
    for name, key in (("ENDPOINT", "endpoint"), ("ALIAS", "alias"), ("VERSION", "version")):
        value = os.environ.get("ADEAP_MODEL_" + name)
        if value is not None:
            require(value.strip() == value and value and len(value) <= 256
                    and value.isprintable(), "invalid_model_binding")
            model[key] = value
    try:
        url = urlsplit(model["endpoint"])
        require(url.port and url.username is None and url.password is None, "invalid_model_binding")
        local_provider(model["endpoint"])
    except ValueError as exc:
        raise ValueError("invalid_model_binding") from exc
    return model


def register(manifest, tag, folder, *, allow_saved=False):
    profile = profile_for(read(manifest))
    pair = load_pair(manifest, tag)
    if not allow_saved:
        require(not changed_sources(package_root(manifest, profile), pair), "draft_changed")
    single = profile.get("single")
    suite = starter.suite(manifest) if single else read(REPO / profile["suite"])
    selected = ARMS
    if single:
        baseline, candidate = starter.choice_ids(Path(pair["directory"]), pair)
        require(all(c["assertions"][0]["expected"] in candidate for c in suite["cases"]), "incompatible_cases")
        if baseline != candidate:
            selected = ("candidate",)
    simulate = single and os.environ.get("ADEAP_DECISION_MODE") != "live"
    if simulate:
        suite["model"].update(provider="simulation", endpoint="offline", alias=starter.SIM, version="1")
    else:
        suite["model"] = selected_model(suite["model"])
    if "ADEAP_TASK_BRIEF" in os.environ:
        brief = os.environ["ADEAP_TASK_BRIEF"].strip()
        require(profile.get("brief") and 1 <= len(brief) <= 2048, "invalid_brief")
        suite["cases"][0]["input"]["brief"] = brief
    if os.environ.get("ADEAP_PORTABLE") == "1" and "ADEAP_UNITY_EDITOR" in profile["resources"]:
        require(shutil.which("pwsh.exe") is not None, "missing_pwsh")
        editor = Path(os.environ.get("ADEAP_UNITY_EDITOR", ""))
        require(editor.name.lower() == "unity.exe" and editor.is_file(), "missing_unity")
    registry = Registry()
    if simulate:
        registry.provider("simulation", lambda _: starter.simulate)
    else:
        check_model(suite["model"])
    for plugin in profile["plugins"]:
        registry.install(REPO / plugin)
    require(profile_digest(profile) == pair["profile"], "stale_candidate")
    folder.mkdir(parents=True)
    suite_path = folder / "bound-suite.json"
    save(suite_path, suite)
    # Register only comparable arms before the first provider call.
    arms = {}
    capability = None
    for arm in selected:
        source = Path(pair["directory"]) / arm
        spec = pair["arms"][arm]
        entry, snapshot = follow(source, spec["snapshot"], source)
        if single:
            starter.check(source, snapshot)
            cap = snapshot["effectiveConfiguration"]["capability"]["capabilityId"]
            if capability is None:
                capability = cap
                starter.export_suite(folder / "evaluation", suite, cap)
            require(capability == cap, "capability_mismatch")
        dest = folder / arm
        digest = runner.prepare(source, entry, suite_path, dest, registry, created_at=snapshot["createdAt"])
        lock, frozen = runner.inputs(dest, digest)
        require(
            frozen == suite and lock["sources"][spec["snapshot"]["uri"]] == spec["snapshot"]["digest"],
            "stale_candidate",
        )
        arms[arm] = dict(
            lock=digest,
            label=spec["label"],
            snapshot=spec["snapshot"]["digest"],
            actual=lock["target"]["digest"],
        )
    context = jcs(
        dict(
            format=FORMAT,
            profile=pair["profile"],
            boundSuite=jcs(suite),
            **({"choiceIds": sorted(candidate)} if single else {}),
            implementation=lock["implementation"],
            schema=lock["files"]["protocol.schema.json"],
            plugins=registry.plugins,
        )
    )
    data = dict(
        format=FORMAT,
        created=now(),
        candidateId=tag,
        presentation=pair.get("presentation", {}),
        context=context,
        binding=suite["model"],
        arms=arms,
        title=profile["title"],
        cases=[c["id"] for c in suite["cases"]],
    )
    if selected != ARMS:
        data["baselineExcluded"] = dict(reason="choice_ids_differ", label=pair["arms"]["baseline"]["label"],
                                        snapshot=pair["arms"]["baseline"]["snapshot"]["digest"])
    save(folder / "registration.json", data)
    return registry, data


def score(folder, registration, *, anchors=None):
    task_compare.verifier()
    require(registration["format"] == FORMAT, "invalid_batch")
    results = {}
    selected = ("candidate",) if "baselineExcluded" in registration else ARMS
    require(set(registration["arms"]) == set(selected), "invalid_batch")
    if selected != ARMS:
        require(registration["title"] == "Decision" and
                registration["baselineExcluded"]["reason"] == "choice_ids_differ", "invalid_batch")
    for arm in selected:
        spec = registration["arms"][arm]
        dest = folder / arm
        record = dict(
            snapshot=spec["snapshot"],
            actual=spec["actual"],
            label=spec["label"],
            agreed=False,
            cases={key: "unknown" for key in registration["cases"]},
            state="unverified",
        )
        results[arm] = record
        try:
            pinned = anchors[arm].get("seal") if anchors is not None else None
            if not (dest / "started.json").exists() and not (dest / "work").exists() and not pinned:
                record["state"] = "not_started"
                continue
            record["state"] = "insufficient_evidence"
            token = read(dest / "completion.json")["seal"]
            if anchors is not None:
                require(pinned and pinned == token, "changed_seal")
            record["seal"] = token
            record["state"] = "unverified"
            comparison = task_compare.compare(dest, spec["lock"], token)
            if comparison["verdict"] not in ("pass", "fail"):
                record["state"] = comparison["verdict"]
                if record["state"] == "disagreement":
                    record["difference"] = comparison
                continue
            rows = comparison["python"]["cases"]
            require([r["id"] for r in rows] == registration["cases"], "invalid_batch")
            lock = read(dest / "lock.json")
            require(
                lock["target"]["digest"] == spec["actual"] and spec["snapshot"] in lock["sources"].values(),
                "changed_lock",
            )
            if registration["title"] == "Decision":
                suite = read(dest / "frozen/suite.json")
                load = checked_reader(dest, token)
                require(sha(dest / "seal.json") == token and sha(dest / "frozen/suite.json") ==
                        lock["files"]["suite.json"], "changed_seal")
                routes = {}
                for i, case in enumerate(suite["cases"]):
                    step = load(f"case-{i}/outcome.json")["step"]
                    delivery = load(f"case-{i}/step-{step}/delivery.json")
                    routes[case["id"]] = dict(input=case["input"]["situation"],
                        expected=case["assertions"][0]["expected"], actual=delivery["output"].get("choiceId", "—"))
                record["routes"] = routes
            usage = {
                key: sum(r["usage"].get(key, 0) for r in rows)
                for key in ("elapsedMs", "modelRequests", "toolCalls", "inputTokens", "outputTokens")
            }
            record.update(
                agreed=True,
                state="dual",
                rawVerified=all(r["rawChecks"] for r in rows),
                comparisonDigest=jcs(comparison),
                details=rows,
                cases={r["id"]: r["verdict"] for r in rows},
                rework=sum(r["rework"] for r in rows),
                seal=token,
                **usage,
            )
        except (*task_compare.INVALID, subprocess.SubprocessError) as exc:
            print(f"{arm}: {type(exc).__name__}: {exc}", file=sys.stderr)
    return dict(
        id=folder.name,
        format=FORMAT,
        created=registration["created"],
        context=registration["context"],
        title=registration["title"],
        binding=registration.get("binding"),
        candidateId=registration["candidateId"],
        presentation=registration.get("presentation", {}),
        digest=jcs(registration),
        results=results,
    )


def checked_reader(dest, token):
    seal = dest / "seal.json"
    inventory = read(seal)["files"]
    require(sha(seal) == token, "changed_seal")

    def load(key):
        raw = local(dest / "work", key, dest / "work").read_bytes()
        require("sha256:" + hashlib.sha256(raw).hexdigest() == inventory[key], "changed_seal")
        return parse(raw)
    return load


def deliveries(folder, report):
    """Only expose case outputs that still match the raw seal just checked by both implementations."""
    result = {}
    for arm in report["results"]:
        row = report["results"][arm]
        if not row["agreed"]:
            result[arm] = dict(state=row["state"])
            continue
        dest = folder / arm
        load = checked_reader(dest, row["seal"])
        items = {}
        for idx, (case, verdict) in enumerate(row["cases"].items()):
            step = load(f"case-{idx}/outcome.json")["step"]
            delivery = load(f"case-{idx}/step-{step}/delivery.json")
            items[case] = dict(**row.get("routes", {}).get(case, {}), verdict=verdict, submitted=delivery["submitted"],
                               review=delivery["output"], artifacts=delivery["artifacts"])
        result[arm] = items
    return result


def evaluate(manifest, tag, folder, *, allow_saved=False):
    task_compare.verifier()
    registry, registration = register(manifest, tag, folder, allow_saved=allow_saved)
    with (folder / "runtime.log").open("x", encoding="utf8") as log:
        with contextlib.redirect_stdout(log), contextlib.redirect_stderr(log):
            for arm in registration["arms"]:
                dest = folder / arm
                save(dest / "started.json", dict(at=now()))
                try:
                    mode, token = runner.execute(dest, registration["arms"][arm]["lock"], registry)
                    require(mode == "seal", "incomplete_run")
                    save(dest / "completion.json", dict(seal=token))
                except Exception:
                    # Preserve this arm as unknown. The other arm has its own isolated workspace.
                    traceback.print_exc()
            report = score(folder, registration)
    save(folder / "report.json", report)
    return report
