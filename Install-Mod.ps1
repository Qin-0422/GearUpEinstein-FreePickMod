param(
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"

function Find-GearUpEinsteinDir {
    $candidates = New-Object System.Collections.Generic.List[string]

    # 1. Read Steam install path from Windows Registry and parse libraryfolders.vdf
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

    # 2. Check common default Steam locations across drives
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
Write-Host "  《备战吧！爱因斯坦》自由选择干员 & 特质 MOD 安装程序" -ForegroundColor Cyan
Write-Host "  (支持单机 & 好友全员安装联机帧同步)" -ForegroundColor Cyan
Write-Host "=====================================================" -ForegroundColor Cyan

if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = Find-GearUpEinsteinDir
}

if ([string]::IsNullOrWhiteSpace($GameDir) -or -not (Test-Path -LiteralPath (Join-Path $GameDir "Gear Up Einstein_Data\Managed"))) {
    Write-Host "未能自动检测到游戏目录，请手动输入《备战吧！爱因斯坦》的本地安装路径" -ForegroundColor Yellow
    Write-Host "例如: D:\SteamLibrary\steamapps\common\Gear Up Einstein!" -ForegroundColor DarkGray
    $GameDir = (Read-Host "请输入游戏根目录").Trim('"').Trim()
}

$dataDir = Join-Path $GameDir "Gear Up Einstein_Data"
$managedDir = Join-Path $dataDir "Managed"
$csPath = Join-Path $PSScriptRoot "EinsteinFreePickMod.cs"
$modDllName = "EinsteinFreePickMod.dll"
$localDllPath = Join-Path $PSScriptRoot $modDllName
$outDllPath = Join-Path $managedDir $modDllName

if (-not (Test-Path -LiteralPath $managedDir)) {
    throw "未找到游戏目录: $managedDir ，请检查游戏安装路径是否正确。"
}
Write-Host "已定位游戏目录: $GameDir" -ForegroundColor Green

$running = Get-Process -Name "Gear Up Einstein" -ErrorAction SilentlyContinue
if ($running) {
    throw "检测到游戏《备战吧！爱因斯坦》正在运行，请先关闭游戏再执行安装脚本！"
}

# 1. 查找 dotnet SDK 的 Roslyn csc.dll 进行实时编译；若无 SDK 则使用预编译 DLL
$dotnetExe = $null
$cmdDotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmdDotnet) {
    $dotnetExe = $cmdDotnet.Source
} elseif (Test-Path "C:\Program Files\dotnet\dotnet.exe") {
    $dotnetExe = "C:\Program Files\dotnet\dotnet.exe"
}

$cscDll = $null
if ($dotnetExe) {
    $dotnetRoot = Split-Path -Parent $dotnetExe
    $sdkDir = Join-Path $dotnetRoot "sdk"
    if (Test-Path -LiteralPath $sdkDir) {
        $foundCsc = Get-ChildItem -LiteralPath $sdkDir -Filter "csc.dll" -Recurse -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($foundCsc) {
            $cscDll = $foundCsc.FullName
        }
    }
}

if ($dotnetExe -and $cscDll -and (Test-Path -LiteralPath $csPath)) {
    Write-Host "[1/3] 正在编译 C# 源码 EinsteinFreePickMod.cs ..." -ForegroundColor Yellow

    $refDllNames = @(
        "mscorlib.dll",
        "System.dll",
        "System.Core.dll",
        "netstandard.dll",
        "0Harmony.dll",
        "UnityEngine.dll",
        "UnityEngine.CoreModule.dll",
        "UnityEngine.IMGUIModule.dll",
        "UnityEngine.TextRenderingModule.dll",
        "UnityEngine.UI.dll",
        "UnityEngine.UIModule.dll",
        "Unity.InputSystem.dll",
        "Unity.Entities.dll",
        "Unity.Collections.dll",
        "Unity.Mathematics.dll",
        "UnityEngineX.dll",
        "UnityX.FixMath.dll",
        "CCC.Core.dll",
        "CCC.UI.dll",
        "Simulation.Core.dll",
        "SimulationIO.dll",
        "Simulation.Game.Data.dll",
        "Simulation.Game.dll",
        "Game.Authoring.dll",
        "Game.dll"
    )

    $cscArgs = @(
        "exec",
        $cscDll,
        "-nologo",
        "-nostdlib",
        "-noconfig",
        "-target:library",
        "-optimize+",
        "-langversion:latest",
        "-out:$localDllPath"
    )

    foreach ($dll in $refDllNames) {
        $fullRef = Join-Path $managedDir $dll
        if (-not (Test-Path -LiteralPath $fullRef)) {
            throw "缺少游戏依赖程序集: $fullRef"
        }
        $cscArgs += "-r:$fullRef"
    }
    $cscArgs += $csPath

    & $dotnetExe @cscArgs
    if ($LASTEXITCODE -ne 0) {
        throw "EinsteinFreePickMod.cs 编译失败 (退出码: $LASTEXITCODE)。"
    }

    Write-Host "  -> 编译完成: $localDllPath" -ForegroundColor Green
} elseif (-not (Test-Path -LiteralPath $localDllPath)) {
    throw "未找到 .NET SDK 编译器，且本地不存在预编译的 $localDllPath 。"
} else {
    Write-Host "[1/3] 使用预编译的 $localDllPath ..." -ForegroundColor Yellow
}

