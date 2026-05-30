# Transit Scope AI Collaboration Context

Transit Scope is a Cities: Skylines II mod. Treat the repository as a mixed C# ECS mod plus a React/TypeScript UI.

## Project Shape

- Backend C# code lives in `code/`.
- UI code lives in `UI/src/`.
- Reverse-engineering and implementation notes live in `Knowledge Base/`.
- The current traffic statistics path is intended to stay close to the vanilla `Game.Tools.TrafficRoutesSystem` behavior.

## Architectural Boundaries

- `code/Core`: mod entry point, lifecycle, logging.
- `code/Selection`: selection tool state, hover, confirmed selection.
- `code/Analysis`: route/path source matching, classification, aggregation, statistics models.
- `code/Presentation`: overlays and UI bindings.
- `code/Shared`: reusable overlay drawing helpers and color constants.
- Frontend should consume backend DTOs; it should not infer or repair backend statistics.

## Review Priorities

When reviewing implementation, prioritize:

1. Behavioral mismatches with vanilla CS2 ECS route/path logic.
2. Entity lifetime, missing `Exists` checks, invalid dynamic buffer access, and temp/deleted entity leakage.
3. Classification or aggregation bugs that double count or drop path sources.
4. UI contract drift between C# DTOs and TypeScript contracts.
5. Build risks in `dotnet msbuild .\Transit Scope.csproj /t:Compile` and `npm run build` from `UI/`.

## Reverse-Engineering Priorities

When asked for reverse analysis, use repository notes first:

- `Knowledge Base/traffic-routes-reverse-analysis.md`
- `Knowledge Base/descript.md`
- `Knowledge Base/Hover_Highlight.md`
- `Knowledge Base/hover-building-effect-research.md`
- `Knowledge Base/MOVE_IT_KNOWLEDGE.md`
- `Knowledge Base/CS2_Mod_Knowledge_Migration.md`

Focus on concrete ECS systems, components, buffers, update phases, and data flow. Clearly separate verified facts from inference.

## Output Style

- Prefer concise Markdown.
- Give file and symbol references where possible.
- Do not make edits unless explicitly asked.
- If information is uncertain, say what would need to be inspected next.
