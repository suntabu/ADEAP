"""Local capabilities. Only the operator can install code, never a suite, prompt or run."""

import hashlib
import re
from copy import deepcopy
from types import MappingProxyType

import jsonschema
from common import jcs, parse, require, sha

from .providers import local_provider


def within(path, scopes):
    return any(path == item or item.endswith("/") and path.startswith(item) for item in scopes)


def safe_schema(schema):
    # No network lookups, including refs smuggled into nested schema resources.
    def visit(node):
        if isinstance(node, dict):
            for key, value in node.items():
                if key in ("$ref", "$dynamicRef"):
                    require(isinstance(value, str) and value.startswith("#"), "external schema reference")
                visit(value)
        elif isinstance(node, list):
            for value in node:
                visit(value)

    visit(schema)
    jsonschema.Draft202012Validator.check_schema(schema)
    return jsonschema.Draft202012Validator(schema)


class Registry:
    def __init__(self):
        self.tools = {}
        self.checks = {}
        self.providers = {"loopback": local_provider}
        self.plugins = {}
        self._source = None

    def install(self, path):
        path = path.resolve(strict=True)
        require(path.is_file() and path.suffix == ".py", "expected trusted Python module")
        source = path.read_bytes()
        digest = "sha256:" + hashlib.sha256(source).hexdigest()
        require(path.name not in self.plugins, "duplicate plugin")
        self.plugins[path.name] = digest
        module = {"__file__": str(path), "__name__": "adeap_plugin"}
        exec(compile(source, str(path), "exec"), module)
        self._source = digest
        try:
            module["register"](self)
        finally:
            self._source = None

    def dependency(self, key, path):
        require(key not in self.plugins, "duplicate dependency")
        self.plugins[key] = sha(path)

    def tool(self, tool_id, model_name, access, handler, *, version="1"):
        require(
            tool_id not in self.tools
            and access in ("read", "write")
            and re.fullmatch(r"[a-zA-Z0-9_-]{1,64}", model_name),
            "duplicate or invalid tool",
        )
        binding = dict(resourceId=tool_id, modelName=model_name, version=version, digest=self._source)
        self.tools[tool_id] = (binding, access, handler)

    def checker(self, name, observe):
        require(name not in self.checks, "duplicate observation")
        self.checks[name] = observe

    def provider(self, name, factory):
        require(name not in self.providers, "duplicate provider")
        self.providers[name] = factory

    def bind(self, tool):
        ident = tool["toolId"]
        require(ident in self.tools, "missing tool: " + ident)
        binding, access, _ = self.tools[ident]
        require(access == tool["access"], "tool access mismatch")
        safe_schema(tool["inputSchema"])
        safe_schema(tool["outputSchema"])
        return tool | binding

    def invoke(self, tool, request, files, writable, evidence):
        require(
            self.bind(tool) == tool
            and request.get("type") == "function"
            and request["function"]["name"] == tool["modelName"],
            "unbound call",
        )
        _, access, handler = self.tools[tool["toolId"]]
        args = parse(request["function"]["arguments"])
        safe_schema(tool["inputSchema"]).validate(args)
        result, changes = handler(deepcopy(args), MappingProxyType(deepcopy(files)), evidence)
        require(
            isinstance(changes, dict) and (not changes or access == "write") and set(changes) <= set(writable),
            "unauthorized write",
        )
        safe_schema(tool["outputSchema"]).validate(result)
        jcs([result, changes])
        return result, changes
