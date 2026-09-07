$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backup = Join-Path $repo "upgrade-backups\$stamp"
New-Item -ItemType Directory -Path $backup | Out-Null
$tasks = @('FuturosPaperPortfolioV2','FuturosOpportunityPaper','FuturosEarlyMomentumPaper','FuturosOpportunityScanner')
foreach ($name in $tasks) {
    $task = Get-ScheduledTask -TaskName $name -ErrorAction Stop
    Export-ScheduledTask -TaskName $name | Set-Content -LiteralPath (Join-Path $backup "$name.xml")
    Disable-ScheduledTask -TaskName $name | Out-Null
    Stop-ScheduledTask -TaskName $name
}
$runtimeNames = @('v2-runtime','dynamic-runtime','early-runtime','scanner-runtime')
$dlls = @($runtimeNames | ForEach-Object { Join-Path $repo "$_\Futuros.Bot.dll" })
foreach ($process in Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'") {
    foreach ($dll in $dlls) {
        if ($process.CommandLine -and $process.CommandLine.Contains($dll)) {
            Stop-Process -Id $process.ProcessId -ErrorAction SilentlyContinue
        }
    }
}
foreach ($runtime in $runtimeNames) {
    Copy-Item -LiteralPath (Join-Path $repo $runtime) -Destination (Join-Path $backup $runtime) -Recurse
}
Get-ScheduledTask -TaskName $tasks | Select-Object TaskName,State | Format-Table
Write-Output "BACKUP=$backup"
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {$_.CommandLine -like '*Futuros*'} | Select-Object ProcessId,CommandLine | ConvertTo-Json
