# 编译 WinPushReceiver.exe（仅需系统自带 csc，无需 VS / Windows SDK 安装 / NuGet）
param([string]$OutDir = '')          # 产物目录；留空 = 与脚本同目录
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrEmpty($OutDir)) { $OutDir = $root }
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
$exePath = Join-Path $OutDir 'WinPushReceiver.exe'

# csc（.NET Framework 4.x 自带）
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }

# WinRT 元数据：必须取 UnionMetadata\<版本>\Windows.winmd（数 MB 的真元数据），
# 不能取 Facade\Windows.winmd（百 KB 的类型转发桩，会导致 CS1070 找不到 WinRT 类型）
$winmdRoot = 'C:\Program Files (x86)\Windows Kits\10\UnionMetadata'
$winmd = Get-ChildItem $winmdRoot -Recurse -Filter 'Windows.winmd' -ErrorAction SilentlyContinue |
         Where-Object { $_.FullName -notlike '*\Facade\*' -and $_.Length -gt 1MB } |
         Sort-Object Length -Descending | Select-Object -First 1 -ExpandProperty FullName

# .NET Framework facade：WinRT 类型需要 System.Runtime 门面程序集
$fac = Get-ChildItem 'C:\Program Files (x86)\Reference Assemblies\Microsoft\Framework\.NETFramework' -Directory -ErrorAction SilentlyContinue |
       Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'Facades\System.Runtime.dll' } |
       Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not (Test-Path $csc))    { throw "找不到 csc: $csc" }
if (-not $winmd)              { throw "找不到 WinRT 元数据（$winmdRoot 下没有 >1MB 的 Windows.winmd；请安装 Windows SDK）" }
if (-not $fac)                { throw '找不到 .NET Framework Facades\System.Runtime.dll（需要 .NET Framework 4.5+ 的开发包或 4.8 运行时）' }

Write-Host "csc   : $csc"
Write-Host "winmd : $winmd"
Write-Host "facade: $fac"

# UI-GUARD：文字必须统一走 GDI（TextRenderer.DrawText）。GDI+ DrawString 在小字号下不做 hinting，
# 会出现锯齿/发虚，且与全局标签不一致 —— 一旦源码里再出现它，直接让构建失败。
$guard = Select-String -Path (Join-Path $root 'PushReceiver.cs') -Pattern 'DrawString(' -SimpleMatch
if ($guard) {
    $guard | ForEach-Object { Write-Host ('  ' + $_.LineNumber + ': ' + $_.Line.Trim()) }
    throw 'UI-GUARD 失败：PushReceiver.cs 中仍有 GDI+ DrawString(，请改用 TextRenderer.DrawText'
}

# UI-GUARD 2..5：同一语义只允许一处实现（这些检查各自都能失败，已验证会用 throw 拦下）
$csPath = Join-Path $root 'PushReceiver.cs'
$csLines = Get-Content $csPath
function Get-MarkerLine([string]$marker) {
    for ($i = 0; $i -lt $csLines.Count; $i++) { if ($csLines[$i].Contains($marker)) { return $i + 1 } }
    return 0
}

# 2) 文字的量与画只允许在 Ui 入口块里调用 TextRenderer
$uiBegin = Get-MarkerLine '[UI-ENTRY-BEGIN]'
$uiEnd = Get-MarkerLine '[UI-ENTRY-END]'
if (-not $uiBegin -or -not $uiEnd) { throw 'UI-GUARD 失败：找不到 [UI-ENTRY-BEGIN]/[UI-ENTRY-END] 标记（唯一文字入口块）' }
$bad = Select-String -Path $csPath -Pattern 'TextRenderer\.' | Where-Object { ($_.LineNumber -lt $uiBegin -or $_.LineNumber -gt $uiEnd) -and -not $_.Line.TrimStart().StartsWith('//') }
if ($bad) {
    $bad | ForEach-Object { Write-Host ('  ' + $_.LineNumber + ': ' + $_.Line.Trim()) }
    throw 'UI-GUARD 失败：TextRenderer.* 必须只出现在 Ui 入口块（量字用 Ui.Advance/Ui.Height，画字用 Ui.Text）'
}

