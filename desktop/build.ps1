param([string]$OutputPath, [string]$EntryPoint = 'DesktopGifRecorder.Program')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw '需要 Windows 自带的 .NET Framework 4.x。' }
$references = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Xaml.dll',
  (Join-Path $framework 'WPF\WindowsBase.dll'),
  (Join-Path $framework 'WPF\PresentationCore.dll'))
if (!$OutputPath) { $OutputPath = Join-Path $projectRoot 'GIF录制器.exe' }
$arguments = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/utf8output', ('/main:' + $EntryPoint), ('/out:' + $OutputPath))
foreach ($reference in $references) { $arguments += '/reference:' + $reference }
$arguments += (Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs').FullName
& $compiler $arguments
if ($LASTEXITCODE -ne 0) { throw '编译失败。' }
Write-Output $OutputPath
