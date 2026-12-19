#requires -Version 7.0
<#
.SYNOPSIS
以独立工艺清单核对示教表，输出待审核的必检清单，不修改现有配方。
.DESCRIPTION
ChecklistCsv 为独立维护的 UTF-8 文件，列名 Pos,Id,Type，例如 1,N001,N。
本工具不从示教表推导必检范围。候选清单记录文件 SHA-256，用于检测文件变更。
人工核对点号、拍位、坐标、模板、阈值和版本后，才将候选文件纳入工程。
修改点表或模板后须重新核对并重开工程，不要在同一工件检测过程中切换。
.EXAMPLE
./New-InspectionPlan.ps1 -ProjectDirectory 'E:\工程文件\铆钉有无检测' -ChecklistCsv './必检点.csv' -Revision '试样-01' -MinimumSpacing 24 -MinimumAnchorDistance 1000
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProjectDirectory,
    [Parameter(Mandatory)][string]$ChecklistCsv,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Revision,
    [string]$OutputPath,
    [string]$TableFile = '示教点位.json',
    [hashtable]$TemplateFiles = @{},
    [string[]]$AnchorTemplateFiles = @('模板/A.png', '模板/Z.png'),
    [int[]]$TargetWindow = @(240,240),
    [int[]]$AnchorWindow = @(300,300),
    [Parameter(Mandatory)][double]$MinimumSpacing,
    [double]$MinimumAnchorDistance = 0
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Get-Item -LiteralPath $ProjectDirectory).FullName
if (!$OutputPath) { $OutputPath = Join-Path $root '必检清单.待审核.json' }
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if ([IO.Path]::GetFileName($destination) -eq '必检清单.json') {
    throw '请使用候选文件名，先人工审核再发布到工程。'
}
if ([string]::IsNullOrWhiteSpace($Revision) -or $MinimumSpacing -le 0 -or
    $MinimumAnchorDistance -lt 0 -or $AnchorTemplateFiles.Count -notin @(0,2)) {
    throw '请核对版本、间距和基准模板数量。'
}
function Get-PlanAsset([string]$RelativePath) {
    $path = [IO.Path]::GetFullPath($RelativePath, $root)
    $relative = [IO.Path]::GetRelativePath($root, $path)
    if ([IO.Path]::IsPathRooted($relative) -or $relative -match '^\.\.([\\/]|$)') {
        throw "文件不在工程内 $RelativePath"
    }
    [ordered]@{file=$relative.Replace('\','/');sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash}
}
function Get-PlanWindow([int[]]$Size) {
    if ($Size.Count -ne 2 -or $Size[0] -le 0 -or $Size[1] -le 0) { throw '窗口宽高必须为两个正整数。' }
    [ordered]@{width=$Size[0];height=$Size[1]}
}
$table = Get-PlanAsset $TableFile
$data = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $root $table.file) | ConvertFrom-Json
$rows = @(Import-Csv -LiteralPath $ChecklistCsv -Encoding UTF8)
if (!$rows.Count) { throw '独立工艺清单为空。' }
$ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$byPosition = @{}
$models = [ordered]@{}
foreach ($row in $rows) {
    $pos = [int]$row.Pos
    if ($pos -lt 1 -or $row.Pos -notmatch '^[0-9]+$' -or [string]::IsNullOrWhiteSpace($row.Id) -or
        !$ids.Add($row.Id) -or $row.Id -cne $row.Id.Trim() -or [string]::IsNullOrWhiteSpace($row.Type)) {
        throw "工艺清单的拍位、编号或类型无效，或编号重复 $($row.Id)"
    }
    if (!$byPosition.ContainsKey($pos)) { $byPosition[$pos] = [ordered]@{} }
    $byPosition[$pos].Add($row.Id,$row.Type)
    if (!$models.Contains($row.Type)) {
        $modelPath = if ($TemplateFiles.ContainsKey($row.Type)) { $TemplateFiles[$row.Type] } else { "模板/$($row.Type).png" }
        $models.Add($row.Type,(Get-PlanAsset $modelPath))
    }
}
if ($byPosition.Count -ne $data.shots.Count) { throw '拍位总数与工艺清单不一致。' }
$shots = for ($i = 1; $i -le $byPosition.Count; $i++) {
    $view = $data.shots[$i - 1]
    $expected = $byPosition[$i]
    if (!$expected -or $view.pos -ne $i -or $view.points.Count -ne $expected.Count) {
        throw "第 $i 拍顺序或点数与工艺清单不一致。"
    }
    foreach ($point in $view.points) {
        if (!$ids.Remove($point.id) -or !$expected.Contains($point.id) -or $expected[$point.id] -cne $point.type) {
            throw "第 $i 拍存在重复、错位或类型错误的点 $($point.id)"
        }
    }
    [ordered]@{pos=$i;points=$expected}
}
if ((Get-PlanAsset $TableFile).sha256 -ne $table.sha256) { throw '读取时点表已变更，请重新核对。' }
$plan = [ordered]@{
    schemaVersion=1;revision=$Revision;table=$table.file;tableSha256=$table.sha256
    width=$data.width;height=$data.height;total=$byPosition.Count;pointCount=$rows.Count
    targetWindow=(Get-PlanWindow $TargetWindow);anchorWindow=(Get-PlanWindow $AnchorWindow)
    minimumSpacing=$MinimumSpacing;minimumAnchorDistance=$MinimumAnchorDistance
    templates=$models;anchorTemplates=@($AnchorTemplateFiles | ForEach-Object { Get-PlanAsset $_ })
    shots=@($shots)
}
$json = $plan | ConvertTo-Json -Depth 12
$bytes = [Text.Encoding]::UTF8.GetBytes($json)
$stream = [IO.File]::Open($destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
Write-Output "已生成待审核文件 $destination，共 $($byPosition.Count) 拍、$($rows.Count) 个必检点。"
