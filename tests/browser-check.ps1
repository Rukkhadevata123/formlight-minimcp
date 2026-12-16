param(
    [switch]$ManagedTunnel, [switch]$PortConflict, [switch]$CleanupFault, [switch]$SettingsRecovery, [switch]$WorkspaceSessions,
    [string]$ChromePath = "$env:ProgramFiles/Google/Chrome/Application/chrome.exe",
    [string]$PublishedWebPath,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug'
)
$ErrorActionPreference = 'Stop'
if (@($ManagedTunnel, $PortConflict, $CleanupFault, $SettingsRecovery, $WorkspaceSessions).Where({ $_.IsPresent }).Count -gt 1) {
    throw 'Select one browser scenario per invocation.'
}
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

function Assert-Check([bool]$Passed, [string]$Message) {
    if (-not $Passed) { throw $Message }
}

function Get-Port {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { return $listener.LocalEndpoint.Port } finally { $listener.Stop() }
}

function Test-Listener([int]$Port) {
    $listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    return [bool]($listeners | Where-Object { $_.Port -eq $Port -and $_.Address.Equals([Net.IPAddress]::Loopback) })
}

function Start-CheckProcess([string]$Exe, [string[]]$Arguments, [bool]$CaptureOutput, [hashtable]$Environment = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.CreateNoWindow = $true
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $CaptureOutput
    $start.RedirectStandardError = $true
    $start.WorkingDirectory = $fixture.FullName
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    foreach ($key in $Environment.Keys) { $start.Environment[$key] = $Environment[$key] }
    return [Diagnostics.Process]::Start($start)
}

function Start-ManagementHost([int]$Port, [hashtable]$Environment = @{}) {
    $arguments = $program + @('--port', "$Port", '--config', 'settings.json')
    $process = Start-CheckProcess $hostExe $arguments $true $Environment
    $instance = @{ Port = $Port; Process = $process; Errors = $process.StandardError.ReadToEndAsync() }
    $webHosts.Add($instance)

    $deadline = [Diagnostics.Stopwatch]::StartNew()
    while ($deadline.Elapsed.TotalSeconds -lt 10) {
        $remaining = [TimeSpan]::FromSeconds(10) - $deadline.Elapsed
        if ($remaining -le [TimeSpan]::Zero) { break }
        $line = $process.StandardOutput.ReadLineAsync().WaitAsync($remaining).GetAwaiter().GetResult()
        if ($null -eq $line) { break }
        if ($line -match '^Management access code: ([0-9A-F]{32})$') {
            $instance.Code = $Matches[1]
            $instance.Output = $process.StandardOutput.ReadToEndAsync()
            return $instance
        }
    }
    throw "Management host on port $Port did not print the access code."
}

function Stop-ManagementHost($Instance) {
    if (-not $Instance.Process.HasExited) {
        $Instance.Process.Kill($true)
        $Instance.Process.WaitForExit()
    }
}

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

function Wait-ChromeDebugPort([Diagnostics.Process]$Process, [string]$PortFile) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Process.HasExited) {
            throw "Chrome exited with code $($Process.ExitCode) before publishing its DevTools port."
        }

        try {
            # Chrome can create the file before the first line is readable and complete.
            $content = [IO.File]::ReadAllText($PortFile)
            if ($content -match '\A([0-9]{1,5})\r?\n') {
                $port = [int]$Matches[1]
                if ($port -ge 1 -and $port -le 65535) { return $port }
            }
            $lastProbe = 'The file did not contain a complete, valid port line.'
        }
        catch [IO.IOException] {
            $lastProbe = $_.Exception.GetBaseException().Message
        }
        Start-Sleep -Milliseconds 100
    } while ($deadline.Elapsed.TotalSeconds -lt 10)

    throw "Chrome did not publish a DevTools port within 10 seconds. Last attempt: $lastProbe"
}

