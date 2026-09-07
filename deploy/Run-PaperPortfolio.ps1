$ErrorActionPreference = 'Stop'

$deployPath = Split-Path -Parent $MyInvocation.MyCommand.Path
$repositoryPath = Split-Path -Parent $deployPath
$projectPath = Join-Path $repositoryPath 'src\Futuros.Bot\Futuros.Bot.csproj'
$logDirectory = Join-Path $repositoryPath 'run-logs'
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source

New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$runTimestamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$stdoutPath = Join-Path $logDirectory "scheduled-paper-$runTimestamp.stdout.log"
$stderrPath = Join-Path $logDirectory "scheduled-paper-$runTimestamp.stderr.log"

$runArguments = @(
    'run',
    '--project', $projectPath,
    '--configuration', 'Release',
    '--no-build',
    '--',
    'paper-portfolio'
)

& $dotnetPath @runArguments 1>> $stdoutPath 2>> $stderrPath
exit $LASTEXITCODE
