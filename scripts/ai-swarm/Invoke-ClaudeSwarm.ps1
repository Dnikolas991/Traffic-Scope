[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("reverse", "review")]
    [string] $Mode,

    [Parameter(Mandatory = $true, Position = 1)]
    [string] $Question,

    [string] $OutFile,

    [ValidateSet("sonnet", "opus")]
    [string] $Model = "sonnet",

    [ValidateSet("low", "medium", "high", "xhigh")]
    [string] $Effort = "high",

    [string[]] $ScopePath = @(),

    [switch] $IncludeDiff,

    [int] $MaxFileChars = 20000,

    [int] $TimeoutSeconds = 180
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir "..\..")
$agentsPath = Join-Path $scriptDir "agents.json"

if (-not (Get-Command claude -ErrorAction SilentlyContinue)) {
    throw "Claude CLI was not found on PATH. Install Claude Code or add it to PATH before using the swarm scripts."
}

$agentName = if ($Mode -eq "reverse") { "cs2-reverse-analyst" } else { "transit-scope-reviewer" }
$agents = Get-Content -LiteralPath $agentsPath -Raw | ConvertFrom-Json
$agentPrompt = $agents.$agentName.prompt
$templatePath = Join-Path $scriptDir "$Mode.prompt.md"
$template = Get-Content -LiteralPath $templatePath -Raw

function Add-TextSection {
    param(
        [Parameter(Mandatory = $true)] [System.Text.StringBuilder] $Builder,
        [Parameter(Mandatory = $true)] [string] $Title,
        [Parameter(Mandatory = $true)] [string] $Text
    )

    [void] $Builder.AppendLine()
    [void] $Builder.AppendLine("## $Title")
    [void] $Builder.AppendLine()
    [void] $Builder.AppendLine('```text')
    [void] $Builder.AppendLine($Text.TrimEnd())
    [void] $Builder.AppendLine('```')
}

