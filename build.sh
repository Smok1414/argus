#!/usr/bin/env bash
# Build argus in Release and print only errors/warnings summary.
set -o pipefail
cd "$(dirname "$0")/src/Argus" || exit 1
dotnet build -c Release --nologo -v q 2>&1 | grep -E " error | warning CS|rror\(s\)|Ошибок|шибок" | sed -E 's/ \[.*//' | sort -u | head -40
