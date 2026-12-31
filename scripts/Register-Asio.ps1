param([string]$DllPath, [switch]$Unregister, [switch]$Plan)
$ErrorActionPreference = 'Stop'
if (!$DllPath) {
    $packagedPath = Join-Path $PSScriptRoot '../asio/Auralis.VirtualAsio.dll'
    $DllPath = if (Test-Path -LiteralPath $packagedPath -PathType Leaf) { $packagedPath } else { Join-Path $PSScriptRoot '../artifacts/asio/Auralis.VirtualAsio.dll' }
}
$resolved = [IO.Path]::GetFullPath($DllPath)
if (!(Test-Path -LiteralPath $resolved -PathType Leaf) -or [IO.Path]::GetFileName($resolved) -ne 'Auralis.VirtualAsio.dll') { throw 'Supply the full path of the built or installed Auralis.VirtualAsio.dll.' }
$registrationTool = Join-Path $env:SystemRoot 'System32/regsvr32.exe'
if (![Environment]::Is64BitProcess) { $registrationTool = Join-Path $env:SystemRoot 'Sysnative/regsvr32.exe' }
$arguments = @('/s')
if ($Unregister) { $arguments += '/u' }
$arguments += ('"' + $resolved + '"')
if ($Plan) {
    [pscustomobject]@{ Operation = $(if ($Unregister) { 'Unregister' } else { 'Register' }); Tool = $registrationTool; Arguments = $arguments; DllPath = $resolved; RequiresAdministrator = $true; ChangesMade = $false }
    return
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'ASIO COM registration writes HKLM. Run this explicitly from an elevated PowerShell session.' }
$registration = Start-Process -FilePath $registrationTool -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
if ($registration.ExitCode -ne 0) { throw "ASIO registration failed with exit code $($registration.ExitCode)." }
if ($Unregister) { Write-Output 'Auralis virtual ASIO registration removed. The DLL file remains in place.' }
else { Write-Output 'Auralis Virtual Audio is registered for x64 ASIO hosts. Restart the DAW device list to select it.' }
