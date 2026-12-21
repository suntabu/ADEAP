"""Network-free contracts for the same CLI used by real workloads."""

import json
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "runtime/python"))
from common import jcs, parse, read, ref, save, sha
from core.planning import prepare, waves
from core.registry import Registry
from runner import execute, score, inventory
import task_compare


class Runtime(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        # Windows TEMP can use a short alias. Pass canonical roots just like the CLI.
        self.base = Path(temp.name).resolve(strict=True)
        self.out = self.base / "trial"
        self.host = Registry()
        self.host.provider("offline", lambda _: self.reply)
        self.host._source = jcs("test")
        self.host.tool("urn:test:put", "put", "write", self.put)
        self.host.checker("all-equal", lambda docs, folder: {"ok": all(v == 1 for v in docs.values())})
        self.agent = dict(
            protocolVersion="0.7",
            kind="AgentDefinition",
            agentId="urn:test:worker",
            name="test",
            agentType="general",
            capability=dict(
                capabilityId="urn:test:make",
                description="make",
                inputSchema={"type": "object"},
                outputSchema={"type": "object"},
            ),
            responsibilities=[dict(responsibilityId="main", description="use put")],
            model=dict(modelId="urn:test:m", parameters=dict(temperature=0, maxOutputTokens=100)),
            prompt=dict(rendererId="urn:test:r", templateIds=[], maxInputTokens=1000),
            maxModelRounds=6,
            parameters={},
            tools=[
                dict(
                    toolId="urn:test:put",
                    description="put",
                    access="write",
                    inputSchema={"type": "object"},
                    outputSchema={"type": "object"},
                )
            ],
        )
        self.case = dict(
            id="case1",
            initial={},
            input={},
            artifacts=["a"],
            assertions=[dict(pointer="/artifacts/a", op="equals", expected=1)],
        )
        self.suite = dict(
            model=dict(modelId="urn:test:m", alias="test", version="1", provider="offline", endpoint=""),
            rendererId="urn:test:r",
            budget=dict(inputTokens=20000, outputTokens=2000, modelRequests=20, toolCalls=10, elapsedMs=60000),
            cases=[self.case],
        )
        self.barrier = None
        self.calls = []
        self.illegal = False
        self.repair = False
        self.values = {}
        self.target = self.agent

    def group(self, names):
        save(self.base / "rule.json", dict(pointer="/observation/status", op="equals", expected="ok"))
        members = []
        for name in ["head", *names]:
            doc = dict(self.agent, agentId="urn:test:" + name)
            if name == "head":
                doc["tools"] = []
            save(self.base / (name + ".json"), doc)
            members.append(
                dict(
                    memberId=name,
                    agent=dict(agentId=doc["agentId"], uri=name + ".json"),
                    writeScope=[] if name == "head" else [name],
                )
            )
        self.target = dict(
            protocolVersion="0.7",
            kind="AgentGroupDefinition",
            groupId="urn:test:g",
            name="test",
            capability=self.agent["capability"],
            members=members,
            policy=dict(
                selection="all",
                delegateBy=["head"],
                submitBy="head",
                requiredChecks=["valid"],
                maxParallel=2,
                execution=dict(
                    review="on_delegation",
                    maxReworkRounds=1,
                    finalBudgetReserve=dict(
                        modelRequests=1, toolCalls=0, inputTokens=1000, outputTokens=100, elapsedMs=1
                    ),
                    reviewRule=dict(
                        checkerId="urn:adeap:checker:json-equals",
                        version="1",
                        configuration=ref(self.base, self.base / "rule.json"),
                    ),
                ),
            ),
        )
        self.case.update(
            artifacts=names,
            checks=dict(
                valid=dict(
                    observer="all-equal",
                    value=1,
                    equals=dict(pointer="/observation/ok", op="equals", expected=True),
                )
            ),
        )

    def put(self, args, files, folder):
        if self.barrier:
            self.barrier.wait(timeout=6)
        return {"ok": True}, {
            "other" if self.illegal else args["path"]: self.values.get(args["path"], args["value"])
        }

    def reply(self, folder, body):
        context = json.loads(body["messages"][1]["content"])
        done = sum(m["role"] == "tool" for m in body["messages"])
        self.calls.append(done)
        if body.get("tools") and done < len(context["writeScope"]):
            args = dict(
                path=context["writeScope"][done], value=0 if self.repair and not context["feedback"] else 1
            )
            call = dict(type="function", id=f"n{done}", function=dict(name="put", arguments=json.dumps(args)))
            msg = dict(role="assistant", tool_calls=[call])
        else:
            msg = dict(role="assistant", content='{"status":"ok"}')
        answer = dict(
            model="test", choices=[dict(message=msg)], usage=dict(prompt_tokens=10, completion_tokens=8)
        )
        save(folder / "response.json", answer)
        return answer

    def register(self):
        save(self.base / "target.json", self.target)
        save(self.base / "cases.json", self.suite)
        return prepare(self.base, self.base / "target.json", self.base / "cases.json", self.out, self.host)

    def dual(self, lock, seal):
        report = task_compare.compare(self.out, lock, seal)
        self.assertEqual(report["python"], report["csharp"])
        self.assertIn(report["verdict"], ("pass", "fail"))
        return report["python"]

    def observed_task(self, observer, field, callback):
        self.host.checker(observer, callback)
        expected = dict(pointer="/observation/" + field, op="equals", expected=True)
        self.case.update(
            artifacts=list(self.values),
            checks={"gate": dict(observer=observer, equals=expected)},
            assertions=[dict(expected, pointer="/checks/gate/" + field)],
        )
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        return lock, seal

    def test_order_check_cannot_delegate_truth_to_the_plugin(self):
        # The model, observer, receipt and submitted delivery all say yes. Only the artifacts disagree.
        self.values = {"dispatch.json": {"orderId": "R101"}, "notice.json": {"orderId": "R102"}}
        lock, seal = self.observed_task("linked-records", "linked", lambda *_: dict(linked=True))
        self.assertTrue(read(self.out / "work/case-0/step-1/delivery.json")["submitted"])
        self.assertEqual(task_compare.compare(self.out, lock, seal)["verdict"], "insufficient_evidence")

    def test_unknown_plugin_does_not_get_trusted_by_default(self):
        self.values = {"demo": 1}
        lock, seal = self.observed_task("unknown-observer", "ok", lambda *_: dict(ok=True))
        self.assertEqual(task_compare.compare(self.out, lock, seal)["verdict"], "insufficient_evidence")

    def test_raw_editmode_evidence_under_a_coherent_passing_receipt(self):
        profile = read(ROOT / "runtime/observers.json")["editmode"]
        self.host.dependency(profile["fixture"], ROOT / profile["fixture"])
        self.values = {profile["source"]: "example source"}

        def observe(files, folder):
            (folder / "input.cs").write_bytes(files[profile["source"]].encode())
            start = dict(phase="started", startedAt="2026-01-01T00:00:01.0000000Z", pid=23)
            end = dict(start, phase="completed", completedAt="2026-01-01T00:00:04Z", timedOut=False, exitCode=0)
            (folder / "process.jsonl").write_text(json.dumps(start) + "\n" + json.dumps(end), encoding="utf8")
            counts = (
                'result="Passed" total="2" testcasecount="2" passed="2" failed="0" skipped="0" inconclusive="0"'
            )
            leaves = "".join(
                f'<test-case name="{n.split(".")[-1]}" fullname="{n}" result="Passed"/>'
                for n in profile["tests"]
            )
            xml = (
                f'<test-run {counts} start-time="2026-01-01 00:00:02Z" end-time="2026-01-01 00:00:03Z">'
                f'<test-suite type="Assembly" {counts}><properties><property name="_PID" value="23"/>'
                f'<property name="platform" value="EditMode"/></properties>{leaves}</test-suite></test-run>'
            )
            (folder / "results.xml").write_bytes(xml.encode())
            return dict(passed=True, diagnostic="Passed")

        lock, seal = self.observed_task("editmode", "passed", observe)
        self.assertEqual(self.dual(lock, seal)["cases"][0]["verdict"], "pass")
        work = self.out / "work"
        folder = work / "case-0/step-1/check-0"
        xml = (folder / "results.xml").read_text(encoding="utf8")
        journal = (folder / "process.jsonl").read_text(encoding="utf8")
        mutations = {
            "wrong source": {"input.cs": "old source"},
            "missing xml": {"results.xml": None},
            "wrong pid": {"results.xml": xml.replace('value="23"', 'value="7"')},
            "wrong time": {"results.xml": xml.replace("00:00:03", "00:00:08")},
            "missing end": {"process.jsonl": journal.splitlines()[0]},
            "timed out": {"process.jsonl": journal.replace("false", "true")},
            "wrong exit": {"process.jsonl": journal.replace('"exitCode": 0', '"exitCode": 2')},
            "wrong test": {"results.xml": xml.replace("IgnoresDuringCooldown", "AcceptsAfterCooldown")},
            "bad count": {"results.xml": xml.replace('passed="2"', 'passed="1"')},
            "suite error": {
                "results.xml": xml.replace(
                    'type="Assembly" result="Passed"', 'type="Assembly" result="Failed" site="SetUp"'
                )
            },
            "DTD": {"results.xml": "<!DOCTYPE test-run>" + xml},
            "raw failure": {
                "process.jsonl": journal.replace('"exitCode": 0', '"exitCode": 2'),
                "results.xml": xml.replace('result="Passed"', 'result="Failed"').replace(
                    'passed="2" failed="0"', 'passed="0" failed="2"'
                ),
            },
        }
        token = self.out / "seal.json"
        original = token.read_bytes()
        for label, replacements in mutations.items():
            with self.subTest(label=label):
                old = {f: (folder / f).read_bytes() for f in replacements}
                for name, value in replacements.items():
                    p = folder / name
                    if value is None:
                        p.unlink()
                    else:
                        p.write_bytes(value.encode())
                token.unlink()
                save(token, dict(parse(original), files=inventory(work)))
                self.assertEqual(
                    task_compare.compare(self.out, lock, sha(token))["verdict"], "insufficient_evidence"
                )
                for name, content in old.items():
                    (folder / name).write_bytes(content)
        token.write_bytes(original)
        self.dual(lock, seal)

    def test_resealed_contradictions_block_scoring(self):
        self.group(["a"])
        self.repair = True
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        self.dual(lock, seal)
        work = self.out / "work"
        token = self.out / "seal.json"
        original = token.read_bytes()
        for path, field, value in (
            ("outcome.json", "rework", 0),
            ("step-0/m01/tool.json", "callId", "foreign"),
            ("step-0/m01/tool.json", "output", {"ok": False}),
            ("step-0/m01/request.json", "tools", []),
            ("step-0/m01/request.json", "temperature", 7),
            ("step-0/m01/identity.json", "round", 5),
            ("step-1/review/observation.json", "producerId", "other"),
            ("step-1/check-0/receipt.json", "status", "pass"),
            ("step-0/m01/response.json", "model", "unexpected"),
        ):
            with self.subTest(path=path):
                item = work / "case-0" / path
                previous = item.read_bytes()
                item.unlink()
                save(item, dict(parse(previous), **{field: value}))
                token.unlink()
                save(token, dict(parse(original), files=inventory(work)))
                result = task_compare.compare(self.out, lock, sha(token))
                self.assertEqual(result["verdict"], "insufficient_evidence")
                item.write_bytes(previous)
        token.write_bytes(original)
        self.dual(lock, seal)

    def test_separate_cases_multi_tool_turns_and_resume(self):
        self.case["artifacts"].append("b")
        self.suite["cases"].append(dict(self.case, id="case2", artifacts=["a"]))
        lock = self.register()
        mode, token = execute(self.out, lock, self.host, one_step=True)
        self.assertEqual((mode, self.calls), ("checkpoint", [0, 1, 2]))
        _, seal = execute(self.out, lock, self.host, token)
        self.assertEqual(self.calls, [0, 1, 2, 0, 1])
        result = self.dual(lock, seal)
        self.assertEqual([c["verdict"] for c in result["cases"]], ["pass", "pass"])
        self.assertEqual([c["usage"]["toolCalls"] for c in result["cases"]], [2, 1])
        (self.out / "work/case-0/step-0/m01/tool.json").unlink()
        with self.assertRaisesRegex(ValueError, "evidence"):
            score(self.out, lock, seal)

    def test_real_overlap_with_review_and_two_outputs(self):
        self.group(["a", "b"])
        self.barrier = threading.Barrier(2)
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        self.assertEqual(self.dual(lock, seal)["cases"][0]["verdict"], "pass")
        self.assertEqual(len(read(self.out / "work/case-0/workflow.json")["events"]), 2)

    def test_one_repair_and_no_budget_reset(self):
        self.group(["a"])
        self.repair = True
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        case = self.dual(lock, seal)["cases"][0]
        self.assertEqual((case["verdict"], case["rework"], case["usage"]["modelRequests"]), ("pass", 1, 6))

    def test_no_retry_if_owner_has_no_turns_left(self):
        self.agent["maxModelRounds"] = 2
        self.group(["a"])
        self.repair = True
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        case = self.dual(lock, seal)["cases"][0]
        self.assertEqual((case["verdict"], case["rework"], case["usage"]["modelRequests"]), ("fail", 0, 3))

    def test_disabled_rework_blocks_bad_delivery(self):
        self.group(["a"])
        self.repair = True
        self.target["policy"]["execution"]["maxReworkRounds"] = 0
        lock = self.register()
        _, seal = execute(self.out, lock, self.host)
        case = self.dual(lock, seal)["cases"][0]
        self.assertEqual((case["verdict"], case["submitted"]), ("fail", False))

    def test_wrong_identity(self):
        self.group(["a"])
        self.target["members"][1]["agent"]["agentId"] = "urn:test:other"
        with self.assertRaisesRegex(ValueError, "identity"):
            self.register()

    def test_conflicts_dependencies_and_cycles(self):
        jobs = [{"to": m, "writeScope": [p]} for m, p in zip("abc", "xxy")]
        self.assertEqual(waves(jobs, {}, 2), [["a", "c"], ["b"]])
        self.assertEqual(waves(jobs, {"c": ["b"]}, 2), [["a"], ["b"], ["c"]])
        with self.assertRaisesRegex(ValueError, "cyclic"):
            waves(jobs, {"a": ["b"], "b": ["a"]}, 2)

    def test_out_of_scope_write_and_inflight_retry_denied(self):
        self.illegal = True
        lock = self.register()
        with self.assertRaisesRegex(ValueError, "unauthorized"):
            execute(self.out, lock, self.host)
        with self.assertRaises(FileExistsError):
            execute(self.out, lock, self.host)
        self.assertEqual(len(self.calls), 1)

    def test_unknown_effect_after_checkpoint_blocks_resume(self):
        lock = self.register()
        _, token = execute(self.out, lock, self.host, one_step=True)
        save(self.out / "work/case-0/step-1/intent.json", {})
        with self.assertRaisesRegex(ValueError, "reconcile"):
            execute(self.out, lock, self.host, token)

    def test_changed_host_binding(self):
        lock = self.register()
        self.host.plugins["other"] = "changed"
        with self.assertRaisesRegex(ValueError, "binding"):
            execute(self.out, lock, self.host)

    def test_no_tools_in_budget(self):
        self.suite["budget"]["toolCalls"] = 0
        lock = self.register()
        with self.assertRaisesRegex(ValueError, "tool budget"):
            execute(self.out, lock, self.host)
        self.assertFalse(list(self.out.rglob("intent.json")))

    def test_external_schema_ref_never_resolved(self):
        self.agent["capability"]["inputSchema"] = {"$ref": "https://example.invalid/schema"}
        with self.assertRaisesRegex(ValueError, "external"):
            self.register()


class IsolatedDistribution(unittest.TestCase):
    def test_tool_package_needs_only_runtime_core_and_schema(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp).resolve(strict=True)
            runtime = root / "runtime/python"
            runtime.mkdir(parents=True)
            for file in ("common.py", "runner.py"):
                shutil.copyfile(ROOT / "runtime/python" / file, runtime / file)
            shutil.copytree(ROOT / "runtime/python/core", runtime / "core")
            schema = Path("docs/spec/schemas/protocol.schema.json")
            (root / schema.parent).mkdir(parents=True)
            shutil.copyfile(ROOT / schema, root / schema)
            package = root / "arbitrary-name"
            shutil.copytree(ROOT / "examples/fulfillment", package)
            source = package / "agent.definition.json"
            command = [sys.executable, "-B", str(runtime / "runner.py")]
            out = root / "trial"
            options = [
                "--package",
                str(package),
                "--entry",
                str(source),
                "--suite",
                str(package / "cases.json"),
            ]
            plugin = ["--plugin", str(package / "tools.py")]
            proc = subprocess.run(
                command + ["prepare", str(out), *options, *plugin],
                cwd=root,
                capture_output=True,
                text=True,
                check=True,
            )
            lock = read(out / "lock.json")
            self.assertEqual(len(lock["plans"]), 2)
            self.assertEqual(set(lock["plugins"]), {"stock.json", "tools.py"})
            self.assertFalse(any("unity" in p.lower() for p in lock["implementation"]))
            # The mutable source can move on. External dependencies, however, must match.
            source.unlink()
            (package / "stock.json").write_text("{}", encoding="utf8")
            result = subprocess.run(
                command + ["run", str(out), proc.stdout.strip(), *plugin],
                cwd=root,
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("host binding changed", result.stderr)
            self.assertFalse((out / "work").exists())

    def test_case_suite_cannot_install_tools(self):
        registry = Registry()
        package = ROOT / "examples/fulfillment"
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaisesRegex(ValueError, "missing tool"):
                prepare(
                    package,
                    package / "agent.definition.json",
                    package / "cases.json",
                    Path(tmp).resolve(strict=True) / "trial",
                    registry,
                )


if __name__ == "__main__":
    unittest.main()
