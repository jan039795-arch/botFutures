$ErrorActionPreference = 'Stop'

$deployPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryPath = Split-Path -Parent $deployPath
$runtimePath = Join-Path $repositoryPath 'dynamic-runtime\Futuros.Bot.dll'
$logDirectory = Join-Path $repositoryPath 'run-logs-dynamic'
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source

if (-not (Test-Path -LiteralPath $runtimePath -PathType Leaf)) {
    throw "No existe el runtime PAPER dinámico aislado: $runtimePath"
}

New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runTimestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdoutPath = Join-Path $logDirectory "opportunity-paper-$runTimestamp.stdout.log"
$stderrPath = Join-Path $logDirectory "opportunity-paper-$runTimestamp.stderr.log"

& $dotnetPath $runtimePath 'opportunity-paper-v2' 1>> $stdoutPath 2>> $stderrPath
exit $LASTEXITCODE
