#!/bin/sh
# Only the verified Skan archive goes into the temporary feed.
set -eu
export LC_ALL=C
umask 077
fail() { printf '%s\n' "$1" >&2; exit 1; }
if [ "$#" -gt 1 ]; then fail "Usage: sh run.sh [new-file.pdf]"; fi
if [ "$#" -eq 1 ]; then
    case "$1" in
        *.[pP][dD][fF]) ;;
        *) fail "Pass a path ending in .pdf." ;;
    esac
    case "$1" in /*) ;; *) set -- "$PWD/$1" ;; esac
    if [ -e "$1" ] || [ -L "$1" ] || [ ! -d "$(dirname -- "$1")" ]; then
        fail "Use a new PDF name in an existing directory."
    fi
fi

target=${ZiarnoTargetFrameworks:-net11.0}
case "$target" in net10.0|net11.0) ;; *) fail "Choose net10.0 or net11.0." ;; esac
package=${ZiarnoPackageVersion:-}
if [ -n "$package" ]; then
    case "$package" in *[!0-9A-Za-z.-]*) fail "Invalid Ziarno package version." ;; esac
    printf '%s\n' "$package" | LC_ALL=C grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?$' ||
        fail "Use an exact Ziarno package version."
fi

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
if [ -z "$package" ] && [ ! -f "$here/../../src/Ziarno/Ziarno.csproj" ]; then package=1.0.0; fi
work=$(CDPATH= cd -- "${TMPDIR:-/tmp}" && mktemp -d "$PWD/document-check.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT
trap 'exit 1' HUP INT TERM
mkdir "$work/tmp"
unset NUGET_FALLBACK_PACKAGES RestoreSources RestoreAdditionalProjectSources RestoreFallbackFolders RestorePackagesPath DOTNET_CLI_USE_MSBUILD_SERVER
export DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1
export TMPDIR="$work/tmp" DOTNET_CLI_HOME="$work/home" DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false DOTNET_GENERATE_ASPNET_CERTIFICATE=false
export DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true MSBUILDDISABLENODEREUSE=1 UseSharedCompilation=false
export NUGET_PACKAGES="$work/packages" NUGET_HTTP_CACHE_PATH="$work/http"
export NUGET_SCRATCH="$work/scratch" NUGET_PLUGINS_CACHE_PATH="$work/plugins"

expected=8e4bfd8595dc36cb6c6ae7ebed0906b2ff319f26bebc942c0f845f3209d3fd07
curl --disable --fail --silent --show-error --location --proto '=https' --proto-redir '=https' \
    --max-time 90 --output "$work/Skan.nupkg" \
    https://github.com/DamianTarnowski/skan/releases/download/v1.1.0/Skan.1.1.0.nupkg
if command -v sha256sum >/dev/null 2>&1; then
    actual=$(sha256sum < "$work/Skan.nupkg")
else
    actual=$(shasum -a 256 < "$work/Skan.nupkg")
fi
[ "${actual%% *}" = "$expected" ] || fail "Skan 1.1.0 failed SHA-256 verification."
mkdir "$work/feed"
mv "$work/Skan.nupkg" "$work/feed/Skan.1.1.0.nupkg"
cat > "$work/NuGet.Config" <<'XML'
<configuration>
  <packageSources>
    <clear />
    <add key="release" value="./feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="release"><package pattern="Skan" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
  <disabledPackageSources><clear /></disabledPackageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
</configuration>
XML
if [ "$#" -gt 0 ]; then set -- -- "$@"; fi
if [ -n "$package" ]; then set -- "--property:ZiarnoPackageVersion=$package" "$@"; fi
cd "$here"
dotnet run --project "$here/DocumentCheck.csproj" -c Release --no-launch-profile \
    --artifacts-path "$work/build" --property:RestoreConfigFile="$work/NuGet.Config" \
    --property:ZiarnoTargetFrameworks="$target" "$@"
