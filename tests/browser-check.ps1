param(
    [switch]$ManagedTunnel, [switch]$PortConflict, [switch]$CleanupFault, [switch]$SettingsRecovery, [switch]$WorkspaceSessions,
    [switch]$Worktrees,
    [string]$ChromePath = "$env:ProgramFiles/Google/Chrome/Application/chrome.exe",
    [string]$PublishedWebPath,
    [string]$ScreenshotDirectory,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug'
)
$ErrorActionPreference = 'Stop'
$scenarios = @('ManagedTunnel', 'PortConflict', 'CleanupFault', 'SettingsRecovery', 'WorkspaceSessions', 'Worktrees', 'ScreenshotDirectory').Where({
    $PSBoundParameters[$_]
})
if ($scenarios.Count -gt 1) {
    throw 'Select one browser scenario per invocation.'
}
$scenario = if ($scenarios.Count) { $scenarios[0] } else { 'Default' }
Write-Output "RUN browser $scenario"
$repo = Split-Path -Parent $PSScriptRoot
if ($PublishedWebPath) {
    if ($CleanupFault) { throw 'CleanupFault uses its own test host.' }
    $PublishedWebPath = (Resolve-Path -LiteralPath $PublishedWebPath).Path
}
if (-not (Test-Path -LiteralPath $ChromePath -PathType Leaf)) { throw "Chrome not found at '$ChromePath'. Supply -ChromePath." }
$ChromePath = (Resolve-Path -LiteralPath $ChromePath).Path
$fixture = [IO.Directory]::CreateTempSubdirectory('minimcp-browser-')
$chrome = $null
$blocker = $null
$webHosts = [System.Collections.Generic.List[hashtable]]::new()
$clients = [System.Collections.Generic.List[Net.WebSockets.ClientWebSocket]]::new()
$requestId = 0

. (Join-Path $PSScriptRoot 'browser-harness.ps1')

