#!/usr/bin/env python3
"""Emit one input class, one output type, and one attributed method per operation.

NSwag supplies the DTO classes and the HTTP implementations. This file is the
public surface: each method takes a single input object and returns a named
output type. Path, query, header, form, and body members carry [JsonProperty]
and [PandaDocParameter].
"""

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SPEC = ROOT / "openapi" / "openapi.normalized.json"
GENERATED = ROOT / "Generated" / "PandaDocApi.g.cs"
OUTPUT = ROOT / "Generated" / "PandaDocOperations.g.cs"

KEYWORDS = {
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
    "checked", "class", "const", "continue", "decimal", "default", "delegate",
    "do", "double", "else", "enum", "event", "explicit", "extern", "false",
    "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit",
    "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
    "new", "null", "object", "operator", "out", "override", "params", "private",
    "protected", "public", "readonly", "ref", "return", "sbyte", "sealed",
    "short", "sizeof", "stackalloc", "static", "string", "struct", "switch",
    "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked",
    "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
}


def pascal(text):
    parts = re.split(r"[^A-Za-z0-9]+", text)
    name = "".join(part[:1].upper() + part[1:] for part in parts if part)
    if not name:
        name = "Value"
    if name[0].isdigit():
        name = "P" + name
    if name.lower() in KEYWORDS:
        name += "Value"
    return name


def field_name(client_class):
    stem = client_class.removesuffix("Client")
    parts = [part for part in stem.split("_") if part]
    head = parts[0][:1].lower() + parts[0][1:]
    tail = "".join(part[:1].upper() + part[1:] for part in parts[1:])
    return "_" + head + tail


def split_top(text):
    parts = []
    buf = []
    depth = 0
    for char in text:
        if char == "<":
            depth += 1
        elif char == ">":
            depth -= 1
        elif char == "," and depth == 0:
            parts.append("".join(buf).strip())
            buf = []
            continue
        buf.append(char)
    tail = "".join(buf).strip()
    if tail:
        parts.append(tail)
    return parts


def parse_methods(text):
    methods = {}
    current = None
    for line in text.splitlines():
        class_match = re.search(r"\bclass (\w+Client)\b", line)
        if class_match and "class " in line:
            current = class_match.group(1)
        marker = "public virtual async System.Threading.Tasks.Task"
        if marker not in line or current is None:
            continue
        start = line.index(marker) + len(marker)
        if line[start] == "<":
            depth = 0
            ret = []
            for index, char in enumerate(line[start:], start):
                if char == "<":
                    depth += 1
                elif char == ">":
                    depth -= 1
                    if depth == 0:
                        ret = line[start + 1:index]
                        start = index + 1
                        break
            return_type = "".join(ret) if isinstance(ret, str) else ret
        else:
            return_type = "void"
        name = line[start:].split("(", 1)[0].strip()
        params_text = line.split("(", 1)[1].rsplit(")", 1)[0]
        params = []
        for part in split_top(params_text):
            optional = "=" in part
            left = part.split("=", 1)[0].strip()
            param_name = left.split()[-1]
            param_type = left[: left.rfind(param_name)].strip()
            params.append((param_type, param_name, optional))
        methods[name] = (current, return_type, params)
    return methods


def resolve_parameter(document, parameter):
    if "$ref" in parameter:
        name = parameter["$ref"].rsplit("/", 1)[-1]
        return document["components"]["parameters"][name]
    return parameter


def parameter_locations(document, path_item, operation):
    locations = {}
    combined = list(path_item.get("parameters") or []) + list(operation.get("parameters") or [])
    for parameter in combined:
        resolved = resolve_parameter(document, parameter)
        locations[resolved["name"]] = resolved.get("in", "query")
    return locations


def is_multipart(operation):
    content = ((operation.get("requestBody") or {}).get("content")) or {}
    return any("multipart" in key for key in content)


def classify_return(return_type):
    if return_type == "void":
        return "void", None
    if return_type.startswith("System.Collections.Generic.ICollection<") or return_type.startswith("System.Collections.Generic.IEnumerable<"):
        return "collection", return_type
    if return_type.startswith("System.Collections.Generic.IDictionary<"):
        return "map", return_type
    simple = return_type.split(".")[-1].rstrip("?")
    if simple == "FileResponse":
        return "file", return_type
    return "model", simple


