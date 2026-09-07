$ErrorActionPreference = 'Stop'

$deployPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryPath = Split-Path -Parent $deployPath
$runtimePath = Join-Path $repositoryPath 'v2-runtime\Futuros.Bot.dll'
$logDirectory = Join-Path $repositoryPath 'run-logs-v2'
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source

if (-not (Test-Path -LiteralPath $runtimePath -PathType Leaf)) {
    throw "No existe el runtime V2 aislado: $runtimePath"
}

New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runTimestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdoutPath = Join-Path $logDirectory "scheduled-paper-v2-$runTimestamp.stdout.log"
$stderrPath = Join-Path $logDirectory "scheduled-paper-v2-$runTimestamp.stderr.log"

& $dotnetPath $runtimePath 'paper-portfolio-v2' 1>> $stdoutPath 2>> $stderrPath
exit $LASTEXITCODE
