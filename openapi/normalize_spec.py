#!/usr/bin/env python3
"""Make the PandaDoc OpenAPI document something NSwag can turn into usable C#.

NSwag drops properties when a schema allOfs two or more object $refs (C# has
single inheritance), and it drops oneOfs: the create-document body kept only the template variant,
and document-details recipients became a type that was never generated.
Scalar oneOfs (bool|string|number field values) collapse to the first type.

This rewrites those shapes into single object schemas. Paths are not rewritten;
generate.sh strips the spec's fake "?upload" path suffixes from the generated
URL builder.
"""

import copy
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "openapi" / "openapi.json"
TARGET = ROOT / "openapi" / "openapi.normalized.json"
SCALARS = {"string", "number", "integer", "boolean"}


def ref_name(ref):
    return ref.rsplit("/", 1)[-1]


def is_scalar(schema):
    return (
        isinstance(schema, dict)
        and schema.get("type") in SCALARS
        and "$ref" not in schema
        and "oneOf" not in schema
        and "allOf" not in schema
        and "anyOf" not in schema
    )


def expand(schemas, schema, stack):
    schema = copy.deepcopy(schema)
    if "$ref" in schema:
        name = ref_name(schema["$ref"])
        if name in stack:
            return {"type": "object", "description": schema.get("description", "")}
        return expand(schemas, schemas[name], stack | {name})
    if "allOf" in schema:
        return merge_parts(schemas, schema, schema["allOf"], stack, intersect_required=False)
    if "oneOf" in schema:
        parts = schema["oneOf"]
        if parts and all(is_scalar(part) for part in parts):
            out = {}
            if schema.get("description"):
                out["description"] = schema["description"]
            return out
        return merge_parts(schemas, schema, parts, stack, intersect_required=True)
    if "anyOf" in schema:
        parts = schema["anyOf"]
        if parts and all(is_scalar(part) for part in parts):
            out = {}
            if schema.get("description"):
                out["description"] = schema["description"]
            return out
        return merge_parts(schemas, schema, parts, stack, intersect_required=True)
    return schema


def merge_parts(schemas, schema, parts, stack, intersect_required):
    properties = {}
    required_sets = []
    for part in parts:
        sub = expand(schemas, part, stack)
        for key, value in (sub.get("properties") or {}).items():
            properties.setdefault(key, value)
        required_sets.append(set(sub.get("required") or []))

    out = {"type": "object", "properties": properties}
    if schema.get("description"):
        out["description"] = schema["description"]
    if schema.get("title"):
        out["title"] = schema["title"]
    if required_sets:
        required = set.intersection(*required_sets) if intersect_required else set.union(*required_sets)
        if required:
            out["required"] = [name for name in properties if name in required]
            # Keep required names that are not properties (rare) at the end.
            out["required"] += [name for name in required if name not in properties]
    return out


def flatten_named_schemas(schemas):
    for name in list(schemas):
        schema = schemas[name]
        if not isinstance(schema, dict):
            continue
        needs_allof = "allOf" in schema
        needs_oneof = "oneOf" in schema
        needs_anyof = "anyOf" in schema
        if needs_allof or needs_oneof or needs_anyof:
            schemas[name] = expand(schemas, schema, {name})


def strip_boolean_enums(node):
    """Boolean enums of true/false make NSwag emit `bool.False`, which does not compile."""
    if isinstance(node, dict):
        if node.get("type") == "boolean" and isinstance(node.get("enum"), list):
            if all(isinstance(value, bool) for value in node["enum"]):
                node.pop("enum", None)
        for value in node.values():
            strip_boolean_enums(value)
    elif isinstance(node, list):
        for value in node:
            strip_boolean_enums(value)


def strip_scalar_unions(node):
    if isinstance(node, dict):
        for key in ("oneOf", "anyOf"):
            parts = node.get(key)
            if isinstance(parts, list) and parts and all(is_scalar(part) for part in parts):
                description = node.get("description")
                node.clear()
                if description:
                    node["description"] = description
                return
        for value in node.values():
            strip_scalar_unions(value)
    elif isinstance(node, list):
        for value in node:
            strip_scalar_unions(value)


def mark_freeform_objects(node):
    """Maps with no declared properties become dictionaries instead of object.

    NSwag emits a dictionary only when additionalProperties is a schema. A
    boolean true, or a type of object with nothing else, becomes System.Object.
    """
    if isinstance(node, dict):
        children = list(node.values())
        bare_map = (
            "properties" not in node
            and "allOf" not in node
            and "oneOf" not in node
            and "anyOf" not in node
        )
        additional = node.get("additionalProperties", None)
        if bare_map and (node.get("type") == "object" or additional is True):
            node["type"] = "object"
            if additional is None or additional is True:
                node["additionalProperties"] = {}
        for value in children:
            mark_freeform_objects(value)
    elif isinstance(node, list):
        for value in node:
            mark_freeform_objects(value)


def mark_nullable(node):
    """The live API returns null for fields the spec marks required. Nullable properties deserialize."""
    if isinstance(node, dict):
        properties = node.get("properties")
        if isinstance(properties, dict):
            for prop in properties.values():
                if isinstance(prop, dict):
                    prop["nullable"] = True
        for value in node.values():
            mark_nullable(value)
    elif isinstance(node, list):
        for value in node:
            mark_nullable(value)


def main():
    document = json.loads(SOURCE.read_text())
    schemas = document["components"]["schemas"]
    strip_boolean_enums(document)
    flatten_named_schemas(schemas)
    strip_scalar_unions(document)
    strip_boolean_enums(document)
    mark_freeform_objects(document)
    mark_nullable(document)
    TARGET.write_text(json.dumps(document, indent=2))
    print(f"wrote {TARGET}")


if __name__ == "__main__":
    main()
