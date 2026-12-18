# Windows PowerShell 5.1. Replay synthetic accessibility nodes, never open Zoom.
param([string]$TestPipe)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\scripts\controller\ZoomDesktop.ps1')

function Assert-True($Test, $Message) { if (!$Test) { throw $Message } }
function Assert-Rejected([scriptblock]$Command, $Pattern) {
    try { & $Command | Out-Null } catch {
        if ($_.Exception.Message -match $Pattern) { return }
        throw
    }
    throw "Expected refusal matching $Pattern"
}
function Node($Role,$Name,$Depth=1,$State=0) {
    $node = [pscustomobject]@{ Role=$Role; Name=$Name; Depth=$Depth; State=$State }
    $node | Add-Member ScriptMethod Invoke {
        $script:clicks += $this.Name
    }
    $node
}
$script:clicks = @()
$script:unlocked = $true
$session = '123456789012345678901234'
function Get-SessionKey($Window) { $session }
function Test-Unlocked { $script:unlocked }
function Get-Controls($Window) { $Window }
function Get-ZoomWindows($Class) {}
function Get-Panel {
    Node 43 'Mute, currently unmuted, Alt+A, Original sound for musician is on. Mute my audio (Alt+A)'
    Node 43 'Start my video, Alt+V'
    Node 43 'Participants, close panel, 12 participants, Alt+U'
    Node 43 'End, Alt+Q'
}
if ($TestPipe) {
    if ($TestPipe -cnotmatch '^ZoomTest[0-9a-f]{32}$') { throw 'Expected a private test pipe' }
    $pipe = New-ZoomPipe ([Security.Principal.WindowsIdentity]::GetCurrent().User) $TestPipe
    try {
        [Console]::WriteLine('Ready')
        Receive-ZoomRequest $pipe
        Receive-ZoomRequest $pipe
    } finally { $pipe.Dispose() }
    return
}
$state = Invoke-Zoom @{action='status'}
Assert-True ($state.profile -eq 'Singing' -and $state.mic -eq 'live' -and $state.video -eq 'off' -and $state.participants -eq 12) 'Toolbar detection'
$muted = Get-LiveState @((Node 43 'Unmute, currently muted, Alt+A'),(Node 43 'Stop my video, Alt+V'))
Assert-True ($muted.profile -eq 'unknown' -and $muted.lastProfile -eq 'Singing' -and $muted.mic -eq 'muted' -and $muted.video -eq 'on') 'Muted profile must be labelled as historical'
Assert-True ((Get-LiveState (Node 43 'Mute, currently unmuted, Noise removal is on')).profile -eq 'Speaking') 'Noise removal'
$menu = @((Node 12 'Original sound for musicians, Checked'),(Node 12 'Noise removal (default), Unchecked'))
Assert-True ((Read-Profile $menu) -eq 'Singing') 'Menu readback'
Assert-Rejected { Read-Profile ($menu + (Node 12 'Noise removal (default), Checked')) } 'checked microphone mode'
Assert-Rejected { Invoke-Zoom @{action='end';target=$session} } 'Confirmation required'
Assert-Rejected { Invoke-Zoom @{action='end';target='stale';confirm=$true} } 'window changed'
Assert-Rejected { Invoke-Zoom @{action='videoOn';target='stale'} } 'window changed'
Assert-Rejected { Invoke-Control @((Node 43 'Start'),(Node 43 'Start')) '^Start$' } 'uniquely'
Assert-Rejected { Invoke-Control (Node 43 'Start' 1 1) '^Start$' } 'uniquely'
$null = Invoke-Zoom @{action='unmute';target=$session}
$script:unlocked = $false
Assert-True ((Invoke-Zoom @{action='end';target=$session;confirm=$true}).state -eq 'locked') 'Locked desktop'
Assert-True ($script:clicks.Count -eq 0) 'Unexpected invocation'

$agendaItems = @(
    Node 20 '(Agenda) Monday, January 4, 2027, 0 all day events'
    Node 34 '9:00 AM to 10:00 AM In 20 min'
    Node 57 'More options for Morning session' 2
    Node 43 'Start' 2
    Node 34 '11:00 AM to 12:00 PM Next'
    Node 57 'More options for Practice' 2
    Node 43 'Join' 2 1
)
$rows = @(Read-AgendaRows $agendaItems)
$event = $rows[0].Summary
Assert-True ($rows.Count -eq 1 -and $event.title -eq 'Morning session' -and $event.date -eq '2027-01-04' -and $event.key -cmatch '^[a-f0-9]{24}$') 'Agenda parsing'
$agendaItems[1].Name = '9:00 AM to 10:00 AM In 19 min'
Assert-True ((Read-AgendaRows $agendaItems).Summary.key -eq $event.key) 'Countdown changed key'
$card = @((Node 41 'Morning session'),(Node 41 'Monday January 4, 9:00 - 10:00 AM'),(Node 43 'Start'))
Assert-True (Test-CardMatches $card $event) 'Matching event card'
$card[2].Name = 'Join'
Assert-True (!(Test-CardMatches $card $event)) 'Wrong action accepted'
$card[2].Name = 'Start'
$card[1].Name = 'Monday January 4, 8:00 - 10:00 AM'
Assert-True (!(Test-CardMatches $card $event)) 'Wrong time accepted'
$agendaItems[5].Name = 'More options for Another meeting'
$agendaItems[6].State = 0
Assert-True (@(Read-AgendaRows $agendaItems).Count -eq 2) 'Join row missing'

