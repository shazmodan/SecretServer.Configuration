# CLAUDE.md

An F# library, published as the NuGet package `Shazmodan.SecretServer.Configuration`. It resolves Delinea Secret
Server secrets into `Microsoft.Extensions.Configuration`. It's unofficial and not affiliated with Delinea; keep it
that way in all naming and docs. README.md covers user-facing behaviour and CONTRIBUTING.md covers releases. This file
covers what those two don't.

## Build and test

```sh
dotnet build -c Release
dotnet test -c Release
dotnet test -c Debug      # always as well; see "F# pitfalls"
```

- The library and tests target `net8.0;net10.0;net11.0`. Every test runs once per target framework.
- `global.json` pins SDK 11.0.100 and opts into the Microsoft.Testing.Platform test runner. On SDK 10+, `dotnet test`
  fails without that opt-in.
- `Directory.Build.props` sets `TreatWarningsAsErrors`.
- Integration tests run only when `SECRETSERVER_TEST_*` is set (see CONTRIBUTING.md). Otherwise they report as
  skipped.

## Layout

The compile order below matches the `.fsproj`.

| File | Contents |
|---|---|
| `Placeholders.fs` | `${secretserver:<id>:<slug>}` parser (internal) |
| `Options.fs` | Public options, `SecretServerException`, internal `SecretNotFoundException`, validation |
| `Authentication.fs` | `IAuth`, `TokenAuth`, Windows and custom auth, HTTP handler |
| `SecretServerClient.fs` | Public `Secret` and `SecretServerClient`; `ClientErrors` maps HTTP and transport failures |
| `Resolver.fs` | Turns placeholders and mappings into configuration keys |
| `SecretServerResolver.fs` | Public standalone API: resolves strings and key/value sets without `AddSecretServer` |
| `ConfigurationProvider.fs` | Provider and source; rebuilds the earlier sources; timer-based reload |
| `ConfigurationExtensions.fs` | `AddSecretServer` |

Ideas agreed on but not built yet are in `FutureWork.md`.

Tests use `FakeSecretServer`, an in-memory `HttpMessageHandler`, from `tests/.../Fakes.fs`.

## Design decisions to preserve

Change these only with the owner's agreement.

- **Public API for C#.** No F# `option`, unions or `Async` in the public surface. Use `Task`, plain properties and
  overloads rather than optional parameters. `AddSecretServer` stays in the `Microsoft.Extensions.Configuration`
  namespace.
- **Low dependency floors.** Keep FSharp.Core at 8.0.x (`DisableImplicitFSharpCoreReference`) and the
  Microsoft.Extensions.* packages at 8.0.0, so the package doesn't force upgrades on its consumers.
- **REST API over `HttpClient`.** Never take a dependency on Delinea's closed-source SDK.
- **Explicit `Auth:Type`, never auto-detected.** A missing or unknown type is an error that lists the valid values.
  - `Password`: `{Url}/oauth2/token`
  - `Windows`: Negotiate via `{Url}/winauthwebservices/api/v1`, allowed on any OS
  - `Platform`: `{PlatformUrl}/identity/api/oauth2/token/xpmplatform` with scope `xpmheadless`
- **Mappings win.** When an explicit mapping in `SecretServer:Secrets` and an earlier configuration value set the
  same key, the mapping wins and a warning is logged. Mapped secrets are fetched first, and a placeholder that a
  mapping overrides is never fetched. When two mappings set the same key, the later one wins, also with a warning.
- **Optional entries tolerate only "not found".** That means `SecretNotFoundException` (HTTP 404) or a missing
  field. Auth, 403 and network failures stay fatal even when optional, so an outage or a revoked permission can't turn a
  password into "". This was a security-review decision.
- **Fail fast, with every problem listed at once.** A failed reload keeps the last good values.
- **Bounded time settings.** `Timeout` is at most 10 minutes and `ReloadInterval` at most one day. Both use hh:mm:ss,
  and a bare number is rejected (it would otherwise mean days).
- **No secret material in output.** Never put secret values, tokens or credentials in exceptions, logs or `ToString`.
  Messages may contain secret IDs, field slugs and configuration keys. Read only known error fields from response
  bodies (`HttpErrors.describe`), never the raw body.
- **Transport safety:**
  - https only, unless `AllowInsecureHttp` is set
  - redirects are never followed
  - responses capped at 4 MB
  - Windows credentials scoped to the configured host
  - at most 4 secrets fetched at a time

  "No redirects" and the credential scoping come from the built-in handler (`Auth.createHandler`). The scoping
  applies only to `Auth:Type` Windows with no custom `Authenticator`, and covers scheme, host and port. When a consumer
  supplies `HttpMessageHandlerFactory`, the library uses that handler as-is, so both guarantees become the consumer's
  job. Don't assume them in code paths that use a custom handler.
- **No disk cache.** Secrets live only in memory.
- **The `SecretServer` section is never scanned for placeholders.**
- **The README stays simple and example-led.** The owner explicitly asked for clear examples and a careful
  "Resolving secrets" section. When behaviour changes, update that section rather than trimming it.

## F# pitfalls found here

- **Invalid IL in `task { }`.** `use x = new T(..., Prop = v)` inside `task { }` produced `InvalidProgramException`
  with this compiler and FSharp.Core 8.0.400. Set properties after construction. Keep parsing and `try/with` logic in
  plain functions outside `task { }` (see `TokenResponse`, `ClientErrors`). Debug and Release build different state
  machines, so test both.
- **`reraise()` doesn't work inside `task { }` handlers.** Use the `rethrow` helper in `Authentication.fs`.
- **Protected members of `ConfigurationProvider`** (`Data`, `OnReload`) can't be used from closures. Wrap them in
  private members.
- **A captured `let mutable` silently becomes a ref cell.** For flags set from another thread in tests, use
  `ManualResetEventSlim`.

## Not yet verified against a real Secret Server

The fake server encodes assumptions. Treat these as open questions:

- Delinea Platform auth against a live tenant.
- Windows (Negotiate) auth on Linux and macOS.
- Whether a nonexistent secret returns 404, or 400/403. This decides whether optional entries tolerate it.
- Whether `autoComment` works on `/winauthwebservices`.

## Workflow

- Branches are named `feature/<summary>` (or `fix/<summary>` for bug fixes), with at most five lowercase hyphenated
  words. Work goes through PRs into `main`.
- **Before any commit or push:** all tests pass (Release and Debug), and both the `reviewer` and
  `security-reviewer` agents have approved.
- **Review findings:** fix every finding, or record why you're skipping it in the PR description. Ask the owner before
  skipping anything important. Re-review the fixed diff until it's clean.
- **Merge gate:** CI green on GitHub, `reviewer` approved, and `security-reviewer` approved with zero findings. Then
  `gh pr merge --squash --delete-branch`.
- Pushing a `v*` tag publishes to nuget.org, which can't be undone. Only the owner decides when to tag, and when to
  make the repo public. This is a process rule. The workflow enforces only that the tag points at a commit on `main`.
  Required reviewers on the `nuget-release` environment are a GitHub setting the owner may not have turned on yet.
- Branch protection on `main` (PR and passing CI required) gets turned on when the repo goes public.
- GitHub Actions are pinned to commit SHAs. Update them deliberately, resolving each tag through the GitHub API.
