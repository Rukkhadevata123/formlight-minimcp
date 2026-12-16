# The registered 'review' checkout came from Git. Only the checkout created through the UI may be removed.
$destination = Join-Path $fixture.FullName 'docs task'
$origin = Join-Path $fixture.FullName 'repo'
$commit = git -C $origin rev-parse HEAD
if ($LASTEXITCODE) { throw 'Cannot inspect fixture HEAD.' }
$null = Invoke-Cdp $a.Socket 'Page.navigate' @{url="$webUrl/settings"}
$null = Wait-Page $a '!!document.querySelector("#manage-worktrees")' 'worktree management link'
$null = Eval $a 'document.querySelector("#manage-worktrees").click()'
$null = Wait-Page $a 'document.querySelector("#worktree-source")?.value==="repo/main"' 'registered Git repository'
$null = Eval $a 'document.querySelector("#inspect-worktree").click()'
$null = Wait-Page $a '!!document.querySelector("#removal-blocker") && !document.querySelector("#remove-worktree")' 'manual checkout protected'
$null = Eval $a @'
(() => {
    for (const [id,value] of [["id","docs"],["branch","task/docs"],["path","./docs task"]]) {
        const el = document.querySelector("#worktree-"+id);
        el.value = value;
        el.dispatchEvent(new Event("input",{bubbles:true}));
    }
    document.querySelector("#preview-worktree").click();
})()
'@
$null = Wait-Page $a "document.querySelector('#worktree-plan')?.innerText.includes('$commit') && document.querySelector('#worktree-plan').innerText.includes('task/docs')" 'pinned creation preview'
Confirm-Action $a $false '#create-worktree'
$null = Wait-Page $a 'document.querySelector("#create-worktree")?.matches(":enabled")' 'declining worktree creation'
Assert-Check (!(Test-Path -LiteralPath $destination)) 'Dismissed creation wrote a directory.'
Confirm-Action $a $true '#create-worktree'
$null = Wait-Page $a 'document.querySelector("#worktree-source")?.value==="repo/docs" && document.querySelector("#worktree-message")?.innerText.includes("已创建")' 'worktree saved'
Assert-Check ((git -C $destination branch --show-current) -ceq 'task/docs') 'Wrong new branch.'
$null = Wait-Page $b 'document.querySelector("#pending-settings")?.innerText.includes("repo/docs")' 'other tab pending restart'
$null = Eval $b 'document.querySelector("#pending-settings button").click()'
$null = Wait-Page $b "($runningId) && document.querySelector('#run-id').textContent !== '$runId'" 'worktree activation'
Open-McpWorkSession repo docs
$bash = Invoke-McpTool bash @{command='git branch --show-current'}
Assert-Check ($bash.stdout.Trim() -ceq 'task/docs') 'The new session did not use the linked checkout.'
$null = Eval $a 'document.querySelector("#inspect-worktree").click()'
$null = Wait-Page $a 'document.querySelector("#remove-worktree")?.disabled' 'running catalog blocks removal'
$null = Eval $b 'document.querySelector(".actions button").click()'
$null = Wait-Page $a 'document.querySelector("#remove-worktree")?.disabled===false' 'service drained'
$null = Invoke-Cdp $a.Socket 'Emulation.setDeviceMetricsOverride' @{width=360;height=800;deviceScaleFactor=1;mobile=$false}
Assert-Check (Eval $a 'document.documentElement.scrollWidth<=innerWidth') 'Worktree review overflows at 360px.'
Confirm-Action $a $false '#remove-worktree'
$null = Wait-Page $a 'document.querySelector("#remove-worktree")?.disabled===false' 'dismissed worktree removal'
Assert-Check (Test-Path -LiteralPath $destination) 'Declining removal deleted the directory.'
$untracked = Join-Path $destination 'unsaved.txt'
[IO.File]::WriteAllText($untracked,'preserve')
Confirm-Action $a $true '#remove-worktree'
$null = Wait-Page $a 'document.querySelector("#worktree-message")?.innerText.includes("未跟踪")' 'last-minute external change blocks removal'
Assert-Check ([IO.File]::ReadAllText($untracked) -ceq 'preserve') 'The untracked file was not preserved.'
Remove-Item -LiteralPath $untracked
$null = Eval $a 'document.querySelector("#inspect-worktree").click()'
$null = Wait-Page $a 'document.querySelector("#remove-worktree")?.disabled===false' 'clean checkout'
Confirm-Action $a $true '#remove-worktree'
$null = Wait-Page $a 'document.querySelector("#worktree-message")?.innerText.includes("已解除登记并移除") && document.querySelector("#worktree-source")?.options.length===2' 'saved removal'
Assert-Check (!(Test-Path -LiteralPath $destination) -and (git -C $origin rev-parse refs/heads/task/docs) -ceq $commit) 'Directory must be gone, branch must remain.'
Write-Output 'PASS confirmed Git worktree creation, activation, session, narrow review, stale confirmation, safe removal and branch retention'
