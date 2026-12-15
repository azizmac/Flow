# Local Windows development with the signed-in OpenCode CLI v2.
# Run from PowerShell with -CheckOnly to test startup without running Flow.
param(
    [ValidateRange(1, 65535)][int]$Port = 14096,
    [ValidateRange(1, 65535)][int]$FlowPort = 5187,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
if ($Port -eq $FlowPort) { throw 'Flow and OpenCode need different ports.' }
$bin = $env:OPENCODE_BIN
if (!$bin) {
    $bin = Join-Path $env:LOCALAPPDATA 'Programs\ai.opencode.desktop\resources\opencode-cli.exe'
    if (!(Test-Path -LiteralPath $bin -PathType Leaf)) {
        $bin = (Get-Command opencode.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    }
}
if (!$bin -or $bin -notmatch '^[a-zA-Z]:[\\/].+\.exe$' -or !(Test-Path -LiteralPath $bin -PathType Leaf)) {
    throw 'Set OPENCODE_BIN to the absolute path of the OpenCode v2 executable.'
}
$model = $env:OPENCODE_SUBSCRIPTION_MODEL_ID
if (!$model) { $model = 'gpt-6-astra' }
$url = "http://127.0.0.1:$Port"
$root = Split-Path -Parent $PSScriptRoot
$api = Join-Path $root 'src\Flow.Api'
$project = Join-Path $api 'Flow.Api.csproj'
if (!$CheckOnly) {
    # Run the built DLL directly, so the server is our child process even on Windows PowerShell 5.
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    & $dotnet build $project --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Flow build failed.' }
    $assembly = & $dotnet msbuild $project -nologo -getProperty:TargetPath
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $assembly -PathType Leaf)) { throw 'Flow build output not found.' }
}
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'flow-opencode-' + [Guid]::NewGuid().ToString('N')
$dir = Join-Path $temp $name
$work = Join-Path $dir 'work'
$config = Join-Path $dir 'config'
$file = Join-Path $config 'opencode.jsonc'
$random = [Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = [byte[]]::new(32)
try { $random.GetBytes($bytes) } finally { $random.Dispose() }
$secret = [Convert]::ToBase64String($bytes)

function Get-FlowSessionStatus([string]$Password) {
    $credentials = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("opencode:$Password"))
    $http.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Basic', $credentials)
    try {
        $res = $http.GetAsync("$url/api/session?limit=1", [Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        try { return [int]$res.StatusCode } finally { $res.Dispose() }
    } catch { return 0 }
}

$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseProxy = $false
$http = [Net.Http.HttpClient]::new($handler)
$http.Timeout = [TimeSpan]::FromSeconds(3)
$cli = $null
try {
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $Port)
    try { $probe.Start() } catch { throw "Port $Port is not available." } finally { $probe.Stop() }
    $null = New-Item -ItemType Directory -Path $work, $config
    $settings = [IO.File]::ReadAllText((Join-Path $root 'docker\opencode\opencode.jsonc'))
    [IO.File]::WriteAllText($file, $settings.Replace('host.docker.internal', '127.0.0.1'))

    # Keep CLI account storage, isolate the config and workspace. Do not pass Flow secrets.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $bin
    $start.WorkingDirectory = $work
    $start.UseShellExecute = $false
    # Share the launcher's console so Ctrl+C reaches the CLI as well as Flow.
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.EnvironmentVariables.Clear()
    foreach ($key in 'PATH','HOME','USERPROFILE','USERNAME','SystemRoot','TEMP','TMP','APPDATA','LOCALAPPDATA','COMSPEC','ProgramData') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $start.EnvironmentVariables[$key] = $value }
    }
    $start.EnvironmentVariables['XDG_CONFIG_HOME'] = $config
    $start.EnvironmentVariables['OPENCODE_CONFIG'] = $file
    $start.EnvironmentVariables['OPENCODE_DISABLE_AUTOUPDATE'] = 'true'
    $start.Arguments = '--version'
    $start.RedirectStandardOutput = $true
    $version = [Diagnostics.Process]::Start($start)
    try {
        $reported = $version.StandardOutput.ReadToEnd()
        $version.WaitForExit()
        if ($version.ExitCode -ne 0 -or $reported -notmatch '\bv?2\.') {
            throw 'Flow requires OpenCode v2. Check OPENCODE_BIN.'
        }
    } finally { $version.Dispose() }
    $start.RedirectStandardOutput = $false
    $start.Arguments = "serve --hostname 127.0.0.1 --port $Port"
    $start.EnvironmentVariables['OPENCODE_PASSWORD'] = $secret
    $cli = [Diagnostics.Process]::Start($start)
    for ($i = 0; $i -lt 40 -and !$cli.HasExited; $i++) {
        if ((Get-FlowSessionStatus $secret) -eq 200) { break }
        Start-Sleep -Seconds 1
    }
    if ($i -eq 40 -or $cli.HasExited) { throw "Cannot start OpenCode v2 at $url." }
    if ((Get-FlowSessionStatus 'invalid') -notin 401, 403) { throw 'OpenCode did not reject invalid credentials.' }
    Write-Host "OpenCode v2 ready at $url. Flow subscription profile: openai/$model"
    if ($CheckOnly) { return }

    $flow = [Diagnostics.ProcessStartInfo]::new()
    $flow.FileName = $dotnet
    $flow.Arguments = '"' + $assembly + '"'
    $flow.WorkingDirectory = $api
    $flow.UseShellExecute = $false
    $flow.EnvironmentVariables['OpenCode__Enabled'] = 'true'
    $flow.EnvironmentVariables['OpenCode__BaseUrl'] = $url
    $flow.EnvironmentVariables['OpenCode__Username'] = 'opencode'
    $flow.EnvironmentVariables['OpenCode__Password'] = $secret
    $flow.EnvironmentVariables['OpenCode__SubscriptionProviderId'] = 'openai'
    $flow.EnvironmentVariables['OpenCode__SubscriptionModelId'] = $model
    $flow.EnvironmentVariables['Repositories__AgentWorkspaceRoot'] = $work
    $flow.EnvironmentVariables['ASPNETCORE_ENVIRONMENT'] = 'Development'
    $flow.EnvironmentVariables['DOTNET_ENVIRONMENT'] = 'Development'
    $flow.EnvironmentVariables['ASPNETCORE_URLS'] = "http://127.0.0.1:$FlowPort"
    $app = [Diagnostics.Process]::Start($flow)
    try {
        while (!$app.WaitForExit(500)) {
            if ($cli.HasExited) { throw 'OpenCode exited unexpectedly.' }
        }
        if ($app.ExitCode -ne 0) { throw "Flow exited with code $($app.ExitCode)." }
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
} finally {
    $http.Dispose()
    if ($cli) {
        if (!$cli.HasExited) { $cli.Kill(); $cli.WaitForExit() }
        $cli.Dispose()
    }
    if (Test-Path -LiteralPath $dir) {
        $path = (Resolve-Path -LiteralPath $dir).ProviderPath
        if ($path -ne [IO.Path]::GetFullPath((Join-Path $temp $name))) { throw 'Unexpected temporary directory.' }
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
