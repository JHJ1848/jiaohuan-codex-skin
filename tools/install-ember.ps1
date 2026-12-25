# Windows PowerShell 5.1+. Run the same command for fresh installs and upgrades.
& {
    [CmdletBinding()]
    param([switch]$VerifyOnly)
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'
    $revision = '47c1b55f7ddf26c8156157d239fe1cf479759994'
    $digest = '7F192239AC0E7B76D79D658F6339A0F6FF71B845650083655D0FE6A30D812C7F'
    $target = Join-Path $env:LOCALAPPDATA 'CodexObsidian'
    $binary = Join-Path $target 'CodexGlass.exe'
    $runtime = @('CodexGlass.exe','flame.bin','oxide.png')
    $launcher = @('LaunchCodex.exe','ObsidianFollow.exe')
    $art = Join-Path $target 'reference.bin'
    $stamp = Join-Path $target 'ember-build.txt'
    function Assert-RegularPath($path) {
        if ((Test-Path -LiteralPath $path) -and
            ((Get-Item -Force -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to replace linked path: $path"
        }
    }
    function Get-EmberHash($path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    function Get-EmberStamp {
        $hashes = foreach ($file in $runtime) { Get-EmberHash "$target\$file" }
        "$revision $variant $($hashes -join ' ')"
    }
    function Get-EmberProcess {
        Get-Process -Name CodexGlass -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $binary }
    }
    function Start-EmberOverlay {
        $child = Start-Process -FilePath $binary -WorkingDirectory $target -WindowStyle Hidden -PassThru
        if ($child.WaitForExit(2500)) { throw 'Ember exited during startup.' }
    }
    function Update-EmberRuntime($app) {
        # The launcher and follow service are unchanged since v0.0.1.
        $backup = Join-Path $target ('backup-' + [guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $backup
        foreach ($file in $runtime) {
            Copy-Item -LiteralPath "$target\$file" -Destination $backup
            if ((Get-EmberHash "$backup\$file") -ne (Get-EmberHash "$target\$file")) { throw 'Backup failed.' }
        }
        Write-Host "Backup: $backup"
        $running = @(Get-EmberProcess)
        if ($running.Count -gt 1) { throw 'Close duplicate Ember processes first.' }
        if ($running.Count) {
            Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
            $query = [System.Windows.Automation.PropertyCondition]::new(
                [System.Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$running[0].Id)
            $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
                [System.Windows.Automation.TreeScope]::Children, $query)
            foreach ($window in $windows) {
                if ($window.Current.Name -match '\u7279\u6548\u8bbe\u7f6e|\u5e38\u7528\u8bed$') {
                    throw 'Close the Ember settings and phrase editor before updating.'
                }
            }
            Stop-Process -InputObject $running[0] -Force
            if (!$running[0].WaitForExit(5000)) { throw 'Ember is still running.' }
        }
        $changed = @()
        try {
            foreach ($file in $runtime) {
                $expected = Get-EmberHash "$app\$file"
                if ((Get-EmberHash "$backup\$file") -eq $expected) { continue }
                $changed += $file
                Copy-Item -LiteralPath "$app\$file" -Destination "$target\$file" -Force
                if ((Get-EmberHash "$target\$file") -ne $expected) { throw "Copy failed: $file" }
            }
            if ($running.Count) { Start-EmberOverlay }
        } catch {
            foreach ($file in $changed) {
                Copy-Item -LiteralPath "$backup\$file" -Destination "$target\$file" -Force
            }
            if ($running.Count -and !(Get-EmberProcess)) { Start-EmberOverlay }
            throw
        }
    }
    if (!$env:WINDIR -or ![Environment]::Is64BitOperatingSystem) { throw 'Windows x64 required.' }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $owned = $false
    $lock = [Threading.Mutex]::new($true,"Local\Ember.Install.$sid",[ref]$owned)
    $work = $null
    try {
        if (!$owned) { throw 'Another Ember installation is running.' }
        Assert-RegularPath $target
        Assert-RegularPath $stamp
        Assert-RegularPath $art
        $existing = @(foreach ($file in ($runtime + $launcher)) {
            Assert-RegularPath "$target\$file"
            if (Test-Path -LiteralPath "$target\$file" -PathType Leaf) { $file }
        })
        if ($existing.Count -and $existing.Count -ne ($runtime + $launcher).Count) {
            throw "Incomplete installation. No changes made to $target."
        }
        $variant = if (Test-Path -LiteralPath $art -PathType Leaf) { 'local' } else { 'standard' }
        if (!$VerifyOnly -and $existing.Count -and (Test-Path -LiteralPath $stamp) -and
            (Get-Content -LiteralPath $stamp -Raw).Trim() -eq (Get-EmberStamp)) {
            Write-Host "Ember $variant is up to date ($revision)."
            return
        }
        $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
        $name = 'ember-' + [guid]::NewGuid().ToString('N')
        $work = (New-Item -ItemType Directory -Path (Join-Path $temp $name)).FullName
        $zip = Join-Path $work 'source.zip'
        Write-Host "Downloading Ember $revision ..."
        Invoke-WebRequest -UseBasicParsing "https://codeload.github.com/JHJ1848/jiaohuan-codex-skin/zip/$revision" -OutFile $zip
        if ((Get-EmberHash $zip) -ne $digest) { throw 'Source archive SHA256 mismatch.' }
        Expand-Archive -LiteralPath $zip -DestinationPath $work
        $src = Join-Path $work "jiaohuan-codex-skin-$revision"
        $options = @('-Skin','ember','-Test')
        if ($variant -eq 'local') {
            $null = New-Item -ItemType Directory -Path "$src\local\ember"
            Copy-Item -LiteralPath $art -Destination "$src\local\ember\reference.bin"
            $options += '-LocalArt'
        }
        & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$src\build.ps1" @options
        if ($LASTEXITCODE) { throw 'Ember build or self-test failed.' }
        $app = "$src\build\ember\$variant\app"
        if ($VerifyOnly) { Write-Host "Verified $variant. No installation changes."; return }
        if ($existing.Count) {
            Update-EmberRuntime $app
        } else {
            # The follow service intentionally outlives Setup. Wait for the installer only.
            $setup = Start-Process -FilePath "$app\Setup.exe" -ArgumentList '--install' -WorkingDirectory $app -WindowStyle Hidden -PassThru
            $setup.WaitForExit()
            if ($setup.ExitCode) { throw 'Ember installation failed.' }
        }
        Set-Content -LiteralPath $stamp -Value (Get-EmberStamp) -Encoding Ascii
        Write-Host "Ember $variant installed ($revision)."
    } finally {
        $lock.Dispose()
        if ($work -and (Resolve-Path -LiteralPath $work).Path -eq (Join-Path $temp $name)) {
            Assert-RegularPath $work
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    }
} @args
