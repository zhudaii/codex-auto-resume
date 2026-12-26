# Run via ui_test.py. Operates only on that test's live PID, isolated home and data directory.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$Binary,
    [Parameter(Mandatory)][string]$HomePath,
    [Parameter(Mandatory)][string]$DataDir,
    [Parameter(Mandatory)][ValidateSet("dashboard", "reopened", "restarted")][string]$Phase
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class ScreenAwareness {
    [DllImport("user32.dll")]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
}
"@
[void][ScreenAwareness]::SetThreadDpiAwarenessContext([IntPtr](-4))

$process = Get-Process -Id $AppPid
$cmd = (Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$AppPid").CommandLine
if ($process.Path -ne (Resolve-Path -LiteralPath $Binary).Path -or $env:CODEX_HOME -ne $HomePath -or
    !$cmd.Contains("--isolated-test") -or !$cmd.Contains($HomePath) -or !$cmd.Contains($DataDir) -or
    [IO.Path]::GetDirectoryName($HomePath) -ne [IO.Path]::GetDirectoryName($DataDir) -or
    !(Select-String -LiteralPath (Join-Path $HomePath "config.toml") -SimpleMatch "http://127.0.0.1:" -Quiet)) {
    throw "Refusing to inspect an unrelated process."
}
$results = [System.Collections.Generic.List[string]]::new()
function Confirm-View([string]$Label, [scriptblock]$Test) {
    $until = [DateTime]::UtcNow.AddSeconds(5)
    do {
        if (& $Test) {
            $results.Add($Label)
            return
        }
        Start-Sleep -Milliseconds 125
    } while ([DateTime]::UtcNow -lt $until)
    throw "UI assertion failed: $Label"
}
function Find-Widget([string]$Id) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Invoke-Widget([string]$Id) {
    $button = Find-Widget $Id
    if (!$button.Current.IsEnabled) { throw "Button disabled: $Id" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 250
}
function Select-Section([string]$Id) {
    (Find-Widget $Id).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 200
}
function Set-SearchField([string]$Text) {
    (Find-Widget "Search").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
    Start-Sleep -Milliseconds 200
}

Confirm-View "$Phase window visible" { $process.Refresh(); $process.MainWindowHandle -ne 0 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
if ($root.Current.ProcessId -ne $AppPid -or $root.Current.Name -ne 'Codex Auto Resume') { throw 'Wrong dashboard.' }
if ($Phase -eq 'dashboard') {
    Confirm-View "fresh dashboard uses light without saving a preference" {
        (Find-Widget 'Theme').Current.Name -eq '切换到深色' -and !(Test-Path -LiteralPath (Join-Path $DataDir 'theme.txt'))
    }
    Confirm-View "both percentages express remaining capacity" {
        (Find-Widget "FiveRemaining").Current.Name -eq '80' -and (Find-Widget "WeekRemaining").Current.Name -eq '0'
    }
    Confirm-View "waiting UI, scoped startup protection" {
        (Find-Widget 'Headline').Current.Name -eq '等待额度恢复' -and !(Find-Widget 'Startup').Current.IsEnabled
    }
    $clock = (Find-Widget "FiveTime").Current.Name
    $scroll = (Find-Widget 'Sessions').GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    $scroll.SetScrollPercent(-1, 100)
    Confirm-View "virtualized list scrolls" { $scroll.Current.VerticalScrollPercent -gt 95 }
    $scroll.SetScrollPercent(-1, 0)
    Invoke-Widget 'Maximize'
    $area = [System.Windows.Forms.Screen]::FromHandle($process.MainWindowHandle).WorkingArea
    Confirm-View "footer above taskbar when maximized" {
        (Find-Widget 'Maximize').Current.Name -eq '向下还原' -and
        (Find-Widget 'Logs').Current.BoundingRectangle.Bottom -le $area.Bottom
    }
    Invoke-Widget 'Maximize'
    $resize = $root.GetCurrentPattern([System.Windows.Automation.TransformPattern]::Pattern)
    if ($resize.Current.CanResize) {
        $resize.Resize([Math]::Ceiling($root.Current.BoundingRectangle.Width * .80),
                       [Math]::Ceiling($root.Current.BoundingRectangle.Height * .84))
        Confirm-View "scope and search fit at compact size" {
            (Find-Widget 'Search').Current.BoundingRectangle.Right -lt (Find-Widget 'Scope').Current.BoundingRectangle.Left
        }
    }
    Confirm-View "live countdown advances" { (Find-Widget "FiveTime").Current.Name -ne $clock }
    Set-SearchField 'not-a-real-session'
    Confirm-View "empty search state" { (Find-Widget 'EmptyTitle').Current.Name -eq '没有匹配的会话' }
    Set-SearchField 'ui-TARGET'
    $byName = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '会话详情')
    $button = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byName)
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Confirm-View "matching row opens the correct drawer" { (Find-Widget 'JobTitle').Current.Name -eq 'UI-target' }
    Confirm-View "no deep link from fixture, waiting action available" {
        !(Find-Widget 'Open').Current.IsEnabled -and (Find-Widget 'Stop').Current.Name -eq '取消等待'
    }
    Invoke-Widget 'CloseDetails'
    Invoke-Widget 'Clear'
    Select-Section 'HistoryTab'
    Confirm-View "history columns and count" {
        (Find-Widget 'ActionColumn').Current.Name -eq '续跑次数' -and (Find-Widget 'HistoryCount').Current.Name -eq '1'
    }
    Select-Section 'SessionsTab'
    Invoke-Widget 'Theme'
    Confirm-View "theme control flipped to night" { (Find-Widget 'Theme').Current.Name -eq '切换到浅色' }
    Invoke-Widget 'Refresh'
    Confirm-View "refresh handshake completed" { (Find-Widget 'Refresh').Current.IsEnabled }
    Invoke-Widget 'Scope'
    Confirm-View "selected session only" {
        (Find-Widget 'Scope').Current.Name -eq '监控全部会话' -and (Find-Widget 'SessionCount').Current.Name -eq '1'
    }
    Invoke-Widget 'Pause'
    Confirm-View "paused explicitly" { (Find-Widget 'Headline').Current.Name -eq '自动续跑已暂停' }
    Invoke-Widget 'Pause'
    Confirm-View "resume only returns to waiting" { (Find-Widget 'Headline').Current.Name -eq '等待额度恢复' }
} elseif ($Phase -eq 'reopened') {
    Confirm-View "scope and theme survived tray hide" {
        (Find-Widget 'Theme').Current.Name -eq '切换到浅色' -and (Find-Widget 'Scope').Current.Name -eq '监控全部会话'
    }
} else {
    Confirm-View "saved night theme survived a full restart" { (Find-Widget 'Theme').Current.Name -eq '切换到浅色' }
    Invoke-Widget 'Theme'
    Confirm-View "theme control flipped back to daytime" { (Find-Widget 'Theme').Current.Name -eq '切换到深色' }
}
Invoke-Widget 'Dismiss'
Confirm-View "$Phase hidden to tray" { $process.Refresh(); !$process.HasExited -and $process.MainWindowHandle -eq 0 }
ConvertTo-Json -InputObject $results.ToArray() -Compress
