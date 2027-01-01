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
if ($package -and $package -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+([.-][0-9A-Za-z]+)*)?\z') {
    throw 'Use an exact Ziarno package version.'
}

# Give each child its own environment so the calling shell keeps its original settings.
function Invoke-DocumentCheckCommand([string] $Tool, [string[]] $Arguments, [string] $Directory = $PSScriptRoot, [switch] $ReadOutput) {
    $start = [Diagnostics.ProcessStartInfo]::new($Tool)
    $start.WorkingDirectory = $Directory
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $ReadOutput.IsPresent
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($name in 'NUGET_FALLBACK_PACKAGES','RestoreSources','RestoreAdditionalProjectSources',
            'RestoreFallbackFolders','RestorePackagesPath','DOTNET_CLI_USE_MSBUILD_SERVER') {
        [void] $start.Environment.Remove($name)
    }
    foreach ($setting in $settings.GetEnumerator()) { $start.Environment[$setting.Key] = $setting.Value }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if ($ReadOutput) { $text = $process.StandardOutput.ReadToEnd() }
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw "$Tool exited with code $($process.ExitCode)." }
        if ($ReadOutput) { $text.Trim() }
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

    $version = '0.1.0-preview.2'
    $commit = '6ec6cd41ee05675de5b42842002256ea17acc0be'
    $checkout = Join-Path $work 'skan'
    Invoke-DocumentCheckCommand git @('clone', '--quiet', '--no-checkout', '--depth', '1',
        '--branch', "v$version", 'https://github.com/DamianTarnowski/skan.git', $checkout)
    $actual = Invoke-DocumentCheckCommand git @('rev-parse', '--verify', 'HEAD') $checkout -ReadOutput
    if ($actual -cne $commit) { throw 'The Skan tag differs from the expected commit.' }
    Invoke-DocumentCheckCommand git @('checkout', '--quiet', '--detach', $commit) $checkout

    $feed = [IO.Directory]::CreateDirectory("$work/feed").FullName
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
    Invoke-DocumentCheckCommand dotnet @('pack', 'src/Skan/Skan.csproj', '-c', 'Release',
        '-o', $feed, '--nologo', "--property:RestoreConfigFile=$config") $checkout
    if ((Get-Item -LiteralPath "$feed/Skan.$version.nupkg").Length -eq 0) { throw 'Empty Skan package.' }

    $run = @('run', '--project', "$PSScriptRoot/DocumentCheck.csproj", '-c', 'Release',
        '--no-launch-profile', '--artifacts-path', "$work/build", "--property:RestoreConfigFile=$config",
        "--property:ZiarnoTargetFrameworks=$target")
    if ($package) { $run += "--property:ZiarnoPackageVersion=$package" }
    if ($PdfPath) { $run += @('--', $PdfPath) }
    Invoke-DocumentCheckCommand dotnet $run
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
