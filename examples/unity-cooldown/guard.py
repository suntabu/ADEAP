"""Restrict edits to the arithmetic subset of the cooldown fixture."""
import re


def bound_code(source):
    """Allow only the local fixture declaration and a small arithmetic C# subset."""
    if not isinstance(source, str) or not 0 < len(source.encode("utf-8")) < 12_000:
        raise ValueError("Invalid size or type for the model-produced source.")
    if re.search(r"[\\#@\"']", source):
        raise ValueError("The candidate source includes syntax outside the fixture's allowed subset.")
    code = re.sub(r"//[^\r\n]*|/\*.*?\*/", " ", source, flags=re.DOTALL)
    allowed = {
        "using", "UnityEngine", "System", "namespace", "AdeapUnityCooldown", "public", "sealed", "class",
        "InteractionCooldown", "MonoBehaviour", "SerializeField", "private", "float", "double", "bool", "int", "var",
        "get", "set", "value", "CooldownSeconds", "TryInteract", "nowSeconds", "if", "else", "return", "true", "false", "this",
        "Math", "Mathf", "Max", "Min", "Abs", "Clamp", "IsNaN", "IsInfinity", "IsNegativeInfinity", "IsPositiveInfinity",
        "NegativeInfinity", "PositiveInfinity",
    }
    token_pattern = r"[A-Za-z_][A-Za-z0-9_]*|(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?[fFdD]?|[ \t\r\n]|[\[\]{};.,:=!?()<>|&+*/%-]"
    tokens = re.findall(token_pattern, code, flags=re.ASCII)
    if "".join(tokens) != code:
        raise ValueError("The candidate source uses unsupported C# syntax.")
    for name in re.findall(r"\b[A-Za-z_][A-Za-z0-9_]*\b", re.sub(r"\b\d[.0-9eEfFdD]*\b", "", code)):
        if name not in allowed and not re.fullmatch(r"[a-z_][a-zA-Z0-9_]*", name):
            raise ValueError(f"Unexpected external identifier in candidate source: {name}")
    for module in re.findall(r"\busing\s+([^;]+);", code):
        if module.strip() not in {"UnityEngine", "System"}:
            raise ValueError("The candidate imports an unauthorized namespace.")
    if re.findall(r"\bclass\s+(\w+)\s*:\s*(\w+)", code) != [("InteractionCooldown", "MonoBehaviour")]:
        raise ValueError("The candidate must contain the fixture MonoBehaviour.")
    if re.findall(r"\bnamespace\s+([A-Za-z_.]+)", code) != ["AdeapUnityCooldown"]:
        raise ValueError("The candidate changes the fixture namespace.")
    if re.search(r"\b(?:new|unsafe|extern|static|delegate|lock|while|for|foreach|do|goto|throw|operator|event|stackalloc|async|await)\b", code):
        raise ValueError("The candidate source uses an unauthorized operation.")
    callable_names = re.findall(r"\b([A-Za-z_][A-Za-z0-9_.]*)\s*\(", code)
    permitted_calls = {
        "if", "return", "TryInteract", "double.IsNaN", "double.IsInfinity", "double.IsPositiveInfinity",
        "double.IsNegativeInfinity", "float.IsNaN", "float.IsInfinity",
        "Math.Max", "Math.Min", "Math.Abs", "Math.Clamp", "Mathf.Max", "Mathf.Min", "Mathf.Abs", "Mathf.Clamp",
    }
    if callable_names.count("TryInteract") != 1 or not set(callable_names) <= permitted_calls:
        raise ValueError("The candidate source calls or declares an unauthorized method.")
    attributes = re.findall(r"\[\s*([^\]]*)\]", code)
    if any(attribute.strip() != "SerializeField" for attribute in attributes):
        raise ValueError("The candidate source uses an unauthorized attribute.")
    return source.encode("utf-8")