# Exercise the scheduled action end to end with synthetic Zoom windows.
$script:unlocked = $true
$script:clicks = @()
$script:agendaItems[6].State = 1
$card[1].Name = 'Monday January 4, 9:00 - 10:00 AM'
function Start-Sleep($Milliseconds) {}
function Get-Panel {}
function Get-ZoomWindows($Class) {
    if ($Class -eq 'ZPPTMainFrmWndClassEx') { Node 37 'Meetings 2 of 5' 1 2 }
}
function Get-AgendaItems {
    Node 43 'Today, Monday January 4'
    $script:agendaItems
}
function Get-CardItems {
    if ($script:clicks -contains $script:agendaItems[1].Name) { $script:card }
}
function Wait-Meeting { @{state='preview'} }
$list = Invoke-Zoom @{action='agenda'}
Assert-True ($list.meetings -is [array] -and $list.meetings.Count -eq 1 -and $list.meetings[0].key -eq $event.key) 'Single agenda entry'
$start = @{action='startScheduled';target=$event.key;confirm=$true}
$script:agendaItems[2].Name = 'More options for Changed'
Assert-Rejected { Invoke-Zoom $start } 'scheduled meeting'
$script:agendaItems[2].Name = 'More options for Morning session'
$card[0].Name = 'Unrelated event'
Assert-Rejected { Invoke-Zoom $start } 'details did not match'
Assert-True ($script:clicks -notcontains 'Start') 'Started wrong meeting'
$script:clicks = @()
$card[0].Name = 'Morning session'
Assert-True ((Invoke-Zoom $start).state -eq 'preview' -and $script:clicks[-1] -eq 'Start') 'Scheduled start did not reach preview'

# Zoom can show the action only on the details card for a later meeting.
$script:clicks = @()
$future = [datetime]::Today.AddDays(1)
$header = $future.ToString('dddd, MMMM d, yyyy',[cultureinfo]::InvariantCulture)
$label = $future.ToString('dddd MMMM d',[cultureinfo]::InvariantCulture)
$script:agendaItems = @(
    Node 20 "(Agenda) $header, 0 all day events"
    Node 34 '1:00 PM to 2:00 PM Afternoon session'
    Node 43 'Open Chat Afternoon session' 3
    Node 57 'More options for Afternoon session' 4
)
$script:card = @(
    Node 41 'Afternoon session'
    Node 41 "$label, 1:00 - 2:00 PM"
    Node 43 ' Start'
    Node 57 'More options for Afternoon session'
    Node 43 'Close'
)
function Get-CardItems {
    if ($script:clicks[-1] -eq $script:agendaItems[1].Name) { $script:card }
}
$list = Invoke-Zoom @{action='agenda'}
Assert-True ($list.meetings.Count -eq 1 -and $list.meetings[0].button -eq 'Start') 'Missing meeting with Start only on its card'
Assert-True ($script:clicks[-1] -eq 'Close' -and $script:clicks -notcontains ' Start') 'Listing activated a meeting or left the card open'
$target = $list.meetings[0].key
$script:agendaItems += Node 43 'Start' 2
Assert-True ((Invoke-Zoom @{action='agenda'}).meetings[0].key -eq $target) 'Key changed when inline Start appeared'
$script:agendaItems = $script:agendaItems[0..3]
$script:card[2].Name = 'Join'
$list = Invoke-Zoom @{action='agenda'}
Assert-True ($list.meetings[0].button -eq 'Join' -and $list.meetings[0].key -ne $target) 'Card-only Join identity'
Assert-Rejected { Invoke-Zoom @{action='startScheduled';target=$target;confirm=$true} } 'details did not match|scheduled meeting'
Assert-True ($script:clicks -notcontains 'Join') 'Changed action executed'
$script:card[2].State = 1
Assert-True ((Invoke-Zoom @{action='agenda'}).meetings.Count -eq 0) 'Disabled card action listed'
$script:card[2].State = 0
$script:card += Node 43 'Start'
Assert-True ((Invoke-Zoom @{action='agenda'}).meetings.Count -eq 0) 'Ambiguous card actions listed'
$script:card = $script:card[0..4]
$script:card[1].Name = "$label, 1:00 - 3:00 PM"
Assert-True ((Invoke-Zoom @{action='agenda'}).meetings.Count -eq 0) 'Wrong time listed'
$script:card[1].Name = "$label, 1:00 - 2:00 PM"
$script:card[2].Name = ' Start'
$script:clicks = @()
Assert-True ((Invoke-Zoom @{action='startScheduled';target=$target;confirm=$true}).state -eq 'preview' -and $script:clicks[-1] -eq ' Start') 'Card-only confirmed start'
$script:agendaItems[0].Name = '(Agenda) Monday, January 4, 2021, 0 all day events'
$script:clicks = @()
Assert-True ((Invoke-Zoom @{action='agenda'}).meetings.Count -eq 0 -and $script:clicks -notcontains $script:agendaItems[1].Name) 'Opened a completed event'
Write-Host 'PASS Zoom desktop accessibility replay, mode, lock, confirmation and agenda identity'
