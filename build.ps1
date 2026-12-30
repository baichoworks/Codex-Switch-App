param([switch]$Test)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    if ($Test) {
        dotnet run --project tests/Checks.csproj -c Release
        if ($LASTEXITCODE) { throw "Checks failed ($LASTEXITCODE)" }
    }
    dotnet publish CodexSwitch/CodexSwitch.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -o dist
    if ($LASTEXITCODE) { throw "Publish failed ($LASTEXITCODE)" }
    Compress-Archive -LiteralPath ./dist/CodexSwitch.exe,./README.md -DestinationPath ./dist/CodexSwitch-win-x64.zip -Force
    Get-FileHash -Algorithm SHA256 -LiteralPath ./dist/CodexSwitch.exe
} finally {
    Pop-Location
}
