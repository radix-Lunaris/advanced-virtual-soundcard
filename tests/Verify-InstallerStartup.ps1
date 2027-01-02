#requires -Version 5.1
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path $PSScriptRoot -Parent
. (Join-Path $repository 'scripts/Auralis.Startup.ps1')
. (Join-Path $repository 'scripts/Auralis.Version.ps1')
$script:checks=0
function Assert-Startup([bool]$Condition,[string]$Message) {
    if (!$Condition) { throw $Message }
    $script:checks++
}
function Clone($Value) { return ($Value | ConvertTo-Json -Depth 16 -Compress | ConvertFrom-Json) }
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$name='Auralis-ConsoleStartup-'+$sid
$root=Join-Path ([IO.Path]::GetTempPath()) 'Auralis'
$exe=Join-Path $root 'app/Auralis.exe'
$legacyCommand='"'+(Join-Path ([Environment]::SystemDirectory) 'schtasks.exe')+'" /Run /TN "'+$name+'"'
$command='"'+$exe+'" --startup-task'
$script:tasks=@{}
$script:state=$null
$script:writes=0
$script:failure=''
$script:fired=$false
function Reset-Fixture {
    $script:tasks=@{}
    $script:state=[pscustomobject]@{UserSid=$sid;Run=$null;Marker=$null;RunKind='String';MarkerKind='String'}
    $script:writes=0
    $script:failure=''
    $script:fired=$false
}
function Assert-AuralisStartupInstallation([string]$InstallPath) {
    if ($InstallPath -ine $root) { throw 'Unexpected installation target.' }
}
function Get-AuralisStartupUserState([string]$UserSid) {
    if ($UserSid -ine $sid) { throw 'Fixture user hive is not loaded.' }
    return (Clone $script:state)
}
function Set-AuralisStartupUserState($State) {
    $script:writes++
    $script:state=Clone $State
    if ($script:failure -eq 'preferences' -and !$script:fired) { $script:fired=$true; throw 'Injected preference write failure.' }
}
function New-ScheduledTaskAction([string]$Execute,[string]$Argument,[string]$WorkingDirectory) {
    return [pscustomobject]@{Execute=$Execute;Arguments=$Argument;WorkingDirectory=$WorkingDirectory}
}
function New-ScheduledTaskPrincipal([string]$UserId,[string]$LogonType,[string]$RunLevel) {
    return [pscustomobject]@{UserId=$UserId;LogonType=$LogonType;RunLevel=$RunLevel}
}
function New-ScheduledTaskSettingsSet([switch]$AllowStartIfOnBatteries,[switch]$DontStopIfGoingOnBatteries,[TimeSpan]$ExecutionTimeLimit,[string]$MultipleInstances) {
    return [pscustomobject]@{AllowStartIfOnBatteries=[bool]$AllowStartIfOnBatteries;DontStopIfGoingOnBatteries=[bool]$DontStopIfGoingOnBatteries;ExecutionTimeLimit=$ExecutionTimeLimit;MultipleInstances=$MultipleInstances}
}
function New-ScheduledTask($Action,$Principal,$Settings,[string]$Description) {
    return [pscustomobject]@{Actions=@($Action);Principal=$Principal;Settings=$Settings;Description=$Description;TaskName='';Triggers=@()}
}
function Get-ScheduledTask {
    [CmdletBinding()]param([string]$TaskName,[string]$TaskPath)
    foreach ($key in @($script:tasks.Keys)) { if ($key -like $TaskName) { $script:tasks[$key] } }
}
function Export-ScheduledTask([string]$TaskName,[string]$TaskPath) { return ($script:tasks[$TaskName] | ConvertTo-Json -Depth 16 -Compress) }
function Register-ScheduledTask {
    [CmdletBinding()]param([string]$TaskName,[string]$TaskPath,$InputObject,[string]$Xml,[switch]$Force)
    if ($script:failure -eq 'task' -and !$script:fired) { $script:fired=$true; throw 'Injected task registration failure.' }
    $value=if ($Xml) { $Xml | ConvertFrom-Json } else { $InputObject }
    $value.TaskName=$TaskName
    $script:tasks[$TaskName]=$value
    return $value
}
function Unregister-ScheduledTask {
    [CmdletBinding(SupportsShouldProcess=$true)]param([string]$TaskName,[string]$TaskPath)
    $script:tasks.Remove($TaskName)
}
function Expect-Rejected([scriptblock]$Action,[string]$Message) {
    $rejected=$false
    try { & $Action } catch { $rejected=$true }
    Assert-Startup $rejected $Message
}

