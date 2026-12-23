# Default scenario. Keep the same listener across tabs and browser navigation.
function Get-SignInFormToken([string]$Url, $Session) {
    $form = Invoke-WebRequest -Uri $Url -WebSession $Session -TimeoutSec 5
    if ($form.Content -notmatch 'name="__RequestVerificationToken"\s+value="([^"]+)"') {
        throw 'The sign-in form is missing its antiforgery token.'
    }
    return [Net.WebUtility]::HtmlDecode($Matches[1])
}

function Test-SignInCookieLifecycle($Primary, [int]$OtherPort) {
    $primaryUrl = "http://127.0.0.1:$($Primary.Port)"
    $signIn = "$primaryUrl/sign-in"
    $session = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $request = @{
        WebSession = $session
        TimeoutSec = 5
        SkipHttpErrorCheck = $true
        MaximumRedirection = 0
        ErrorAction = 'SilentlyContinue'
    }
    $form = @{
        code = $Primary.Code
        __RequestVerificationToken = Get-SignInFormToken $signIn $session
    }
    $oldCookieNames = @($session.Cookies.GetCookies($signIn).Name)
    Assert-Check ($oldCookieNames.Count -eq 1) 'The first sign-in page did not issue a single antiforgery cookie.'
    $retiredCookie = $oldCookieNames[0]

    $otherHost = Start-ManagementHost $OtherPort
    $null = Get-SignInFormToken "http://127.0.0.1:$OtherPort/sign-in" $session
    $otherCookie = $session.Cookies.GetCookies($signIn).Name | Where-Object { $_ -ne $retiredCookie }
    $response = Invoke-WebRequest @request -Uri $signIn -Method Post -Body $form
    $signedIn = $response.StatusCode -eq 302 -and $response.Headers.Location -contains '/'
    Assert-Check $signedIn 'A second management port invalidated the first sign-in form.'
    Stop-ManagementHost $otherHost
    Assert-Check ($otherHost.Output.Result -notmatch 'DefaultAntiforgery\[7\]') 'The second port tried to decrypt a cookie from the first port.'

    Stop-ManagementHost $Primary
    $restarted = Start-ManagementHost $Primary.Port
    $response = Invoke-WebRequest @request -Uri $primaryUrl
    Assert-Check ($response.StatusCode -eq 302) 'The management login survived restarting the host.'
    $form.code = $restarted.Code
    $response = Invoke-WebRequest @request -Uri $signIn -Method Post -Body $form
    Assert-Check ($response.StatusCode -eq 400) 'The restarted host accepted a stale form with the current access code.'

    $form.__RequestVerificationToken = Get-SignInFormToken $signIn $session
    $cookieNames = $session.Cookies.GetCookies($signIn).Name
    Assert-Check ($retiredCookie -notin $cookieNames) 'Opening sign-in retained the retired antiforgery cookie.'
    Assert-Check ($otherCookie -in $cookieNames) 'Opening sign-in removed the antiforgery cookie for another port.'
    $response = Invoke-WebRequest @request -Uri $signIn -Method Post -Body $form
    $signedIn = $response.StatusCode -eq 302 -and $response.Headers.Location -contains '/'
    Assert-Check $signedIn 'A fresh form could not sign in after a management restart.'
    Stop-ManagementHost $restarted
    Assert-Check ($restarted.Output.Result -notmatch 'DefaultAntiforgery\[7\]') 'The restarted host tried to decrypt the retired cookie.'
    Write-Output 'PASS port-scoped antiforgery, restart invalidation, retired-cookie cleanup and fresh sign-in'
}