def xml_text(value):
    text = " ".join((value or "").split())
    return text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def summary_of(operation):
    summary = xml_text(operation.get("summary") or "")
    if summary and not summary.endswith("."):
        summary += "."
    return summary


def alias_name(method_name):
    """Details{X}Async -> Get{X}Async and Status{X}Async -> Get{X}StatusAsync."""
    stem = method_name.removesuffix("Async")
    if stem.startswith("Details") and len(stem) > len("Details"):
        return "Get" + stem[len("Details"):] + "Async"
    if stem.startswith("Status") and len(stem) > len("Status"):
        return "Get" + stem[len("Status"):] + "StatusAsync"
    return None


def camel(name):
    lowered = name[:1].lower() + name[1:]
    return lowered + "Value" if lowered in KEYWORDS else lowered


def csharp_string(value):
    return value.replace("\\", "\\\\").replace("\"", "\\\"")


METHOD_REMARKS = {
    "CreateDocumentAsync": "Application code creates a template document with CreateDocumentOnceAsync. This method is the wire call.",
    "CreateDocumentFromUploadAsync": "Application code uploads a file with CreateDocumentFromUploadOnceAsync. This method is the wire call.",
    "CreateDocumentFromMarkdownUploadAsync": "Application code uploads markdown with CreateDocumentFromMarkdownUploadOnceAsync. This method is the wire call.",
    "SendDocumentAsync": "Application code sends with SendDocumentOnceAsync. This method is the wire call. An approval step stays on SendDocumentAsync.",
    "CreateManualReminderAsync": "Application code sends a reminder with CreateManualReminderOnceAsync. This method is the wire call.",
    "CreateDocumentSigningSessionAsync": "Application code opens a recipient link with CreateSigningLinkAsync. This method is the wire call.",
}


