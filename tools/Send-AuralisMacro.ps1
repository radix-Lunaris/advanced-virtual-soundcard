[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$DestinationAddress,
    [Parameter(Mandatory = $true)][string]$MacroId,
    [ValidateRange(1, 65535)][int]$Port = 6980,
    [string]$StreamName = 'Command1',
    [Nullable[float]]$Value = $null,
    [uint32]$Sequence = [uint32]([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() -band 4294967295)
)
$ErrorActionPreference = 'Stop'
$destinationIp = [System.Net.IPAddress]::Parse($DestinationAddress)
if ($destinationIp.AddressFamily -ne [System.Net.Sockets.AddressFamily]::InterNetwork -or $destinationIp.Equals([System.Net.IPAddress]::Any) -or $destinationIp.GetAddressBytes()[0] -ge 224) { throw 'A unicast IPv4 destination is required.' }
if ($StreamName.Length -lt 1 -or $StreamName.Length -gt 16 -or $StreamName -match '[^ -~]' -or [string]::IsNullOrWhiteSpace($StreamName)) { throw 'StreamName must contain 1-16 printable ASCII characters.' }
if ([string]::IsNullOrWhiteSpace($MacroId) -or $MacroId.Length -gt 128) { throw 'MacroId must contain 1-128 characters.' }
$command = @{ macroId = $MacroId }
if ($null -ne $Value) {
    $level = [float]$Value
    if ([float]::IsNaN($level) -or [float]::IsInfinity($level) -or $level -lt 0 -or $level -gt 1) { throw 'Value must be between 0 and 1.' }
    $command.value = $level
}
$payload = [System.Text.Encoding]::UTF8.GetBytes(($command | ConvertTo-Json -Compress))
if ($payload.Length -gt 1436) { throw 'The encoded command exceeds the VBAN packet limit.' }
$packet = [byte[]]::new(28 + $payload.Length)
[System.Text.Encoding]::ASCII.GetBytes('VBAN').CopyTo($packet, 0)
$packet[4] = 0x52; $packet[7] = 0x10
[System.Text.Encoding]::ASCII.GetBytes($StreamName).CopyTo($packet, 8)
$counter = [System.BitConverter]::GetBytes($Sequence)
if (-not [System.BitConverter]::IsLittleEndian) { [array]::Reverse($counter) }
$counter.CopyTo($packet, 24); $payload.CopyTo($packet, 28)
$client = [System.Net.Sockets.UdpClient]::new()
try {
    $sent = $client.Send($packet, $packet.Length, [System.Net.IPEndPoint]::new($destinationIp, $Port))
    Write-Output "Sent $sent bytes, sequence $Sequence, macro $MacroId to $($DestinationAddress):$Port. UDP provides no delivery acknowledgement."
}
finally { $client.Dispose() }
