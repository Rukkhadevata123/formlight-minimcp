# Settings drafts, explicit restart and recovery review across two tabs.
function Confirm-Action($Tab, [bool]$Accept, [string]$Selector = '#restore-record') {
    $null = Invoke-Cdp $Tab.Socket 'Page.enable'
    $jsonSelector = $Selector | ConvertTo-Json -Compress
    $null = Eval $Tab "setTimeout(() => document.querySelector($jsonSelector).click(), 50); true"
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $null = Invoke-Cdp $Tab.Socket 'Page.handleJavaScriptDialog' @{ accept=$Accept }
            return
        } catch {
            if ($_.Exception.Message -notlike '*No dialog*') { throw }
            Start-Sleep -Milliseconds 80
        }
    } while ($deadline.Elapsed.TotalSeconds -lt 5)
    $state = Eval $Tab 'JSON.stringify({path:location.pathname, activated:navigator.userActivation.hasBeenActive, dirty:document.body.innerText.includes("有未保存的修改")})'
    throw "The confirmation dialog for $Selector did not open. $state"
}

Open-McpWorkSession
$other = $fixture.CreateSubdirectory('项目 B')
$null = $fixture.CreateSubdirectory('extra')
$null = $fixture.CreateSubdirectory('shared')
$sample = Join-Path $project.FullName 'undo.txt'
$encoding = [Text.UTF8Encoding]::new($true)
$prefix = ('界' * 500) + "`r`n"
[IO.File]::WriteAllText($sample, $prefix + 'old value', $encoding)
$original = [IO.File]::ReadAllBytes($sample)
$patch = "*** Begin Patch`n*** Update File: undo.txt`n@@`n-old value`n+new value`n*** End Patch"
$committed = Invoke-McpTool 'apply_patch' @{patch=$patch}
$change = $committed.commit.changeId
$changed = [IO.File]::ReadAllBytes($sample)
$reverse = Invoke-McpTool 'apply_patch' @{patch=$patch.Replace('-old value','-new value').Replace('+new value','+old value');dry_run=$true}
foreach ($tab in @($a,$b)) {
    $null = Invoke-Cdp $tab.Socket 'Page.navigate' @{url="$webUrl/settings"}
    $null = Wait-Page $tab "document.querySelector('.workspace-root')?.value === './project' && document.body.innerText.includes('本机凭据已就绪') && document.querySelector('.validation')?.innerText.includes('review')" 'saved v3 draft, branch and credential check'
}
$null = Eval $b "var port = document.querySelector('#listen-port'); port.value = '$extraPort'; port.dispatchEvent(new Event('input',{bubbles:true}))"
$null = Wait-Page $b "document.body.innerText.includes('有未保存的修改')" 'second tab dirty draft'
Confirm-Action $b $false 'nav a[href="/logs"]'
$null = Wait-Page $b "location.pathname === '/settings' && document.querySelector('#listen-port').value === '$extraPort'" 'declining navigation preserves the draft'
$null = Eval $a "document.querySelector('#add-project').click()"
$null = Wait-Page $a "document.querySelectorAll('.project-entry').length === 3" 'add project'
$null = Eval $a "document.querySelectorAll('.remove-project')[2].click()"
$null = Wait-Page $a "document.querySelectorAll('.project-entry').length === 2" 'remove draft project'
$null = Eval $a "document.querySelector('#add-project').click()"
$null = Wait-Page $a "document.querySelectorAll('.project-entry').length === 3" 'new project row'
$null = Eval $a "document.querySelectorAll('.add-workspace')[2].click()"
$null = Wait-Page $a "document.querySelectorAll('.workspace-entry').length === 4" 'add workspace'
$null = Eval $a "document.querySelectorAll('.remove-workspace')[3].click()"
$null = Wait-Page $a "document.querySelectorAll('.workspace-entry').length === 3" 'remove draft workspace'
$null = Eval $a "document.querySelectorAll('.add-workspace')[2].click()"
$null = Wait-Page $a "document.querySelectorAll('.workspace-entry').length === 4" 'new workspace row'
$null = Eval $a @'
    (() => {
        function edit(selector, index, value) {
            const input = document.querySelectorAll(selector)[index];
            input.value = value;
            input.dispatchEvent(new Event("input", {bubbles:true}));
        }
        edit(".workspace-root", 0, "./项目 B");
        edit(".project-id", 2, "extra");
        edit(".workspace-root", 2, "./extra");
        edit(".workspace-id", 3, "shared");
        edit(".workspace-root", 3, "./shared");
    })()