function Test-ThemeNavigation($FirstTab, $SecondTab) {
    $systemLight = @{ features = @(@{ name = 'prefers-color-scheme'; value = 'light' }) }
    $surface = 'getComputedStyle(document.documentElement).backgroundColor'
    $toggle = 'document.querySelector("[data-theme-toggle]").click()'
    foreach ($tab in @($FirstTab, $SecondTab)) {
        $null = Invoke-Cdp $tab.Socket 'Emulation.setEmulatedMedia' $systemLight
        $null = Wait-Page $tab 'matchMedia("(prefers-color-scheme: light)").matches' 'system light preference'
    }
    $light = Eval $FirstTab $surface
    $null = Eval $FirstTab $toggle
    $dark = Wait-Page $FirstTab "($surface !== '$light') && $surface" 'manual dark palette'
    $null = Wait-Page $SecondTab "$surface === '$dark'" 'dark palette synced to second tab'

    $null = Eval $SecondTab 'window.themeTestDocument = true; document.querySelector("nav a[href=\"/logs\"]").click()'
    $null = Wait-Page $SecondTab 'location.pathname === "/logs" && !!document.querySelector("#run-filter")' 'log page via sidebar'
    Assert-Check (Eval $SecondTab 'window.themeTestDocument === true') 'The sidebar reloaded the document instead of exercising enhanced navigation.'
    Assert-Check (Eval $SecondTab "$surface === '$dark'") 'Enhanced navigation discarded the manual theme.'

    $null = Eval $SecondTab $toggle
    $lightTheme = "document.documentElement.dataset.theme === 'light' && $surface === '$light'"
    $null = Wait-Page $SecondTab $lightTheme 'one click in the log page switches to light'
    $null = Wait-Page $FirstTab "$surface === '$light'" 'light palette synced back to first tab'

    $null = Invoke-Cdp $SecondTab.Socket 'Page.reload'
    $reloadedLogs = '!window.themeTestDocument && !!document.querySelector("#run-filter")'
    $null = Wait-Page $SecondTab "$reloadedLogs && $lightTheme" 'manual theme retained after reloading'
    Write-Output 'PASS cross-tab themes, enhanced navigation, single-click switch and reload'
}