try {
    $managementPort = Get-Port
    do { $mcpPort = Get-Port } while ($mcpPort -eq $managementPort)
    do { $extraPort = Get-Port } while ($extraPort -in @($managementPort, $mcpPort))
    $webUrl = "http://127.0.0.1:$managementPort"
    $mcpUrl = "http://127.0.0.1:$mcpPort"
    $project = $fixture.CreateSubdirectory('project')
    $settings = Join-Path $fixture.FullName 'settings.json'
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    [IO.File]::WriteAllText((Join-Path $project.FullName 'sample.txt'), "first`nsecond`nthird")
    [IO.File]::WriteAllText((Join-Path $fixture.FullName 'local-mcp-token'), $token)
    $model = @{
        schemaVersion = 3; projects = @(@{id='default'; workspaces=@(@{id='main';root='./project'})})
        port = $mcpPort; recoveryDirectory = './history'
        authentication = @{ mode = 'Local' }
    }
    if ($ScreenshotDirectory) {
        . (Join-Path $PSScriptRoot 'browser-screenshots.ps1')
        Initialize-ScreenshotProjects
        $model = Get-Content -LiteralPath (Join-Path $repo 'examples/settings.multi.json') -Raw | ConvertFrom-Json -AsHashtable
        $model.port = $mcpPort
    }
    if ($WorkspaceSessions -or $Worktrees) {
        . (Join-Path $PSScriptRoot 'browser-sessions.ps1')
        Add-SessionWorktrees
    }
    if ($SettingsRecovery) {
        $gitRoot = $fixture.CreateSubdirectory('git-root')
        git -C $gitRoot.FullName init --quiet --initial-branch=review
        if ($LASTEXITCODE) { throw 'Failed to initialize the Git browser fixture.' }
        $model.projects += @{id='git'; workspaces=@(@{id='main';root='./git-root'})}
    }
    if ($ManagedTunnel) {
        $marker = Join-Path $fixture.FullName 'connector-fixture.token'
        [IO.File]::WriteAllText($marker, 'offline-fixture')
        $model.authentication = @{ mode = 'CloudflareAccess'; publicOrigin = 'https://mcp.example.test'; team = 'fixture'; audience = 'fixture-app' }
        $model.tunnel = @{
            enabled = $true
            executablePath = Join-Path $repo "tests/MiniMcp.ProtocolChecks/bin/$Configuration/net11.0/MiniMcp.ProtocolChecks.exe"
            tokenFilePath = $marker
        }
    }
    $model | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $settings -Encoding utf8

    $dll = Join-Path $repo "src/MiniMcp.Web/bin/$Configuration/net11.0/MiniMcp.Web.dll"
    $program = @($dll)
    if ($CleanupFault) {
        $program = @((Join-Path $repo "tests/MiniMcp.ProtocolChecks/bin/$Configuration/net11.0/MiniMcp.ProtocolChecks.dll"), '--cleanup-fixture')
    }
    $hostExe = 'dotnet'
    if ($PublishedWebPath) {
        $hostExe = $PublishedWebPath
        $program = @()
    }
    $primaryHost = Start-ManagementHost $managementPort @{
        Kestrel__Endpoints__Extra__Url = "http://127.0.0.1:$extraPort"
    }
    $code = $primaryHost.Code
    Assert-Check (-not (Test-Listener $extraPort)) 'The host accepted an extra endpoint from Kestrel configuration.'

    $withoutCookie = Invoke-WebRequest -Method Post -Uri "$webUrl/_blazor/negotiate?negotiateVersion=1" `
        -MaximumRedirection 0 -SkipHttpErrorCheck -ErrorAction SilentlyContinue
    Assert-Check ($withoutCookie.StatusCode -in @(302, 401)) 'The management hub accepted a client without a session.'
    $crossOrigin = Invoke-WebRequest -Uri "$webUrl/sign-in" -Headers @{ Origin = 'http://127.0.0.1:1' } -SkipHttpErrorCheck
    Assert-Check ($crossOrigin.StatusCode -eq 403) 'The management endpoint accepted another origin.'
    $fromEdge = Invoke-WebRequest -Uri "$webUrl/sign-in" -Headers @{ 'CF-Ray' = 'fixture' } -SkipHttpErrorCheck
    Assert-Check ($fromEdge.StatusCode -eq 403) 'An edge request reached the management login page.'
    $noAntiforgery = Invoke-WebRequest -Method Post -Uri "$webUrl/sign-in" `
        -ContentType 'application/x-www-form-urlencoded' -Body @{ code = $code } -SkipHttpErrorCheck
    Assert-Check ($noAntiforgery.StatusCode -eq 400) 'The sign-in endpoint accepted a request without an antiforgery token.'

    $profile = $fixture.CreateSubdirectory('chrome-profile').FullName
    $chrome = Start-CheckProcess $ChromePath @(
        '--headless=new', '--remote-debugging-port=0', "--user-data-dir=$profile", '--no-first-run',
        '--disable-background-networking', '--no-proxy-server', 'about:blank') $false
    $chromeErrors = $chrome.StandardError.ReadToEndAsync()
    $debugPort = Wait-ChromeDebugPort $chrome (Join-Path $profile 'DevToolsActivePort')
    $debugBase = "http://127.0.0.1:$debugPort"

    $a = Open-Tab
    $null = Wait-Page $a 'location.pathname === "/sign-in" && !!document.querySelector("#code")' 'sign-in page'
    if ($PortConflict) {
        $uncached = [guid]::NewGuid().ToString()
        $null = Invoke-Cdp $a.Socket 'Page.navigate' @{url="$webUrl/logs?runId=$uncached"}
        $null = Wait-Page $a "document.querySelector('input[name=returnUrl]')?.value === '/logs?runId=$uncached'" 'authenticated log return URL'
    }
    $encoded = $code | ConvertTo-Json -Compress
    $null = Eval $a "document.querySelector('#code').value = $encoded; document.querySelector('form').requestSubmit()"
    if ($PortConflict) {
        $null = Wait-Page $a "document.querySelector('#run-filter')?.value === '$uncached' && document.body.innerText.includes('当前缓存中没有此 RunId')" 'deep link restored after sign-in'
        $null = Eval $a 'document.querySelector("nav a[href=\"/\"]").click()'
    }
    $null = Wait-Page $a 'document.querySelector("#runtime-status")?.dataset.state === "Stopped"' 'tab A stopped state'
    Assert-Check (Eval $a '!!getComputedStyle(document.documentElement).getPropertyValue("--panel").trim()') 'The application stylesheet did not load.'
    $b = Open-Tab
    $null = Wait-Page $b 'document.querySelector("#runtime-status")?.dataset.state === "Stopped"' 'tab B stopped state'
    Assert-Check (-not (Test-Listener $mcpPort)) 'The MCP listener was active before browser startup.'

    if ($PortConflict -or $CleanupFault) {
        $expectedRoot = $project.FullName | ConvertTo-Json -Compress
        $null = Wait-Page $a "document.body.innerText.includes('已保存的工作区') && document.querySelector('.workspace-list strong')?.textContent === 'default/main' && document.querySelector('.workspace-list code')?.textContent === $expectedRoot" 'saved workspace preview'
        if ($PortConflict) {
            $blocker = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $mcpPort)
            $blocker.Start()
        }
        $null = Eval $a 'document.querySelector(".actions button").click()'
        $expected = if ($CleanupFault) { 'CleanupRequired' } else { 'StartFailed' }
        $primary = if ($CleanupFault) { '停止并清理残留资源' } else { '重试启动' }
        $state = 'document.querySelector("#runtime-status")?.dataset.state'
        $action = 'document.querySelector(".actions button")'
        $null = Wait-Page $a "$state === '$expected' && $action.textContent === '$primary'" 'fault primary action'
        $id = Eval $a 'document.querySelector("#run-id").textContent'
        Assert-Check (Test-Listener $mcpPort) 'The fixture should still own its listener at this point.'
        $null = Eval $b 'document.querySelector(".fault a").click()'
        $null = Wait-Page $b "location.pathname === '/logs' && document.querySelector('#run-filter')?.value === '$id' && document.querySelectorAll('.logs li').length === 3" 'run-filtered logs and two preceding events'
        $report = Eval $b 'decodeURIComponent(document.querySelector("a[download]").href.split(",")[1])'
        Assert-Check ($report.Contains('正在绑定') -and $report.Contains('[Error]') -and $report.Contains($id)) 'The report lost its error context.'
        if ($PortConflict) { Assert-Check ($report.Contains("端口 $mcpPort 已被占用")) 'Missing actual port conflict.' }
        Assert-Check (-not $report.Contains('fixture-private-diagnostic')) 'A private exception reached the export.'
        $null = Eval $b 'document.querySelector(".logs input").click()'
        $null = Wait-Page $b '!document.querySelector("button[aria-label=复制选中]").disabled' 'selection enables copy'
        $null = Invoke-Cdp $b.Socket 'Emulation.setEmulatedMedia' @{ features = @(@{name='prefers-color-scheme';value='light'}) }
        $light = Wait-Page $b 'matchMedia("(prefers-color-scheme: light)").matches && getComputedStyle(document.querySelector("main .panel")).backgroundColor' 'light system theme'
        $null = Invoke-Cdp $b.Socket 'Emulation.setEmulatedMedia' @{ features = @(@{name='prefers-color-scheme';value='dark'}) }
        $null = Wait-Page $b "matchMedia('(prefers-color-scheme: dark)').matches && getComputedStyle(document.querySelector('main .panel')).backgroundColor !== '$light'" 'dark surface color'
        $null = Invoke-Cdp $b.Socket 'Emulation.setDeviceMetricsOverride' @{ width=360;height=800;deviceScaleFactor=1;mobile=$false }
        Assert-Check (Eval $b 'document.documentElement.scrollWidth <= innerWidth') 'Narrow log page overflows horizontally.'
        $null = Eval $b 'document.querySelector("main a[href=\"/\"]").click()'
        $null = Wait-Page $b "$state === '$expected'" 'return to faulted overview'
        if ($CleanupFault) {
            $null = Eval $b "$action.click()"
            $null = Wait-Page $a "$state === 'Stopped'" 'shared cleanup completion'
            Assert-Check (-not (Test-Listener $mcpPort)) 'Cleanup did not release the fixture listener.'
        } else { $blocker.Stop() }
        $null = Eval $a "$action.click()"
        $null = Wait-Page $b "$state === 'Running' && document.querySelector('#run-id')?.textContent !== '$id'" 'fresh run after retry'
        Open-McpWorkSession
        Read-Mcp
        $null = Invoke-Cdp $b.Socket 'Page.navigate' @{url="$webUrl/logs?runId=$id"}
        $null = Wait-Page $b "document.querySelector('#run-filter')?.value === '$id' && document.querySelectorAll('.logs input').length > 0" 'old session after restart'
        Assert-Check (-not (Eval $b 'document.querySelector(".logs").innerText.includes("MCP 已启动")')) 'A newer session leaked into the historical filter.'
        $null = Eval $b 'const s = document.querySelector("#run-filter"); s.value = ""; s.dispatchEvent(new Event("change", {bubbles:true}))'
        $null = Wait-Page $b '!location.search && document.querySelector(".logs")?.innerText.includes("MCP 已启动")' 'all cached runs via the filter'
        $null = Eval $b "const f = document.querySelector('#run-filter'); f.value = '$id'; f.dispatchEvent(new Event('change', {bubbles:true}))"
        $null = Wait-Page $b "location.search.includes('$id') && !document.querySelector('.logs')?.innerText.includes('MCP 已启动')" 'return to the failed run via the filter'
        $null = Eval $b 'Array.from(document.querySelectorAll("button")).find(b => b.textContent === "清空日志缓存").click()'
        $null = Wait-Page $b 'document.body.innerText.includes("确认清空全部日志")' 'clear confirmation'
        $null = Eval $b 'Array.from(document.querySelectorAll("button")).find(b => b.textContent === "确认清空全部日志").click()'
        $null = Wait-Page $b 'document.body.innerText.includes("当前缓存中没有此 RunId")' 'retained deep link empty state'
        $null = Wait-Page $a "!document.querySelector('.logs li') && $state === 'Running'" 'shared cache cleared without stopping service'
        Write-Output "PASS $expected primary action, filtered logs, narrow/dark view, cleanup and retry"
        return
    }

    $null = Eval $a 'document.querySelector(".actions button:first-child").click()'
    $runningId = 'document.querySelector("#runtime-status")?.dataset.state === "Running" && document.querySelector("#run-id")?.textContent'
    $runId = Wait-Page $a $runningId 'tab A running state'
    $parsedRunId = [guid]::Empty
    Assert-Check ([guid]::TryParse($runId, [ref]$parsedRunId)) 'The displayed RunId is invalid.'
    Assert-Check ((Wait-Page $b $runningId 'tab B running state') -ceq $runId) 'Tab B observed a different RunId.'
    if ($WorkspaceSessions) {
        Test-WorkspaceSessions $a $b $runId
        return
    }
    if ($Worktrees) {
        . (Join-Path $PSScriptRoot 'browser-worktrees.ps1')
        return
    }
    if ($ScreenshotDirectory) {
        Save-DocumentationScreenshots $a $runId
        return
    }
    if ($SettingsRecovery) {
        . (Join-Path $PSScriptRoot 'browser-settings.ps1')
        return
    }
    if ($ManagedTunnel) {
        $button = 'document.querySelector("section[aria-labelledby=tunnel-heading] button")'
        $null = Wait-Page $a "${button}?.textContent.trim() === '停止隧道'" 'running connector'
        $null = Invoke-Cdp $b.Socket 'Page.navigate' @{url="$webUrl/logs?runId=$runId"}
        $null = Wait-Page $b 'document.querySelector(".logs [data-level=Warning] strong")?.textContent === "警告" && document.querySelector(".logs").innerText.includes("连接被拒绝")' 'sanitized connector warning and error'
        $export = Eval $b 'decodeURIComponent(document.querySelector("a[download]").href.split(",")[1])'
        Assert-Check ($export.Contains("cloudflared · 已连接 Cloudflare 边缘节点") -and $export -notmatch 'private-|Bearer |connector-fixture.token') 'Connector log export lacks a registration or contains private input.'
        $null = Invoke-Cdp $b.Socket 'Page.navigate' @{url=$webUrl}
        $null = Wait-Page $b $runningId 'return from connector diagnostics'
        $null = Eval $a "$button.click()"
        $null = Wait-Page $b "${button}?.textContent.trim() === '启动隧道'" 'connector stopped in second tab'
        $null = Eval $b "$button.click()"
        $null = Wait-Page $a "${button}?.textContent.trim() === '停止隧道'" 'connector restarted from second tab'
        [IO.File]::WriteAllText("$marker.exit", '')
        $null = Wait-Page $a "${button}?.textContent.trim() === '重试隧道'" 'unexpected connector exit'
        Remove-Item -LiteralPath "$marker.exit"
        $null = Eval $a "$button.click()"
        $null = Wait-Page $b "${button}?.textContent.trim() === '停止隧道'" 'connector retry'
        Assert-Check ((Eval $b $runningId) -ceq $runId) 'Tunnel controls replaced the MCP run.'
        Assert-Check ((Invoke-RestMethod -Uri "$mcpUrl/healthz").status -eq 'ok') 'MCP health unavailable after connector retry.'
        $null = Eval $a 'document.querySelector(".actions button:last-child").click()'
        $null = Wait-Page $b 'document.querySelector("#runtime-status")?.dataset.state === "Stopped"' 'MCP and connector stopped'
        Write-Output 'PASS two tabs share tunnel stop/start/fault/retry state while MCP keeps its RunId'
        return
    }
    . (Join-Path $PSScriptRoot 'browser-overview.ps1')
}
catch {
    foreach ($instance in $webHosts) {
        Stop-ManagementHost $instance
        if ($instance.Output) { Write-Output $instance.Output.Result }
        Write-Output $instance.Errors.Result
    }
    throw
}
finally {
    if ($blocker) { $blocker.Stop() }
    foreach ($client in $clients) { $client.Dispose() }
    if ($chrome) {
        if (-not $chrome.HasExited) { $chrome.Kill($true); $chrome.WaitForExit() }
        $chrome.Dispose()
    }
    foreach ($instance in $webHosts) {
        Stop-ManagementHost $instance
        $instance.Process.Dispose()
    }
    $path = $fixture.FullName
    if ([IO.Path]::GetDirectoryName($path) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        $objects = Join-Path $path $(if ($ScreenshotDirectory) { 'notes/.git/objects' } else { 'repo/.git/objects' })
        if (($WorkspaceSessions -or $Worktrees -or $ScreenshotDirectory) -and (Test-Path -LiteralPath $objects)) {
            Get-ChildItem -LiteralPath $objects -File -Recurse -Force | ForEach-Object { $_.IsReadOnly = $false }
        }
        $cleanup = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            try { $fixture.Delete($true); break }
            catch [IO.IOException] {
                if ($cleanup.Elapsed.TotalSeconds -ge 5) { throw }
                Start-Sleep -Milliseconds 100
            }
        }
    }
}
