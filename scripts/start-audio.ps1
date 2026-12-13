$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path $PSScriptRoot -Parent
$Application = Join-Path $ProjectRoot "app/Caption.exe"
if (Test-Path -LiteralPath $Application) {
    Start-Process -FilePath $Application -WorkingDirectory (Split-Path $Application -Parent)
    return
}
$Application = Join-Path $ProjectRoot "iLearn/bin/Debug/net8.0/Caption.dll"
if (-not (Test-Path -LiteralPath $Application)) {
    throw "请先使用 .NET 8 SDK 编译 iLearn/iLearn.csproj。"
}
$Dotnet = (Get-Command dotnet -ErrorAction Stop).Source
Start-Process -FilePath $Dotnet -ArgumentList ('"' + $Application + '"') -WorkingDirectory $ProjectRoot -WindowStyle Hidden
