#!/usr/bin/env python3
"""Fail when an operation is missing an explicit input, output, or attribute."""

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SPEC = ROOT / "openapi" / "openapi.normalized.json"
DTO = ROOT / "Generated" / "PandaDocApi.g.cs"
OPS = ROOT / "Generated" / "PandaDocOperations.g.cs"


def pascal(text):
    parts = re.split(r"[^A-Za-z0-9]+", text)
    return "".join(part[:1].upper() + part[1:] for part in parts if part)


def class_bodies(text):
    matches = list(re.finditer(r"\b(?:public|internal) (?:partial )?class (\w+)", text))
    bodies = {}
    for index, match in enumerate(matches):
        start = text.find("{", match.end())
        end = matches[index + 1].start() if index + 1 < len(matches) else len(text)
        bodies[match.group(1)] = text[start:end]
    return bodies


def properties(body):
    found = []
    pending = []
    for line in body.splitlines():
        stripped = line.strip()
        if stripped.startswith("["):
            pending.append(stripped)
            continue
        if stripped.startswith("public ") and "{ get" in stripped:
            name = stripped.split("{", 1)[0].split()[-1]
            found.append((name, pending))
            pending = []
            continue
        if stripped and not stripped.startswith("///") and not stripped.startswith("//"):
            pending = []
    return found


def main():
    document = json.loads(SPEC.read_text())
    operation_ids = []
    for item in document["paths"].values():
        for key, operation in item.items():
            if isinstance(operation, dict) and "operationId" in operation:
                operation_ids.append(operation["operationId"])

    dto = DTO.read_text()
    ops = OPS.read_text()
    errors = []

    anonymous = re.findall(r"\bclass (Anonymous\d+)\b", dto + ops)
    for name in anonymous:
        errors.append(f"generated type still starts with Anonymous: {name}")

    classes = {}
    classes.update(class_bodies(dto))
    classes.update(class_bodies(ops))

    methods = re.findall(
        r'\[PandaDocOperation\("([^"]+)", "([^"]+)"\)\]\s+public async System\.Threading\.Tasks\.Task<(\w+)> (\w+)\((\w+) input',
        ops,
    )
    by_name = {name: (http, path, output, input_name) for http, path, output, name, input_name in methods}
    if len(methods) != len(operation_ids):
        errors.append(f"expected {len(operation_ids)} attributed operations, found {len(methods)}")

    for operation_id in operation_ids:
        method_name = pascal(operation_id) + "Async"
        if method_name not in by_name:
            errors.append(f"{operation_id} has no [PandaDocOperation] method {method_name}")
            continue
        _http, _path, output, input_name = by_name[method_name]
        if not input_name.endswith("Input"):
            errors.append(f"{method_name} input type {input_name} is not an input class")
        if input_name not in classes:
            errors.append(f"{operation_id} is missing input class {input_name}")
        else:
            for prop, attrs in properties(classes[input_name]):
                joined = " ".join(attrs)
                if "JsonProperty" not in joined:
                    errors.append(f"{input_name}.{prop} has no [JsonProperty]")
                if "PandaDocParameter" not in joined:
                    errors.append(f"{input_name}.{prop} has no [PandaDocParameter]")
        if output not in classes:
            errors.append(f"{operation_id} is missing output class {output}")
        else:
            for prop, attrs in properties(classes[output]):
                if "JsonProperty" not in " ".join(attrs):
                    errors.append(f"{output}.{prop} has no [JsonProperty]")

    if errors:
        print(f"attribute audit failed with {len(errors)} problem(s):")
        for error in errors[:80]:
            print(" -", error)
        if len(errors) > 80:
            print(f" - ... {len(errors) - 80} more")
        return 1

    print(f"attribute audit passed for {len(operation_ids)} operations")
    return 0


if __name__ == "__main__":
    sys.exit(main())
