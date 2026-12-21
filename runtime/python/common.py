import hashlib
import json
import os
from datetime import datetime, timezone
from pathlib import Path

import jsonschema
import rfc8785


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def now():
    return datetime.now(timezone.utc).isoformat().replace("+00:00","Z")


def unique(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "duplicate JSON key")
    return result


def parse(raw):
    return json.loads(raw, object_pairs_hook=unique)


def read(p):
    return parse(p.read_bytes())


def save(p, data):
    p.parent.mkdir(parents=True, exist_ok=True)
    with p.open("xb") as f:
        f.write((json.dumps(data, ensure_ascii=False, indent=2, allow_nan=False) + "\n").encode())


def sha(p):
    with p.open("rb") as f:
        return "sha256:" + hashlib.file_digest(f, "sha256").hexdigest()


def jcs(value):
    return "sha256:" + hashlib.sha256(rfc8785.dumps(value)).hexdigest()


def ref(base, p):
    return {"uri": Path(os.path.relpath(p, base)).as_posix(), "digest": jcs(read(p))}


def local(base, path, root):
    item = (base / path).resolve()
    require(item.is_relative_to(root.resolve()), "out of package")
    return item


def follow(base, link, root):
    p = local(base, link["uri"], root)
    obj = read(p)
    require(jcs(obj) == link["digest"], "broken reference " + str(p))
    return p, obj


def validate(root, obj, kind=None):
    checker = jsonschema.FormatChecker()
    require("date-time" in checker.checkers, "missing_date_validator")
    schema = read(root / "protocol.schema.json")
    jsonschema.Draft202012Validator({"$defs": schema["$defs"], "$ref": "#/$defs/" + (kind or obj["kind"])},
                                       format_checker=checker).validate(obj)


def pointer(obj, path):
    require(path == "" or path.startswith("/"), "invalid pointer")
    for segment in path.split("/")[1:]:
        key = segment.replace("~1", "/").replace("~0", "~")
        if isinstance(obj, list):
            if not key.isascii() or not key.isdecimal() or (key.startswith("0") and len(key) > 1):
                raise IndexError("invalid array index")
            obj = obj[int(key)]
        else:
            obj = obj[key]
    return obj


def child_environment():
    """Only pass system/runtime locations needed by the local verifiers and host tools."""
    allowed = {
        "PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "COMSPEC", "TEMP", "TMP", "TMPDIR",
        "HOME", "HOMEDRIVE", "HOMEPATH", "USERPROFILE", "USERNAME", "USER", "LOCALAPPDATA",
        "APPDATA", "PROGRAMDATA", "ALLUSERSPROFILE", "PUBLIC", "SYSTEMDRIVE", "PROGRAMFILES",
        "PROGRAMFILES(X86)", "PROGRAMW6432", "COMMONPROGRAMFILES", "COMMONPROGRAMFILES(X86)",
        "COMMONPROGRAMW6432", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "PSMODULEPATH",
        "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_CLI_HOME", "LANG", "LC_ALL", "DISPLAY",
        "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME",
    }
    return {key: value for key, value in os.environ.items() if key.upper() in allowed}
