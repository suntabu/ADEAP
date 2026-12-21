"""GLM Messages transport only. No task routing, role selection or tool execution."""
import json
import os
import urllib.error
import urllib.request
from pathlib import Path

from common import jcs, now, parse, require, save, sha

ENDPOINT = "https://open.bigmodel.cn/api/anthropic/v1/messages"
VERSION = "2023-06-01"
PROVIDER = "glm-messages"
SCHEMA_PREFIX = "\nReturn only JSON matching this schema, without Markdown:\n"


def binding(model, editor):
    require(model["endpoint"] == ENDPOINT and model["alias"] == "glm-5.2", "unapproved GLM endpoint/model")
    require(model["parameters"]["thinking"] == "disabled" and "seed" not in model["parameters"],
            "invalid GLM parameters")
    return dict(editor=sha(Path(editor)), provider=jcs(model), adapter=sha(Path(__file__)))


def credentials():
    token = os.environ.get("ADEAP_GLM_API_KEY")
    require(token and not any(c.isspace() for c in token), "Set ADEAP_GLM_API_KEY")
    return token


def request_body(body):
    require(body["messages"][0]["role"] == "system" and body["model"] == "glm-5.2", "invalid model request")
    native = {k:body[k] for k in ("model","max_tokens","temperature","stream")}
    native.update(system=body["messages"][0]["content"], messages=body["messages"][1:],
                  thinking=dict(type="disabled"))
    if "response_format" in body:
        schema = body["response_format"]["json_schema"]["schema"]
        native["system"] += SCHEMA_PREFIX+json.dumps(schema, ensure_ascii=False, separators=(",",":"))
    if "tools" in body:
        native["tools"] = [dict(name=t["name"],description=t["description"],input_schema=t["parameters"])
                           for t in (entry["function"] for entry in body["tools"])]
        native["tool_choice"] = {"type":"auto","disable_parallel_tool_use":True}
    return native


def response_body(data):
    require(data["model"].lower()=="glm-5.2" and data["role"]=="assistant" and
            data["stop_reason"] in ("end_turn","tool_use","stop_sequence"), "incomplete or unexpected GLM response")
    pieces = data["content"]
    require(all(p["type"] in ("text","tool_use","thinking","redacted_thinking") for p in pieces),
            "unknown GLM content")
    msg = dict(role="assistant",content="".join(p["text"] for p in pieces if p["type"]=="text"))
    calls = [dict(type="function",id=p["id"],function=dict(name=p["name"],
             arguments=json.dumps(p["input"],ensure_ascii=False))) for p in pieces if p["type"]=="tool_use"]
    if calls:
        msg["tool_calls"] = calls
    usage = data["usage"]
    inputs = usage["input_tokens"] + sum(usage.get(k,0) for k in ("cache_read_input_tokens","cache_creation_input_tokens"))
    return dict(id=data["id"], model=data["model"].lower(), choices=[dict(message=msg)],
                usage=dict(prompt_tokens=inputs,completion_tokens=usage["output_tokens"]))


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self,*args,**kwargs):
        return None


def exchange(folder, body):
    native = request_body(body)
    save(folder/"glm.request.json",native)
    token = credentials()
    req = urllib.request.Request(ENDPOINT,(folder/"glm.request.json").read_bytes(),
        {"Authorization":"Bearer "+token,"Content-Type":"application/json","anthropic-version":VERSION})
    try:
        with urllib.request.build_opener(NoRedirect).open(req,timeout=100) as resp:
            raw = resp.read()
            status = resp.status
    except urllib.error.HTTPError as exc:
        save(folder/"transport.json",dict(provider=PROVIDER,status=exc.code,receivedAt=now(),
             nativeRequestDigest=sha(folder/"glm.request.json"),reason=str(exc.reason)))
        raise
    require(token.encode() not in raw,"response contains credential")
    (folder/"glm.response.json").write_bytes(raw)
    answer = response_body(parse(raw))
    save(folder/"response.json",answer)
    save(folder/"transport.json",dict(provider=PROVIDER,endpoint=ENDPOINT,apiVersion=VERSION,
         status=status,receivedAt=now(),requestDigest=sha(folder/"request.json"),
         responseDigest=sha(folder/"response.json"),nativeRequestDigest=sha(folder/"glm.request.json"),
         nativeResponseDigest=sha(folder/"glm.response.json")))
    return answer
