# DecompilerServer

DecompilerServer is an MCP server that decompiles and analyzes .NET assemblies. Coding agents connect to it to read, search, and compare .NET code they have no source for, including several versions of the same assembly side by side.

The main user of this server is another agent. Tool names, descriptions, parameters, and error payloads are model-facing text: write them for a model that has never seen this repo.

## What we never compromise on

### 1. Agents stay in MCP

A good session finds code through the tools, not through shell scans. When a guess misses, the response should carry enough structured diagnostics (`member_not_found` candidates, scope hints) for the next call to land. A tool that leaves the agent with nothing to try is a bug.

### 2. Stable contracts

Agents and skills depend on these shapes:

- Member IDs: `<mvid-32hex>:<token-8hex>:<kind-code>`.
- Structured JSON output, not pre-rendered text, for overview and compare tools.
- Pagination via `limit` / `cursor`.

Change a durable contract only on purpose, and update `ARCHITECTURE.md` in the same change.

### 3. Multi-version first

Multi-context workspaces are the primary model, not an add-on. Every discovery tool must route correctly when several contexts and aliases are loaded.

### 4. Honest compare

`compare_contexts` is structural: `changed` means the direct member surface changed. `compare_symbols(compareMode: "body")` is method-only and opt-in. Broadening either one needs a symbol-kind-specific design first.

## A note from Steven

I like ambitious ideas, simple systems, and software that feels obvious. Do not preserve complexity just because it already exists. Do not introduce machinery because it looks architecturally impressive. Understand the real constraint, then fight for the smallest model that makes the correct behavior unsurprising.

Channel both "measure twice, cut once" and "yagni". Fight scope creep. Try to honor the dev's intent in both a minimal and realistic fashion.

The rest of this document is meant to help you navigate the codebase and make changes effectively. Think of these instructions less as "hard rules", more as "good defaults". The developer's preferences should be able to override anything here.

Of note: Most DecompilerServer contributions will come from T3 Code, often controlled remotely. This means you should be careful about accessing data, killing dev servers, and other things that may damage the T3 Code session or the DecompilerServer instance that the contributor is using.

## Terminology

- **you** = the agent reading this file. **Steven** = owner of this fork. **upstream** = `pardeike/DecompilerServer`.
- **context** = one loaded assembly version. **alias** = a context's name in a workspace. **workspace** = the set of loaded contexts.
- Service and routing names (`DecompilerWorkspace`, `ToolSessionRouter`, `TypeSurfaceComparer`, ...): see [ARCHITECTURE.md](ARCHITECTURE.md).

## Hit every seam

Before calling a tool change done, check which of these it touched:

- **Routing.** Discovery and search tools use `using var session = ToolSessionRouter.GetForContext(...)`. `memberId` follow-ups use `ToolSessionRouter.GetForMember(...)`.
- **Responses.** Return through `ResponseFormatter.TryExecute(...)`.
- **Annotations.** Every tool sets `ReadOnly` on its `McpServerTool` attribute. Workspace and cache mutations are not read-only. `Tests/ToolAnnotationTests.cs` enforces this.
- **Shared semantics.** Type-surface compare goes through `TypeSurfaceComparer`. Focused body retrieval goes through `DecompilerService.DecompileEntitySnippet(...)`.
- **Skill.** If the recommended agent workflow changes, update [skills/decompiler-mcp/SKILL.md](skills/decompiler-mcp/SKILL.md).

## Verifying

Run after code changes:

```bash
./scripts/verify.py
```

It runs formatting, Release tests, and a diff check. It prints only `ok` on success; full output goes to ignored `artifacts/logs/`.

## Testing

- xUnit against real compiled assemblies (`TestLibrary/`, `EmbeddedSourceTestLibrary/`, `NestedNoSymbolsTestLibrary/`). Avoid mocks of the decompiler.
- `Tests/ServiceTestBase.cs` is the base fixture for service tests.
- MCP tool behavior goes in a dedicated `*ToolTests.cs` file.
- Version-drift and compare tests build assemblies with `Tests/TemporaryAssemblyBuilder.cs`.
- Workspace-aware tests register `DecompilerWorkspace` in the test service provider.

## Pull requests

- Only open a PR when asked.
- `origin` is Steven's fork. Target `origin/main` unless told to go upstream.
- Conventional commit titles in plain language: `fix(find_callers): hint at workspace scope when assembly scope is empty`.
- Body: the problem in a sentence or two, then the fix, then how you verified it.
- Releases ship by pushing a `v*` tag that matches the version in `DecompilerServer.csproj`. See the Releasing section in [README.md](README.md).

## Documentation

Three docs, one job each:

- [README.md](README.md): user-facing install and workflow.
- [ARCHITECTURE.md](ARCHITECTURE.md): durable implementation and contract details.
- [TODO.md](TODO.md): backlog only.

Put new durable knowledge in one of those. Keep plans, research notes, and helper or testing guides out of the repo. When a documented contract changes, rewrite the affected text instead of appending a new account.

## Where code lives

- `Tools/` - one MCP tool per file, as static methods.
- `Services/` - workspace, sessions, resolution, decompilation, search, compare, response formatting.
- `Tests/` - xUnit tests and fixtures.
- `skills/decompiler-mcp/` - portable agent skill shipped with the repo.
- `scripts/` - `verify.py` and the Codex install script.

## Taste

- Deep tools over many shallow ones: one call should answer the question an agent actually has.
- Return structured data and let the caller render it.
- Fix the diagnostic, not the agent: if agents keep misusing a tool, improve its description or error payload.
- If a rule here fights the task in front of you, say so loudly and get Steven's sign-off before breaking it.
