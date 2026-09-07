param([switch]$StartTasks)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)).TrimEnd('\')
$map = @(
    @{Task='FuturosPaperPortfolioV2';Runtime='v2-runtime';Section='PaperTrading';Logs='run-logs-v2'},
    @{Task='FuturosOpportunityPaper';Runtime='dynamic-runtime';Section='OpportunityPaper';Logs='run-logs-dynamic'},
    @{Task='FuturosEarlyMomentumPaper';Runtime='early-runtime';Section='EarlyMomentum';Logs='run-logs-early'},
    @{Task='FuturosOpportunityScanner';Runtime='scanner-runtime';Section=$null;Logs='run-logs-scanner'}
)
# Validate ALL targets before moving any data. This script intentionally refuses
# to reset a running bot or a runtime that has not received the tested R2 build.
$builtHash = (Get-FileHash -LiteralPath (Join-Path $repo 'artifacts\paper-r2\Futuros.Bot.dll')).Hash
foreach ($item in $map) {
    $task = Get-ScheduledTask -TaskName $item.Task
    if ($task.State -ne 'Disabled') { throw "Primero detener/deshabilitar $($item.Task)." }
    $dll = Join-Path $repo "$($item.Runtime)\Futuros.Bot.dll"
    if ((Get-FileHash -LiteralPath $dll).Hash -ne $builtHash) { throw "R2 no desplegado: $($item.Runtime)" }
    if (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {$_.CommandLine -and $_.CommandLine.Contains($dll)}) { throw 'Hay un proceso activo; no se resetea' }
    $config = Get-Content -LiteralPath (Join-Path $repo "$($item.Runtime)\appsettings.v2.json") -Raw | ConvertFrom-Json -AsHashtable
    if ($config.Safety.PaperOnly -ne $true -or $config.Telegram.Enabled -ne $true -or $config.Telegram.Required -ne $true) { throw 'PAPER ONLY/Telegram requerido' }
}
$now = [DateTimeOffset]::UtcNow
$until = $now.AddDays(7)
$archive = Join-Path $repo ('upgrade-backups\clean-start-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $archive | Out-Null
foreach ($item in $map) {
    foreach ($relative in @("$($item.Runtime)\data", "$($item.Runtime)\logs", $item.Logs)) {
        $source = [IO.Path]::GetFullPath((Join-Path $repo $relative))
        $destination = [IO.Path]::GetFullPath((Join-Path $archive $relative))
        if (-not $source.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase) -or
            -not $destination.StartsWith($archive + '\', [StringComparison]::OrdinalIgnoreCase) -or $source -eq $repo) { throw 'Ruta fuera de alcance' }
        if (Test-Path -LiteralPath $source) {
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Move-Item -LiteralPath $source -Destination $destination
        }
        New-Item -ItemType Directory -Path $source -Force | Out-Null
    }
    $configPath = Join-Path $repo "$($item.Runtime)\appsettings.v2.json"
    Copy-Item -LiteralPath $configPath -Destination (Join-Path $archive "$($item.Runtime)\appsettings.v2.json")
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
    if ($item.Section) { $config[$item.Section].InitialBalance = 3500 }
    $config.PaperUpgrade = @{Version='PAPER-20260907-R2';EndTimeUtc=$until.UtcDateTime.ToString('o')}
    $config | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $configPath -Encoding utf8
    if ($item.Section) {
        @{Version='PAPER-20260907-R2';DeployedAtUtc=$now.UtcDateTime.ToString('o');EndTimeUtc=$until.UtcDateTime.ToString('o');Balance=3500;
            ResetAuthorized=$true;PreviousDataArchive=$archive;BinarySha256=$builtHash;ConfigSha256=(Get-FileHash -LiteralPath $configPath).Hash
        } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $repo "$($item.Runtime)\data\deployment-baseline-r2.json") -Encoding utf8
    }
    $task = Get-ScheduledTask -TaskName $item.Task
    foreach ($trigger in $task.Triggers) { if ($trigger.EndBoundary) { $trigger.EndBoundary = $until.AddDays(1).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ') } }
    Set-ScheduledTask -TaskName $item.Task -Trigger $task.Triggers | Out-Null
}
Write-Output "RECOVERABLE_ARCHIVE=$archive"
Write-Output "FRESH_PAPER_BALANCE=3500 EACH; END_UTC=$($until.UtcDateTime.ToString('o'))"
if ($StartTasks) {
    foreach ($item in $map) { Enable-ScheduledTask -TaskName $item.Task | Out-Null; Start-ScheduledTask -TaskName $item.Task }
    Get-ScheduledTask -TaskName @($map.Task) | Select-Object TaskName,State | Format-Table
}
