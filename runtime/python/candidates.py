"""Build immutable, portable development inputs without running any model or tool."""
from copy import deepcopy
import hashlib
import os
from pathlib import Path
import tempfile
import starter

from common import follow, jcs, local, now, read, ref, require, save, sha, validate
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
DOCS = REPO / "docs/spec"
CORE = DOCS / "examples/core"
PROFILES = HERE / "development-profiles.json"

SCHEMA = DOCS / "schemas"
PROFILE = HERE / "independent.json"
STORE = (Path(os.environ["LOCALAPPDATA"]) / "ADEAPEditor" / "Runs"
         if os.environ.get("ADEAP_PORTABLE") == "1" else REPO / "runs/editor")


def profile_for(doc):
    # Only the trusted checkout maps a group identity to code and test data.
    role = starter.family(doc)
    if role == "decision":
        return dict(title="Decision", root="examples/fulfillment", group=".", single=True,
                    plugins=[], resources=[], versions=["v1"], exclude=[])
    profile = read(PROFILES).get("urn:fulfillment:team" if role == "group" else doc["target"]["id"])
    require(profile and doc["target"]["kind"] == "group", "unsupported_package")
    return profile


def package_root(manifest, profile):
    tail = Path(profile["group"]).parts
    require(manifest.name == "agent.manifest.json" and
            (not tail or manifest.parent.parts[-len(tail):] == tail), "unsupported_package")
    return manifest.parents[len(tail)]


def trusted_group(profile, version=None):
    return read(REPO / profile["root"] / profile["group"] /
                ("snapshot." + (version or profile["versions"][-1]) + ".json"))


def profile_digest(profile):
    if profile.get("single"):
        return jcs([profile, sha(Path(starter.__file__))])
    paths = [profile["suite"], *profile["plugins"]]
    return jcs([profile, {key:sha(REPO/key) for key in paths}])


def check_group(root, path, group, trusted):
    """Validate portable assets against the host registry, never against editable definitions."""
    profile = profile_for(group)
    trusted_root = REPO / profile["root"]
    settings = group["effectiveConfiguration"]["settings"]
    base = trusted["effectiveConfiguration"]["settings"]
    policy = deepcopy(base["policy"])
    actual = settings["policy"]["execution"]
    for key in ("maxReworkRounds", "finalBudgetReserve"):
        policy["execution"][key] = actual[key]
    require(settings["policy"] == policy, "unsupported_policy")
    follow(path.parent, actual["reviewRule"]["configuration"], root)
    permitted = {row["memberId"]:row for row in base["members"]}
    seen = set()
    for slot in settings["members"]:
        mid = slot["memberId"]
        original = permitted.get(mid)
        require(original and mid not in seen and original["agentId"] == slot["agentId"]
                and original.get("role") == slot.get("role"), "member_identity")
        seen.add(mid)
        require(set(slot["writeScope"]) <= set(original["writeScope"]), "scope_expansion")
        location, agent = follow(path.parent, slot["snapshot"], root)
        validate(SCHEMA, agent, "AgentSnapshot")
        require(agent["target"] == {"kind":"agent", "id":slot["agentId"]}, "member_identity")
        host_dir = trusted_root / profile["group"]
        approved_path, approved = follow(host_dir, original["snapshot"], trusted_root)
        require(location.parent == root / approved_path.parent.relative_to(trusted_root)
                and location.name == "snapshot."+agent["snapshotId"]+".json", "member_identity")
        effective = agent["effectiveConfiguration"]
        known = approved["effectiveConfiguration"]
        require(effective["agentType"] == known["agentType"] and
                (effective["agentType"] == "super-agent") == (slot.get("role") == "coordinator"),
                "unsupported_role")
        binding, reference = effective["settings"], known["settings"]
        require(binding["model"] == reference["model"], "unsupported_model")
        require(binding["parameters"] == reference["parameters"], "unsupported_role")
        for worker in binding["parameters"].get("workers", []):
            if worker.get("binding") == "owner-group":
                require(worker["target"] == group["target"], "member_identity")
        def tools(config):
            return [{k:v for k,v in t.items() if k != "description"} for t in config["tools"]]
        require(tools(binding) == tools(reference), "tool_permission")
        prompt = binding["prompt"]
        for key in ("renderer","templates"):
            require(prompt[key] == reference["prompt"][key], "unsupported_template")
            _, material = follow(location.parent, prompt[key], root)
            if key == "templates":
                require(set(prompt["templateIds"]) <= {t["templateId"] for t in material["templates"]},
                        "unsupported_template")
    require(seen == set(permitted), "unsupported_roster")