def emit():
    document = json.loads(SPEC.read_text())
    methods = parse_methods(GENERATED.read_text())
    operations = []
    for path, item in document["paths"].items():
        for http_method, operation in item.items():
            if not isinstance(operation, dict) or "operationId" not in operation:
                continue
            operations.append((http_method, path, operation))

    clients = []
    seen_clients = set()
    lines = [
        "// <auto-generated>",
        "//     Input classes, output wrappers, and attributed operations.",
        "//     Regenerate with ./generate.sh",
        "// </auto-generated>",
        "",
        "#nullable enable",
        "#pragma warning disable CS8618",
        "#pragma warning disable CS8604",
        "#pragma warning disable CS8625",
        "#pragma warning disable CS0612",
        "#pragma warning disable CS0108 // IPandaDocClient restates members it also inherits from IPandaDocDocumentFlow",
        "",
        "namespace PandaDocDotNetSDK",
        "{",
        "",
        "    public partial class PandaDocClient",
        "    {",
        "",
    ]

    method_blocks = []
    interface_lines = []
    input_blocks = []
    output_blocks = []
    used_input_names = set()
    conveniences = []

    for http_method, path, operation in operations:
        operation_id = operation["operationId"]
        method_name = pascal(operation_id) + "Async"
        if method_name not in methods:
            raise SystemExit(f"No generated method for {operation_id} ({method_name})")
        client, return_type, params = methods[method_name]
        if client not in seen_clients:
            seen_clients.add(client)
            clients.append(client)

        prefix = pascal(operation_id)
        input_name = prefix + "Input"
        if input_name in used_input_names:
            input_name = prefix + "RequestInput"
        used_input_names.add(input_name)

        kind, payload = classify_return(return_type)
        if kind == "model":
            output_name = payload
        else:
            output_name = prefix + "Output"

        locations = parameter_locations(document, item, operation)
        multipart = is_multipart(operation)
        real_path = path.split("?", 1)[0]
        call_args = []
        properties = []
        used_props = set()

        for param_type, param_name, _optional in params:
            if param_name == "cancellationToken":
                call_args.append("cancellationToken")
                continue
            if param_name in locations:
                location = locations[param_name]
                wire = param_name
            elif multipart:
                location = "form"
                wire = param_name
            elif "{" + param_name + "}" in path:
                location = "path"
                wire = param_name
            elif param_name == "body":
                location = "body"
                wire = "body"
            else:
                raise SystemExit(f"{operation_id} parameter '{param_name}' has no spec location")
            prop = pascal(wire if location != "body" else "body")
            if prop in used_props:
                prop = prop + "Value"
            used_props.add(prop)
            properties.append((location, wire, param_type, prop))
            call_args.append("input." + prop)

        input_blocks.append(render_input(input_name, properties))
        if kind == "collection":
            output_blocks.append(render_collection_output(output_name, payload))
        elif kind == "map":
            output_blocks.append(render_map_output(output_name, payload))
        elif kind == "file":
            output_blocks.append(render_file_output(output_name))
        elif kind == "void":
            output_blocks.append(render_empty_output(output_name))

        remark = METHOD_REMARKS.get(method_name)
        summary = summary_of(operation)
        doc = (summary + " " + xml_text(remark)).strip() if remark else summary
        alias = alias_name(method_name)
        path_props = [entry for entry in properties if entry[0] == "path"]
        optional_rest = all(entry[2].endswith("?") for entry in properties if entry[0] != "path")
        path_only = 0 < len(path_props) <= 2 and optional_rest and all(entry[2].rstrip("?") == "string" for entry in path_props)
        conveniences.append((method_name, alias, input_name, output_name, doc, path_props if path_only else None, http_method.upper(), real_path))
        method_blocks.append(render_method(
            http_method.upper(),
            real_path,
            method_name,
            input_name,
            output_name,
            field_name(client),
            call_args,
            kind,
            doc,
            hidden=alias is not None,
        ))
        if doc:
            interface_lines.append(f"        /// <summary>{doc}</summary>")
        if alias is not None:
            interface_lines.append(f"        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]")
        interface_lines.append(
            f"        System.Threading.Tasks.Task<{output_name}> {method_name}({input_name} input, System.Threading.CancellationToken cancellationToken = default);"
        )

    for client in clients:
        lines.append(f"        private readonly {client} {field_name(client)};")
    lines.append("")
    lines.append("        public PandaDocClient(System.Net.Http.HttpClient httpClient)")
    lines.append("        {")
    lines.append("            if (httpClient == null)")
    lines.append("            {")
    lines.append('                throw new System.ArgumentNullException(nameof(httpClient));')
    lines.append("            }")
    lines.append("")
    lines.append("            if (httpClient.Timeout != System.Threading.Timeout.InfiniteTimeSpan)")
    lines.append("            {")
    lines.append('                throw new System.InvalidOperationException("HttpClient.Timeout must be InfiniteTimeSpan. Attempt and overall timeouts come from PandaDocClientOptions, so a finite HttpClient.Timeout cannot cancel the retry loop.");')
    lines.append("            }")
    lines.append("")
    lines.append("            _http = httpClient;")
    for client in clients:
        lines.append(f"            {field_name(client)} = new {client}(httpClient);")
    lines.append("        }")
    lines.append("")
    lines.append("        private readonly System.Net.Http.HttpClient _http;")
    lines.append("")
    lines.append("        /// <summary>Points every operation at another API root. It must be an absolute https URL (http only for localhost).</summary>")
    lines.append("        public void UseBaseUrl(string baseUrl)")
    lines.append("        {")
    lines.append("            baseUrl = RequireBaseUrl(baseUrl);")
    for client in clients:
        lines.append(f"            {field_name(client)}.BaseUrl = baseUrl;")
    lines.append("        }")
    lines.append("")
    for block in method_blocks:
        lines.extend(block)
    declared = {entry[0] for entry in conveniences}
    convenience_class, convenience_interface = render_conveniences(conveniences, declared)
    lines.extend(convenience_class)
    interface_lines.extend(convenience_interface)
    lines.append("    }")
    lines.append("")
    lines.append("    public partial interface IPandaDocClient")
    lines.append("    {")
    lines.append("")
    for signature in interface_lines:
        lines.append(signature)
        lines.append("")
    lines.append("    }")
    lines.append("")
    for block in input_blocks:
        lines.extend(block)
    for block in output_blocks:
        lines.extend(block)
    lines.append("}")
    lines.append("")
    OUTPUT.write_text("\n".join(lines))
    print(f"wrote {len(operations)} operations to {OUTPUT}")