function Invoke-Cdp($Socket, [string]$Method, [hashtable]$Parameters = @{}) {
    $id = ++$script:requestId
    $command = @{ id = $id; method = $Method; params = $Parameters } | ConvertTo-Json -Depth 8 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($command)
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(8))
    $buffer = [byte[]]::new(32768)
    try {
        $Socket.SendAsync([ArraySegment[byte]]::new($bytes), [Net.WebSockets.WebSocketMessageType]::Text,
            $true, $timeout.Token).GetAwaiter().GetResult()
        while ($true) {
            $stream = [IO.MemoryStream]::new()
            try {
                do {
                    $received = $Socket.ReceiveAsync([ArraySegment[byte]]::new($buffer), $timeout.Token).GetAwaiter().GetResult()
                    if ($received.MessageType -eq [Net.WebSockets.WebSocketMessageType]::Close) { throw 'Chrome closed the CDP connection' }
                    $stream.Write($buffer, 0, $received.Count)
                } while (-not $received.EndOfMessage)
                $reply = [Text.Encoding]::UTF8.GetString($stream.ToArray()) | ConvertFrom-Json
            }
            finally { $stream.Dispose() }
            if ($reply.id -ne $id) { continue }
            if ($reply.error) { throw "$Method failed: $($reply.error.message)" }
            return $reply.result
        }
    }
    finally { $timeout.Dispose() }
}

function Eval($Tab, [string]$Expression) {
    $reply = Invoke-Cdp $Tab.Socket 'Runtime.evaluate' @{ expression = $Expression; returnByValue = $true; userGesture = $true }
    if ($reply.exceptionDetails) { throw "Browser expression failed: $($reply.exceptionDetails.exception.description)" }
    return $reply.result.value
}

function Wait-Page($Tab, [string]$Expression, [string]$Description) {
    $deadline = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = Eval $Tab $Expression
        if ($value) { return $value }
        Start-Sleep -Milliseconds 120
    } while ($deadline.Elapsed.TotalSeconds -lt 10)
    $state = Eval $Tab 'JSON.stringify({body:document.body?.innerText, path:location.pathname + location.search, selected:document.querySelector("select")?.outerHTML, blazor:typeof Blazor})'
    throw "Timed out waiting for $Description. Page text: $state"
}

