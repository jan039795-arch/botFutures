$ErrorActionPreference = 'Stop'

$deployPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryPath = Split-Path -Parent $deployPath
$runtimePath = Join-Path $repositoryPath 'scanner-runtime\Futuros.Bot.dll'
$logDirectory = Join-Path $repositoryPath 'run-logs-scanner'
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source

if (-not (Test-Path -LiteralPath $runtimePath -PathType Leaf)) {
    throw "No existe el runtime aislado del escáner: $runtimePath"
}

New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runTimestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdoutPath = Join-Path $logDirectory "opportunity-scan-$runTimestamp.stdout.log"
$stderrPath = Join-Path $logDirectory "opportunity-scan-$runTimestamp.stderr.log"

& $dotnetPath $runtimePath 'opportunity-scan-v2' '--notify' 1>> $stdoutPath 2>> $stderrPath
exit $LASTEXITCODE