def render_input(name, properties):
    lines = [f"    public partial class {name}", "    {", ""]
    if not properties:
        lines.append("    }")
        lines.append("")
        return lines
    for location, wire, param_type, prop in properties:
        if name == "ListDocumentsInput" and prop == "Status":
            lines.append("        /// <summary>Numeric list filter. Map a document status with PandaDocListStatus.For.</summary>")
        lines.append(f'        [PandaDocParameter("{csharp_string(location)}", "{csharp_string(wire)}")]')
        lines.append(f'        [Newtonsoft.Json.JsonProperty("{csharp_string(wire)}")]')
        lines.append(f"        public {param_type} {prop} {{ get; set; }}")
        lines.append("")
    lines.append("    }")
    lines.append("")
    return lines


def render_collection_output(name, item_type):
    return [
        f"    public partial class {name}",
        "    {",
        "",
        '        [Newtonsoft.Json.JsonProperty("items")]',
        f"        public {item_type}? Items {{ get; set; }}",
        "",
        "    }",
        "",
    ]


def render_map_output(name, map_type):
    return [
        f"    public partial class {name}",
        "    {",
        "",
        '        [Newtonsoft.Json.JsonProperty("value")]',
        f"        public {map_type}? Value {{ get; set; }}",
        "",
        "    }",
        "",
    ]


def render_file_output(name):
    return [
        f"    public partial class {name}",
        "    {",
        "",
        '        [Newtonsoft.Json.JsonProperty("statusCode")]',
        "        public int StatusCode { get; set; }",
        "",
        '        [Newtonsoft.Json.JsonProperty("contentType")]',
        "        public string? ContentType { get; set; }",
        "",
        '        [Newtonsoft.Json.JsonProperty("content")]',
        "        public byte[]? Content { get; set; }",
        "",
        "    }",
        "",
    ]


def render_empty_output(name):
    return [
        f"    public partial class {name}",
        "    {",
        "    }",
        "",
    ]


def render_method(http_method, path, method_name, input_name, output_name, field, call_args, kind, doc=None, hidden=False):
    joined = ", ".join(call_args)
    lines = []
    if doc:
        lines.append(f"        /// <summary>{doc}</summary>")
    lines.append(f"        /// <remarks><c>{http_method} {xml_text(path)}</c></remarks>")
    if hidden:
        lines.append("        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]")
    lines.extend([
        f'        [PandaDocOperation("{http_method}", "{csharp_string(path)}")]',
        f"        public async System.Threading.Tasks.Task<{output_name}> {method_name}({input_name} input, System.Threading.CancellationToken cancellationToken = default)",
        "        {",
        "            if (input == null)",
        "            {",
        "                throw new System.ArgumentNullException(nameof(input));",
        "            }",
        "",
        f'            using (PandaDocCall.Enter("{http_method}", "{csharp_string(path)}"))',
        "            {",
    ])
    body_start = len(lines)
    invocation = f"await {field}.{method_name}({joined}).ConfigureAwait(false)"
    if kind == "model":
        lines.append(f"                return {invocation};")
    elif kind == "void":
        lines.append(f"                {invocation};")
        lines.append(f"                return new {output_name}();")
    elif kind == "collection":
        lines.append(f"                return new {output_name}")
        lines.append("                {")
        lines.append(f"                    Items = {invocation}")
        lines.append("                };")
    elif kind == "map":
        lines.append(f"                return new {output_name}")
        lines.append("                {")
        lines.append(f"                    Value = {invocation}")
        lines.append("                };")
    elif kind == "file":
        lines.append(f"                var file = {invocation};")
        lines.append("                using (file)")
        lines.append("                {")
        lines.append("                    var content = await ReadDownloadAsync(file.Stream, cancellationToken).ConfigureAwait(false);")
        lines.append("                    string? contentType = null;")
        lines.append('                    if (file.Headers != null && file.Headers.TryGetValue("Content-Type", out var contentTypes))')
        lines.append("                    {")
        lines.append("                        contentType = System.Linq.Enumerable.FirstOrDefault(contentTypes);")
        lines.append("                    }")
        lines.append(f"                    return new {output_name}")
        lines.append("                    {")
        lines.append("                        StatusCode = file.StatusCode,")
        lines.append("                        ContentType = contentType,")
        lines.append("                        Content = content")
        lines.append("                    };")
        lines.append("                }")
    # Record the HTTP method on a PandaDoc error without catching it (the filter returns false), so
    # PandaDocOutcome.IsRetryable can tell an idempotent read from a write that may have happened.
    body = ["    " + line if line else line for line in lines[body_start:]]
    del lines[body_start:]
    lines.append("                try")
    lines.append("                {")
    lines.extend(body)
    lines.append("                }")
    lines.append(f'                catch (System.Exception error) when (PandaDocOutcome.NoteMethod(error, "{http_method}"))')
    lines.append("                {")
    lines.append("                    throw;")
    lines.append("                }")
    lines.append("            }")
    lines.append("        }")
    lines.append("")
    return lines