'@
$null = Wait-Page $a "document.body.innerText.includes('有未保存的修改')" 'first tab dirty draft'
$null = Eval $a "document.querySelector('#save-settings').click()"
$savedMessage = Wait-Page $a "document.querySelector('#settings-message')?.textContent" 'settings save result'
Assert-Check ($savedMessage.Contains('已保存配置')) "Saving workspace edits failed. $savedMessage"
$null = Wait-Page $b "document.body.innerText.includes('重启后生效') && document.querySelector('.pending code')?.textContent.endsWith('project')" 'active project stays in effect in the other tab'
$null = Eval $b "document.querySelector('#save-settings').click()"
$null = Wait-Page $b "document.querySelector('#settings-message')?.textContent.includes('保存冲突')" 'stale draft rejected'
$saved = Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json
Assert-Check ($saved.schemaVersion -eq 3 -and $saved.projects[0].workspaces[0].root -ceq './项目 B' -and $saved.port -eq $mcpPort) 'Stale draft changed the saved configuration.'
Assert-Check ($saved.projects[2].id -ceq 'extra' -and $saved.projects[2].workspaces[1].id -ceq 'shared' -and $saved.projects[2].workspaces[1].root -ceq './shared') 'Added workspace did not round trip.'
Assert-Check ((Invoke-McpTool list_projects @{}).projects.Count -eq 2) 'Pending configuration was applied before restart.'
$encodedSettings = Eval $a 'document.querySelector("a[download]").href.split(",")[1]'
$export = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($encodedSettings))
Assert-Check ($encodedSettings -ceq [Convert]::ToBase64String([IO.File]::ReadAllBytes($settings))) 'The download differs from the saved v3 bytes.'
Assert-Check (!$export.Contains($token) -and ($export | ConvertFrom-Json).projects[0].workspaces[0].root -ceq './项目 B') 'Browser export leaked the credential or lost the UTF-8 project path.'
$null = Invoke-Cdp $a.Socket 'Emulation.setDeviceMetricsOverride' @{width=360;height=800;deviceScaleFactor=1;mobile=$false}
Assert-Check (Eval $a 'document.documentElement.scrollWidth <= innerWidth && document.querySelector(".pending").innerText.includes("extra/shared")') 'Narrow settings must fit and include the added workspace.'

$reviewUrl = "$webUrl/recovery?changeId=$change"
$null = Invoke-Cdp $a.Socket 'Page.navigate' @{url=$reviewUrl}
$ready = 'document.querySelector("#restore-record")?.disabled === false'
$null = Wait-Page $a $ready 'live worksheet review'
$null = Eval $a "var pick = document.querySelector('#recovery-workspace'); pick.value = 'git/main'; pick.dispatchEvent(new Event('change',{bubbles:true}))"
$null = Wait-Page $a "document.querySelector('#recovery-root')?.textContent.endsWith('git-root') && document.querySelector('.workspace-head')?.textContent === 'review' && !document.querySelector('#restore-record') && !location.search.includes('changeId')" 'switch target clears confirmation and refreshes branch'
$null = Invoke-Cdp $a.Socket 'Page.navigate' @{url=$reviewUrl}
$null = Wait-Page $a $ready 'reopen original workspace review'
$diff = Eval $a 'document.querySelector(".inverse-diff").textContent'
Assert-Check ($diff -ceq $reverse.diff) 'The rendered inverse diff differs from the complete engine diff.'
$null = Invoke-Cdp $a.Socket 'Emulation.setDeviceMetricsOverride' @{width=360;height=800;deviceScaleFactor=1;mobile=$false}
Assert-Check (Eval $a 'document.documentElement.scrollWidth <= innerWidth && document.querySelector(".inverse-diff").scrollWidth > document.querySelector(".inverse-diff").clientWidth') 'Long diff should scroll inside its narrow viewport.'
Confirm-Action $a $false
$null = Wait-Page $a $ready 'dismissed confirmation'
Assert-Check ([Convert]::ToHexString([IO.File]::ReadAllBytes($sample)) -ceq [Convert]::ToHexString($changed)) 'Dismissal changed the project.'
[IO.File]::WriteAllText($sample,'external edit')
Confirm-Action $a $true
$null = Wait-Page $a "document.querySelector('#restore-result')?.textContent.includes('重新载入')" 'stale confirmation rejected'
Assert-Check ([IO.File]::ReadAllText($sample) -ceq 'external edit') 'Confirmation overwrote an external edit.'
$reload = 'Array.from(document.querySelectorAll("button")).find(b => b.textContent === "重新载入记录").click()'
$null = Eval $a $reload
$null = Wait-Page $a 'document.body.innerText.includes("ContentChanged") && document.querySelector("#restore-record")?.disabled' 'conflict disables restore'
[IO.File]::WriteAllBytes($sample,$changed)
$null = Eval $a $reload
$null = Wait-Page $a $ready 'new conflict-free preparation'
Confirm-Action $a $true
$null = Wait-Page $a "document.querySelector('#restore-result a')?.textContent === '查看新记录'" 'committed live restore'
Assert-Check ([Convert]::ToHexString([IO.File]::ReadAllBytes($sample)) -ceq [Convert]::ToHexString($original)) 'Restore did not reproduce the original BOM, CRLF or final line.'