def catalog(manifest, doc=None):
    doc = read(manifest) if doc is None else doc
    validate(SCHEMA, doc, "AgentManifest")
    profile = profile_for(doc)
    root = package_root(manifest, profile)
    installed = REPO / profile["root"] / profile["group"]
    approved = read(installed / "agent.manifest.json")
    require((starter.family(doc) or doc["target"] == approved["target"]) and doc["spec"] == approved["spec"], "wrong_group")
    spec = follow(manifest.parent, doc["spec"], root)[1]
    require(spec["schemaDigest"] == jcs(read(SCHEMA/"protocol.schema.json")) and
            spec["normativeDocumentDigest"] == sha(DOCS/"protocol.md"), "wrong_spec")
    require("activationGate" not in doc and "activation" not in doc, "activation_required")
    trusted = {} if profile.get("single") else {label:trusted_group(profile, label) for label in profile["versions"]}
    choices = {}
    labels = set()
    for link in doc["snapshots"]:
        path, group = follow(manifest.parent, link, root)
        validate(SCHEMA, group, "AgentSnapshot")
        require(group["target"] == doc["target"], "wrong_group")
        label = group["snapshotId"]
        require(label not in labels, "duplicate_snapshot")
        labels.add(label)
        require(link["uri"] == "snapshot."+label+".json" and path.parent == manifest.parent, "wrong_group")
        if label in profile["exclude"] and link in approved["snapshots"]:
            continue
        if profile.get("single"):
            starter.check(root, group)
            choices[label] = (path, group, link)
            continue
        require("execution" in group["effectiveConfiguration"]["settings"]["policy"], "unsupported_snapshot")
        check_group(root, path, group, trusted.get(label, trusted[profile["versions"][-1]]))
        choices[label] = (path, group, link)
    current = next((name for name, (_, _, link) in choices.items() if link == doc["currentSnapshot"]), None)
    require(current is not None, "unsupported_snapshot")
    return root, doc, current, choices


def storage(manifest):
    key = hashlib.sha256(os.path.normcase(str(manifest)).encode()).hexdigest()[:24]
    return STORE / key


def checked_source(path, kind, sources, root):
    data = read(path)
    validate(SCHEMA, data, kind)
    sources[path.relative_to(root).as_posix()] = jcs(data)
    return data


def apply_member(source, agent, renderer, templates):
    old = agent["effectiveConfiguration"]
    settings = old["settings"]
    require(agent["target"] == {"kind":"agent", "id":source["agentId"]}, "member_identity")
    require(source["agentType"] == old["agentType"] and source["parameters"] == settings["parameters"],
            "unsupported_role")
    require(source["model"] == {k:v for k,v in settings["model"].items() if k != "binding"},
            "unsupported_model")
    require(source["prompt"]["rendererId"] == renderer["rendererId"] and
            set(source["prompt"]["templateIds"]) <= {t["templateId"] for t in templates["templates"]},
            "unsupported_template")
    # Editing a draft never grants another physical tool or a new access mode.
    slots = {tool["toolId"]: tool for tool in settings["tools"]}
    require(len(source["tools"]) == len(slots) == len({t["toolId"] for t in source["tools"]}), "tool_permission")
    tools = []
    for tool in source["tools"]:
        bound = slots.get(tool["toolId"])
        require(bound and all(bound.get(k) == v for k,v in tool.items() if k != "description"), "tool_permission")
        tools.append({**bound, **tool})
    settings["tools"] = tools
    for key in ("maxInputTokens", "templateIds"):
        settings["prompt"][key] = source["prompt"][key]
    settings["maxModelRounds"] = source["maxModelRounds"]
    old["capability"] = source["capability"]
    old["responsibilities"] = source["responsibilities"]