Reset-Fixture
$first=Register-AuralisInstallationStartup $root $sid
Assert-Startup ($first.TaskName -eq $name -and $first.StartupEnabled) 'Initial opt-in did not enable the expected task.'
Assert-Startup ($script:state.Run -ceq $command -and $script:state.Marker -ceq $name) 'Initial opt-in did not write the requesting user preferences.'
$task=$script:tasks[$name]
Assert-Startup ($task.Actions.Count -eq 1 -and $task.Actions[0].Execute -ceq $exe -and $task.Actions[0].Arguments -ceq '--startup') 'The task action is not the fixed Auralis startup command.'
Assert-Startup ($task.Actions[0].WorkingDirectory -eq (Split-Path $exe -Parent)) 'The task working directory changed.'
Assert-Startup ($task.Principal.UserId -ceq $sid -and $task.Principal.RunLevel -ceq 'Highest' -and $task.Principal.LogonType -ceq 'Interactive') 'The task principal, permission or password-free login type changed.'
Assert-Startup ($task.Settings.AllowStartIfOnBatteries -and $task.Settings.DontStopIfGoingOnBatteries -and $task.Settings.ExecutionTimeLimit -eq [TimeSpan]::Zero -and $task.Settings.MultipleInstances -ceq 'IgnoreNew') 'The task battery, duration or duplicate policy changed.'
Assert-Startup ($task.Triggers.Count -eq 0) 'The task must rely on the console startup preference instead of an independent trigger.'
$null=Register-AuralisInstallationStartup $root $sid
Assert-Startup ($script:tasks.Count -eq 1 -and $script:state.Run -ceq $command) 'Repeated registration created duplicate tasks or changed the startup command.'
$script:state.Run=$legacyCommand
$null=Register-AuralisInstallationStartup $root $sid
Assert-Startup ($script:state.Run -ceq $command) 'The legacy schtasks console login command was not migrated.'
$script:state.Run=$null
$disabled=Register-AuralisInstallationStartup $root $sid
Assert-Startup (!$disabled.StartupEnabled -and $null -eq $script:state.Run -and $script:state.Marker -ceq $name) 'An update re-enabled a startup preference disabled in the console.'
$script:tasks.Clear()
$repaired=Register-AuralisInstallationStartup $root $sid
Assert-Startup (!$repaired.StartupEnabled -and $script:tasks.Count -eq 1 -and $null -eq $script:state.Run) 'Repairing a missing task changed the disabled preference.'

