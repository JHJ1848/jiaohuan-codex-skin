[CmdletBinding()]
param(
    [ValidatePattern('^[a-z][a-z0-9-]{0,39}$')][string]$Skin = 'ember',
    [switch]$List,
    [switch]$LocalArt,
    [switch]$Test,
    [switch]$Package
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = 'jiaohuan-codex-skin'
$catalog = Join-Path $PSScriptRoot 'skins'
if ($List) {
    Get-ChildItem -LiteralPath $catalog -Directory | ForEach-Object {
        $path = Join-Path $_.FullName 'skin.json'
        if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json }
    } | Format-Table id, name, renderer, accent
    return
}
$assets = Join-Path $catalog $Skin
$spec = Get-Content -LiteralPath "$assets\skin.json" -Raw -Encoding UTF8 | ConvertFrom-Json
if ($spec.id -cne $Skin -or $spec.renderer -cnotmatch '^[a-z][a-z0-9-]{0,39}$' -or
    $spec.name -notmatch '^[\p{L}\p{N}][\p{L}\p{N} _-]{0,23}$' -or $spec.accent -notmatch '^#[a-f0-9]{6}$') {
    throw "Invalid skin manifest in $assets"
}
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fx 'csc.exe'
if (!(Test-Path $csc)) { throw 'Windows x64 with .NET Framework 4.x is required.' }
$variant = if ($LocalArt) {'local'} else {'standard'}
$build = Join-Path $PSScriptRoot "build\$Skin\$variant"
$out = Join-Path $build 'app'
$null = New-Item -ItemType Directory -Path $out -Force
$source = Join-Path $PSScriptRoot 'src'
$renderer = Join-Path $source "Renderers\$($spec.renderer)"
$files = @('LaunchCodex.exe','CodexGlass.exe','oxide.png','flame.bin')
if ($LocalArt) {
    $files += 'reference.bin'
    Copy-Item -LiteralPath "$PSScriptRoot\local\$Skin\reference.bin" -Destination "$out\reference.bin" -Force
}
Copy-Item -LiteralPath "$assets\oxide.png" -Destination "$out\oxide.png" -Force
Copy-Item -LiteralPath "$assets\theme.txt" -Destination "$out\theme.txt" -Force
# Retain the original archive. Installed frames are independently seekable and byte-verified.
$packer = Join-Path $build 'PackFrames.exe'
& $csc /nologo /optimize+ "/out:$packer" "$PSScriptRoot\tools\PackFrames.cs"
if ($LASTEXITCODE) { throw 'Frame packer compilation failed' }
& $packer "$assets\flame.bin.gz" "$build\flame.next"
if ($LASTEXITCODE) { throw 'Flame frame round trip failed' }
Move-Item -LiteralPath "$build\flame.next" -Destination "$out\flame.bin" -Force
$config = Join-Path $build 'Skin.g.cs'
$runtime = ($files | ForEach-Object {'"' + $_ + '"'}) -join ', '
@"
[assembly: System.Reflection.AssemblyVersion("0.0.3.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.0.3.0")]
internal static class Skin {
    public const string Name = "$($spec.name)";
    public const int Accent = unchecked((int)0xFF$($spec.accent.Substring(1)));
    public static readonly bool LocalArt = $($LocalArt.IsPresent.ToString().ToLowerInvariant());
    public static readonly string[] RuntimeFiles = { $runtime };
}
"@ | Set-Content -LiteralPath $config -Encoding Unicode
function Build-SkinProgram([string]$name, [string]$entry, [string[]]$sources) {
    & $csc /nologo /optimize+ /target:winexe "/main:$entry" "/out:$out\$name" /r:Microsoft.CSharp.dll /r:System.Runtime.Serialization.dll "/r:$fx\WPF\UIAutomationClient.dll" "/r:$fx\WPF\UIAutomationTypes.dll" "/r:$fx\WPF\WindowsBase.dll" $sources
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile $name" }
}
$code = @(Get-ChildItem -LiteralPath "$source\Overlay",$renderer -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object { $_.FullName })
Build-SkinProgram 'CodexGlass.exe' 'Arc' ($code + $config)
Build-SkinProgram 'LaunchCodex.exe' 'Launch' @("$source\Host\Launch.cs",$config)
Build-SkinProgram 'Setup.exe' 'ObsidianFollow' @("$source\Host\Launch.cs","$source\Host\ObsidianFollow.cs",$config)
Write-Output "Built $out"
if ($Test) {
    foreach ($opts in @('--self-test', "--render-check ""$build\preview.png""")) {
        $check = Start-Process -FilePath "$out\CodexGlass.exe" -ArgumentList $opts -WorkingDirectory $out -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput "$build\test.out" -RedirectStandardError "$build\test.err"
        Get-Content "$build\test.out","$build\test.err"
        if ($check.ExitCode -ne 0) { throw "Failed check $opts" }
    }
}
if ($Package) {
    $dist = Join-Path $PSScriptRoot 'dist'
    $null = New-Item -ItemType Directory -Path $dist -Force
    $zip = Join-Path $dist "$project-$Skin-$variant-win-x64.zip"
    $paths = @(($files + @('Setup.exe','theme.txt')) | ForEach-Object { Join-Path $out $_ })
    $paths += @("$PSScriptRoot\README.md","$PSScriptRoot\README.zh-CN.md")
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $tmp = Join-Path $build "package.zip"
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp }
    $archive = [IO.Compression.ZipFile]::Open($tmp,"Create")
    try {
        foreach ($path in $paths) {
            if (Test-Path -LiteralPath $path -PathType Leaf) {
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,$path,[IO.Path]::GetFileName($path))
            }
        }
        foreach ($doc in "ember.png","skins.md") {
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,"$PSScriptRoot\docs\$doc","docs/$doc")
        }
    } finally { $archive.Dispose() }
    Move-Item -LiteralPath $tmp -Destination $zip -Force
    Get-FileHash -LiteralPath $zip | Format-List Path,Hash
}
