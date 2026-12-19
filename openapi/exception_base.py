#!/usr/bin/env python3
"""Derive the NSwag PandaDocApiException from the hand-written PandaDocException.

One base type lets a caller write catch (PandaDocException) for every PandaDoc
failure. The generated message keeps the status and at most 512 characters of
the body. ToString no longer prepends the full body, so a logged exception does
not copy a whole response (which can hold recipient data) into the log.
"""

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MODELS = ROOT / "Generated" / "PandaDocApi.g.cs"

BASE_OLD = "public partial class PandaDocApiException : System.Exception"
BASE_NEW = "public partial class PandaDocApiException : PandaDocException"
TOSTRING_OLD = """        public override string ToString()
        {
            return string.Format("HTTP Response: \\n\\n{0}\\n\\n{1}", Response, base.ToString());
        }
"""


def main():
    text = MODELS.read_text()
    if BASE_OLD not in text and BASE_NEW not in text:
        print("PandaDocApiException declaration not found", file=sys.stderr)
        return 1
    text = text.replace(BASE_OLD, BASE_NEW)
    text = text.replace(TOSTRING_OLD, "")
    # Fail loudly if NSwag changed its ToString shape: a body-dumping ToString would put recipient data in logs.
    start = text.find("public partial class PandaDocApiException")
    end = text.find("public partial class PandaDocApiException<", start)
    if start < 0 or "HTTP Response:" in text[start:end if end > 0 else len(text)]:
        print("PandaDocApiException.ToString still prints the response body; update TOSTRING_OLD", file=sys.stderr)
        return 1
    MODELS.write_text(text)
    print("PandaDocApiException derives from PandaDocException")
    return 0


if __name__ == "__main__":
    sys.exit(main())
