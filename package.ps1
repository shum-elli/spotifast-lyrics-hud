[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1') -Test
$version = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
$output = Join-Path $PSScriptRoot 'bin'
$stage = Join-Path $output ('package-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $stage
$exeName = 'Spotifast-Lyrics-HUD-v' + $version + '-windows.exe'
$standalone = Join-Path $output $exeName
Copy-Item -LiteralPath (Join-Path $output 'Spotifast Lyrics HUD.exe') -Destination $standalone -Force
Copy-Item -LiteralPath $standalone -Destination (Join-Path $stage 'Spotifast Lyrics HUD.exe')
$zipName = 'Spotifast-Lyrics-HUD-v' + $version + '-windows.zip'
$zip = Join-Path $output $zipName
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip -Force
$checksums = foreach ($file in @($standalone, $zip)) {
    (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($file)
}
[IO.File]::WriteAllLines((Join-Path $output 'SHA256SUMS.txt'), [string[]]$checksums)
$notes = @"
## 下载 / Download

直接下载 EXE，放到可写目录运行，无需安装或解压。ZIP 为可选下载。
Download the EXE and run it from a writable folder. No installation or extraction needed. The ZIP is optional.

需要 Windows 10/11、Microsoft .NET Framework 4.8 或 4.8.1，以及同一账号下运行的 Sonora 或 Spotifast。
Requires Windows 10/11, Microsoft .NET Framework 4.8 or 4.8.1, and Sonora or Spotifast running under the same Windows account.

[运行库 / Runtime](https://dotnet.microsoft.com/download/dotnet-framework/net48)

settings.json 保存在 EXE 旁，升级时请保留。许可文本已内置，可在托盘菜单“开源许可”中查看和复制。
Keep settings.json beside the EXE when upgrading. Embedded license texts can be read and copied via the tray menu: 开源许可 (Open-source licenses).

新增 Sonora 支持，已在 0.55.1 上验证歌词同步。默认自动跟随正在播放的客户端。右键托盘图标 → 播放器，可固定使用 Sonora 或 Spotifast。请在 Sonora 中开启歌词，浮窗会跟随当前选中的版本。
Adds Sonora support with lyric sync verified on 0.55.1. The overlay follows the active player by default. Right-click the tray icon and choose 播放器 (Player) to select Sonora or Spotifast. Enable lyrics in Sonora to display its selected version.
"@
[IO.File]::WriteAllText((Join-Path $output 'RELEASE_NOTES.txt'), $notes)
Write-Output ('Packaged ' + $standalone)
Write-Output ('Packaged ' + $zip)
