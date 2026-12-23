# Shared process, Chrome DevTools and MCP helpers. The driver owns all processes and temporary files.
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

function Send-CdpRequest($Socket, [string]$Method, [hashtable]$Parameters, [Threading.CancellationToken]$Token) {
    $id = ++$script:requestId
    $command = @{ id = $id; method = $Method; params = $Parameters } | ConvertTo-Json -Depth 8 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($command)
    $null = $Socket.SendAsync([ArraySegment[byte]]::new($bytes), [Net.WebSockets.WebSocketMessageType]::Text,
        $true, $Token).GetAwaiter().GetResult()
    return $id
}

function Invoke-Cdp($Socket, [string]$Method, [hashtable]$Parameters = @{}, [hashtable]$Dialog) {
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(8))
    $buffer = [byte[]]::new(32768)
    $receivedReply = $false
    $dialogId = $null
    $handled = $false
    $lastEvent = 'none'
    try {
        $id = Send-CdpRequest $Socket $Method $Parameters $timeout.Token
        while (!$receivedReply -or ($Dialog -and !$handled)) {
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
            if ($reply.method) {
                $lastEvent = $reply.method
                if ($lastEvent -eq 'Page.javascriptDialogOpening') {
                    # A synchronous dialog can block the triggering command. A Blazor confirmation
                    # can also arrive after it returns. Keep both replies on this receive loop.
                    $kind = $reply.params.type
                    if (!$Dialog -or $dialogId -or $kind -ne $Dialog.type) {
                        throw "Unexpected Chrome dialog '$kind' during $Method."
                    }
                    $dialogId = Send-CdpRequest $Socket 'Page.handleJavaScriptDialog' @{accept=$Dialog.accept} $timeout.Token
                }
                continue
            }
            if ($reply.id -eq $id) {
                if ($reply.error) { throw "$Method failed: $($reply.error.message)" }
                $result = $reply.result
                if ($result.exceptionDetails) { return $result }
                $receivedReply = $true
            } elseif ($dialogId -and $reply.id -eq $dialogId) {
                if ($reply.error) { throw "Page.handleJavaScriptDialog failed: $($reply.error.message)" }
                $handled = $true
            }
        }
        return $result
    }
    catch {
        if (!$timeout.IsCancellationRequested) { throw }
        # Log only protocol metadata and source locations, never evaluated expressions or dialog contents.
        $locations = (Get-PSCallStack | Where-Object { $_.ScriptName -and $_.ScriptName -ne $PSCommandPath } |
            ForEach-Object { "$([IO.Path]::GetFileName($_.ScriptName)):$($_.ScriptLineNumber)" }) -join ' <- '
        $pending = if (!$receivedReply) { $Method } elseif (!$dialogId) { 'Page.javascriptDialogOpening' } else { 'Page.handleJavaScriptDialog' }
        throw "Chrome timed out after 8s waiting for $pending ($Method #$id, last event $lastEvent) at $locations."
    }
    finally { $timeout.Dispose() }
}

function Eval($Tab, [string]$Expression, [hashtable]$Dialog) {
    $reply = Invoke-Cdp $Tab.Socket 'Runtime.evaluate' @{ expression = $Expression; returnByValue = $true; userGesture = $true } -Dialog $Dialog
    if ($reply.exceptionDetails) { throw "Browser expression failed: $($reply.exceptionDetails.exception.description)" }
    return $reply.result.value
}

function Confirm-Action($Tab, [bool]$Accept, [string]$Selector = '#restore-record', [string]$Type = 'confirm') {
    $null = Invoke-Cdp $Tab.Socket 'Page.bringToFront'
    $null = Invoke-Cdp $Tab.Socket 'Page.enable'
    $jsonSelector = $Selector | ConvertTo-Json -Compress
    $null = Eval $Tab "document.querySelector($jsonSelector).click()" -Dialog @{type=$Type;accept=$Accept}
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

function Invoke-McpTool([string]$Name, [hashtable]$Arguments, [switch]$ExpectError, [switch]$Background) {
    $bound = $Name -in 'find_files', 'search_text', 'read_file', 'list_skills', 'read_skill', 'bash', 'apply_patch'
    if ($bound) {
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
    if ($bound) {
        return $result.result.structuredContent.data
    }
    return $result.result.structuredContent
}

function Submit-ReviewedPatch([string]$Patch) {
    $preview = Invoke-McpTool 'apply_patch' @{ patch = $Patch; dry_run = $true }
    Assert-Check (![string]::IsNullOrEmpty($preview.revision)) 'Missing patch revision.'
    return Invoke-McpTool 'apply_patch' @{ patch = $Patch; expected_revision = $preview.revision }
}

function Open-McpWorkSession([string]$ProjectId = 'default', [string]$WorkspaceId = 'main') {
    $script:workSession = Invoke-McpTool open_session @{ project_id=$ProjectId; workspace_id=$WorkspaceId }
    Assert-Check ($script:workSession.session_id -and $script:workSession.project_id -ceq $ProjectId -and $script:workSession.workspace_id -ceq $WorkspaceId) 'Expected a bound workspace session.'
}

function Read-Mcp {
    $read = Invoke-McpTool 'read_file' @{ path='sample.txt'; start_line=2; end_line=2 }
    Assert-Check ($read.content -ceq "second`n") 'The independent MCP client did not read the sample line.'
}
