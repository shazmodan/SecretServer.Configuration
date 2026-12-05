# Future work

Ideas that have been agreed on, but haven't been built yet.

## Settings from environment variables

`SecretServerOptions.FromEnvironment()`, so console tools and scripts can be configured without any configuration
system.

- Use the same names as configuration already does: `SecretServer__Url`, `SecretServer__Auth__Type`,
  `SecretServer__Auth__Password` and so on. Users then have nothing new to learn.
- Reuse `SecretServerOptions.FromConfiguration` by feeding it the environment variables (for example through an
  in-memory configuration built from `Environment.GetEnvironmentVariables()`, mapping `__` to `:`). No new package
  dependency is needed.
- Validation and error messages work as they do today.

## Typed secret objects

`await client.GetSecretAsAsync<SmtpSettings>(42)` maps a secret's fields onto a class's properties by slug,
case-insensitively.

- Build it on `Microsoft.Extensions.Configuration.Binder` 8.0.0, the standard binder at the same version floor as
  the other dependencies, rather than a hand-written mapper.
- Downside: the binder uses reflection, so apps that trim or compile with native AOT get warnings. Mark the API
  accordingly (`RequiresUnreferencedCode`) or document it.
- It partly overlaps with resolving key/values and binding them yourself. Build it only if people ask for it.

## Integration tests against a real Secret Server

The fake server in the tests encodes assumptions that only a real server can confirm:

- Delinea Platform auth against a live tenant.
- Windows (Negotiate) auth on Linux and macOS.
- Whether a nonexistent secret returns 404, or 400/403. This decides whether optional entries tolerate it.
- Whether `autoComment` works on `/winauthwebservices`.

All of these need access to a Secret Server: a company test instance, a Secret Server Cloud trial, or an on-prem
trial install. Set the `SECRETSERVER_TEST_*` variables described in CONTRIBUTING.md to run them.