function Open-Tab {
    $page = Invoke-RestMethod -Method Put -Uri "$debugBase/json/new?about:blank" -TimeoutSec 5
    $socket = [Net.WebSockets.ClientWebSocket]::new()
    $clients.Add($socket)
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    try { $socket.ConnectAsync([uri]$page.webSocketDebuggerUrl, $timeout.Token).GetAwaiter().GetResult() }
    finally { $timeout.Dispose() }
    $null = Invoke-Cdp $socket 'Page.navigate' @{ url = $webUrl }
    return @{ Id = $page.id; Socket = $socket }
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

function Invoke-McpTool([string]$Name, [hashtable]$Arguments, [switch]$ExpectError, [switch]$Background) {
    if ($Name -in 'read_file', 'bash', 'apply_patch') {
        $Arguments = @{
            project_id = $script:workSession.project_id
            workspace_id = $script:workSession.workspace_id
            session_id = $script:workSession.session_id
        } + $Arguments
    }
    $call = @{
        jsonrpc = '2.0'; id = 1; method = 'tools/call'
        params = @{
            name = $Name; arguments = $Arguments
            _meta = @{
                'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
                'io.modelcontextprotocol/clientInfo' = @{ name = 'close-tab-smoke'; version = '1.0' }
                'io.modelcontextprotocol/clientCapabilities' = @{}
            }
        }
    } | ConvertTo-Json -Depth 8 -Compress
    $headers = @{
        Authorization = "Bearer $token"
        Accept = 'application/json, text/event-stream'
        'Mcp-Protocol-Version' = '2026-07-28'
        'Mcp-Method' = 'tools/call'
        'Mcp-Name' = $Name
    }
    $request = @{ Method='Post'; Uri="$mcpUrl/mcp"; ContentType='application/json'; Body=$call; Headers=$headers }
    if ($Background) {
        return Start-ThreadJob -ArgumentList $request -ScriptBlock {
            param($Request)
            (Invoke-WebRequest @Request -TimeoutSec 60 -ErrorAction Stop).Content
        }
    }
    $response = Invoke-WebRequest @request -TimeoutSec 5
    $line = ($response.Content -split '\r?\n' | Where-Object { $_.StartsWith('data: ') } | Select-Object -First 1)
    $result = if ($line) { $line.Substring(6) | ConvertFrom-Json } else { $response.Content | ConvertFrom-Json }
    Assert-Check ($null -ne $result.result -and [bool]$result.result.isError -eq $ExpectError.IsPresent) "Unexpected MCP result for $Name."
    if ($Name -in 'read_file', 'bash', 'apply_patch') {
        return $result.result.structuredContent.data
    }
    return $result.result.structuredContent
}

function Open-McpWorkSession([string]$ProjectId = 'default', [string]$WorkspaceId = 'main') {
    $script:workSession = Invoke-McpTool open_session @{ project_id=$ProjectId; workspace_id=$WorkspaceId }
    Assert-Check ($script:workSession.session_id -and $script:workSession.project_id -ceq $ProjectId -and $script:workSession.workspace_id -ceq $WorkspaceId) 'Expected a bound workspace session.'
}

function Read-Mcp {
    $read = Invoke-McpTool 'read_file' @{ path='sample.txt'; start_line=2; end_line=2 }
    Assert-Check ($read.content -ceq "second`n") 'The independent MCP client did not read the sample line.'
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
    if ($WorkspaceSessions) {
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
    if ($SettingsRecovery) {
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
    $null = Invoke-McpTool 'apply_patch' @{ patch = $patch; dry_run = $true }
    $applied = Invoke-McpTool 'apply_patch' @{ patch = $patch }
    $null = Invoke-McpTool 'read_file' @{ path = 'private-missing-file' } -ExpectError
    $null = Invoke-Cdp $c.Socket 'Page.navigate' @{ url = "$webUrl/logs?runId=$newRunId" }
    $export = Wait-Page $c 'document.querySelector("a[download]") && decodeURIComponent(document.querySelector("a[download]").href.split(",")[1])' 'run log export'
    $calls = @($export -split '\r?\n' | Where-Object { $_ -match ' (read_file|bash|apply_patch) · ' })
    Assert-Check ($calls.Count -eq 5) 'Expected one completion per tool call in this run.'
    $outcomes = @('read_file · \d+ ms · 成功', 'bash · \d+ ms · 退出码 7', 'apply_patch · \d+ ms · 预演 · 1 个文件',
        "apply_patch · \d+ ms · 已提交 · 1 个文件 · changeId=$($applied.commit.changeId)", 'read_file · \d+ ms · 失败')
    for ($i = 0; $i -lt $calls.Count; $i++) {
        Assert-Check ($calls[$i].Contains($newRunId) -and $calls[$i] -match $outcomes[$i]) "Unexpected tool summary at index $i."
    }
    Assert-Check ($export -notmatch 'private-|sample\.txt|second|printf|Begin Patch') 'Private tool inputs or output reached the exported log.'
    Assert-Check ($export.Contains('open_session') -and $export.Contains('default/main') -and !$export.Contains($script:workSession.session_id)) 'Session logs must identify only the workspace.'
    Write-Output 'PASS run-filtered tool summaries and redacted log export'

    Test-BashCommandCards $c $project $newRunId
    Test-SignInCookieLifecycle $primaryHost $extraPort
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
        $objects = Join-Path $path 'repo/.git/objects'
        if ($WorkspaceSessions -and (Test-Path -LiteralPath $objects)) {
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