def package_arm(root, selection, dest, created, draft=None, sources=None):
    gp, group, _ = selection
    group = deepcopy(group)
    config = group["effectiveConfiguration"]
    settings = config["settings"]
    members = settings["members"]
    by_id = {}
    if draft is not None:
        by_id = {m["memberId"]:m for m in draft["members"]}
        require(len(by_id) == len(draft["members"]) == len(members)
                and set(by_id) == {m["memberId"] for m in members}, "unsupported_roster")
        config["capability"] = draft["capability"]
        policy = deepcopy(draft["policy"])
        require("execution" in policy and "reviewRule" in policy["execution"], "unsupported_policy")
        known = settings["policy"]
        permitted = deepcopy(known)
        permitted["execution"]["maxReworkRounds"] = policy["execution"]["maxReworkRounds"]
        permitted["execution"]["finalBudgetReserve"] = policy["execution"]["finalBudgetReserve"]
        require(policy == permitted, "unsupported_policy")
        settings["policy"] = policy

    def copy_link(base, link):
        path, item = follow(base, link, root)
        file = dest / path.relative_to(root)
        if not file.exists():
            save(file, item)
        require(jcs(read(file)) == link["digest"], "bad_material")
        return item

    review = settings["policy"]["execution"]["reviewRule"]
    copy_link(gp.parent, review["configuration"])
    for member in members:
        mid = member["memberId"]
        require(mid.isidentifier(), "member_identity")
        path, agent = follow(gp.parent, member["snapshot"], root)
        validate(SCHEMA, agent, "AgentSnapshot")
        require(agent["target"] == {"kind":"agent","id":member["agentId"]}, "member_identity")
        prompt = agent["effectiveConfiguration"]["settings"]["prompt"]
        renderer = copy_link(path.parent, prompt["renderer"])
        templates = copy_link(path.parent, prompt["templates"])
        if draft is not None:
            slot = by_id[mid]
            require(slot["agent"]["agentId"] == member["agentId"] and slot.get("role") == member.get("role"),
                    "member_identity")
            require(set(slot["writeScope"]) <= set(member["writeScope"]), "scope_expansion")
            member["writeScope"] = slot["writeScope"]
            source_path = local(gp.parent, slot["agent"]["uri"], root)
            source = checked_source(source_path, "AgentDefinition", sources, root)
            prior = jcs(agent["effectiveConfiguration"])
            apply_member(source, agent, renderer, templates)
            effective_digest = jcs(agent["effectiveConfiguration"])
            if effective_digest != prior:
                agent.pop("sourceArchive", None)
                agent.update(createdAt=created, snapshotId="draft-"+jcs([created, effective_digest])[7:23])
                path = path.with_name("snapshot."+agent["snapshotId"]+".json")
            validate(SCHEMA, agent)
            save(dest/"sources"/(mid+".json"), source)
        output = dest / path.relative_to(root)
        save(output, agent)
        member["snapshot"] = ref(dest / gp.parent.relative_to(root), output)
    if draft is not None:
        group.pop("sourceArchive", None)
        group.update(createdAt=created, snapshotId="draft-"+jcs([created,config])[7:23])
        gp = gp.with_name("snapshot."+group["snapshotId"]+".json")
        validate(SCHEMA, group)
        save(dest/"sources/group.json", draft)
    else:
        require(jcs(group) == selection[2]["digest"], "baseline_changed")
    file = dest/gp.relative_to(root)
    save(file, group)
    return dict(snapshot=ref(dest,file), label=group["snapshotId"],
                limit=settings["policy"]["execution"]["maxReworkRounds"])


