# Builds CafeTogether.dll into the game's plugins folder with the compiler that ships with Windows.
# -Test builds the version that drives itself and takes screenshots.
param([switch]$Test)
$ErrorActionPreference = 'Stop'
$game = Join-Path (Split-Path $PSScriptRoot) 'windows_content'
$managed = Join-Path $game 'Internet Cafe Simulator_Data\Managed'
$plugins = Join-Path $game 'BepInEx\plugins'
$out = Join-Path $plugins 'CafeTogether\CafeTogether.dll'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

$refs = @('mscorlib', 'System', 'System.Core', 'netstandard', 'Assembly-CSharp', 'Assembly-CSharp-firstpass', 'UnityEngine', 'UnityEngine.UI') |
    ForEach-Object { Join-Path $managed "$_.dll" }
$refs += Get-ChildItem $managed -Filter 'UnityEngine.*Module.dll' | ForEach-Object FullName
$refs += Join-Path $game 'BepInEx\core\BepInEx.dll'
$refs += Join-Path $game 'BepInEx\core\0Harmony.dll'
$refs += Join-Path $plugins 'ICSCoop\ICSCoop.dll'

$cscArgs = @('/nologo', '/noconfig', '/nostdlib', '/target:library', '/optimize+', '/codepage:65001', '/nowarn:1701,1702', "/out:$out")
if ($Test) { $cscArgs += '/define:TEST' }
$cscArgs += $refs | ForEach-Object { "/reference:$_" }
$cscArgs += Get-ChildItem (Join-Path $PSScriptRoot 'src') -Filter *.cs | ForEach-Object FullName
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" @cscArgs
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
"Built $out"
