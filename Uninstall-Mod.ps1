param(
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"

function Find-GearUpEinsteinDir {
    $candidates = New-Object System.Collections.Generic.List[string]
    $regPaths = @(
        "HKCU:\Software\Valve\Steam",
        "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam",
        "HKLM:\SOFTWARE\Valve\Steam"
    )
    foreach ($rp in $regPaths) {
        if (Test-Path $rp) {
            $props = Get-ItemProperty -Path $rp -ErrorAction SilentlyContinue
            $steamPath = $props.SteamPath
            if (-not $steamPath) { $steamPath = $props.InstallPath }
            if ($steamPath) {
                $steamPath = $steamPath -replace "/", "\"
                $candidates.Add((Join-Path $steamPath "steamapps\common\Gear Up Einstein!"))

                $vdf = Join-Path $steamPath "steamapps\libraryfolders.vdf"
                if (Test-Path -LiteralPath $vdf) {
                    $vdfContent = Get-Content -LiteralPath $vdf -Raw -ErrorAction SilentlyContinue
                    $matches = [regex]::Matches($vdfContent, '"path"\s+"([^"]+)"')
                    foreach ($m in $matches) {
                        $libPath = $m.Groups[1].Value -replace "\\\\", "\"
                        $candidates.Add((Join-Path $libPath "steamapps\common\Gear Up Einstein!"))
                    }
                }
            }
        }
    }

    foreach ($drive in @("C", "D", "E", "F", "G")) {
        $candidates.Add("${drive}:\Program Files (x86)\Steam\steamapps\common\Gear Up Einstein!")
        $candidates.Add("${drive}:\SteamLibrary\steamapps\common\Gear Up Einstein!")
        $candidates.Add("${drive}:\Steam\steamapps\common\Gear Up Einstein!")
    }

    foreach ($dir in $candidates) {
        if ($dir -and (Test-Path -LiteralPath (Join-Path $dir "Gear Up Einstein_Data\Managed"))) {
            return $dir
        }
    }
    return $null
}

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "  《备战吧！爱因斯坦》自由选干员 & 特质 MOD 卸载还原程序" -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan

if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = Find-GearUpEinsteinDir
}

if ([string]::IsNullOrWhiteSpace($GameDir) -or -not (Test-Path -LiteralPath (Join-Path $GameDir "Gear Up Einstein_Data\Managed"))) {
    $GameDir = (Read-Host "未能自动检测到游戏目录，请手动输入游戏根目录").Trim('"').Trim()
}

$dataDir = Join-Path $GameDir "Gear Up Einstein_Data"
$managedDir = Join-Path $dataDir "Managed"
$modDllPath = Join-Path $managedDir "EinsteinFreePickMod.dll"

$running = Get-Process -Name "Gear Up Einstein" -ErrorAction SilentlyContinue
if ($running) {
    throw "检测到游戏正在运行，请先关闭游戏再执行卸载还原！"
}

$saPath = Join-Path $dataDir "ScriptingAssemblies.json"
$saBakPath = Join-Path $dataDir "ScriptingAssemblies.json.vanilla.bak"
$riPath = Join-Path $dataDir "RuntimeInitializeOnLoads.json"
$riBakPath = Join-Path $dataDir "RuntimeInitializeOnLoads.json.vanilla.bak"

if (Test-Path -LiteralPath $saBakPath) {
    Copy-Item -LiteralPath $saBakPath -Destination $saPath -Force
    Remove-Item -LiteralPath $saBakPath -Force
    Write-Host "  -> 已还原原版 ScriptingAssemblies.json" -ForegroundColor Green
}

if (Test-Path -LiteralPath $riBakPath) {
    Copy-Item -LiteralPath $riBakPath -Destination $riPath -Force
    Remove-Item -LiteralPath $riBakPath -Force
    Write-Host "  -> 已还原原版 RuntimeInitializeOnLoads.json" -ForegroundColor Green
}

if (Test-Path -LiteralPath $modDllPath) {
    Remove-Item -LiteralPath $modDllPath -Force
    Write-Host "  -> 已移除 EinsteinFreePickMod.dll" -ForegroundColor Green
}

Write-Host ""
Write-Host "已 100% 还原为游戏纯净原版状态！" -ForegroundColor Green