def draft_info(manifest):
    # An invalid draft must not disable history or recovery of a previous publication.
    path = manifest.parent / "agent.definition.json"
    if path.is_symlink() or not path.is_file():
        return {}
    try:
        doc, src = read(manifest), read(path)
        ident = "agentId" if doc["target"]["kind"] == "agent" else "groupId"
        if src[ident] != doc["target"]["id"] or not isinstance(src["name"], str):
            return {}
        info = dict(projectName=src["name"])
        if src.get("agentType") == "decision":
            ids = [choice["id"] for choice in src["parameters"]["choices"]]
            if all(isinstance(item, str) and item.strip() for item in ids):
                info["choiceIds"] = list(dict.fromkeys(ids))
        return info
    except (OSError, KeyError, ValueError, TypeError) as error:
        import sys
        print(f"Draft display unavailable: {type(error).__name__}", file=sys.stderr)
        return {}


def prepare(manifest, baseline=None, *, name="", note=""):
    require(isinstance(name, str) and isinstance(note, str) and len(name) <= 60 and len(note) <= 240
            and name.isprintable() and note.isprintable(), "invalid_caption")
    root, doc, current, choices = catalog(manifest)
    baseline = baseline or current
    require(baseline in choices, "unsupported_snapshot")
    profile = profile_for(doc)
    template = choices[profile["versions"][-1]]
    sources = {}
    draft_path = local(manifest.parent, doc["definition"]["uri"], root)
    require(draft_path == manifest.parent/"agent.definition.json", "wrong_group")
    single = profile.get("single")
    build = starter.arm if single else package_arm
    draft = checked_source(draft_path, "AgentDefinition" if single else "AgentGroupDefinition", sources, root)
    require(draft["agentId" if single else "groupId"] == doc["target"]["id"], "wrong_group")
    folder = storage(manifest)/"candidates"
    folder.mkdir(parents=True, exist_ok=True)
    created = now()
    with tempfile.TemporaryDirectory(dir=folder) as staging:
        path = Path(staging)/"pair"
        arms = {"baseline":build(root, choices[baseline], path/"baseline", created),
                "candidate":build(root, template, path/"candidate", created, draft, sources)}
        require(all(jcs(read(root/p)) == h for p,h in sources.items()) and doc == read(manifest), "source_changed")
        record = dict(createdAt=created, arms=arms, sources=sources, profile=profile_digest(profile),
                      files={p.relative_to(path).as_posix():sha(p) for p in path.rglob("*.json")})
        # Keep display data out of the execution configuration and comparison context.
        record["presentation"] = dict(projectName=draft["name"], snapshotName=name.strip(), note=note.strip())
        tag = jcs(record)[7:]
        save(path/"candidate.json", record)
        path.rename(folder/tag)
    return tag


def changed_sources(root, record, cache=None):
    """Compare the exact draft closure captured at preparation, ignoring JSON formatting."""
    cache = {} if cache is None else cache
    changed = []
    for name, digest in record["sources"].items():
        if name not in cache:
            try:
                cache[name] = jcs(read(local(root, name, root)))
            except (ValueError, OSError, RecursionError, RuntimeError) as error:
                import sys
                print(f"Candidate source unavailable: {type(error).__name__}", file=sys.stderr)
                cache[name] = None
        if cache[name] != digest:
            changed.append(name)
    return changed


def load_pair(manifest, tag):
    require(len(tag) == 64 and all(c in "0123456789abcdef" for c in tag), "bad_candidate")
    directory = storage(manifest)/"candidates"/tag
    record = read(directory/"candidate.json")
    require(jcs(record)[7:] == tag and record["profile"] == profile_digest(profile_for(read(manifest))), "stale_candidate")
    for name, digest in record["files"].items():
        require(sha(local(directory,name,directory)) == digest, "stale_candidate")
    for arm, meta in record["arms"].items():
        require(arm in ("baseline","candidate"), "stale_candidate")
        package = directory / arm
        _, snap = follow(package, meta["snapshot"], package)
        require(snap["target"] == read(manifest)["target"] and snap["snapshotId"] == meta["label"], "wrong_group")
    return {**record, "directory":str(directory), "candidateId":tag}
