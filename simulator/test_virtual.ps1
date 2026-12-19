param([switch]$ReuseOnly)
$ErrorActionPreference = 'Stop'
function Test-StatusResponse($stream, [int]$address) {
    $stream.ReadTimeout = 2500
    [byte[]]$request = @(170,85,$address,1,0,1,0,0)
    $crc = 65535
    foreach ($b in $request[0..5]) {
        $crc = $crc -bxor $b
        for ($i=0; $i -lt 8; $i++) {
            if ($crc -band 1) { $crc = ($crc -shr 1) -bxor 40961 }
            else { $crc = $crc -shr 1 }
        }
    }
    $request[6] = $crc -band 255
    $request[7] = $crc -shr 8
    $stream.Write($request,0,8)
    do {
        $header = @(for ($j=0; $j -lt 10; $j++) { $stream.ReadByte() })
    } while ($header[3] -eq 0)
    if (($header[0..7] -join ',') -ne "170,85,$address,1,2,129,0,0") { throw "Bad STATUS: $header" }
}
function Invoke-VirtualMenuTest([string[]]$Steps, [bool]$ReleaseAfterRead) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSScriptRoot 'bin\Release\exSimulator.exe'))
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::Start($info)
    $ports = @{}
    $clients = @()
    $pairs = @()
    try {
        foreach ($digits in $Steps) {
            $process.StandardInput.WriteLine($digits)
            do {
                $read = $process.StandardOutput.ReadLineAsync()
                if (!$read.Wait(150000) -or $null -eq $read.Result) { throw 'Startup failed' }
                $line = $read.Result
                if ($line -match '처리 실패') { throw $line }
            } until ($line -match '^장비 활성화')
            Write-Host $line
            if ($line -match '앱=(COM\d+)\s+\d+bps') {
                $name = $Matches[1]
                $pairCatalog = Join-Path $env:LOCALAPPDATA 'exSimulator\VirtualPorts\pairs.txt'
                $pair = Get-Content -LiteralPath $pairCatalog | Where-Object { ($_ -split '\|')[0] -eq $name } |
                    Select-Object -First 1
                if (!$pair) { throw "Missing saved pair for $name" }
                $peer = ($pair -split '\|')[1]
                if ($line -match "\b$peer\b") { throw "Internal port appeared in device status: $line" }
                $pairs += "$name $peer"
                if (!$ports.ContainsKey($name)) {
                    $ports[$name] = [IO.Ports.SerialPort]::new($name,9600)
                    $ports[$name].Open()
                    $ports[$name].DiscardInBuffer()
                }
                if ($line -notmatch 'ID=(\d+)') { throw 'Missing ID' }
                Test-StatusResponse $ports[$name] ([int]$Matches[1])
                if ($ReleaseAfterRead) {
                    $ports[$name].Dispose()
                    $ports.Remove($name)
                }
            } elseif ($line -match 'TCP/IP 127.0.0.1:(\d+)') {
                $client = [Net.Sockets.TcpClient]::new('127.0.0.1',[int]$Matches[1])
                $clients += $client
                Test-StatusResponse ($client.GetStream()) 1
            } else { throw "Unexpected endpoint: $line" }
        }
        return $pairs
    } finally {
        foreach ($client in $clients) { $client.Dispose() }
        foreach ($port in $ports.Values) { $port.Dispose() }
        if (!$process.HasExited) { $process.StandardInput.WriteLine('4') }
        if (!$process.WaitForExit(30000)) { throw 'Shutdown timeout' }
        $null = $process.StandardOutput.ReadToEnd()
        if ($process.ExitCode -ne 0) { throw "Process exit $($process.ExitCode)" }
        $process.Dispose()
    }
}

if ($ReuseOnly) {
    $first = @(Invoke-VirtualMenuTest @('1321','3111321') $true)
    $portsAfterFirst = @([IO.Ports.SerialPort]::GetPortNames())
    if ($first.Count -ne 2 -or $first[0] -ne $first[1]) { throw 'Port not reused after delete' }
    foreach ($name in ($first[0] -split ' ')) {
        if ($name -notin $portsAfterFirst) { throw "Port removed on exit: $name" }
    }
    $second = @(Invoke-VirtualMenuTest @('1321') $true)
    if ($second.Count -ne 1 -or $first[0] -ne $second[0]) { throw 'Port not reused after restart' }
    if (Compare-Object $portsAfterFirst @([IO.Ports.SerialPort]::GetPortNames())) {
        throw 'COM list changed on reuse'
    }
    Write-Output 'PASS same pair after delete and restart, with no additional COM ports'
} else {
    $pairs = @(Invoke-VirtualMenuTest @('112','112','1221','1221','1321','1322','1322') $false)
    if ($pairs.Count -ne 5 -or @($pairs | Sort-Object -Unique).Count -ne 3) { throw 'Unexpected virtual link count' }
    if ($pairs[0] -eq $pairs[1] -or $pairs[2] -ne $pairs[3] -or $pairs[2] -ne $pairs[4]) {
        throw 'Unexpected RS-232 allocation or RS-485 sharing'
    }
    Write-Output 'PASS 7 STATUS replies on 5 links'
}
