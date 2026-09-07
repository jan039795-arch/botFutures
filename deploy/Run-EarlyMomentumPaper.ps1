$ErrorActionPreference = 'Stop'

$deployPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryPath = Split-Path -Parent $deployPath
$runtimePath = Join-Path $repositoryPath 'early-runtime\Futuros.Bot.dll'
$logDirectory = Join-Path $repositoryPath 'run-logs-early'
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source

if (-not (Test-Path -LiteralPath $runtimePath -PathType Leaf)) {
    throw "No existe el runtime PAPER de momentum temprano aislado: $runtimePath"
}

New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runTimestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdoutPath = Join-Path $logDirectory "early-momentum-$runTimestamp.stdout.log"
$stderrPath = Join-Path $logDirectory "early-momentum-$runTimestamp.stderr.log"

& $dotnetPath $runtimePath 'early-momentum-paper-v2' 1>> $stdoutPath 2>> $stderrPath
exit $LASTEXITCODE
