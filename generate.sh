#!/usr/bin/env bash
# Regenerate the C# client from the pinned PandaDoc OpenAPI document.
set -euo pipefail
cd "$(dirname "$0")"

export PATH="$PWD/.dotnet:$PATH"
export DOTNET_ROOT="$PWD/.dotnet"
export DOTNET_CLI_HOME="$PWD/.dotnet-home"
export NUGET_PACKAGES="$PWD/.nuget/packages"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

if [[ ! -f openapi/openapi.json ]]; then
  curl -fsSL -o openapi/openapi.json \
    https://raw.githubusercontent.com/PandaDoc/pandadoc-openapi-specification/main/openapi.json
fi

mkdir -p Generated
python3 openapi/sync_rate_limits.py
python3 openapi/normalize_spec.py
dotnet tool restore
dotnet tool run nswag run nswag.json
python3 openapi/fix_generated_urls.py
python3 openapi/fix_query_timestamps.py
python3 openapi/prepare_generated.py
python3 openapi/emit_operations.py
python3 openapi/pascal_case_members.py
python3 openapi/exception_base.py
python3 openapi/audit_attributes.py
dotnet build PandaDocDotNetSDK.sln --nologo
