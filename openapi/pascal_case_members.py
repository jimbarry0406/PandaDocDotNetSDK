#!/usr/bin/env python3
"""Give generated C# types, properties, and enum members .NET PascalCase names.

NSwag keeps snake_case wire names as identifiers (Template_uuid,
DocumentStatusEnum.Document_completed). The wire name already lives in
[JsonProperty("...")] and [EnumMember(Value = "...")], so only the C#
identifier changes and the JSON on the wire stays the same.

Every rename is checked for a collision inside its type. A collision keeps the
original identifier and is reported, so the build never breaks silently.

The same mapping is applied to hand-written code and tests, so a rerun of
./generate.sh and the code that calls the models stay in step.

Usage: pascal_case_members.py [--check]
  --check  report what would change and exit 1 if anything would.
"""

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MODELS = ROOT / "Generated" / "PandaDocApi.g.cs"
OPERATIONS = ROOT / "Generated" / "PandaDocOperations.g.cs"

TYPE_DECL = re.compile(r"^    public (?:partial class|class|enum) (\w+)", re.M)
PROPERTY_DECL = re.compile(r"^        public [^=;{}()]*?\b(\w+) \{ get;", re.M)
ENUM_MEMBER_DECL = re.compile(r"^        (\w+) = -?\d+,?\s*$", re.M)


def pascal(name):
    if "_" not in name:
        return name
    parts = [part for part in name.split("_") if part]
    if not parts:
        return name
    joined = "".join(part[0].upper() + part[1:] for part in parts)
    if joined[0].isdigit():
        return name
    return joined


def blocks(text):
    """Yield (type name, body) for each top-level type in an NSwag file."""
    matches = list(TYPE_DECL.finditer(text))
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(text)
        yield match.group(1), text[match.end():end]


def build_mapping(text):
    declared_types = set(TYPE_DECL.findall(text))
    type_map = {}
    for name in sorted(declared_types):
        new = pascal(name)
        if new == name:
            continue
        if new in declared_types or new in type_map.values():
            print(f"keep type {name}: {new} already exists", file=sys.stderr)
            continue
        type_map[name] = new

    member_map = {}
    conflicts = {}
    for owner, body in blocks(text):
        owner_final = type_map.get(owner, owner)
        members = set(PROPERTY_DECL.findall(body)) | set(ENUM_MEMBER_DECL.findall(body))
        targets = {}
        for member in members:
            new = pascal(member)
            if new == member:
                continue
            clash = (new in members and new != member) or new == owner_final or new in targets
            if clash:
                conflicts.setdefault(member, set()).add(owner)
                continue
            targets[new] = member
            previous = member_map.get(member)
            if previous is not None and previous != new:
                conflicts.setdefault(member, set()).add(owner)
                continue
            member_map[member] = new

    for member, owners in conflicts.items():
        if member in member_map:
            del member_map[member]
        print(f"keep member {member}: collision in {', '.join(sorted(owners))}", file=sys.stderr)

    return type_map, member_map


def apply_identifiers(text, mapping):
    """Replace whole-word identifiers outside string literals."""
    if not mapping:
        return text
    word = re.compile(r"\b(" + "|".join(map(re.escape, sorted(mapping, key=len, reverse=True))) + r")\b")
    out = []
    literal = re.compile(r'@"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\\n])\'')
    last = 0
    for match in literal.finditer(text):
        out.append(word.sub(lambda m: mapping[m.group(1)], text[last:match.start()]))
        out.append(match.group(0))
        last = match.end()
    out.append(word.sub(lambda m: mapping[m.group(1)], text[last:]))
    return "".join(out)


def targets():
    files = [MODELS, OPERATIONS]
    for path in ROOT.glob("*.cs"):
        files.append(path)
    for path in (ROOT / "Test").rglob("*.cs"):
        if "/obj/" in str(path) or "/bin/" in str(path):
            continue
        files.append(path)
    return files


def main():
    check = "--check" in sys.argv[1:]
    model_text = MODELS.read_text()
    type_map, member_map = build_mapping(model_text)
    mapping = dict(member_map)
    for old, new in type_map.items():
        if old in mapping and mapping[old] != new:
            print(f"keep type {old}: also a member name", file=sys.stderr)
            continue
        mapping[old] = new

    changed = []
    for path in targets():
        original = path.read_text()
        updated = apply_identifiers(original, mapping)
        if updated != original:
            changed.append(path)
            if not check:
                path.write_text(updated)

    print(f"types renamed: {len(type_map)}, members renamed: {len(member_map)}, files changed: {len(changed)}")
    if check and changed:
        for path in changed:
            print("  would change " + str(path.relative_to(ROOT)))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