function Test-BashCommandCards($Tab, [IO.DirectoryInfo]$Project, [string]$RunId) {
    $null = Invoke-Cdp $Tab.Socket 'Page.navigate' @{ url = $webUrl }
    $null = Wait-Page $Tab "document.querySelector('#run-id')?.textContent === '$RunId'" 'return to running overview'
    $workdir = $Project.CreateSubdirectory('live-workdir')
    $releaseFirst = Join-Path $workdir.FullName 'release'
    $releaseSecond = Join-Path $Project.FullName 'release-next'
    $firstCommand = "# private-live <test>&`nwhile [[ ! -f release ]]; do sleep 0.1; done"
    $secondCommand = 'while [[ ! -f release-next ]]; do sleep 0.1; done # private-queued'
    $running = "document.querySelector('.bash-call[data-state=running]')"
    $queued = "document.querySelector('.bash-call[data-state=queued]')"
    $completed = "document.querySelector('.bash-call[data-state=completed]')"
    $runningText = "${running}?.querySelector('pre code')?.textContent"
    $queuedText = "${queued}?.querySelector('pre code')?.textContent"
    $completedText = "${completed}?.querySelector('pre code')?.textContent"

    $first = Invoke-McpTool bash @{ command = $firstCommand; workdir = $workdir.Name; timeout_seconds = 45 } -Background
    $second = $null
    try {
        $null = Wait-Page $Tab "${running}?.querySelector('strong')?.textContent === '运行中'" 'executing Bash'
        $runningWorkdir = Eval $Tab "$running.querySelector('.value-line code').textContent"
        Assert-Check ($runningWorkdir -ceq $workdir.Name) 'The running card shows the wrong working directory.'
        Assert-Check ((Eval $Tab $runningText) -ceq $firstCommand) 'A running command should be expanded by default.'
        $null = Eval $Tab "$running.querySelector('button').click()"
        $runningCollapsed = "${running}?.querySelector('button')?.getAttribute('aria-expanded') === 'false'"
        $null = Wait-Page $Tab $runningCollapsed 'manual collapse of the running command'

        $second = Invoke-McpTool bash @{ command = $secondCommand; timeout_seconds = 45 } -Background
        $null = Wait-Page $Tab "${queued}?.querySelector('strong')?.textContent === '等待执行'" 'queued Bash card'
        Assert-Check ((Eval $Tab $queuedText) -ceq $secondCommand) 'A queued command should be expanded by default.'
        $secondTab = Open-Tab
        $null = Wait-Page $secondTab "!!$running && !!$queued" 'running and queued calls in a new tab'
        Assert-Check ((Eval $secondTab $runningText) -ceq $firstCommand) 'Collapsing a command affected a new tab.'
        Assert-Check ((Eval $secondTab $queuedText) -ceq $secondCommand) 'The new tab did not expand the queued command.'
        $elapsed = "parseInt($running.querySelector('.muted').textContent, 10) >= 1"
        $null = Wait-Page $Tab $elapsed 'updating elapsed time'
        Assert-Check (Eval $Tab $runningCollapsed) 'An elapsed-time update reopened the running command.'

        $null = Eval $Tab "$queued.querySelector('button').click()"
        $queuedCollapsed = "${queued}?.querySelector('button')?.getAttribute('aria-expanded') === 'false'"
        $null = Wait-Page $Tab $queuedCollapsed 'manual collapse of the queued command'
        [IO.File]::WriteAllText($releaseFirst, '')
        $runningFromQueue = "${running}?.querySelector('.value-line code').textContent === '.'"
        $null = Wait-Page $Tab "$runningFromQueue && !$queued" 'queued call takes the workspace'
        Assert-Check (Eval $Tab $runningCollapsed) 'The queued command reopened when it started running.'

        [IO.File]::WriteAllText($releaseSecond, '')
        $successfulCard = "${completed}?.querySelector('strong')?.textContent.includes('退出码 0')"
        $null = Wait-Page $Tab $successfulCard 'last completed Bash call retained'
        $completedCollapsed = "$completed.querySelector('button').getAttribute('aria-expanded') === 'false'"
        Assert-Check (Eval $Tab $completedCollapsed) 'The command reopened when it completed.'
        $retainedCommand = Wait-Page $secondTab $completedText 'retained command visible in second tab'
        Assert-Check ($retainedCommand -ceq $secondCommand) 'The retained card shows the wrong command or inherited the collapse state of the first tab.'
        $null = Eval $Tab "$completed.querySelector('button').click()"
        $reopenedCommand = Wait-Page $Tab $completedText 'manual expansion of the retained command'
        Assert-Check ($reopenedCommand -ceq $secondCommand) 'Reopening the retained card shows the wrong command.'
        $null = Eval $Tab "$completed.querySelector('button').click()"
        $null = Wait-Page $Tab $completedCollapsed 'collapse the retained card before the next call'
        foreach ($job in @($first, $second)) {
            $reply = Receive-Job $job -Wait -ErrorAction Stop
            Assert-Check ($reply -match '"exitCode"\s*:\s*0') 'A live Bash fixture failed.'
        }

        $nextCommand = 'printf next-bash-card'
        $null = Invoke-McpTool bash @{ command = $nextCommand; workdir = $workdir.Name; timeout_seconds = 15 }
        $null = Wait-Page $Tab "$completedText === '$nextCommand'" 'later Bash command replaces the retained card and opens'
        $completedWorkdir = Eval $Tab "$completed.querySelector('.value-line code').textContent"
        Assert-Check ($completedWorkdir -ceq $workdir.Name) 'The new retained card shows the previous working directory.'
        $null = Invoke-Cdp $Tab.Socket 'Page.navigate' @{ url = "$webUrl/logs?runId=$RunId" }
        $download = 'document.querySelector("a[download]")'
        $export = Wait-Page $Tab "$download && decodeURIComponent($download.href.split(',')[1])" 'export after live calls'
        Assert-Check ($export -notmatch 'private-|live-workdir|release-next|next-bash-card') 'Live command or directory leaked into history.'
        Write-Output 'PASS Bash commands open by default, manual collapse survives phase changes, and exports omit command text'
    } finally {
        [IO.File]::WriteAllText($releaseFirst, '')
        [IO.File]::WriteAllText($releaseSecond, '')
        foreach ($job in @($first, $second)) {
            if ($job) { Remove-Job $job -Force }
        }
    }
}

$originalLog = Wait-Page $b 'Array.from(document.querySelectorAll(".logs li span")).find(s => s.textContent.includes("MCP 已启动"))?.textContent' 'startup log in tab B'
Open-McpWorkSession
Read-Mcp
$onlyMcp = Invoke-WebRequest -Uri "$mcpUrl/sign-in" -SkipHttpErrorCheck -TimeoutSec 5
Assert-Check ($onlyMcp.StatusCode -eq 404) 'The MCP port serves a management route.'
Write-Output 'PASS two tabs share the live listener and RunId; management requires an independent session'

Test-ThemeNavigation $a $b

