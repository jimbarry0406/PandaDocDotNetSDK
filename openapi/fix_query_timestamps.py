#!/usr/bin/env python3
"""Write query timestamps as UTC instants.

NSwag emits DateTimeOffset.ToString("s"), which drops the offset. A 00:00
value in a negative offset would then be sent as 00:00 with no zone.
"""

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GENERATED = ROOT / "Generated" / "PandaDocApi.g.cs"
PATTERN = re.compile(
    r"([A-Za-z0-9_\.]+)\.ToString\(\"s\", System\.Globalization\.CultureInfo\.InvariantCulture\)"
)


def main():
    text = GENERATED.read_text()
    updated, count = PATTERN.subn(r"PandaDocTime.Query(\1)", text)
    if count == 0 and "PandaDocTime.Query(" not in text:
        raise SystemExit("query timestamps were not rewritten")
    GENERATED.write_text(updated)
    print(f"rewrote {count} query timestamps to UTC")


if __name__ == "__main__":
    main()