function Get-RepoTextFile {
    param([Parameter(Mandatory = $true)] [string] $Path)

    $fullPath = if ([System.IO.Path]::IsPathRooted($Path)) {
        $Path
    } else {
        Join-Path $repoRoot $Path
    }

    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
        return $null
    }

    $resolvedRoot = (Resolve-Path -LiteralPath $repoRoot).Path.TrimEnd('\', '/')
    $resolvedFile = (Resolve-Path -LiteralPath $fullPath).Path
    $relativePath = if ($resolvedFile.StartsWith($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        $resolvedFile.Substring($resolvedRoot.Length).TrimStart('\', '/')
    } else {
        $resolvedFile
    }
    $content = Get-Content -LiteralPath $fullPath -Raw
    return [pscustomobject]@{
        RelativePath = $relativePath
        Content = $content
    }
}

function Get-DefaultScopePaths {
    if ($Mode -eq "review") {
        return @(
            "code\Analysis\RouteStatisticsPipeline.cs",
            "code\Analysis\RouteStatisticsModels.cs",
            "code\Presentation\UIBridgeSystem.cs",
            "code\Presentation\OverlaySystem.cs",
            "code\Selection\SelectionToolSystem.cs",
            "code\Shared\EntityResolver.cs",
            "UI\src\routeStatsContracts.ts",
            "UI\src\StatsPanel.tsx"
        )
    }

    return @(
        "Knowledge Base\traffic-routes-reverse-analysis.md",
        "Knowledge Base\descript.md",
        "Knowledge Base\Hover_Highlight.md",
        "Knowledge Base\hover-building-effect-research.md",
        "code\Analysis\RouteStatisticsPipeline.cs",
        "code\Shared\EntityResolver.cs"
    )
}

$context = [System.Text.StringBuilder]::new()
Push-Location $repoRoot
try {
    Add-TextSection $context "Git Status" (& git status --short --branch | Out-String)
    if ($IncludeDiff) {
        $diff = & git -c core.safecrlf=false diff -- code UI "Transit Scope.csproj" 2>$null | Out-String
        if ($diff.Length -gt 30000) {
            $diff = $diff.Substring(0, 30000) + "`n`n[diff truncated at 30000 characters]"
        }

        Add-TextSection $context "Git Diff" $diff
    }
    Add-TextSection $context "Repository Files" (& rg --files | Out-String)

    $pathsToRead = if ($ScopePath.Count -gt 0) { $ScopePath } else { Get-DefaultScopePaths }
    foreach ($path in $pathsToRead) {
        $file = Get-RepoTextFile -Path $path
        if ($null -eq $file) {
            Add-TextSection $context "Missing File: $path" "The requested scope path was not found."
            continue
        }

        $content = $file.Content
        if ($content.Length -gt $MaxFileChars) {
            $content = $content.Substring(0, $MaxFileChars) + "`n`n[truncated at $MaxFileChars characters]"
        }

        Add-TextSection $context "File: $($file.RelativePath)" $content
    }
}
finally {
    Pop-Location
}

$prompt = @"
# Agent Role

$agentPrompt

"@ + $template.Replace("{{QUESTION}}", $Question) + @"

# Repository Context Bundle

The following context was collected by the local swarm script. Use only this provided context plus your general reasoning; do not assume you can inspect the filesystem directly.

$context
"@

Push-Location $repoRoot
try {
    $tempBase = Join-Path ([System.IO.Path]::GetTempPath()) ("transit-scope-claude-" + [System.Guid]::NewGuid().ToString("N"))
    $promptPath = "$tempBase.prompt.md"
    $stdoutPath = "$tempBase.out.txt"
    $stderrPath = "$tempBase.err.txt"
    Set-Content -LiteralPath $promptPath -Value $prompt -Encoding UTF8

    $claudeCommand = Get-Command claude
    $processArgs = @(
        "-NoProfile",
        "-ExecutionPolicy", "Bypass",
        "-File", $claudeCommand.Path,
        "--print",
        "--model", $Model,
        "--effort", $Effort,
        "--no-session-persistence",
        "--permission-mode", "dontAsk",
        "--tools="
    )

    $process = Start-Process `
        -FilePath "powershell" `
        -ArgumentList $processArgs `
        -RedirectStandardInput $promptPath `
        -RedirectStandardOutput $stdoutPath `
        -RedirectStandardError $stderrPath `
        -NoNewWindow `
        -PassThru

    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        Stop-Process -Id $process.Id -Force
        throw "Claude CLI timed out after $TimeoutSeconds seconds."
    }
    $process.Refresh()

    $stdout = if (Test-Path -LiteralPath $stdoutPath) { Get-Content -LiteralPath $stdoutPath -Raw } else { "" }
    $stderr = if (Test-Path -LiteralPath $stderrPath) { Get-Content -LiteralPath $stderrPath -Raw } else { "" }

    if ($null -ne $process.ExitCode -and $process.ExitCode -ne 0) {
        throw "Claude CLI exited with code $($process.ExitCode). $stderr"
    }

    if ($OutFile) {
        $outPath = if ([System.IO.Path]::IsPathRooted($OutFile)) {
            $OutFile
        } else {
            Join-Path $repoRoot $OutFile
        }

        $outDir = Split-Path -Parent $outPath
        if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
            New-Item -ItemType Directory -Path $outDir | Out-Null
        }

        $stdout | Set-Content -LiteralPath $outPath -Encoding UTF8
        Write-Host "Claude $Mode report written to $outPath"
    } else {
        $stdout
    }
}
finally {
    if ($promptPath -and (Test-Path -LiteralPath $promptPath)) { Remove-Item -LiteralPath $promptPath -Force }
    if ($stdoutPath -and (Test-Path -LiteralPath $stdoutPath)) { Remove-Item -LiteralPath $stdoutPath -Force }
    if ($stderrPath -and (Test-Path -LiteralPath $stderrPath)) { Remove-Item -LiteralPath $stderrPath -Force }
    Pop-Location
}
