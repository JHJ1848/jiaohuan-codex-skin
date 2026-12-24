param([Parameter(Mandatory)][ValidatePattern("^[a-zA-Z0-9_-]{1,72}$")][string]$Name,[ValidateRange(1,86400)][int]$Seconds=60)
$ErrorActionPreference='Stop'
$proc=Get-Process CodexGlass
if(@($proc).Count -ne 1){throw 'Expected a single CodexGlass process'}
$dir=Split-Path $proc.Path
$file=Join-Path $dir 'status.txt'
$prevCPU=$proc.CPU
$watch=[Diagnostics.Stopwatch]::StartNew()
$last=0;$stamp=0;$exited=$false
$rows=while($watch.Elapsed.TotalSeconds -lt $Seconds){
    Start-Sleep -Milliseconds 500
    $proc.Refresh();if($proc.HasExited){$exited=$true;break}
    $now=$watch.Elapsed.TotalSeconds
    $cpu=($proc.CPU-$prevCPU)*100/(($now-$last)*[Environment]::ProcessorCount)
    $prevCPU=$proc.CPU;$last=$now
    $sample=[ordered]@{sec=[math]::Round($now,2);cpu=[math]::Round($cpu,3);ws=[math]::Round($proc.WorkingSet64/1MB,2);private=[math]::Round($proc.PrivateMemorySize64/1MB,2)}
    try{
      $st=(Get-Item $file).LastWriteTimeUtc.Ticks
      $line=[IO.File]::ReadAllText($file)
      if($st -ne $stamp -and $line -match ' FPS ([\d.]+)'){
        $sample['fps']=[double]$Matches[1];$stamp=$st
        foreach($part in [regex]::Matches($line,'\b(foreground|busy|managedKB|gen0|gen2|totalFrames|meanActiveHz|total95|total99|totalLate|read95|read99|apply95|apply99|activeHz|frameCount|frame95|frame99|miss120|pin95|pin99|pinCount|side95|side99|sideCount|geometryUs|uiReadUs|fire|paperStatus|backgroundWork|masks)=([a-zA-Z\d.]+)')){
          $sample[$part.Groups[1].Value]=$part.Groups[2].Value
        }
      }
    }catch{}
    [pscustomobject]$sample
}
$folder=Join-Path $PSScriptRoot "../local"
$null=New-Item -Path $folder -ItemType Directory -Force
$out=Join-Path $folder "$Name.json"
ConvertTo-Json -InputObject @($rows) | Set-Content -LiteralPath $out
if($exited){throw "CodexGlass exited before the requested interval. Partial data saved to $out"}
$rows|Measure-Object cpu,ws,private,fps -Average -Minimum -Maximum|Format-Table Property,Count,Average,Minimum,Maximum
