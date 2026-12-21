#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $UnityEditorPath,

    [Parameter(Mandatory)]
    [string] $ProjectPath,

    [Parameter(Mandatory)]
    [string] $ResultsPath,

    [Parameter(Mandatory)]
    [string] $LogPath,

    [ValidateRange(1, 3600)]
    [int] $TimeoutSeconds = 180,

    [ValidateNotNullOrEmpty()]
    [string] $ProcessReceiptPath
)

$ErrorActionPreference = 'Stop'

$editor = Get-Item -LiteralPath $UnityEditorPath
$project = Get-Item -LiteralPath $ProjectPath
if ($editor.PSIsContainer -or -not $project.PSIsContainer) {
    throw 'Expected a Unity executable and a Unity project directory.'
}

$resultsFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsPath)
$logFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LogPath)
if ($resultsFile -eq $logFile -or (Test-Path -LiteralPath $resultsFile) -or (Test-Path -LiteralPath $logFile)) {
    throw 'Use distinct, unused file paths for the NUnit result and Unity log.'
}

$receiptFile = $null
if ($PSBoundParameters.ContainsKey('ProcessReceiptPath')) {
    $receiptFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ProcessReceiptPath)
    if ($receiptFile -in @($resultsFile, $logFile) -or (Test-Path -LiteralPath $receiptFile)) {
        throw 'Use an unused process receipt path distinct from the NUnit result and Unity log.'
    }
}

[void] [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($resultsFile))
[void] [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($logFile))

$startInfo = [System.Diagnostics.ProcessStartInfo]::new($editor.FullName)
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
$arguments = @(
    '-batchmode', '-nographics',
    '-projectPath', $project.FullName,
    '-runTests', '-testPlatform', 'EditMode',
    '-assemblyNames', 'AdeapUnityCooldown.Tests',
    '-testResults', $resultsFile,
    '-logFile', $logFile
)
foreach ($argument in $arguments) {
    $startInfo.ArgumentList.Add($argument)
}

$receipt = $null
$unityProcess = $null
try {
    if ($null -ne $receiptFile) {
        [void] [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($receiptFile))
        $stream = [System.IO.File]::Open($receiptFile, 'CreateNew', 'Write', 'Read')
        $receipt = [System.IO.StreamWriter]::new($stream, [System.Text.UTF8Encoding]::new($false))
        $receipt.NewLine = "`n"
        $receipt.AutoFlush = $true
    }

    $unityProcess = [System.Diagnostics.Process]::Start($startInfo)
    $stdoutTask = $unityProcess.StandardOutput.ReadToEndAsync()
    $stderrTask = $unityProcess.StandardError.ReadToEndAsync()
    if ($null -ne $receipt) {
        $startedAt = $unityProcess.StartTime.ToUniversalTime().ToString('o')
        $receipt.WriteLine(([ordered] @{
            phase = 'started'
            pid = $unityProcess.Id
            startedAt = $startedAt
        } | ConvertTo-Json -Compress))
    }

    $timedOut = -not $unityProcess.WaitForExit($TimeoutSeconds * 1000)
    if ($timedOut) {
        try {
            $unityProcess.Kill($true)
        }
        catch [System.InvalidOperationException] {
            if (-not $unityProcess.HasExited) { throw }
        }
        $unityProcess.WaitForExit()
    }

    $unityExitCode = $unityProcess.ExitCode
    if ($null -ne $receipt) {
        $receipt.WriteLine(([ordered] @{
            phase = 'completed'
            pid = $unityProcess.Id
            startedAt = $startedAt
            completedAt = $unityProcess.ExitTime.ToUniversalTime().ToString('o')
            exitCode = $unityExitCode
            timedOut = $timedOut
        } | ConvertTo-Json -Compress))
    }
    if ($timedOut) {
        throw "Unity exceeded the ${TimeoutSeconds}s timeout. See $logFile."
    }

    [void] $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult().Trim()
    if ($unityExitCode -notin @(0, 2) -or -not (Test-Path -LiteralPath $resultsFile -PathType Leaf)) {
        throw "Unity did not complete the EditMode checks (exit $unityExitCode). See $logFile. $stderr"
    }
}
finally {
    try {
        if ($null -ne $unityProcess) { $unityProcess.Dispose() }
    }
    finally {
        if ($null -ne $receipt) { $receipt.Dispose() }
    }
}

$settings = [System.Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
$reader = [System.Xml.XmlReader]::Create($resultsFile, $settings)
try {
    $document = [System.Xml.XmlDocument]::new()
    $document.Load($reader)
}
finally {
    $reader.Dispose()
}

$checks = @(
    @{ criterionId = 'accepts-after-cooldown'; checkId = 'unity_interaction_accepts_after_cooldown'; method = 'AcceptsAfterCooldown' },
    @{ criterionId = 'ignores-during-cooldown'; checkId = 'unity_interaction_ignores_during_cooldown'; method = 'IgnoresDuringCooldown' }
)
$results = foreach ($check in $checks) {
    $fullName = "AdeapUnityCooldown.Tests.InteractionCooldownTests.$($check.method)"
    $cases = $document.SelectNodes("/test-run//test-case[@fullname='$fullName']")
    if ($cases.Count -ne 1) {
        throw "Expected one test result for $fullName. See $resultsFile."
    }

    $result = $cases[0].GetAttribute('result')
    if ($result -cnotin @('Passed', 'Failed')) {
        throw "Test $fullName did not finish with a pass or failure ($result). See $resultsFile."
    }

    [ordered] @{
        criterionId = $check.criterionId
        checkId = $check.checkId
        state = $result.ToLowerInvariant()
    }
}

$hasFailure = 'failed' -in $results.state
if ($hasFailure -ne ($unityExitCode -eq 2)) {
    throw "Unity exit code $unityExitCode does not agree with the NUnit test cases. See $resultsFile."
}

@{ results = @($results) } | ConvertTo-Json -Depth 4 -Compress