foreach ($tab in @($a, $b)) {
    $null = Invoke-RestMethod -Uri "$debugBase/json/close/$($tab.Id)" -TimeoutSec 5
    $tab.Socket.Dispose()
}
$closed = [Diagnostics.Stopwatch]::StartNew()
do {
    $remaining = Invoke-RestMethod -Uri "$debugBase/json/list" -TimeoutSec 5
    if (-not ($remaining | Where-Object { $_.url -like "$webUrl*" })) { break }
    Start-Sleep -Milliseconds 100
} while ($closed.Elapsed.TotalSeconds -lt 5)
Assert-Check (-not ($remaining | Where-Object { $_.url -like "$webUrl*" })) 'A MiniMcp tab remained open.'
Read-Mcp

$c = Open-Tab
Assert-Check ((Wait-Page $c $runningId 'reopened tab running state') -ceq $runId) 'Reopening the page changed the RunId.'
$startupText = $originalLog | ConvertTo-Json -Compress
$null = Wait-Page $c "Array.from(document.querySelectorAll('.logs li span')).some(s => s.textContent === $startupText)" 'retained startup log'
Write-Output 'PASS authenticated read_file after all management tabs close; reopen preserves RunId and logs'

$null = Eval $c 'document.querySelector(".actions button:last-child").click()'
$null = Wait-Page $c 'document.querySelector("#runtime-status")?.dataset.state === "Stopped"' 'stopped listener'
Assert-Check (-not (Test-Listener $mcpPort)) 'MCP still listened after the stop action.'
$null = Eval $c 'document.querySelector(".actions button:first-child").click()'
$newRunId = Wait-Page $c $runningId 'restarted listener'
Assert-Check ($newRunId -cne $runId) 'Restart reused the previous RunId.'
Open-McpWorkSession
Read-Mcp
Write-Output 'PASS management stays active after stop; restarting creates a new RunId and serves read_file'

$null = Invoke-McpTool 'bash' @{ command = 'printf private-command-output; exit 7' }
$patch = "*** Begin Patch`n*** Add File: private-path.txt`n+private-patch-content`n*** End Patch"
$applied = Submit-ReviewedPatch $patch
$found = Invoke-McpTool 'find_files' @{ name = 'private-path' }
$hits = Invoke-McpTool 'search_text' @{ query = 'private-patch-content' }
Assert-Check ($found.paths.Count -eq 1 -and $found.paths[0] -ceq 'private-path.txt' -and
    $hits.matches.Count -eq 1 -and $hits.matches[0].path -ceq $found.paths[0] -and $hits.matches[0].line -eq 1) 'Search missed the new file.'
$null = Invoke-McpTool 'read_file' @{ path = 'private-missing-file' } -ExpectError
$null = Invoke-Cdp $c.Socket 'Page.navigate' @{ url = "$webUrl/logs?runId=$newRunId" }
$export = Wait-Page $c 'document.querySelector("a[download]") && decodeURIComponent(document.querySelector("a[download]").href.split(",")[1])' 'run log export'
$calls = @($export -split '\r?\n' | Where-Object { $_ -match ' (read_file|bash|apply_patch|find_files|search_text) · ' })
$outcomes = @('read_file · \d+ ms · 成功', 'bash · \d+ ms · 退出码 7', 'apply_patch · \d+ ms · 预演 · 1 个文件',
    "apply_patch · \d+ ms · 已提交 · 1 个文件 · changeId=$($applied.commit.changeId)",
    'find_files · \d+ ms · 成功', 'search_text · \d+ ms · 成功', 'read_file · \d+ ms · 失败')
Assert-Check ($calls.Count -eq $outcomes.Count) 'Expected one completion per tool call in this run.'
for ($i = 0; $i -lt $calls.Count; $i++) {
    Assert-Check ($calls[$i].Contains($newRunId) -and $calls[$i] -match $outcomes[$i]) "Unexpected tool summary at index $i."
}
Assert-Check ($export -notmatch 'private-|sample\.txt|second|printf|Begin Patch') 'Private tool inputs or output reached the exported log.'
Assert-Check ($export.Contains('open_session') -and $export.Contains('default/main') -and !$export.Contains($script:workSession.session_id)) 'Session logs must identify only the workspace.'
Write-Output 'PASS find_files and search_text on a committed file, run-filtered tool summaries and redacted log export'

Test-BashCommandCards $c $project $newRunId
Test-SignInCookieLifecycle $primaryHost $extraPort
