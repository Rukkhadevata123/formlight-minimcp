# Loaded by browser-check.ps1 for the two-project, two-worktree scenario.
function Add-SessionWorktrees {
    $root = $fixture.CreateSubdirectory('repo').FullName
    git -C $root init --quiet --initial-branch=main
    if ($LASTEXITCODE) { throw 'Git init failed.' }
    git -C $root -c user.name=Fixture -c user.email=test@example.invalid commit --quiet --allow-empty -m fixture
    if ($LASTEXITCODE) { throw 'Git commit failed.' }
    git -C $root worktree add --quiet -b review (Join-Path $fixture.FullName 'review')
    if ($LASTEXITCODE) { throw 'Git worktree failed.' }
    $model.projects += @{ id='repo'; workspaces=@(@{id='main';root='./repo'}, @{id='review';root='./review'}) }
}

function Set-LogFilter($Tab, [string]$Name, [string]$Value) {
    $selector = "document.querySelector('#$Name-filter')"
    $null = Wait-Page $Tab "[...$selector.options].some(o => o.value === '$Value')" "option $Name=$Value"
    $null = Eval $Tab "(()=>{const s=$selector; s.value='$Value'; s.dispatchEvent(new Event('change',{bubbles:true}))})()"
    $null = Wait-Page $Tab "location.search.includes('$Name=$Value') && ${selector}?.value === '$Value'" "filter $Name=$Value"
}

