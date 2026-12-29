#!/bin/sh
# Builds the mod into Mod/Assemblies, prints only problems, and fails when the build fails.
cd "$(dirname "$0")/.." || exit 1
out=$(DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "/c/Program Files/dotnet/dotnet.exe" build Source/RimCoop/RimCoop.csproj -c Release -v minimal 2>&1); code=$?
echo "$out" | grep -E 'error|warning|错误|警告' | sed 's/\[D:.*//' | sort -u | cut -c1-260
exit $code
