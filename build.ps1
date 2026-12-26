[CmdletBinding()]
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath $framework)) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'Install .NET Framework 4.8 on Windows before building.'
}
$output = Join-Path $projectRoot 'bin'
$null = New-Item -ItemType Directory -Path $output -Force
$references = @()
foreach ($name in @('WindowsBase', 'PresentationCore', 'PresentationFramework')) {
    $references += '/r:' + (Join-Path $framework ('WPF\' + $name + '.dll'))
}
foreach ($name in @('System.Xaml', 'System.Web.Extensions', 'System.Net.Http', 'System.Windows.Forms', 'System.Drawing', 'Microsoft.VisualBasic')) {
    $references += '/r:' + (Join-Path $framework ($name + '.dll'))
}
$resources = @()
$resources += '/resource:' + (Join-Path $projectRoot 'LICENSE') + ',HUD.LICENSE'
$data = Join-Path $projectRoot 'data\opencc'
if (Test-Path -LiteralPath $data) {
    $resources += '/resource:' + (Join-Path $data 'TSCharacters.txt') + ',OpenCC.TSCharacters'
    $resources += '/resource:' + (Join-Path $data 'TSPhrases.txt') + ',OpenCC.TSPhrases'
    $resources += '/resource:' + (Join-Path $data 'LICENSE.txt') + ',OpenCC.LICENSE'
}
$source = Join-Path $projectRoot 'src\Hud.cs'
$players = Join-Path $projectRoot 'src\Players.cs'
$icon = Join-Path $projectRoot 'assets\hud.ico'
$resources += '/resource:' + $icon + ',HUD.Icon'
$resources += '/resource:' + (Join-Path $projectRoot 'assets\settings.xaml') + ',HUD.SettingsTheme'
$program = Join-Path $output 'Spotifast Lyrics HUD.exe'
$version = (Get-Content -LiteralPath (Join-Path $projectRoot 'VERSION') -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw 'VERSION must contain a numeric major.minor.patch version.'
}
$versionSource = Join-Path $output 'Version.cs'
[IO.File]::WriteAllText($versionSource, ('[assembly: System.Reflection.AssemblyVersion("' + $version + '.0")]'))
& $compiler /nologo /optimize+ /target:winexe /platform:anycpu ('/win32icon:' + $icon) ('/out:' + $program) @references @resources $source $players $versionSource
if ($LASTEXITCODE -ne 0) {
    throw 'C# compilation failed.'
}
Write-Output ('Built ' + $program)
if ($Test) {
    $checkSource = Join-Path $projectRoot 'tests\HudChecks.cs'
    if (-not (Test-Path -LiteralPath $checkSource)) {
        throw 'This historical snapshot does not include the current regression checks.'
    }
    $checks = Join-Path $output 'HudChecks.exe'
    $sonoraChecks = Join-Path $projectRoot 'tests\SonoraChecks.cs'
    & $compiler /nologo /target:exe /main:HudChecks ('/out:' + $checks) @references @resources $source $players $versionSource $checkSource $sonoraChecks
    if ($LASTEXITCODE -ne 0) {
        throw 'Regression-check compilation failed.'
    }
    & $checks
    if ($LASTEXITCODE -ne 0) {
        throw 'Regression checks failed.'
    }
}

