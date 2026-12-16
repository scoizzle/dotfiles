---
name: dotnet
description: Use when working in a C# or .NET repository: reading, editing, reviewing or testing .cs, .csproj, .slnx or .razor code. Covers semantic navigation with Roslynk, running tests, and the argument-guard and invariant style.
---

# C# / .NET

- Use the Roslynk MCP tools for semantic questions and edits (definitions,
  references, callers, renames, diagnostics) instead of grep and hand edits.
  Use `dotnet test` for runtime behavior.
- Where the `run-tests` skill is installed, load it before running .NET tests or
  giving a test command.
- Guard arguments with the built-in `ThrowIf*` helpers
  (`ArgumentNullException.ThrowIfNull`, `ArgumentException.ThrowIfNullOrEmpty`,
  `ArgumentOutOfRangeException.ThrowIfNegative`, `ObjectDisposedException.ThrowIf`);
  add `CommunityToolkit.Diagnostics` only where they fall short.
- Broken internal state throws `InvalidOperationException` or
  `UnreachableException` in every build, never a debug-only assert:
  `Debug.Assert` vanishes in Release.
- A repo enforces the guard style by setting CA1510–CA1513 to `warning` in its
  `.editorconfig`. When reviewing, flag a hand-written guard those rules would
  catch.
