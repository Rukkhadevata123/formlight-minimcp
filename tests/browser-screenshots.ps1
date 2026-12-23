# Run through browser-check.ps1. Capture real pages from an isolated host with two sample repositories.
function Initialize-ScreenshotProjects {
    if (Test-Path -LiteralPath $ScreenshotDirectory) { throw 'Choose a new directory for the screenshots.' }
    $null = New-Item -ItemType Directory -Path $ScreenshotDirectory
    foreach ($name in @('notes', 'handbook')) {
        $root = $fixture.CreateSubdirectory($name).FullName
        git -C $root init --quiet --initial-branch=main
        if ($LASTEXITCODE) { throw 'Git init failed for the documentation fixture.' }
        [IO.File]::WriteAllText((Join-Path $root 'README.md'), "# $name`n`nGetting started`n")
    }
    $notes = $fixture.CreateSubdirectory('notes')
    $skill = $fixture.CreateSubdirectory('handbook/.agents/skills/style')
    [IO.File]::WriteAllText((Join-Path $skill.FullName 'SKILL.md'),
        "---`nname: style`ndescription: Handbook style`n---`nUse short headings.`n")
    git -C $notes.FullName add README.md
    if ($LASTEXITCODE) { throw 'Cannot stage the sample README.' }
    git -C $notes.FullName -c user.name=Fixture -c user.email=test@example.invalid commit -q -m 'Initial notes'
    if ($LASTEXITCODE) { throw 'Cannot create the sample commit.' }
    $scripts = $notes.CreateSubdirectory('scripts')
    [IO.File]::WriteAllText((Join-Path $scripts.FullName 'check.sh'),
        "set -eu`ntest -s README.md`ntest -s preferences.json`nwhile [[ ! -f release ]]; do sleep 0.1; done`n")
    [IO.File]::WriteAllText((Join-Path $notes.FullName 'preferences.json'), (@'
{
  "language": "en",
  "theme": "light",
  "autosave": false
}
'@).ReplaceLineEndings("`n") + "`n")
}

function Save-ConsolePage($Tab, [string]$Name, [string]$Theme = 'light') {
    $null = Invoke-Cdp $Tab.Socket 'Page.bringToFront'
    $null = Invoke-Cdp $Tab.Socket 'Emulation.setEmulatedMedia' @{features=@(
        @{name='prefers-color-scheme';value=$Theme}, @{name='prefers-reduced-motion';value='reduce'}
    )}
    $size = @{width=1366;height=760;deviceScaleFactor=2;mobile=$false}
    $null = Invoke-Cdp $Tab.Socket 'Emulation.setDeviceMetricsOverride' $size
    $null = Wait-Page $Tab "matchMedia('(prefers-color-scheme: $Theme)').matches && document.fonts.status === 'loaded' && document.querySelector('.brand img')?.naturalWidth" 'theme, fonts and logo'
    # Substitute only the local account and machine-specific paths in the rendered example.
    $identity = @($fixture.FullName, $env:USERNAME) | ConvertTo-Json -Compress
    $null = Eval $Tab (@'
        (([root,user]) => {
            const safe = s => s.replaceAll(root, 'C:\\Workspace').replaceAll(user, 'developer');
            const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
            while (walk.nextNode()) {
                const node = walk.currentNode;
                if (!['SCRIPT','STYLE'].includes(node.parentElement.tagName) && safe(node.data) !== node.data)
                    node.data = safe(node.data);
            }
            for (const field of document.querySelectorAll('input[type=text],input:not([type])'))
                if (safe(field.value) !== field.value) field.value = safe(field.value);
            window.scrollTo(0, 0);
        })(IDENTITY)
'@).Replace('IDENTITY', $identity)
    $size.height = [int](Eval $Tab 'Math.ceil(Math.max(document.documentElement.scrollHeight, 760))')
    $null = Invoke-Cdp $Tab.Socket 'Emulation.setDeviceMetricsOverride' $size
    $null = Wait-Page $Tab 'innerWidth === 1366 && document.documentElement.scrollHeight <= innerHeight && document.documentElement.scrollWidth <= innerWidth' "complete $Name page"
    $null = Wait-Page $Tab '!document.hidden && !document.getAnimations().some(a=>a instanceof CSSTransition && a.playState==="running")' 'finished theme transitions'
    $visible = Eval $Tab 'document.body.innerText + " " + [...document.querySelectorAll("input")].map(e=>e.value).join(" ")'
    foreach ($secret in @($env:USERNAME,$fixture.FullName,'\Users\','\AppData\','minimcp-browser-',$token,$code) + $script:demoHandles) {
        if ($visible.Contains($secret, [StringComparison]::OrdinalIgnoreCase)) { throw "Private value in $Name. Screenshot skipped." }
    }
    $overflow = Eval $Tab '[...document.querySelectorAll(".panel,.logs,.inverse-diff")].some(e => e.scrollWidth > e.clientWidth+1 || e.scrollHeight > e.clientHeight+1)'
    Assert-Check (-not $overflow) "Clipped content in $Name."
    $image = Invoke-Cdp $Tab.Socket 'Page.captureScreenshot' @{format='png';fromSurface=$true}
    $out = Join-Path (Resolve-Path -LiteralPath $ScreenshotDirectory) "$Name.png"
    [IO.File]::WriteAllBytes($out, [Convert]::FromBase64String($image.data))
    Write-Output "PASS $Name 1366 x $($size.height) @2x"
}

function Save-DocumentationScreenshots($Tab, [string]$RunId) {
    Open-McpWorkSession handbook main
    $script:demoHandles = @($script:workSession.session_id)
    $index = Invoke-McpTool list_skills @{}
    Assert-Check ($index.skills[0].name -ceq 'style') 'The handbook skill was not listed.'
    $style = Invoke-McpTool read_skill @{name='style'}
    Assert-Check ($style.content.EndsWith("Use short headings.`n")) 'The handbook skill was not opened.'
    Open-McpWorkSession notes main
    $script:demoHandles += $script:workSession.session_id
    $files = Invoke-McpTool find_files @{glob='*.json'}
    $hits = Invoke-McpTool search_text @{glob='*.json';query='language'}
    Assert-Check ($files.paths[0] -ceq 'preferences.json' -and $hits.matches[0].path -ceq $files.paths[0] -and
        $hits.matches[0].line -eq 2) 'The preference file and language setting were not found.'
    $null = Invoke-McpTool read_file @{path=$files.paths[0]}
    $patch = (@'
*** Begin Patch
*** Update File: preferences.json
@@
-  "language": "en",
-  "theme": "light",
-  "autosave": false
+  "language": "zh-CN",
+  "theme": "system",
+  "autosave": true
*** End Patch
'@).ReplaceLineEndings("`n")
    $change = (Submit-ReviewedPatch $patch).commit.changeId
    $null = Wait-Page $Tab "document.querySelector('.session-call a')?.href.includes('$change') && document.querySelectorAll('.session-row').length===2" 'two active projects and recorded patch'
    Save-ConsolePage $Tab overview
    Save-ConsolePage $Tab overview-dark dark

    $first = Invoke-McpTool bash @{command='bash scripts/check.sh';timeout_seconds=45} -Background
    $second = $null
    try {
        $null = Wait-Page $Tab '!!document.querySelector(".bash-call[data-state=running]")' 'active command'
        Open-McpWorkSession notes main
        $script:demoHandles += $script:workSession.session_id
        $second = Invoke-McpTool bash @{command='wc -l README.md preferences.json';timeout_seconds=45} -Background
        $null = Wait-Page $Tab 'document.querySelector(".session-call[data-phase=Queued]") && parseInt(document.querySelector(".bash-call[data-state=queued] .muted")?.innerText)>=1' 'queued command'
        Save-ConsolePage $Tab overview-bash
        $null = Eval $Tab 'document.querySelector(".session-call[data-phase=Queued] .cancel-call").click()'
        $null = Wait-Page $Tab '!!document.querySelector(".session-call[data-outcome=Cancelled]")' 'cancel queued command'
        Assert-Check ((Receive-Job $second -Wait -ErrorAction Stop) -match 'Cancelled') 'Expected a cancelled call.'
    } finally {
        [IO.File]::WriteAllText((Join-Path $fixture.FullName 'notes/release'), '')
        foreach ($job in @($first,$second)) {
            if ($job) { $null = Wait-Job $job -Timeout 8; Remove-Job $job -Force }
        }
    }
    $null = Wait-Page $Tab 'document.querySelector(".bash-call[data-state=completed]")?.innerText.includes("退出码 0")' 'finished check'
    $null = Invoke-Cdp $Tab.Socket 'Page.navigate' @{url="$webUrl/logs?runId=$RunId&project=notes&workspace=main"}
    $null = Wait-Page $Tab "document.querySelector('.logs a')?.href.includes('$change') && document.querySelector('.logs')?.innerText.includes('已取消')" 'filtered command and patch events'
    $null = Eval $Tab 'document.querySelectorAll(".logs li").forEach(e=>{if(e.innerText.includes("apply_patch")) e.querySelector("input").click()})'
    $null = Wait-Page $Tab '!!document.querySelector("[aria-label=复制选中]:enabled")' 'selected patch summaries'
    Save-ConsolePage $Tab logs
    $null = Eval $Tab 'document.querySelector(".logs a").click()'
    $null = Wait-Page $Tab "document.querySelector('#restore-record')?.disabled === false && document.querySelector('.record-detail')?.innerText.includes('$change')" 'recovery preview'
    Save-ConsolePage $Tab recovery
    $null = Invoke-Cdp $Tab.Socket 'Page.navigate' @{url="$webUrl/settings"}
    $null = Wait-Page $Tab 'document.querySelectorAll(".project-entry").length===2 && document.querySelector(".validation")?.innerText.includes("handbook/main")' 'two configured workspaces'
    Save-ConsolePage $Tab settings
    $null = Eval $Tab 'document.querySelector("#manage-worktrees").click()'
    $null = Wait-Page $Tab 'document.querySelector("#worktree-source")?.value==="notes/main"' 'worktree manager'
    $null = Eval $Tab @'
    (() => {
        for (const [name,value] of [["id","docs"],["branch","task/docs"],["path","./notes-docs"]]) {
            const input = document.querySelector("#worktree-"+name);
            input.value = value;
            input.dispatchEvent(new Event("input",{bubbles:true}));
        }
        document.querySelector("#preview-worktree").click();
    })()
'@
    $null = Wait-Page $Tab 'document.querySelector("#worktree-plan")?.innerText.includes("task/docs")' 'worktree preview'
    Save-ConsolePage $Tab worktrees
}
