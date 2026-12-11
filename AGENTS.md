# Project memory for AI agents

This file is the shared memory for every coding agent on this repo. Grok Build (Cursor) reads `AGENTS.md` directly; Claude Code reads it through `CLAUDE.md`, which imports this file.

**To add a rule or lasting fact, put it here.** Don't use `.cursor/rules/` or Claude's private memory for project rules. Those are visible to only one tool.

## Tunable settings

Every retry, timeout, threshold, page size, hold, and cap a caller might change is a property on `PandaDocClientOptions` or a type it owns. Name it for the behavior. Document the unit and the default on the property. Initialize it there. Check it in `Validate()`.

`PandaDocPublishedLimits` is PandaDoc's quota table, refreshed by `./generate.sh`. Do not copy those numbers into options. Scale them with a named property such as `QuotaShares`. A customer value that cannot exceed a spec limit takes the spec limit as its ceiling inside `Validate()`.

The host overrides options in the `configure` callback, or by binding configuration section `PandaDoc`, and then `Validate()` runs. Do not add a defaults file, a gitignored override file, or a runtime JSON read. The API key is not a tuning property.

A protocol fact (HTTP status, HMAC length, token shape) or a language clamp is a named constant beside the code that uses it. Test literals stay in tests.

```csharp
// Bad: a behavior number with no name
if (deadline > TimeSpan.FromMinutes(5))

// Good: one property, host can change it before the client is built
if (deadline > Options.MaxStatusWait)
```
