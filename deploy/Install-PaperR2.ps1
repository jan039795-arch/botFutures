param([switch]$StartTasks)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$build = Join-Path $repo 'artifacts\paper-r2'
$backup = Join-Path $repo 'upgrade-backups\20260907-112501'
$until = [DateTimeOffset]::Parse('2026-09-14T18:00:00Z')
$map = @(
    @{Task='FuturosPaperPortfolioV2'; Runtime='v2-runtime'; State='bot_state.json'},
    @{Task='FuturosOpportunityPaper'; Runtime='dynamic-runtime'; State='opportunity_paper_state.json'},
    @{Task='FuturosEarlyMomentumPaper'; Runtime='early-runtime'; State='early_momentum_state.json'},
    @{Task='FuturosOpportunityScanner'; Runtime='scanner-runtime'; State=$null}
)
foreach ($item in $map) {
    $task = Get-ScheduledTask -TaskName $item.Task
    if ($task.State -ne 'Disabled') { throw "Tarea no detenida: $($item.Task)" }
    if (-not (Test-Path -LiteralPath (Join-Path $backup "$($item.Runtime)\Futuros.Bot.dll"))) { throw 'Falta respaldo de runtime' }
    $dll = Join-Path $repo "$($item.Runtime)\Futuros.Bot.dll"
    if (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {$_.CommandLine -and $_.CommandLine.Contains($dll)}) { throw "Runtime activo: $dll" }
    if ($item.State) {
        $statePath = Join-Path $repo "$($item.Runtime)\data\$($item.State)"
        $oldStatePath = Join-Path $backup "$($item.Runtime)\data\$($item.State)"
        if ((Get-FileHash -LiteralPath $statePath).Hash -ne (Get-FileHash -LiteralPath $oldStatePath).Hash) { throw 'Estado cambió durante mantenimiento' }
    }
}
foreach ($item in $map) {
    $runtime = Join-Path $repo $item.Runtime
    foreach ($file in Get-ChildItem -LiteralPath $build -File | Where-Object {$_.Extension -in @('.dll','.pdb') -or $_.Name -in @('Futuros.Bot.deps.json','Futuros.Bot.runtimeconfig.json')}) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $runtime $file.Name) -Force
    }
    $configPath = Join-Path $runtime 'appsettings.v2.json'
    $config = Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json -AsHashtable
    if ($config.Safety.PaperOnly -ne $true -or $config.Telegram.Required -ne $true) { throw 'Barreras PAPER/Telegram inválidas' }
    $config.PaperUpgrade = @{Version='PAPER-20260907-R2';EndTimeUtc=$until.UtcDateTime.ToString('o')}
    if ($config.OpportunityPaper) {
        $config.OpportunityPaper.MaxDailyLossPercent = 2.0
        $config.OpportunityPaper.MaxSameDirectionPositions = 3
        $config.OpportunityPaper.RequireAligned12hTrend = 1
        $config.OpportunityPaper.MaximumSpreadPercent = 0.10
    }
    if ($config.EarlyMomentum) {
        $config.EarlyMomentum.AtrStopMultiplier = 1.0
        $config.EarlyMomentum.MaximumSpreadPercent = 0.10
        $config.EarlyMomentum.MaxDailyLossPercent = 1.0
    }
    $config | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $configPath -Encoding utf8
    if ($item.State) {
        $statePath = Join-Path $runtime "data\$($item.State)"
        $stateDoc = [System.Text.Json.JsonDocument]::Parse([System.IO.File]::ReadAllText($statePath))
        $balance = $stateDoc.RootElement.GetProperty('Balance').GetDecimal()
        $stateDoc.Dispose()
        $baselinePath = Join-Path $runtime 'data\deployment-baseline-r2.json'
        if (Test-Path -LiteralPath $baselinePath) { throw 'La etapa R2 ya tiene referencia; no se sobrescribe' }
        @{Version='PAPER-20260907-R2';DeployedAtUtc=[DateTime]::UtcNow.ToString('o');EndTimeUtc=$until.UtcDateTime.ToString('o');Balance=$balance;
            StateSha256=(Get-FileHash -LiteralPath $statePath).Hash;ConfigSha256=(Get-FileHash -LiteralPath $configPath).Hash;
            BinarySha256=(Get-FileHash -LiteralPath (Join-Path $runtime 'Futuros.Bot.dll')).Hash;Backup=$backup
        } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $baselinePath -Encoding utf8
    }
    $task = Get-ScheduledTask -TaskName $item.Task
    foreach ($trigger in $task.Triggers) { if ($trigger.EndBoundary) { $trigger.EndBoundary = $until.AddDays(1).UtcDateTime.ToString('yyyy-MM-ddTHH:mm:ssZ') } }
    Set-ScheduledTask -TaskName $item.Task -Trigger $task.Triggers | Out-Null
    Write-Output "INSTALLED $($item.Runtime) SHA256=$((Get-FileHash -LiteralPath (Join-Path $runtime 'Futuros.Bot.dll')).Hash)"
}
if ($StartTasks) {
    foreach ($item in $map) { Enable-ScheduledTask -TaskName $item.Task | Out-Null; Start-ScheduledTask -TaskName $item.Task }
}
