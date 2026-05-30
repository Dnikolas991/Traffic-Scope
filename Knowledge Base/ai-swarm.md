# AI Swarm Collaboration

This repository includes a small Claude Code swarm layer so Codex can ask Claude for two focused jobs:

- reverse analysis of vanilla Cities: Skylines II behavior
- implementation review of the current Transit Scope code

## Files

- `CLAUDE.md`: project context automatically discovered by Claude Code.
- `scripts/ai-swarm/agents.json`: the two Claude agent definitions.
- `scripts/ai-swarm/reverse.prompt.md`: reverse-analysis task template.
- `scripts/ai-swarm/review.prompt.md`: implementation-review task template.
- `scripts/ai-swarm/Invoke-ClaudeSwarm.ps1`: PowerShell entry point.

## Usage

Run from the repository root:

```powershell
.\scripts\ai-swarm\Invoke-ClaudeSwarm.ps1 -Mode reverse -Question "How should outside connections be expanded for route statistics?"
```

```powershell
.\scripts\ai-swarm\Invoke-ClaudeSwarm.ps1 -Mode review -Question "Review the current route statistics pipeline against vanilla TrafficRoutesSystem behavior."
```

To save a report:

```powershell
.\scripts\ai-swarm\Invoke-ClaudeSwarm.ps1 -Mode review -Question "Review current changes." -OutFile "Knowledge Base\claude-review-current.md"
```

To narrow the context and make a faster call:

```powershell
.\scripts\ai-swarm\Invoke-ClaudeSwarm.ps1 -Mode review -Question "Review route statistics models." -ScopePath "code\Analysis\RouteStatisticsModels.cs" -Effort low
```

To include the current working-tree diff:

```powershell
.\scripts\ai-swarm\Invoke-ClaudeSwarm.ps1 -Mode review -Question "Review current changes." -IncludeDiff
```

## How Codex Should Use It

For reverse engineering, ask the `reverse` mode a specific question and compare its answer with the existing knowledge base before changing code.

For implementation review, ask the `review` mode after a focused change or before committing. Treat findings as another reviewer's input, not as automatically correct facts.

The script collects a read-only context bundle locally and passes it to Claude with tools disabled. This keeps the swarm reviewer from editing files or hanging on interactive tool permissions.