# 3) 颜色只允许在调色板块里定义
$pBegin = Get-MarkerLine '[PALETTE-BEGIN]'
$pEnd = Get-MarkerLine '[PALETTE-END]'
if (-not $pBegin -or -not $pEnd) { throw 'UI-GUARD 失败：找不到 [PALETTE-BEGIN]/[PALETTE-END] 标记（唯一调色板块）' }
$bad = Select-String -Path $csPath -Pattern 'Color\.FromArgb\(' | Where-Object { ($_.LineNumber -lt $pBegin -or $_.LineNumber -gt $pEnd) -and -not $_.Line.TrimStart().StartsWith('//') }
if ($bad) {
    $bad | ForEach-Object { Write-Host ('  ' + $_.LineNumber + ': ' + $_.Line.Trim()) }
    throw 'UI-GUARD 失败：Color.FromArgb( 必须只出现在调色板块，其它位置请引用已有颜色名'
}

# 4) 字体只允许在 MakeFont 工厂里创建
$fontLine = Get-MarkerLine 'private static Font MakeFont('
if (-not $fontLine) { throw 'UI-GUARD 失败：找不到 MakeFont 工厂（唯一字体入口）' }
$bad = Select-String -Path $csPath -Pattern 'new Font\(' | Where-Object { ($_.LineNumber -lt $fontLine -or $_.LineNumber -gt ($fontLine + 6)) -and -not $_.Line.TrimStart().StartsWith('//') }
if ($bad) {
    $bad | ForEach-Object { Write-Host ('  ' + $_.LineNumber + ': ' + $_.Line.Trim()) }
    throw 'UI-GUARD 失败：new Font( 只允许出现在 MakeFont 工厂里（字体表以外禁止新建字体）'
}

# 5) Ui 里的静态方法不得调用自己（批量替换把方法体换成调用自身，会直接递归卡死）
$csText = [System.IO.File]::ReadAllText($csPath)
$selfCall = [regex]::Matches($csText, 'public static [^\r\n]*? (\w+)\([^\r\n]*\)\s*\{\s*Ui\.\1\(')
if ($selfCall.Count -gt 0) { throw ('UI-GUARD 失败：Ui.' + $selfCall[0].Groups[1].Value + ' 调用了自身（会无限递归）') }
# 6) 内边距左右必须相等（右侧要扣滚动条时，同一行必须出现 ScrollW 说明是刻意扣的）
$badPads = @()
foreach ($m in (Select-String -Path $csPath -Pattern 'new Padding\(')) {
    $mm = [regex]::Match($m.Line, 'new Padding\((\d+),\s*(\d+),\s*(\d+),\s*(\d+)\)')
    if (-not $mm.Success) { continue }
    $left = [int]$mm.Groups[1].Value
    $right = [int]$mm.Groups[3].Value
    if ($left -ne $right -and $m.Line -notmatch 'ScrollW' -and $m.Line -notmatch 'GutterOK') { $badPads += $m }
}
if ($badPads.Count -gt 0) {
    $badPads | ForEach-Object { Write-Host ('  ' + $_.LineNumber + ': ' + $_.Line.Trim()) }
    throw 'UI-GUARD 失败：Padding 左右不相等（留白必须左右对称；右侧扣滚动条用 ScrollW，给兄弟控件留空用 GutterOK 注释说明）'
}
& $csc /nologo /target:winexe /platform:anycpu /optimize+ `
  /win32icon:"$root\app.ico" /win32manifest:"$root\app.manifest" /out:"$exePath" `
  /r:"$winmd" /r:"$fac" "$root\PushReceiver.cs"
if ($LASTEXITCODE -ne 0) { throw "编译失败: $LASTEXITCODE" }

Get-Item $exePath | ForEach-Object { 'OK: ' + $_.FullName + '  ' + $_.Length + ' bytes  ' + $_.LastWriteTime }
'提示: 产物是单个 exe，直接分发即可（DPI 感知由内嵌的 app.manifest 提供，无需 .exe.config）'
