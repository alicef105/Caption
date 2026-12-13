param([string]$Python = "python")
$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path $PSScriptRoot -Parent
$Python = (Get-Command $Python -ErrorAction Stop).Source
$Packages = Join-Path $ProjectRoot ".cloud-deps"
$Requirements = Join-Path $ProjectRoot "iLearn/Speech/requirements-cloud.txt"
& $Python -m pip install --target $Packages --upgrade --no-cache-dir --no-compile -r $Requirements
if ($LASTEXITCODE -ne 0) { throw "云端转写依赖安装失败。" }
foreach ($Folder in @("iLearn/Speech", "app/Speech")) {
    $Target = Join-Path $ProjectRoot $Folder
    if (Test-Path -LiteralPath $Target) {
        @{ PythonPath = $Python; CloudPackages = $Packages } | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $Target "runtime.json")
    }
}
Write-Host "已配置云端转写工具。"
