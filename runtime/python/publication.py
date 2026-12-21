"""Local group publication. The manifest is the only activation pointer."""
from contextlib import contextmanager
from copy import deepcopy
import json
import os
from pathlib import Path
import re
import tempfile

from candidates import SCHEMA, catalog, check_group, load_pair, package_root, profile_for, trusted_group
from common import follow, jcs, now, read, ref, require, sha, validate


def safe_path(root, path):
    require(path.is_relative_to(root) and path.resolve() == path and not path.is_symlink(), "publication_path")
    return path


def write_file(path, value, *, replace=False, expected=None):
    """Stage bytes on the destination volume. Never clobber a published object."""
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as file:
        staged = Path(file.name)
        try:
            file.write((json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False)+"\n").encode())
            file.flush()
            os.fsync(file.fileno())
        except Exception:
            file.close()
            staged.unlink(missing_ok=True)
            raise
    try:
        if replace:
            require(sha(path) == expected, "manifest_conflict")
            os.replace(staged, path)
        else:
            os.link(staged, path)
    finally:
        staged.unlink(missing_ok=True)


@contextmanager
def locked(manifest):
    # All local publishers serialize through a stable file, never the replaced manifest inode.
    root = package_root(manifest, profile_for(read(manifest)))
    safe_path(root, manifest)
    journal = safe_path(root, manifest.parent / ".adeap")
    journal.mkdir(exist_ok=True)
    with safe_path(root, journal/"writer.lock").open("a+b") as file:
        file.seek(0)
        try:
            if os.name == "nt":
                import msvcrt
                msvcrt.locking(file.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl
                fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as error:
            raise ValueError("manifest_conflict") from error
        recover(manifest, journal)
        yield journal


def delta(before, after, pointer=""):
    if jcs(before) == jcs(after):
        return []
    if isinstance(before, dict) and isinstance(after, dict):
        result = []
        for key in sorted(before.keys() | after.keys()):
            at = pointer + "/" + key.replace("~","~0").replace("/","~1")
            if key not in before:
                result.append(dict(pointer=at, op="add", after=after[key]))
            elif key not in after:
                result.append(dict(pointer=at, op="remove", before=before[key]))
            else:
                result.extend(delta(before[key], after[key], at))
        return result
    if isinstance(before, list) and isinstance(after, list) and len(before) == len(after):
        return [change for i, (a,b) in enumerate(zip(before, after)) for change in delta(a,b,pointer+"/"+str(i))]
    return [dict(pointer=pointer, op="replace", before=before, after=after)]


def recover(manifest, journal):
    """Complete the journal only when the manifest replacement actually committed."""
    pending = safe_path(journal, journal/"pending.json")
    if not pending.exists():
        return
    item = read(pending)
    actual = jcs(read(manifest))
    if actual == item["after"]:
        require(re.fullmatch(r"change-[0-9]{8}\.json", item["name"]), "invalid_history")
        path = safe_path(journal, journal/item["name"])
        validate(SCHEMA, item["change"], "SnapshotChange")
        if path.exists():
            require(read(path) == item["change"], "invalid_history")
        else:
            write_file(path, item["change"])
    else:
        require(actual == item["before"], "manifest_conflict")
    pending.unlink()


def state(manifest, journal):
    original = sha(manifest)
    root, doc, current, choices = catalog(manifest)
    require(sha(manifest) == original, "manifest_conflict")
    # SnapshotChange references are relative to the journal directory.
    links = {jcs(ref(journal, item[0])):name for name,item in choices.items()}
    stack, head, hashes = [], None, []
    for seq, path in enumerate(sorted(journal.glob("change-*.json")), 1):
        require(path.name == f"change-{seq:08d}.json", "invalid_history")
        row = read(safe_path(journal,path))
        validate(SCHEMA,row,"SnapshotChange")
        before, after = (links.get(jcs(row[key])) for key in ("before","after"))
        require(before and after and before != after and row["target"] == doc["target"] and
                (head is None or head == before), "invalid_history")
        require(row["changes"] == delta(choices[before][1]["effectiveConfiguration"],
                                        choices[after][1]["effectiveConfiguration"]), "invalid_history")
        if row["reason"] == "rollback":
            require(stack and stack.pop() == after, "invalid_history")
        else:
            require(row["reason"] == "switch", "invalid_history")
            stack.append(before)
        head = after
        hashes.append(jcs(row))
    require(head is None or head == current, "invalid_history")
    info = dict(current=current, choices=list(choices), previous=stack[-1] if stack else None,
                revision=jcs([original, hashes]), sequence=len(hashes),
                published={name:item[2]["digest"] for name,item in choices.items()})
    if profile_for(doc).get("single"):
        info["baselineChoices"] = {name:[row["id"] for row in item[1]["effectiveConfiguration"]
                                        ["settings"]["parameters"]["choices"]] for name,item in choices.items()}
    return info, doc, choices, original


def status(manifest):
    journal = manifest.parent/".adeap"
    if not journal.exists():
        return state(manifest, journal)[0]
    with locked(manifest) as journal:
        return state(manifest,journal)[0]


def install(manifest, tag, doc):
    """Copy the exact portable snapshot closure, not the source drafts or evaluator binaries."""
    pair = load_pair(manifest, tag)
    package = Path(pair["directory"])/"candidate"
    root = package_root(manifest, profile_for(read(manifest)))
    arm = pair["arms"]["candidate"]
    path, group = follow(package,arm["snapshot"],package)
    validate(SCHEMA,group,"AgentSnapshot")
    require(group["target"] == doc["target"] and group["snapshotId"] == arm["label"] and
            re.fullmatch(r"draft-[0-9a-f]{16}",arm["label"]), "wrong_group")
    require(path.relative_to(package) == manifest.parent.relative_to(root)/("snapshot."+arm["label"]+".json"),
            "publication_path")
    if profile_for(doc).get("single"):
        from starter import check
        check(package, group)
        check(root, group)
        members = []
    else:
        trusted = trusted_group(profile_for(doc))
        check_group(package,path,group,trusted)
        members = group["effectiveConfiguration"]["settings"]["members"]
    objects = [follow(path.parent, slot["snapshot"], package) for slot in members] + [(path,group)]
    files = []
    for source, obj in objects:
        dest = safe_path(root,root/source.relative_to(package))
        require(dest.parent.is_dir() and re.fullmatch(r"snapshot\.(?:v[0-9]+|draft-[0-9a-f]{16})\.json",dest.name),
                "publication_path")
        if dest.exists():
            require(jcs(read(dest)) == jcs(obj), "snapshot_collision")
        else:
            files.append((dest,obj))
    # This host has a fixed template and review registry. Check all dependencies in the
    # destination before publishing. Never replace differing files with candidate data.
    for dest,obj in files:
        write_file(dest,obj)
    installed = root/path.relative_to(package)
    if members:
        check_group(root,installed,group,trusted)
    link = ref(manifest.parent,installed)
    require(link["digest"] == arm["snapshot"]["digest"], "stale_candidate")
    return link


def update(manifest, action, expected, target):
    require(action in ("publish","switch","rollback"), "unknown_operation")
    with locked(manifest) as journal:
        info, doc, choices, original = state(manifest, journal)
        require(expected == info["revision"], "manifest_conflict")
        updated = deepcopy(doc)
        change = None
        if action == "publish":
            link = install(manifest,target,doc)
            if link in doc["snapshots"]:
                return info
            updated["snapshots"].append(link)
        else:
            if action == "rollback":
                require(info["previous"] and target == info["previous"], "no_rollback")
            require(target in choices and target != info["current"], "unsupported_snapshot")
            old, new = choices[info["current"]], choices[target]
            updated["currentSnapshot"] = new[2]
            change = dict(protocolVersion="0.7",kind="SnapshotChange",target=doc["target"],
                          before=ref(journal,old[0]),after=ref(journal,new[0]),at=now(),reason=action,
                          changes=delta(old[1]["effectiveConfiguration"],new[1]["effectiveConfiguration"]))
            validate(SCHEMA,change,"SnapshotChange")
        catalog(manifest, updated)
        if change:
            pending = dict(before=jcs(doc),after=jcs(updated),change=change,
                           name=f"change-{info['sequence']+1:08d}.json")
            write_file(journal/"pending.json",pending)
        try:
            write_file(manifest,updated,replace=True,expected=original)
        except (OSError, ValueError):
            if change:
                (journal/"pending.json").unlink(missing_ok=True)
            raise
        recover(manifest,journal)
        return state(manifest,journal)[0]