function Test-WorkspaceSessions($First, $Second, [string]$RunId) {
    Open-McpWorkSession
    $owner = $script:workSession
    $running = "document.querySelector('[data-session=""1""] [data-phase=Running]')"
    $waiting = "document.querySelector('[data-session=""2""] [data-phase=Queued]')"
    $job = Invoke-McpTool bash @{command=': > private-started; sleep 45';timeout_seconds=55} -Background
    $queued = $null
    try {
        $null = Wait-Page $First "!!$running" 'first session running'
        Open-McpWorkSession
        $other = $script:workSession
        $patch = "*** Begin Patch`n*** Add File: private-note.txt`n+private-content`n*** End Patch"
        $queued = Invoke-McpTool apply_patch @{patch=$patch} -Background
        foreach ($tab in @($First,$Second)) {
            $null = Wait-Page $tab "!!$waiting && !!$running && document.querySelector('.shared-root')?.innerText.includes('2 个会话')" 'shared workspace and queued patch'
        }

        Open-McpWorkSession repo main
        $null = Invoke-McpTool bash @{command='printf private-output; exit 3'}
        Open-McpWorkSession repo review
        $review = $script:workSession
        $change = (Invoke-McpTool apply_patch @{patch=$patch}).commit.changeId
        Assert-Check ([IO.File]::Exists((Join-Path $fixture.FullName 'review/private-note.txt'))) 'Parallel worktree write did not finish.'
        $null = Invoke-Cdp $Second.Socket 'Emulation.setDeviceMetricsOverride' @{width=360;height=800;deviceScaleFactor=1;mobile=$false}
        $null = Eval $Second 'window.beforeReload=true'
        $null = Invoke-Cdp $Second.Socket 'Page.reload'
        $null = Wait-Page $Second "!window.beforeReload && !!$waiting && !!$running && document.querySelector('[data-session=""4""] a[href*=""$change""]') && document.querySelector('[data-session=""3""]')?.innerText.includes('退出码 3')" 'live and completed sessions after reload'
        Assert-Check (Eval $Second 'document.documentElement.scrollWidth <= innerWidth') 'Session overview overflows at 360px.'
        $null = Eval $Second "$waiting.querySelector('.cancel-call').click()"
        $cancelled = 'document.querySelector(''[data-session="2"] [data-outcome=Cancelled]'')'
        $null = Wait-Page $First "!!$cancelled && !!$running" 'cancel queued patch without stopping running bash'
        Assert-Check ((Receive-Job $queued -Wait -ErrorAction Stop) -match 'Cancelled') 'Queued call did not return cancellation.'
        $null = Eval $First "$running.querySelector('.cancel-call').click()"
        $null = Wait-Page $Second "!!$cancelled && !!document.querySelector('[data-session=""1""] [data-outcome=Cancelled]')" 'cancel running bash'
        Assert-Check ((Receive-Job $job -Wait -ErrorAction Stop) -match 'Cancelled') 'Running call did not return cancellation.'
        Assert-Check (-not [IO.File]::Exists((Join-Path $project.FullName 'private-note.txt'))) 'Cancelled patch was installed.'

        git -C (Join-Path $fixture.FullName 'repo') switch --quiet -c changed
        if ($LASTEXITCODE) { throw 'Git checkout failed.' }
        $null = Wait-Page $First 'document.querySelector("#refresh-heads")?.disabled === false' 'ready to inspect current branches'
        $null = Eval $First 'document.querySelector("#refresh-heads").click()'
        $null = Wait-Page $First 'document.querySelector(''[data-session="3"] .error'')?.innerText.includes("main") && [...document.querySelectorAll(".workspace-head")].some(e=>e.innerText==="changed")' 'branch changed since session open'

        $null = Eval $First 'document.querySelector(''[data-session="2"] .session-label a'').click()'
        $null = Wait-Page $First 'document.querySelector("#session-filter")?.value==="2" && document.querySelector(".logs")?.innerText.includes("已取消")' 'session-specific log link'
        $null = Invoke-Cdp $Second.Socket 'Page.navigate' @{url="$webUrl/logs?runId=$RunId"}
        $null = Wait-Page $Second "document.querySelector('#run-filter')?.value === '$RunId'" 'second tab run filter'
        Set-LogFilter $Second project repo
        Set-LogFilter $Second workspace review
        Set-LogFilter $Second session 4
        $null = Invoke-Cdp $Second.Socket 'Page.reload'
        $null = Wait-Page $Second "document.querySelector('#session-filter')?.value==='4' && document.querySelector('.logs a')?.href.includes('$change')" 'filters retained on reconnect'
        $null = Invoke-McpTool read_file @{path='private-note.txt'}
        $null = Wait-Page $Second 'document.querySelectorAll(".logs li").length === 3 && document.querySelector(".logs").innerText.includes("read_file")' 'new log after reconnect'
        Assert-Check (Eval $Second 'document.documentElement.scrollWidth <= innerWidth') 'Filtered logs overflow at 360px.'
        $download = 'decodeURIComponent(document.querySelector("a[download]").href.split(",")[1])'
        $left = Eval $First $download
        $right = Eval $Second $download
        Assert-Check ($left.Contains('已取消') -and $left.Contains('default/main') -and $left.Contains('会话 #2') -and $left -notmatch 'repo/|会话 #1|read_file') 'First tab filter changed.'
        Assert-Check ($right.Contains("changeId=$change") -and $right.Contains('repo/review') -and $right.Contains('会话 #4') -and $right -notmatch 'default/|repo/main|已取消') 'Second tab exported unrelated calls.'
        foreach ($secret in @('private-', 'sleep 45', $fixture.FullName, $token, $owner.session_id, $other.session_id, $review.session_id)) {
            Assert-Check (-not ($left + $right).Contains($secret)) 'Private value reached filtered log export.'
        }
        $null = Eval $Second 'document.querySelector(".logs a").click()'
        $null = Wait-Page $Second "document.querySelector('#recovery-workspace')?.value === 'repo/review' && document.querySelector('.record-row a[aria-current]')?.innerText.includes('$change')" 'open exact change in matching worktree'
        Write-Output 'PASS session snapshots, two worktrees, branch change, targeted cancellations, independent filters, redaction and recovery link'
    } finally {
        foreach ($task in @($job,$queued)) {
            if ($task) { Remove-Job $task -Force }
        }
    }
}
