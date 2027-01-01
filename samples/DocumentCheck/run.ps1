#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateNotNullOrEmpty()]
    [string] $PdfPath
)

$ErrorActionPreference = 'Stop'
if ($PSBoundParameters.ContainsKey('PdfPath')) {
    $PdfPath = [IO.Path]::GetFullPath($PdfPath, $PWD.ProviderPath)
    if ([IO.Path]::GetExtension($PdfPath) -ine '.pdf' -or
        (Get-Item -LiteralPath $PdfPath -Force -ErrorAction SilentlyContinue) -or
        -not [IO.Directory]::Exists([IO.Path]::GetDirectoryName($PdfPath))) {
        throw 'Use a new PDF name in an existing directory.'
    }
}

$target = $env:ZiarnoTargetFrameworks
if (!$target) { $target = 'net11.0' }
if ($target -cnotin @('net10.0', 'net11.0')) { throw 'Choose net10.0 or net11.0.' }
$package = $env:ZiarnoPackageVersion
if (!$package -and !(Test-Path -LiteralPath "$PSScriptRoot/../../src/Ziarno/Ziarno.csproj")) { $package = '1.0.0' }
if ($package -and $package -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?\z') {
    throw 'Use an exact Ziarno package version.'
}

# Keep the calling shell's SDK and NuGet settings intact.
function Invoke-DocumentCheck([string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.WorkingDirectory = $PSScriptRoot
    $start.UseShellExecute = $false
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($name in 'NUGET_FALLBACK_PACKAGES','RestoreSources','RestoreAdditionalProjectSources',
            'RestoreFallbackFolders','RestorePackagesPath','DOTNET_CLI_USE_MSBUILD_SERVER') {
        [void] $start.Environment.Remove($name)
    }
    foreach ($setting in $settings.GetEnumerator()) { $start.Environment[$setting.Key] = $setting.Value }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "dotnet exited with code $($process.ExitCode)." }
    }
    finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

$temp = [IO.Directory]::CreateTempSubdirectory('document-check-')
$work = $temp.FullName
try {
    $scratch = [IO.Directory]::CreateDirectory((Join-Path $work 'tmp')).FullName
    $settings = @{
        TMP = $scratch
        TEMP = $scratch
        TMPDIR = $scratch
        DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
        DOTNET_CLI_HOME = "$work/home"
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
        DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
        MSBUILDDISABLENODEREUSE = '1'
        UseSharedCompilation = 'false'
        NUGET_PACKAGES = "$work/packages"
        NUGET_HTTP_CACHE_PATH = "$work/http"
        NUGET_SCRATCH = "$work/scratch"
        NUGET_PLUGINS_CACHE_PATH = "$work/plugins"
    }

    $expected = 'dd3d38e40dc1c6d134e0e645bb220dad7e5530007840dd97c634f42070c16d3d'
    $archive = Join-Path $work 'Skan.nupkg'
    $uri = 'https://github.com/DamianTarnowski/skan/releases/download/v1.0.0/Skan.1.0.0.nupkg'
    Invoke-WebRequest -Uri $uri -OutFile $archive -TimeoutSec 90
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $expected) {
        throw 'Skan 1.0.0 failed SHA-256 verification.'
    }
    $feed = [IO.Directory]::CreateDirectory("$work/feed").FullName
    Move-Item -LiteralPath $archive -Destination (Join-Path $feed 'Skan.1.0.0.nupkg')
    $config = Join-Path $work 'NuGet.Config'
    [IO.File]::WriteAllText($config, @'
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
'@)
    $run = @('run', '--project', "$PSScriptRoot/DocumentCheck.csproj", '-c', 'Release',
        '--no-launch-profile', '--artifacts-path', "$work/build", "--property:RestoreConfigFile=$config",
        "--property:ZiarnoTargetFrameworks=$target")
    if ($package) { $run += "--property:ZiarnoPackageVersion=$package" }
    if ($PdfPath) { $run += @('--', $PdfPath) }
    Invoke-DocumentCheck $run
}
finally {
    $resolved = Get-Item -LiteralPath $work -Force
    $match = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (![string]::Equals($resolved.FullName, $work, $match) -or
        ![string]::Equals($resolved.Parent.FullName, $temp.Parent.FullName, $match) -or
        $resolved.Name -notlike 'document-check-*' -or ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Temporary directory changed. Cleanup stopped.'
    }
    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
}
