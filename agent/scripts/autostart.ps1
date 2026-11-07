<#
.SYNOPSIS
  Runs the voice agent worker by itself whenever you log in to Windows.

.DESCRIPTION
  With no switch: registers the scheduled task "Frontly voice agent", which runs scripts/run-worker.ts
  with no window at log-on, and starts it now. run-worker.ts keeps the worker running and writes its
  output to agent/logs/worker.log. Safe to run again. Needs no administrator rights: the task is yours
  and runs only while you are logged in.

    .\scripts\autostart.ps1           set it up and start the worker
    .\scripts\autostart.ps1 -Stop     stop the worker until the next log-in (or -Start)
    .\scripts\autostart.ps1 -Start    start it again
    .\scripts\autostart.ps1 -Remove   stop it and delete the task

  While it runs there is no need for `npm run dev`; a second worker would only share the calls.
#>
param([switch]$Start, [switch]$Stop, [switch]$Remove)

$ErrorActionPreference = 'Stop'
$taskName = 'Frontly voice agent'
$agent = Split-Path $PSScriptRoot -Parent
$pidFile = Join-Path $agent 'logs\worker.pid'

function Stop-Worker {
    # Task Scheduler's own Stop leaves the processes running, so end run-worker.ts itself: the worker it
    # started goes with it.
    if (Test-Path $pidFile) {
        $id = [int](Get-Content $pidFile)
        $proc = Get-CimInstance Win32_Process -Filter "ProcessId=$id"
        if ($proc -and $proc.CommandLine -match 'run-worker\.ts') {
            Stop-Process -Id $id -Force
            "Stopped the worker."
            return
        }
    }
    "The worker was not running."
}

if ($Stop -or $Remove) {
    Stop-Worker
    if ($Remove) {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
        "Removed the task '$taskName'."
    }
    return
}

if (-not $Start) {
    $user = "$env:USERDOMAIN\$env:USERNAME"
    $node = (Get-Command node).Source
    $script = Join-Path $PSScriptRoot 'run-worker.ts'

    # conhost --headless gives node a console with no window. (Windows 11 opens consoles in Windows
    # Terminal, which would show one.)
    $action = New-ScheduledTaskAction -Execute "$env:WINDIR\System32\conhost.exe" `
        -Argument "--headless `"$node`" `"$script`"" -WorkingDirectory $agent
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
    # No time limit (the default stops a task after three days), and keep going on battery.
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) `
        -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
        -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)

    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal `
        -Settings $settings -Force `
        -Description 'Keeps the Frontly voice agent worker connected to LiveKit so phone calls are answered. Log: agent\logs\worker.log' |
        Out-Null
    "Registered '$taskName': the worker starts when $user logs in."
}

Start-ScheduledTask -TaskName $taskName
"Started. Its log: $(Join-Path $agent 'logs\worker.log')"
