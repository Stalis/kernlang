# AGENTS.md — Kern

## 1. Project purpose

Kern is a statically typed programming language that compiles to .NET assemblies (ECMA-335 IL). It supports direct CLR interoperability and provides a `kern` CLI and an MSBuild project SDK. The current projects target .NET 8; consult the code and [documentation index](docs/README.md) for implemented behavior and limitations.

Do not treat historical plans or proposed features as implemented or finalized language semantics.

## 2. Before changing code

- Inspect relevant source, project files, tests, and documentation before making changes. Follow existing conventions and keep unrelated refactoring out of scope.
- Read [compiler architecture](docs/internals/architecture.md) and the relevant language reference, tooling documentation, or design documents for the task.
- Preserve pre-existing user changes. Do not revert, overwrite, or reformat unrelated work.
- Distinguish implementation details from language-design decisions. For consequential ambiguities, document a provisional decision or discuss alternatives rather than silently establishing a language contract.
- Prefer the smallest complete, testable change. Avoid speculative abstractions and dependencies.

## 3. Technology and repository conventions

- `src/Kern.Compiler` contains the C# compiler and CLI, targets `net8.0`, and uses System.CommandLine and System.Reflection.MetadataLoadContext.
- `src/Kern.Sdk` provides the MSBuild SDK and packages the compiler under `tools/`.
- Lexer and parser tests are executable C# projects; end-to-end tests use MSBuild and Kern fixtures; CLI and SDK tests use Python. Consult [testing](docs/tooling/testing.md) for prerequisites and commands.
- Follow the actual project files and existing naming and nullable conventions. Do not change framework, SDK, package versions, or build settings without a task-related reason. Existing package versions are declared in project files; do not assume central package management is enabled.
- Prefer idiomatic C# and explicit domain types. Reuse existing code and packages before introducing dependencies. Avoid unnecessary interfaces, reflection, dependency injection frameworks, and premature optimization.
- Keep compiler logic and CLI presentation appropriately separated within the existing architecture. Preserve deterministic output where practical.

## 4. Compiler architecture

The current pipeline is:

```text
.kern sources → KernLexer → KernParser → syntax trees
CLR references → MetadataLoadContext → KernBinder → BoundTree
                                            ↓
                                 KernIlEmitter → PE + Portable PDB
```

- The lexer recognizes tokens and preserves source locations; the parser constructs syntax and reports syntax errors.
- The binder resolves declarations, names, types, overloads, control flow, and CLR metadata into bound representations.
- The emitter produces IL, metadata, and debug information from bound semantics; it should not silently redefine language rules.
- The CLI loads inputs, invokes compilation, reports diagnostics, and stages outputs. The SDK integrates sources and references with MSBuild.

Maintain these responsibilities and test compiler stages independently where practical. Consult the architecture and internals documentation for actual implementation details; do not invent additional intermediate representations or backends as prerequisites for unrelated changes.

## 5. Language and interoperability constraints

- Treat the reference documentation and existing tests as the starting point for current behavior, and investigate discrepancies in the implementation.
- Preserve specified checked integer arithmetic, nullability, value and reference semantics, `ref struct`, `const`, generics, control flow, and `defer` behavior when modifying relevant code.
- Preserve CLR interoperability, including metadata, overload resolution, references, and emitted signatures. Test both Kern-to-CLR and CLR-to-Kern interactions when affected.
- Preserve observable behavior, diagnostics, source locations, Portable PDBs, and deterministic builds where applicable. Do not introduce behavior changes merely to simplify emission.
- If a task requires a new language rule, specify its intended behavior and limitations, update the relevant documentation, and add tests. Do not infer a permanent language design from an implementation shortcut.

## 6. Build and test

Run commands from the repository root. Select the suites relevant to the change; run the broader suite when practical:

```sh
dotnet run --project tests/Lexer/Lexer.csproj --configuration Release
dotnet run --project tests/Parser/Parser.csproj --configuration Release
dotnet msbuild tests/EndToEnd/EndToEnd.proj
```

For packaged CLI, SDK, and reference tests, follow [testing](docs/tooling/testing.md), including local package feed setup and required arguments. The end-to-end suite includes CLR interoperability; its numeric fixtures may require `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` on hosts with differing decimal formatting.

Add a regression test for each fixed compiler bug and positive and negative coverage for relevant behavior. Cover source positions, malformed input, type and overload resolution, emitted behavior, diagnostics, and interop as appropriate. Prefer deterministic, behavior-based tests. Do not remove, weaken, skip, or rewrite existing tests merely to make a build pass.

## 7. Diagnostics and error handling

- Treat invalid user source as an expected compiler outcome, not an internal compiler crash.
- Provide meaningful messages and source locations when available; do not invent positions. Preserve locations through compilation where practical.
- Follow existing diagnostic and exit-code conventions. Do not suppress failures or catch all exceptions indiscriminately.
- Preserve existing output files on failed builds where the CLI guarantees this behavior; test changes to output publication.

## 8. Documentation and scope control

Update relevant documentation alongside changes to language behavior, compiler internals, CLI, SDK, build instructions, or documented limitations. Mark provisional behavior and unsupported cases clearly. Check historical plans against current code before relying on them.

Create a commit after each self-contained, independently reviewable stage when its relevant documentation and examples have been updated as needed and required checks pass. Before each commit, check whether the changes require documentation or example updates and include those updates in the same commit. If a required check fails or cannot run, do not automatically commit that stage; report why. Include only changes belonging to the stage, and do not include pre-existing user changes without explicit permission. Explicit user instructions about committing take precedence.

Do not push, create releases, install global tools, or make unrelated repository-wide changes unless requested. Do not include secrets, machine-local configuration, or generated build outputs in source changes.

## 9. Current library documentation

When the user asks about a library, framework, SDK, API, CLI tool, or cloud service, use the `ctx7` CLI to fetch current documentation, including for syntax, configuration, migration, library-specific debugging, setup, and CLI usage. Prefer it over web search for library documentation. This does not apply to general programming concepts or refactoring, debugging, or review that does not depend on a library or platform API.

1. Resolve the official library name: `npx ctx7@latest library <name> "<specific query>"`.
2. Select the best matching `/org/project` ID using name, relevance, snippet count, source reputation, and benchmark score. Retry with another name or query if needed.
3. Fetch documentation: `npx ctx7@latest docs <libraryId> "<specific query>"`. Use separate queries for distinct concepts, or a combined query when their interaction is the subject. Use a version-specific ID from the library output when needed.
4. Answer using the fetched documentation. Run no more than three commands per question, and never include credentials or other sensitive information in queries.

Run Context7 CLI requests outside Codex's default sandbox. If a request fails with DNS or network errors, rerun it outside the sandbox. If the CLI reports a quota error, tell the user and suggest `npx ctx7@latest login` or setting `CONTEXT7_API_KEY` for higher limits; do not silently fall back to training data.

## 10. Definition of done

- The requested change is complete within scope and respects existing compiler boundaries and conventions.
- Relevant positive, negative, and regression tests are added or updated as appropriate.
- Relevant documentation and examples reflect behavior, decisions, and limitations.
- Report validation commands and outcomes, including failed or unrun checks, and any unresolved assumptions. Do not claim functionality is implemented or tested without evidence.