Write-Host "[2/3] 正在部署 EinsteinFreePickMod.dll 到游戏目录..." -ForegroundColor Yellow
$dllExistedBefore = Test-Path -LiteralPath $outDllPath
Copy-Item -LiteralPath $localDllPath -Destination $outDllPath -Force
Write-Host "  -> 已部署: $outDllPath" -ForegroundColor Green

Write-Host "[3/3] 正在备份原版配置并注册 Unity 启动入口..." -ForegroundColor Yellow

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$saPath = Join-Path $dataDir "ScriptingAssemblies.json"
$saBakPath = Join-Path $dataDir "ScriptingAssemblies.json.vanilla.bak"
$riPath = Join-Path $dataDir "RuntimeInitializeOnLoads.json"
$riBakPath = Join-Path $dataDir "RuntimeInitializeOnLoads.json.vanilla.bak"

try {
    if (-not (Test-Path -LiteralPath $saBakPath)) {
        Copy-Item -LiteralPath $saPath -Destination $saBakPath -Force
        Write-Host "  -> 已创建原版备份: ScriptingAssemblies.json.vanilla.bak" -ForegroundColor DarkGray
    }
    if (-not (Test-Path -LiteralPath $riBakPath)) {
        Copy-Item -LiteralPath $riPath -Destination $riBakPath -Force
        Write-Host "  -> 已创建原版备份: RuntimeInitializeOnLoads.json.vanilla.bak" -ForegroundColor DarkGray
    }

    # 更新 ScriptingAssemblies.json (使用 PowerShell 原生 JSON 解析，零外部 DLL 依赖，无 BOM UTF-8 紧凑格式)
    $saRaw = [System.IO.File]::ReadAllText($saPath, $utf8NoBom)
    $saObj = $saRaw | ConvertFrom-Json
    $namesList = New-Object System.Collections.Generic.List[string]
    $typesList = New-Object System.Collections.Generic.List[int]
    foreach ($n in $saObj.names) { $namesList.Add([string]$n) }
    foreach ($t in $saObj.types) { $typesList.Add([int]$t) }

    if (-not $namesList.Contains($modDllName)) {
        $namesList.Add($modDllName)
        $typesList.Add(16)
        $saNewObj = [ordered]@{
            names = $namesList.ToArray()
            types = $typesList.ToArray()
        }
        $saOut = $saNewObj | ConvertTo-Json -Compress -Depth 20
        [System.IO.File]::WriteAllText($saPath, $saOut, $utf8NoBom)
        Write-Host "  -> 已注册程序集到 ScriptingAssemblies.json" -ForegroundColor Green
    } else {
        Write-Host "  -> ScriptingAssemblies.json 已包含注册项，无需重复添加" -ForegroundColor Green
    }

    # 更新 RuntimeInitializeOnLoads.json (使用 PowerShell 原生 JSON 解析，无 BOM UTF-8 紧凑格式)
    $riRaw = [System.IO.File]::ReadAllText($riPath, $utf8NoBom)
    $riObj = $riRaw | ConvertFrom-Json
    $rootList = New-Object System.Collections.ArrayList
    $alreadyInRi = $false
    foreach ($entry in $riObj.root) {
        [void]$rootList.Add($entry)
        if ([string]$entry.assemblyName -eq "EinsteinFreePickMod" -and
            [string]$entry.className -eq "FreePickBootstrap") {
            $alreadyInRi = $true
        }
    }

    if (-not $alreadyInRi) {
        $newEntry = [ordered]@{
            assemblyName = "EinsteinFreePickMod"
            nameSpace    = "EinsteinFreePickMod"
            className    = "FreePickBootstrap"
            methodName   = "Init"
            loadTypes    = 0
            isUnityClass = $false
        }
        [void]$rootList.Add($newEntry)
        $riNewObj = [ordered]@{
            root = $rootList.ToArray()
        }
        $riOut = $riNewObj | ConvertTo-Json -Compress -Depth 20
        [System.IO.File]::WriteAllText($riPath, $riOut, $utf8NoBom)
        Write-Host "  -> 已注册启动钩子到 RuntimeInitializeOnLoads.json" -ForegroundColor Green
    } else {
        Write-Host "  -> RuntimeInitializeOnLoads.json 已包含启动项，无需重复添加" -ForegroundColor Green
    }
}
catch {
    Write-Host "注册启动配置时发生错误，正在回滚本次修改..." -ForegroundColor Red
    if (-not $dllExistedBefore -and (Test-Path -LiteralPath $outDllPath)) {
        Remove-Item -LiteralPath $outDllPath -Force -ErrorAction SilentlyContinue
    }
    throw
}

Write-Host ""
Write-Host "=====================================================" -ForegroundColor Green
Write-Host "  安装成功！未修改任何原版 EXE / DLL 文件。" -ForegroundColor Green
Write-Host "  使用方法：" -ForegroundColor White
Write-Host "  1. 从 Steam 正常启动《备战吧！爱因斯坦》；" -ForegroundColor White
Write-Host "     （如与好友联机合作，请所有玩家都运行本安装脚本）" -ForegroundColor White
Write-Host "  2. 每次转换时代进入【选择干员】界面时，左上角会自动弹出" -ForegroundColor White
Write-Host "     【自由选干员 & 特质】面板（按 F2 可随时折叠/展开）；" -ForegroundColor White
Write-Host "  3. 左侧可任选全部干员，右侧可任选全部特质（含跨干员特质）；" -ForegroundColor White
Write-Host "  4. 点击后原版卡片实时刷新，点原版卡片或【立即招募】即可！" -ForegroundColor White
Write-Host "=====================================================" -ForegroundColor Green