def render_conveniences(conveniences, declared):
    """Get-named aliases for Details/Status operations, and string-id overloads for path-only operations."""
    class_lines = []
    interface_lines = []
    names = set(declared)
    for method_name, alias, input_name, output_name, doc, path_props, http_method, path in conveniences:
        targets = [method_name]
        if alias is not None and alias not in names:
            names.add(alias)
            targets.append(alias)
            summary = doc or ""
            class_lines.extend([
                f"        /// <summary>{summary}</summary>",
                f"        /// <remarks><c>{http_method} {xml_text(path)}</c></remarks>",
                f"        public System.Threading.Tasks.Task<{output_name}> {alias}({input_name} input, System.Threading.CancellationToken cancellationToken = default)",
                "        {",
                f"            return {method_name}(input, cancellationToken);",
                "        }",
                "",
            ])
            if summary:
                interface_lines.append(f"        /// <summary>{summary}</summary>")
            interface_lines.append(f"        System.Threading.Tasks.Task<{output_name}> {alias}({input_name} input, System.Threading.CancellationToken cancellationToken = default);")
        if path_props is None:
            continue
        public_name = targets[-1]
        params = [(camel(prop), prop) for _location, _wire, _type, prop in path_props]
        signature = ", ".join(f"string {arg}" for arg, _prop in params)
        assigns = ", ".join(f"{prop} = {arg}" for arg, prop in params)
        param_docs = [f'        /// <param name="{arg}">The <c>{wire}</c> path value.</param>' for (arg, _prop), (_l, wire, _t, _p) in zip(params, path_props)]
        class_lines.append(f"        /// <summary>{doc or ''}</summary>")
        class_lines.extend(param_docs)
        class_lines.append('        /// <param name="cancellationToken">Cancels the call.</param>')
        class_lines.append(f"        /// <remarks><c>{http_method} {xml_text(path)}</c></remarks>")
        class_lines.append(f"        public System.Threading.Tasks.Task<{output_name}> {public_name}({signature}, System.Threading.CancellationToken cancellationToken = default)")
        class_lines.append("        {")
        for arg, _prop in params:
            class_lines.append(f"            if (string.IsNullOrWhiteSpace({arg}))")
            class_lines.append("            {")
            class_lines.append(f'                throw new System.ArgumentException("{arg} is required.", nameof({arg}));')
            class_lines.append("            }")
            class_lines.append("")
        class_lines.append(f"            return {method_name}(new {input_name} {{ {assigns} }}, cancellationToken);")
        class_lines.append("        }")
        class_lines.append("")
        if doc:
            interface_lines.append(f"        /// <summary>{doc}</summary>")
        interface_lines.append(f"        System.Threading.Tasks.Task<{output_name}> {public_name}({signature}, System.Threading.CancellationToken cancellationToken = default);")
    return class_lines, interface_lines


if __name__ == "__main__":
    emit()
