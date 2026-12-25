param(
    [string] $Version = "0.3.0",
    [string] $RuntimeIdentifier = "win-x64"
)

$ErrorActionPreference = "Stop"
$ProgressPreference    = "SilentlyContinue"

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$artifactsRoot  = Join-Path $repositoryRoot "artifacts"
$packageName    = "UnityRelay-$Version-$RuntimeIdentifier"
$stagingRoot    = Join-Path $artifactsRoot ".offline-staging"
$publishRoot    = Join-Path $stagingRoot $packageName
$archivePath    = Join-Path $artifactsRoot "$packageName.zip"
$checksumPath   = "$archivePath.sha256"
$coplayVersion  = "10.3.0"
$coplayPackage  = Join-Path $env:LOCALAPPDATA "Tristin.MCPManager\packages\com.coplaydev.unity-mcp\$coplayVersion"

if (!(Test-Path -LiteralPath (Join-Path $coplayPackage "package.json")))
{
    throw "Coplay Unity package $coplayVersion is not cached. Connect one Unity project through the Hub, then rebuild."
}

$resolvedArtifacts = [IO.Path]::GetFullPath($artifactsRoot) + [IO.Path]::DirectorySeparatorChar
foreach ($path in @($publishRoot, $archivePath, $checksumPath))
{
    $resolvedPath = [IO.Path]::GetFullPath($path)
    if (!$resolvedPath.StartsWith($resolvedArtifacts, [StringComparison]::OrdinalIgnoreCase))
    {
        throw "Refusing to clean a path outside the artifacts directory: $resolvedPath"
    }

    if (Test-Path -LiteralPath $resolvedPath)
    {
        Remove-Item -LiteralPath $resolvedPath -Recurse -Force
    }
}

New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

dotnet publish (Join-Path $repositoryRoot "src\UnityRelay.UI\UnityRelay.UI.csproj") `
    --configuration Release `
    --runtime $RuntimeIdentifier `
    --self-contained true `
    --output $publishRoot `
    -p:Version=$Version `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0)
{
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# Native dependency symbols are copied even when managed debug output is disabled.
Get-ChildItem -LiteralPath $publishRoot -File -Filter "*.pdb" | Remove-Item

$bundledPackage = Join-Path $publishRoot "packages\com.coplaydev.unity-mcp\$coplayVersion"
New-Item -ItemType Directory -Path (Split-Path -Parent $bundledPackage) -Force | Out-Null
Copy-Item -LiteralPath $coplayPackage -Destination $bundledPackage -Recurse

$serverSitePackages = (& uvx --from "mcpforunityserver==$coplayVersion" python -c "import sysconfig; print(sysconfig.get_paths()['purelib'])" | Select-Object -Last 1).Trim()
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $serverSitePackages))
{
    throw "Unable to resolve the Coplay Server environment through uvx."
}

$serverPython = Join-Path (Split-Path -Parent $serverSitePackages) "..\Scripts\python.exe"
$pythonHome   = (& $serverPython -c "import sys; print(sys.base_prefix)" | Select-Object -Last 1).Trim()
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $pythonHome "python.exe")))
{
    throw "Unable to resolve the Python runtime used by Coplay Server."
}

$bundledPython = Join-Path $publishRoot "runtime\coplay\python"
New-Item -ItemType Directory -Path $bundledPython -Force | Out-Null
# Copy only runtime files and the standard library. Never stage the host's site-packages.
Get-ChildItem -LiteralPath $pythonHome -File |
    Where-Object { $_.Name -in @("python.exe", "LICENSE.txt") -or $_.Extension -eq ".dll" } |
    Copy-Item -Destination $bundledPython
function Copy-RuntimeTree([string] $Source, [string] $Destination, [string[]] $Excluded)
{
    & robocopy.exe $Source $Destination /E /XJ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP /XD $Excluded
    if ($LASTEXITCODE -ge 8)
    {
        throw "Runtime copy failed for $Source (robocopy exit $LASTEXITCODE)."
    }
}
Copy-RuntimeTree (Join-Path $pythonHome "DLLs") (Join-Path $bundledPython "DLLs") @("__pycache__")
Copy-RuntimeTree (Join-Path $pythonHome "Lib") (Join-Path $bundledPython "Lib") @("__pycache__", "site-packages")
Copy-RuntimeTree $serverSitePackages (Join-Path $bundledPython "Lib\site-packages") @("__pycache__", "tests")

Copy-Item -LiteralPath (Join-Path $repositoryRoot "LICENSE") -Destination (Join-Path $publishRoot "LICENSE.txt")
Copy-Item -LiteralPath (Join-Path $repositoryRoot "README.md") -Destination (Join-Path $publishRoot "README.md")
Copy-Item -LiteralPath (Join-Path $repositoryRoot "README.zh-CN.md") -Destination (Join-Path $publishRoot "README.zh-CN.md")
Copy-Item -LiteralPath (Join-Path $repositoryRoot "README.ja.md") -Destination (Join-Path $publishRoot "README.ja.md")
Copy-Item -LiteralPath (Join-Path $repositoryRoot "MCP_AGENT_GUIDE.md") -Destination (Join-Path $publishRoot "MCP_AGENT_GUIDE.md")
New-Item -ItemType Directory -Path (Join-Path $publishRoot "Docs\images") -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repositoryRoot "Docs\images\unity-relay-hero.png") -Destination (Join-Path $publishRoot "Docs\images\unity-relay-hero.png")

Compress-Archive -LiteralPath $publishRoot -DestinationPath $archivePath -CompressionLevel Optimal
$hash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($checksumPath, "$hash  $packageName.zip`n", [Text.UTF8Encoding]::new($false))

Write-Host "Offline package: $archivePath"
Write-Host "SHA-256:        $hash"
