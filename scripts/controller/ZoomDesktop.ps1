# Windows PowerShell 5.1. Runs only as the signed-in Zoom user.
$ErrorActionPreference = 'Stop'
$script:sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId

Add-Type -AssemblyName Accessibility
Add-Type -ReferencedAssemblies Accessibility -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using Accessibility;

public class Acc
{
    [DllImport("user32.dll")]
    static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetUserObjectInformation(IntPtr h, int index, System.Text.StringBuilder name, int len, out int required);
    public static bool Unlocked()
    {
        IntPtr h = OpenInputDesktop(0, false, 1);
        if (h == IntPtr.Zero)
            return false;
        try
        {
            var name = new System.Text.StringBuilder(128);
            int required;
            return GetUserObjectInformation(h, 2, name, 256, out required) && name.ToString() == "Default";
        }
        finally
        {
            CloseDesktop(h);
        }
    }

    public static int ProcessId(int handle)
    {
        int pid;
        GetWindowThreadProcessId(new IntPtr(handle), out pid);
        return pid;
    }

    [DllImport("oleacc.dll")]
    static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible acc);
    [DllImport("oleacc.dll")]
    static extern int AccessibleChildren(IAccessible acc, int start, int count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] kids, out int obtained);
    public static IAccessible Root(int h)
    {
        Guid g = typeof(IAccessible).GUID;
        IAccessible a;
        AccessibleObjectFromWindow(new IntPtr(h), 0xfffffffc, ref g, out a);
        return a;
    }

    public static object[] Children(IAccessible a)
    {
        int n = Math.Min(3000, a.accChildCount);
        object[] c = new object[n];
        int m;
        if (n > 0 && AccessibleChildren(a, 0, n, c, out m) < 0)
            return new object[0];
        return c;
    }

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
    public static void Esc(int h)
    {
        PostMessage(new IntPtr(h), 0x100, new IntPtr(27), IntPtr.Zero);
        PostMessage(new IntPtr(h), 0x101, new IntPtr(27), IntPtr.Zero);
    }

    delegate bool EnumProc(IntPtr h, IntPtr data);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumProc cb, IntPtr data);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    public class Window
    {
        public int NativeWindowHandle;
        public string ClassName;
    }

    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr data);
    public static Window[] Sub(int handle)
    {
        var result = new System.Collections.Generic.List<Window>();
        EnumChildWindows(new IntPtr(handle), delegate (IntPtr h, IntPtr d)
        {
            {
                var s = new System.Text.StringBuilder(256);
                GetClassName(h, s, 256);
                result.Add(new Window { NativeWindowHandle = h.ToInt32(), ClassName = s.ToString() });
            }

            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }

    public static Window[] Windows(int[] ids)
    {
        var result = new System.Collections.Generic.List<Window>();
        EnumWindows(delegate (IntPtr h, IntPtr d)
        {
            int pid;
            GetWindowThreadProcessId(h, out pid);
            if (IsWindowVisible(h) && Array.IndexOf(ids, pid) >= 0)
            {
                var s = new System.Text.StringBuilder(256);
                GetClassName(h, s, 256);
                result.Add(new Window { NativeWindowHandle = h.ToInt32(), ClassName = s.ToString() });
            }

            return true;
        }, IntPtr.Zero);
        return result.ToArray();
    }

    public class Node
    {
        internal IAccessible a;
        internal int i;
        public int Role, State, Depth;
        public string Name;
        public void Invoke()
        {
            if (!Unlocked())
                throw new InvalidOperationException();
            a.accDoDefaultAction(i);
        }
    }

    static void Walk(IAccessible a, int i, int d, System.Collections.Generic.List<Node> l)
    {
        if (a == null || d > 30 || l.Count > 3000)
            return;
        try
        {
            int state = (int)a.get_accState(i);
            if ((state & 0x8000) != 0)
                return;
            l.Add(new Node { a = a, i = i, Role = (int)a.get_accRole(i), State = state, Name = a.get_accName(i), Depth = d });
        }
        catch
        {
        }

        if (i == 0)
            try
            {
                foreach (object k in Children(a))
                {
                    if (k is int)
                        Walk(a, (int)k, d + 1, l);
                    else
                        Walk(k as IAccessible, 0, d + 1, l);
                }
            }
            catch
            {
            }
    }

    public static Node[] Get(int h)
    {
        var list = new System.Collections.Generic.List<Node>();
        Walk(Root(h), 0, 0, list);
        return list.ToArray();
    }
}
"@

function Get-ZoomWindows([string]$Class) {
    $ids = [int[]]@(Get-Process Zoom -ErrorAction SilentlyContinue | Where-Object SessionId -eq $script:sessionId | ForEach-Object Id)
    if (!$ids.Count) { return }
    [Acc]::Windows($ids) | Where-Object ClassName -eq $Class
}
function Get-Controls($Window) {
    if (@($Window).Count -ne 1 -or !$Window) { throw 'Expected one Zoom window' }
    [Acc]::Get($Window.NativeWindowHandle)
}
function Get-One($Candidates, $Description) {
    if (!$Candidates -or @($Candidates).Count -ne 1) { throw "Cannot uniquely identify $Description" }
    $Candidates
}
function Invoke-Control($Items, $Pattern, $Role = 43) {
    $button = Get-One ($Items | Where-Object {
        $_.Role -eq $Role -and !($_.State -band 1) -and $_.Name -match $Pattern
    }) $Pattern
    $button.Invoke()
    Start-Sleep -Milliseconds 250
}
function Get-Panel {
    $parents = @(Get-ZoomWindows 'ConfMultiTabContentWndClass') + @(Get-ZoomWindows 'ZPToolBarParentWndClass')
    $panels = foreach ($parent in $parents) {
        [Acc]::Sub($parent.NativeWindowHandle) | Where-Object ClassName -eq 'ZPControlPanelClass'
    }
    if ($panels) { Get-One $panels 'meeting toolbar' }
}
function Get-ModeMenu {
    Get-ZoomWindows 'WCN_ModelessWnd' | Where-Object {
        (Get-Controls $_) | Where-Object Name -eq 'Microphone modes'
    }
}
$profiles = [ordered]@{
    Singing  = 'Original sound for musicians'
    Speaking = 'Noise removal (default)'
    Isolation = 'Personalized audio isolation'
}
function Read-Profile($Menu) {
    $items = Get-Controls $Menu
    $active = foreach ($mode in $profiles.Keys) {
        if ($items | Where-Object Name -eq ($profiles[$mode] + ', Checked')) { $mode }
    }
    Get-One $active 'checked microphone mode'
}
function Open-ModeMenu($Panel) {
    Invoke-Control (Get-Controls $Panel) '^Audio settings$' 57
    for ($i=0; $i -lt 10; $i++) {
        $menu = Get-ModeMenu
        if ($menu) { return Get-One $menu 'microphone modes menu' }
        Start-Sleep -Milliseconds 100
    }
    throw 'Audio menu unavailable'
}
function Invoke-Profile($Panel, $Mode) {
    if (Get-ModeMenu) { throw 'Audio menu already open' }
    try {
        $menu = Open-ModeMenu $Panel
        $before = Read-Profile $menu
        if ($Mode -eq 'ReadMode' -or $before -eq $Mode) { return $before }
        Invoke-Control (Get-Controls $menu) ('^' + [regex]::Escape($profiles[$Mode]) + ', Unchecked$') 12
        $menu = Get-ModeMenu
        if (!$menu) { $menu = Open-ModeMenu $Panel }
        $after = Read-Profile $menu
        if ($after -ne $Mode) { throw 'Zoom did not confirm the requested mode' }
        $after
    } finally {
        $open = Get-ModeMenu
        if ($open -and @($open).Count -eq 1) { [Acc]::Esc($open.NativeWindowHandle) }
    }
}
function Get-LiveState($Panel) {
    $controls = Get-Controls $Panel
    $state = [ordered]@{
        state='meeting'; session=(Get-SessionKey $Panel)
        mic='unknown'; video='unknown'; profile='unknown'; participants=$null
    }
    foreach ($button in $controls | Where-Object Role -eq 43) {
        switch -Regex ($button.Name) {
            '^Unmute, currently muted,' { $state.mic='muted' }
            '^Mute, currently unmuted,' { $state.mic='live' }
            'Original sound for musicians? is on' { $state.profile='Singing' }
            'Noise removal is on' { $state.profile='Speaking' }
            '^Start my video,' { $state.video='off' }
            '^Stop my video,' { $state.video='on' }
            '^Participants,.*?(\d+) participants?' { $state.participants=[int]$Matches[1] }
        }
    }
    if ($state.profile -ne 'unknown') {
        $script:lastProfile = $state.profile
    } elseif ($state.mic -eq 'muted') {
        $state.lastProfile = $script:lastProfile
    } else {
        $script:lastProfile = $null
    }
    $state
}

# Rotate the public identifier whenever the window or Zoom process changes.
function Get-SessionKey($Window) {
    $handle = $Window.NativeWindowHandle
    $processId = [Acc]::ProcessId($handle)
    $process = Get-Process -Id $processId
    if ($process.ProcessName -ne 'Zoom' -or $process.SessionId -ne $script:sessionId) { throw 'Unexpected window' }
    $identity = "$handle/$processId/$($process.StartTime.Ticks)"
    if ($identity -ne $script:identity) {
        $script:identity = $identity
        $script:lastProfile = $null
        $script:sessionKey = [guid]::NewGuid().ToString('N').Substring(0,24)
    }
    $script:sessionKey
}
function Assert-Target($Window, $Request) {
    if (!$Window -or (Get-SessionKey $Window) -cne $Request.target) { throw 'Zoom window changed' }
}
function Wait-Meeting([switch]$FromPreview) {
    for ($i=0; $i -lt 36; $i++) {
        Start-Sleep -Milliseconds 200
        $panel = Get-Panel
        if ($panel) { return Get-LiveState $panel }
        $preview = Get-ZoomWindows 'VideoPreviewWndClass'
        if ($preview -and !$FromPreview) { return @{state='preview';session=(Get-SessionKey (Get-One $preview 'preview'))} }
    }
    throw 'Start or join not confirmed'
}

# Zoom 7.2 embeds the agenda and each detail card in different WebView2 windows.
# Read only the corresponding document, never the invite text or meeting URL.
function Get-CalendarDocument($ParentClass, $DocumentName) {
    $documents = foreach ($parent in Get-ZoomWindows $ParentClass) {
        foreach ($view in [Acc]::Sub($parent.NativeWindowHandle)) {
            if ($view.ClassName -ne 'Chrome_RenderWidgetHostHWND') { continue }
            $items = @(Get-Controls $view)
            if ($items.Count -le 1) {
                # WebView2 starts with a "Chrome Legacy Window" placeholder after a cold launch.
                # An accessibility client request activates its document provider.
                $element = [Windows.Automation.AutomationElement]::FromHandle([IntPtr]$view.NativeWindowHandle)
                [void]$element.FindAll('Descendants',[Windows.Automation.Condition]::TrueCondition)
                $items = @(Get-Controls $view)
            }
            if ($items.Count -and $items[0].Role -eq 15 -and $items[0].Name -eq $DocumentName) {
                [pscustomobject]@{ Items=$items }
            }
        }
    }
    if ($documents) { (Get-One $documents $DocumentName).Items }
}
function Get-CardItems {
    Get-CalendarDocument 'BubblePopupContainerWnd' 'Zoom Calendar Event Card'
}
function Get-AgendaItems {
    Get-CalendarDocument 'ZPPTMainFrmWndClassEx' 'Zoom Calendar'
}
function Get-AgendaKey($Meeting, $Action) {
    # Use the same identity whether the action appears on the row or only on its card.
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $identity = "$($Meeting.date)|$($Meeting.start)|$($Meeting.end)|$Action|$($Meeting.title)"
        $bytes = [Text.Encoding]::UTF8.GetBytes($identity)
        ([BitConverter]::ToString($hash.ComputeHash($bytes))).Replace('-','').Substring(0,24).ToLowerInvariant()
    } finally { $hash.Dispose() }
}
function Read-AgendaRows($Items, $RequestedKey) {
    $day = $null
    for ($i=0; $i -lt $Items.Count; $i++) {
        $row = $Items[$i]
        if ($row.Role -eq 20 -and $row.Name -like '(Agenda)*') {
            $day = $null
            if ($row.Name -match '([A-Za-z]+, [A-Za-z]+ \d{1,2}, \d{4}), \d+ all day events?') {
                $day = [datetime]::ParseExact($Matches[1],'dddd, MMMM d, yyyy',[cultureinfo]::InvariantCulture)
            }
        }
        if ($row.Role -ne 34 -or !$row.Name) { continue }
        # Only buttons nested in this row count.
        $children = @(for ($j=$i+1; $j -lt $Items.Count -and $Items[$j].Depth -gt $row.Depth; $j++) {
            $Items[$j]
        })
        $buttons = @($children | Where-Object { $_.Role -eq 43 -and ([string]$_.Name).Trim() -in 'Start','Join' })
        if ($buttons.Count -and ((Get-One $buttons 'row action').State -band 1)) { continue }
        if (!$day -or $row.Name -notmatch '^(\d{1,2}:\d{2} [AP]M) to (\d{1,2}:\d{2} [AP]M) ') {
            if ($buttons.Count) { throw 'Unrecognised Zoom date or time' }
            continue
        }
        $start,$end = $Matches[1],$Matches[2]
        if (!$buttons.Count) {
            $endTime = [datetime]::ParseExact($end,'h:mm tt',[cultureinfo]::InvariantCulture)
            if ($day.Add($endTime.TimeOfDay) -le [datetime]::Now) { continue }
        }
        $menus = @($children | Where-Object {
            $_.Role -eq 57 -and $_.Name -match '^More options for .+' -and $_.Name -notin 'More options for Start','More options for Join'
        })
        if (!$buttons.Count -and $menus.Count -ne 1) { continue }
        $menu = Get-One $menus 'meeting title'
        $title = $menu.Name.Substring('More options for '.Length).Trim()
        if (!$title) { continue }
        $summary = [ordered]@{ date=$day.ToString('yyyy-MM-dd'); start=$start; end=$end; title=$title }
        if ($buttons.Count) {
            $command = $buttons[0].Name.Trim()
        } elseif ($RequestedKey) {
            # On confirmation only open the requested card. The caller must verify
            # the current action, title and time again before invoking anything.
            $command = 'Start','Join' | Where-Object { (Get-AgendaKey $summary $_) -ceq $RequestedKey }
        } else {
            $command = Read-CardAction $row $summary
        }
        if (!$command) { continue }
        $summary.button = $command
        $summary.key = Get-AgendaKey $summary $command
        [pscustomobject]@{ Summary=$summary; Row=$row }
    }
}
function Get-CardAction($Items, $Meeting) {
    $date = [datetime]::ParseExact($Meeting.date,'yyyy-MM-dd',[cultureinfo]::InvariantCulture)
    $prefix = $date.ToString('dddd MMMM d',[cultureinfo]::InvariantCulture)
    $start = $Meeting.start
    if ($start.Substring($start.Length-2) -eq $Meeting.end.Substring($Meeting.end.Length-2)) {
        $start = $start.Substring(0,$start.Length-3)
    }
    $expected = "$prefix, $start - $($Meeting.end)"
    $labels = @($Items | Where-Object Role -eq 41 | ForEach-Object { ([string]$_.Name).Trim() })
    if ($labels -cnotcontains $Meeting.title -or $labels -notcontains $expected) { return }
    $buttons = @($Items | Where-Object { $_.Role -eq 43 -and ([string]$_.Name).Trim() -in 'Start','Join' })
    if ($buttons.Count -eq 1 -and !($buttons[0].State -band 1)) { $buttons[0].Name.Trim() }
}
function Test-CardMatches($Items, $Meeting) {
    return (Get-CardAction $Items $Meeting) -ceq $Meeting.button
}
function Read-CardAction($Row, $Meeting) {
    if ((Get-Panel) -or (Get-ZoomWindows 'VideoPreviewWndClass') -or (Get-CardItems)) { throw 'Zoom is busy' }
    $card = @()
    $Row.Invoke()
    try {
        for ($attempt=0; $attempt -lt 10; $attempt++) {
            Start-Sleep -Milliseconds 150
            $card = @(Get-CardItems)
            if (!$card.Count) { continue }
            $action = Get-CardAction $card $Meeting
            if ($action) { return $action }
        }
    } finally {
        if ($card | Where-Object Name -ceq ('More options for ' + $Meeting.title)) {
            Invoke-Control $card '^Close$'
        }
    }
}
function Invoke-Agenda($Main, $Key) {
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
    if (Get-CardItems) { throw 'Close the current meeting details before listing' }
    $tab = Get-One ((Get-Controls $Main) | Where-Object { $_.Role -eq 37 -and $_.Name -match '^Meetings \d+ of \d+' }) 'Meetings tab'
    if (!($tab.State -band 2)) { $tab.Invoke(); Start-Sleep -Milliseconds 650 }
    for ($i=0; $i -lt 25; $i++) {
        $items = @(Get-AgendaItems)
        $today = $items | Where-Object { $_.Role -eq 43 -and $_.Name -match '^Today, ' }
        if ($today) { break }
        Start-Sleep -Milliseconds 200
    }
    (Get-One $today 'calendar Today button').Invoke()
    Start-Sleep -Milliseconds 650
    $loaded = $false
    for ($i=0; $i -lt 35; $i++) {
        $items = @(Get-AgendaItems)
        $hasRows = ($items | Where-Object Name -match '^\(Agenda\)') -and ($items | Where-Object Role -eq 34)
        $empty = ($items | Where-Object Name -eq 'No events available yet') -and !($items | Where-Object Name -eq 'Loading')
        if ($hasRows -or $empty) { $loaded = $true; break }
        Start-Sleep -Milliseconds 220
    }
    if (!$loaded) { throw 'Agenda did not finish loading' }
    $rows = @(Read-AgendaRows $items $Key)
    if ($rows | Group-Object { $_.Summary.key } | Where-Object Count -gt 1) { throw 'Ambiguous meetings with identical times and titles' }
    if (!$Key) { return @{state='agenda'; meetings=@($rows | ForEach-Object Summary)} }
    $chosen = Get-One ($rows | Where-Object { $_.Summary.key -eq $Key }) 'scheduled meeting. Refresh the list'
    if (Get-Panel) { throw 'Meeting already active' }
    # Re-open the exact row. Require matching label, date, time and enabled action.
    $started = $false
    $chosen.Row.Invoke()
    try {
        for ($i=0; $i -lt 15; $i++) {
            Start-Sleep -Milliseconds 180
            $card = @(Get-CardItems)
            if ($card.Count -and (Test-CardMatches $card $chosen.Summary)) {
                if ((Get-Panel) -or (Get-ZoomWindows 'VideoPreviewWndClass')) { throw 'Zoom is busy' }
                $actionButton = Get-One ($card | Where-Object {
                    $_.Role -eq 43 -and ([string]$_.Name).Trim() -eq $chosen.Summary.button -and !($_.State -band 1)
                }) 'verified meeting action'
                $actionButton.Invoke()
                $started = $true
                return Wait-Meeting
            }
        }
        throw 'Meeting details did not match the selected title, time and action'
    } finally {
        if (!$started -and $card.Count -and ($card | Where-Object Name -eq ('More options for ' + $chosen.Summary.title))) {
            Invoke-Control $card '^Close$'
        }
    }
}

