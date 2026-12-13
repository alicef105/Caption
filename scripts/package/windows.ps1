param(
    [ValidateSet("win-x64")]
    [string]$Rid = "win-x64",
    [ValidatePattern('^v?[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version,
    [switch]$RequireInstaller
)

$ErrorActionPreference = "Stop"
$Root = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$Project = Join-Path $Root "iLearn/iLearn.csproj"
if (-not $Version) {
    $Version = ([xml](Get-Content -LiteralPath $Project -Raw -Encoding UTF8)).SelectSingleNode('/Project/PropertyGroup/Version').InnerText
}
$AppVersion = $Version.TrimStart('v')
$Name = "Caption-v$AppVersion-$Rid"
$PackageRoot = Join-Path $Root "artifacts/package"
$ZipPath = Join-Path $PackageRoot "$Name.zip"

$Compiler = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $Compiler) {
    $Compiler = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if ($RequireInstaller -and -not $Compiler) {
    throw "Install Inno Setup 6 or put ISCC.exe on PATH to build the installer."
}

# Publish into a fresh directory so a previous build cannot leak local settings or old DLLs.
$StageRoot = [IO.Path]::GetFullPath((Join-Path $Root "artifacts/publish"))
$Stage = Join-Path $StageRoot ([Guid]::NewGuid().ToString("N"))
$AppDir = Join-Path $Stage "Caption"
New-Item -ItemType Directory -Force -Path $AppDir, $PackageRoot | Out-Null
try {
    dotnet publish $Project -c Release -r $Rid --self-contained true `
        "-p:Version=$AppVersion" -p:DebugType=None -p:PublishSingleFile=false `
        -p:PublishTrimmed=false -o $AppDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

    Compress-Archive -LiteralPath $AppDir -DestinationPath $ZipPath -Force
    Write-Host "Created $ZipPath"
    if ($Compiler) {
        & $Compiler /Qp "/DPublishDir=$AppDir" "/DProductVersion=$AppVersion" `
            "/O$PackageRoot" "/F$Name-setup" (Join-Path $Root "iLearnSetup/build.iss")
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }
        Write-Host "Created $PackageRoot\$Name-setup.exe"
    } else {
        Write-Host "Portable ZIP only. Install Inno Setup 6 to also build the installer."
    }
} finally {
    $stagePath = (Resolve-Path -LiteralPath $Stage).Path
    if ([IO.Path]::GetDirectoryName($stagePath) -eq $StageRoot) {
        Remove-Item -LiteralPath $stagePath -Recurse -Force
    }
}
