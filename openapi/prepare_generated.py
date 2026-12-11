#!/usr/bin/env python3
"""Rename Anonymous* schemas and drop extension-data bags from NSwag output.

Anonymous types get the name of the class and property that use them.
Extension-data properties have no [JsonProperty], so they are removed and the
declared properties remain the explicit contract.
"""

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GENERATED = ROOT / "Generated" / "PandaDocApi.g.cs"


def strip_extension_data(text):
    pattern = re.compile(
        r"\n[ \t]*private System\.Collections\.Generic\.IDictionary<string, object>\? _additionalProperties;\n"
        r"\n[ \t]*\[Newtonsoft\.Json\.JsonExtensionData\]\n"
        r"[ \t]*public System\.Collections\.Generic\.IDictionary<string, object> AdditionalProperties\n"
        r"[ \t]*\{\n"
        r"[ \t]*get \{ return _additionalProperties \?\? \(_additionalProperties = new System\.Collections\.Generic\.Dictionary<string, object>\(\)\); \}\n"
        r"[ \t]*set \{ _additionalProperties = value; \}\n"
        r"[ \t]*\}\n"
    )
    updated, count = pattern.subn("\n", text)
    return updated, count


def rename_anonymous(text):
    parts = re.split(r"\n    public partial class ", text)
    existing = set(re.findall(r"class (\w+)", text))
    mapping = {}
    for part in parts[1:]:
        owner = part.split()[0].split(":")[0]
        for line in part.splitlines():
            if "Anonymous" not in line or "public " not in line:
                continue
            match = re.search(r"\b(Anonymous\d+)\b", line)
            prop = re.search(r"(\w+)\s*\{\s*get", line)
            if not match or not prop:
                continue
            anon = match.group(1)
            if anon in mapping:
                continue
            base = owner + prop.group(1)
            name = base
            if name in existing or name in mapping.values():
                name = base + anon.removeprefix("Anonymous")
            mapping[anon] = name
            existing.add(name)

    text, mapping = rename_remaining(text, existing, mapping)
    for anon in sorted(mapping, key=len, reverse=True):
        text = re.sub(r"\b" + re.escape(anon) + r"\b", mapping[anon], text)
    return text, mapping


def rename_remaining(text, existing, mapping):
    declared = re.findall(r"public (?:partial class|enum) (Anonymous\d*)\b", text)
    for anon in declared:
        if anon in mapping:
            continue
        chosen = None
        for match in re.finditer(r"\b" + re.escape(anon) + r"\b", text):
            line_start = text.rfind("\n", 0, match.start()) + 1
            line_end = text.find("\n", match.end())
            line = text[line_start:line_end]
            if re.search(r"public (?:partial class|enum) " + re.escape(anon) + r"\b", line):
                continue
            class_match = re.search(r"\bclass (\w+)", line)
            param_match = re.search(re.escape(anon) + r"(?:>)?\??\s+(\w+)", line)
            method_match = re.search(r"\b(\w+)\(", line)
            if class_match and "class " in line and "(" not in line.split(anon, 1)[0]:
                chosen = class_match.group(1) + "Value"
            elif method_match and param_match:
                owner = method_match.group(1)
                if owner.endswith("Async"):
                    owner = owner[:-5]
                chosen = owner[:1].upper() + owner[1:] + param_match.group(1)[:1].upper() + param_match.group(1)[1:]
            if chosen:
                break
        if not chosen:
            chosen = "Generated" + anon
        name = chosen
        if name in existing or name in mapping.values():
            name = chosen + anon.removeprefix("Anonymous")
        mapping[anon] = name
        existing.add(name)
    return text, mapping


def widen_document_field_value(text):
    """The merged Field schema keeps the checkbox boolean. Text values must deserialize too."""
    marker = "\n    public partial class Field\n    {\n"
    start = text.find(marker)
    if start < 0:
        raise SystemExit("generated Field class was not found")
    end = text.find("\n    public partial class ", start + len(marker))
    if end < 0:
        raise SystemExit("generated Field class did not end")
    body = text[start:end]
    replacement = "public object? Value { get; set; }"
    if replacement in body:
        return text
    original = "public bool? Value { get; set; }"
    if original not in body:
        raise SystemExit("Field.Value was not a bool?")
    body = body.replace("/// Value of the Checkbox field.", "/// Field value. A checkbox is a boolean, and text is a string.", 1)
    body = body.replace(original, replacement, 1)
    return text[:start] + body + text[end:]


def main():
    text = GENERATED.read_text()
    text, stripped = strip_extension_data(text)
    text, mapping = rename_anonymous(text)
    text = widen_document_field_value(text)
    GENERATED.write_text(text)
    print(f"removed {stripped} extension-data properties")
    print(f"renamed {len(mapping)} anonymous types")
    for anon, name in sorted(mapping.items(), key=lambda item: int(item[0].removeprefix("Anonymous") or "0")):
        print(f"  {anon} -> {name}")


if __name__ == "__main__":
    main()