function Test-Unlocked { [Acc]::Unlocked() }
function Invoke-Zoom($Request) {
    $action = $Request.action
    if (!(Test-Unlocked)) { $script:identity = $null; return @{state='locked'} }
    if ($action -in 'startInstant','startScheduled','confirmStart','end' -and $Request.confirm -ne $true) {
        throw 'Confirmation required'
    }
    $panel = Get-Panel
    $preview = Get-ZoomWindows 'VideoPreviewWndClass'
    $main = Get-ZoomWindows 'ZPPTMainFrmWndClassEx'
    if (!$panel) {
        if (Get-ZoomWindows 'ConfMultiTabContentWndClass') { throw 'Meeting controls unavailable' }
        if ($preview) {
            $preview = Get-One $preview 'preview'
            if ($action -eq 'status') { return @{state='preview';session=(Get-SessionKey $preview)} }
            if ($action -ne 'confirmStart') { throw 'Zoom preview is open' }
            Assert-Target $preview $Request
            $media = Get-ZoomWindows 'VideoPreviewFitPanelClass'
            foreach ($pattern in @('^Audio,Turn off','^Video,Turn off')) {
                $controls = Get-Controls $media
                if ($controls | Where-Object Name -match $pattern) { Invoke-Control $controls $pattern }
            }
            $controls = Get-Controls $media
            if (!($controls | Where-Object Name -eq 'Audio,Turn on,currently muted') -or
                !($controls | Where-Object Name -eq 'Video,Turn on,video currently off')) {
                throw 'Cannot confirm preview mic and camera are off'
            }
            Assert-Target (Get-One (Get-ZoomWindows 'VideoPreviewWndClass') 'preview') $Request
            Invoke-Control (Get-Controls $preview) '^(Start|Join)$'
            return Wait-Meeting -FromPreview
        }
        if ($action -eq 'open') {
            $paths = @("$env:APPDATA\Zoom\bin\Zoom.exe", "$env:ProgramFiles\Zoom\bin\Zoom.exe")
            $exe = $paths | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
            if (!$exe) { throw 'Open Zoom on the PC' }
            Start-Process -FilePath $exe
            Start-Sleep -Milliseconds 1000
            return Invoke-Zoom @{action='status'}
        }
        if (!$main) {
            $script:identity = $null
            if ($action -eq 'status') { return @{state='closed'} }
            throw 'Zoom window unavailable'
        }
        $main = Get-One $main 'Zoom Home'
        if ($action -eq 'agenda') { return Invoke-Agenda $main $null }
        if ($action -eq 'startScheduled' -and $Request.target -cmatch '^[a-f0-9]{24}$') {
            return Invoke-Agenda $main $Request.target
        }
        $controls = Get-Controls $main
        if ($action -eq 'startInstant') {
            Assert-Target $main $Request
            Invoke-Control $controls '^Start a new meeting'
            return Wait-Meeting
        }
        if ($action -ne 'status') { throw 'No active meeting' }
        $start = @($controls | Where-Object { $_.Role -eq 43 -and !($_.State -band 1) -and $_.Name -match '^Start a new meeting' })
        return @{state='desktop';session=(Get-SessionKey $main);canStart=($start.Count -eq 1)}
    }
    $state = Get-LiveState $panel
    if ($action -eq 'status') { return $state }
    Assert-Target $panel $Request
    if ($action -in 'singing','speaking','readMode') {
        $state.profile = Invoke-Profile $panel $action
        Assert-Target (Get-Panel) $Request
        $script:lastProfile = $state.profile
        $state.Remove('lastProfile')
        return $state
    }
    if ($action -eq 'end') {
        if (Get-ZoomWindows 'zLeaveWndClass') { throw 'End dialog already open' }
        Invoke-Control (Get-Controls $panel) '^End, Alt\+Q$'
        $dialog = Get-One (Get-ZoomWindows 'zLeaveWndClass') 'end confirmation'
        Assert-Target (Get-Panel) $Request
        Invoke-Control (Get-Controls $dialog) '^End meeting for all$'
        for ($i=0; $i -lt 20; $i++) {
            if (!(Get-Panel) -and !(Get-ZoomWindows 'ConfMultiTabContentWndClass')) {
                $script:identity = $null
                return Invoke-Zoom @{action='status'}
            }
            Start-Sleep -Milliseconds 250
        }
        throw 'Meeting end not confirmed'
    }
    $commands = @{
        Mute     = @('mic','muted','^Mute, currently unmuted,')
        Unmute   = @('mic','live','^Unmute, currently muted,')
        VideoOn  = @('video','on','^Start my video,')
        VideoOff = @('video','off','^Stop my video,')
    }
    if (!$commands.ContainsKey($Action)) { throw 'Unsupported action in meeting' }
    $field,$target,$pattern = $commands[$Action]
    if ($state[$field] -eq $target) { return $state }
    Invoke-Control (Get-Controls $panel) $pattern
    for ($i=0; $i -lt 15; $i++) {
        $state = Get-LiveState $panel
        if ($state[$field] -eq $target) { return $state }
        Start-Sleep -Milliseconds 150
    }
    throw 'Zoom did not confirm the requested action'
}

