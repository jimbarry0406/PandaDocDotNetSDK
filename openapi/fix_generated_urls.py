#!/usr/bin/env python3
"""Drop fake query suffixes the PandaDoc spec puts in path keys.

The spec uses paths such as /public/v1/documents?upload so two POST operations
can share one real URL. NSwag treats that query as part of the path and then
appends another '?', which produces an invalid URL. The live endpoints do not
use those query flags.
"""

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GENERATED = ROOT / "Generated" / "PandaDocApi.g.cs"


def main():
    text = GENERATED.read_text()
    updated = text.replace("?upload-markdown", "").replace("?upload", "")
    GENERATED.write_text(updated)
    print(f"removed {text.count('?upload') - updated.count('?upload')} '?upload' path suffixes")


if __name__ == "__main__":
    main()
