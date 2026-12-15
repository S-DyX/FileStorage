function Test-StorageImage([string]$Image, [switch]$Package) {
    $spec = @('run','-d','-p','127.0.0.1::11580','-p','127.0.0.1::11581')
    if ($Package) {
        $spec += @('--user','bsafilestorage','--workdir','/opt/bsa-filestorage',$Image,
            'sh','-ec','unit=/usr/lib/systemd/system/bsa-filestorage.service; if ! test -f $unit; then unit=/lib/systemd/system/bsa-filestorage.service; fi; test -w /var/bsa/filestorage; test -r filestorage.json; exec $(sed -n s/^ExecStart=//p $unit)')
    } else { $spec += $Image }
    $id = docker @spec
    if ($LASTEXITCODE -or $id -notmatch '^[a-f0-9]{64}$') { throw "Cannot start $Image" }
    try {
        $http = (docker port $id 11580/tcp).Split(':')[-1]
        $tcp = [int](docker port $id 11581/tcp).Split(':')[-1]
        $deadline = (Get-Date).AddSeconds(45)
        while ($true) {
            try {
                $reply = Invoke-RestMethod "http://127.0.0.1:$http/api/v1/filestorage/count?name=smoke" -TimeoutSec 5
                if ($null -eq $reply.count -or $reply.count -ne 0) { throw 'Unexpected HTTP count' }
                break
            } catch {
                if ((Get-Date) -ge $deadline -or (docker inspect -f '{{.State.Running}}' $id) -ne 'true') { throw }
                Start-Sleep -Milliseconds 500
            }
        }
        foreach ($route in 'live','storage','ready') {
            $health = Invoke-WebRequest "http://127.0.0.1:$http/health/$route" -TimeoutSec 5
            if ($health.StatusCode -ne 200 -or $health.Content.ToString() -ne 'Healthy') { throw "Health check failed: $route" }
        }
        $peer = New-Object Net.Sockets.TcpClient
        try {
            $peer.Connect('127.0.0.1',$tcp)
            $stream = $peer.GetStream()
            $stream.ReadTimeout = 5000
            $reader = New-Object IO.BinaryReader($stream)
            $writer = New-Object IO.BinaryWriter($stream)
            $payload = [Text.Encoding]::UTF8.GetBytes('{"Type":8,"RequestId":"fs43"}')
            $writer.Write([byte]64)
            $writer.Write([int]$payload.Length)
            $writer.Write($payload)
            $writer.Write([byte]35)
            $writer.Flush()
            if ($reader.ReadByte() -ne 64) { throw 'Missing TCP header' }
            $length = $reader.ReadInt32()
            if ($length -lt 1 -or $length -gt 65536) { throw 'Invalid TCP size' }
            $response = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($length)) | ConvertFrom-Json
            if ($reader.ReadByte() -ne 35 -or $response.Type -ne 200 -or $response.RequestId -ne 'fs43') {
                throw 'Invalid TCP handshake'
            }
        } finally { $peer.Dispose() }
        docker stop --time 60 $id | Out-Null
        if ($LASTEXITCODE -or (docker inspect -f '{{.State.ExitCode}}' $id) -ne '0') { throw 'Unclean shutdown' }
        Write-Host "PASS $Image HTTP count=0 live/storage/ready=200 TCP OpenConnection=200 SIGTERM exit=0"
    } catch {
        docker logs --tail 60 $id
        throw
    } finally { docker rm -fv $id | Out-Null }
}