function New-ZoomPipe([Security.Principal.SecurityIdentifier]$ServiceSid, $Name='CameraController.Zoom') {
    $acl = New-Object IO.Pipes.PipeSecurity
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.SetOwner($user)
    $network = [Security.Principal.SecurityIdentifier]::new('S-1-5-2')
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($network,'FullControl','Deny'))
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($user,'FullControl','Allow'))
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($ServiceSid,'ReadWrite,ReadPermissions','Allow'))
    [IO.Pipes.NamedPipeServerStream]::new($Name,'InOut',1,'Byte','None',4096,65536,$acl)
}

function Receive-ZoomRequest($pipe) {
    $utf8 = [Text.UTF8Encoding]::new($false)
    $pipe.WaitForConnection()
    try {
        $reader = [IO.StreamReader]::new($pipe,$utf8,$false,1024,$true)
        try {
            $request = $reader.ReadLine() | ConvertFrom-Json
            $result = Invoke-Zoom $request
        } catch {
            # Never return raw Zoom labels, invitation data or exception text.
            $result = @{state='error'}
        } finally { $reader.Dispose() }
        $bytes = $utf8.GetBytes((ConvertTo-Json -InputObject $result -Depth 5 -Compress) + [char]10)
        $pipe.Write($bytes,0,$bytes.Length)
        $pipe.WaitForPipeDrain()
    } catch [IO.IOException] {
        # The camera service may restart between a request and its reply.
    } finally { $pipe.Disconnect() }
}

# Dot sourcing loads the functions for offline accessibility replays.
if ($MyInvocation.InvocationName -ne '.') {
    if ($script:sessionId -eq 0) { throw 'Run the Zoom helper in an interactive desktop session.' }
    $account = [Security.Principal.NTAccount]::new('NT SERVICE','CameraController')
    $pipe = New-ZoomPipe ($account.Translate([Security.Principal.SecurityIdentifier]))
    try {
        while ($true) { Receive-ZoomRequest $pipe }
    } finally { $pipe.Dispose() }
}