Reset-Fixture
$script:state.Run='"'+$exe+'" --startup'
$null=Register-AuralisInstallationStartup $root $sid
Assert-Startup ($script:state.Run -ceq $command) 'An existing direct startup command was not migrated on explicit opt-in.'
foreach ($conflict in @('run','marker','action','principal')) {
    Reset-Fixture
    $null=Register-AuralisInstallationStartup $root $sid
    switch ($conflict) {
        'run' { $script:state.Run='Other software' }
        'marker' { $script:state.Marker='Other task' }
        'action' { $script:tasks[$name].Actions[0].Execute='C:\Other.exe' }
        'principal' { $script:tasks[$name].Principal.UserId='S-1-5-18' }
    }
    $beforeState=$script:state | ConvertTo-Json -Compress
    $beforeTask=Export-ScheduledTask $name '\'
    Expect-Rejected { $null=Register-AuralisInstallationStartup $root $sid } ('A conflicting '+$conflict+' registration was overwritten.')
    Assert-Startup (($script:state | ConvertTo-Json -Compress) -ceq $beforeState -and (Export-ScheduledTask $name '\') -ceq $beforeTask) 'A rejected registration changed the previous state.'
}
foreach ($faultCase in @('task','preferences')) {
    foreach ($existing in @($false,$true)) {
        Reset-Fixture
        if ($existing) { $null=Register-AuralisInstallationStartup $root $sid; $script:state.Run=$null }
        $beforeState=$script:state | ConvertTo-Json -Compress
        $beforeTask=if ($existing) {Export-ScheduledTask $name '\'} else {''}
        $script:failure=$faultCase
        Expect-Rejected { $null=Register-AuralisInstallationStartup $root $sid } 'An injected startup failure was not reported.'
        Assert-Startup (($script:state | ConvertTo-Json -Compress) -ceq $beforeState) 'Startup failure did not restore exact user preferences.'
        Assert-Startup ($(if ($existing) {(Export-ScheduledTask $name '\') -ceq $beforeTask} else {$script:tasks.Count -eq 0})) 'Startup failure did not restore the original scheduled task.'
    }
}
Reset-Fixture
$script:failure='task'
$output=@(Complete-AuralisStartupRegistration $root $sid 3>&1)
Assert-Startup (@($output | Where-Object {$_ -like 'AURALIS_STARTUP|warning|*'}).Count -eq 1) 'An optional startup failure did not produce a completion warning.'
Assert-Startup ($script:tasks.Count -eq 0 -and $null -eq $script:state.Run) 'An optional startup failure left partial state.'

Reset-Fixture
$null=Register-AuralisInstallationStartup $root $sid
$other=Clone $script:tasks[$name]
$other.TaskName=$name+'-42'
$other.Actions[0].Execute='C:\Other.exe'
$other.Principal.UserId=$sid+'-42'
$script:tasks[$other.TaskName]=$other
Remove-AuralisInstallationStartup $root
Assert-Startup (!$script:tasks.ContainsKey($name) -and $script:tasks.ContainsKey($other.TaskName)) 'Uninstall removed an unrelated task or left the owned task.'
Assert-Startup ($null -eq $script:state.Run -and $null -eq $script:state.Marker) 'Uninstall left the owned user startup entries.'

$version=Get-AuralisSourceVersion
[xml]$setup=Get-Content -LiteralPath (Join-Path $repository 'installer/Auralis.Setup/Auralis.Setup.csproj') -Raw
Assert-Startup ($version -match '^2\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$') 'The owner-authorized 2.x three-part source version was not applied.'
Assert-Startup ($setup.Project.PropertyGroup.Version -ceq $version) 'App and installer source versions disagree.'
foreach ($scriptName in @('Build-Installer.ps1','Package-Auralis.ps1')) {
    $plan=& (Join-Path $repository ('scripts/'+$scriptName)) -Plan | Out-String | ConvertFrom-Json
    Assert-Startup ($plan.version -ceq $version) 'A default build plan uses a stale hardcoded version.'
    $preview=& (Join-Path $repository ('scripts/'+$scriptName)) -Plan -Version '1.0.1-preview.1+check.2' | Out-String | ConvertFrom-Json
    Assert-Startup ($preview.version -ceq '1.0.1-preview.1+check.2') 'A build plan lost prerelease or build metadata.'
}
$install=Join-Path $repository 'scripts/Install-Auralis.ps1'
$defaultPlan=& $install -Plan | Out-String | ConvertFrom-Json
Assert-Startup (!$defaultPlan.registerElevatedStartup -and $defaultPlan.preservesExistingStartup) 'A default install silently opts into administrator startup or discards existing settings.'
$selectedPlan=& $install -Plan -RegisterElevatedStartup -StartupUserSid $sid | Out-String | ConvertFrom-Json
Assert-Startup ($selectedPlan.registerElevatedStartup -and $selectedPlan.startupUserSid -ceq $sid) 'The installer plan lost explicit startup consent or the requesting user.'
Expect-Rejected { & $install -Plan -RegisterElevatedStartup -RecoveryAction restore-application | Out-Null } 'Recovery accepted a new startup registration.'
Write-Output ("$script:checks installer startup and version checks passed. No host tasks or registry entries were modified.")