$null = Invoke-Cdp $a.Socket 'Page.navigate' @{url=$webUrl}
$null = Wait-Page $a "document.querySelector('#pending-settings')?.textContent.includes('项目 B')" 'pending changes on overview'
$null = Eval $a 'document.querySelector("#pending-settings button").click()'
$null = Wait-Page $a "($runningId) && document.querySelector('#run-id').textContent !== '$runId' && document.body.innerText.includes('项目 B')" 'restart applies the saved project'
$null = Invoke-McpTool 'apply_patch' @{patch="*** Begin Patch`n*** Add File: stale.txt`n+wrong`n*** End Patch"} -ExpectError
Assert-Check (!([IO.File]::Exists((Join-Path $other.FullName 'stale.txt')))) 'An old session reached the replacement directory.'
Assert-Check ((Invoke-McpTool list_projects @{}).projects.Count -eq 3) 'Restart did not install the new project list.'
Open-McpWorkSession extra shared
$null = Invoke-McpTool 'apply_patch' @{patch="*** Begin Patch`n*** Add File: selected.txt`n+shared`n*** End Patch"}
Assert-Check ([IO.File]::Exists((Join-Path $fixture.FullName 'shared/selected.txt'))) 'The added workspace was not selected.'
Open-McpWorkSession
$offline = Invoke-McpTool 'apply_patch' @{patch="*** Begin Patch`n*** Add File: offline.txt`n+local maintenance`n*** End Patch"}
$offlineFile = Join-Path $other.FullName 'offline.txt'
Assert-Check ([IO.File]::Exists($offlineFile)) 'The restarted MCP listener still used the previous workspace.'
$null = Eval $a 'document.querySelector(".actions button").click()'
$null = Wait-Page $a 'document.querySelector("#runtime-status")?.dataset.state === "Stopped"' 'stopped before local maintenance'
Remove-Item -LiteralPath (Join-Path $fixture.FullName 'local-mcp-token')
$null = Invoke-Cdp $a.Socket 'Page.navigate' @{url="$webUrl/recovery?changeId=$($offline.commit.changeId)"}
$null = Wait-Page $a $ready 'offline owner preview'
Assert-Check (-not (Eval $a "document.querySelector('.record-catalog').innerText.includes('$change')")) 'The offline list contains a record from another project.'
Confirm-Action $a $true
$null = Wait-Page $a "document.querySelector('#restore-result a')?.textContent === '查看新记录'" 'offline restoration'
Assert-Check (-not [IO.File]::Exists($offlineFile) -and -not (Test-Listener $mcpPort)) 'Offline restore did not remove the patch file or started MCP.'
Write-Output 'PASS v3 project and workspace edits, settings conflict, download, explicit restart, stale session and review rejection, narrow diff, live and offline restores'
