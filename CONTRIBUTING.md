# Contributing

## Build and test

Requires the .NET 8, 10 and 11 SDKs/runtimes (the library and tests target all three).

```sh
dotnet build -c Release
dotnet test -c Release
```

Unit tests run against an in-memory fake Secret Server and need no network.

## Integration tests against a real Secret Server

`IntegrationTests` are skipped unless these environment variables are set:

| Variable | Required | Meaning |
|---|---|---|
| `SECRETSERVER_TEST_URL` | yes | Secret Server base URL |
| `SECRETSERVER_TEST_SECRET_ID` | yes | A secret the test account can read |
| `SECRETSERVER_TEST_FIELD` | no (`password`) | Field slug to read |
| `SECRETSERVER_TEST_AUTH_TYPE` | no (`Password`) | `Password`, `Windows` or `Platform` |
| `SECRETSERVER_TEST_USERNAME` / `_PASSWORD` / `_DOMAIN` | for Password | |
| `SECRETSERVER_TEST_PLATFORM_URL` / `_CLIENT_ID` / `_CLIENT_SECRET` | for Platform | |
| `SECRETSERVER_TEST_ACCESS_COMMENT` | no | For secrets that require a comment |

CI does not set them, so CI never needs access to a Secret Server.

## Releasing

Versions come from git tags via [MinVer](https://github.com/adamralph/minver): tag `v0.1.0` and the package is `0.1.0`.

Before the **first** release, remove the README section "Using it before it's on nuget.org" and the Quick start line
that links to it. The README is also the package page on nuget.org.
Pushing a `v*` tag runs `.github/workflows/release.yml`:

1. **build**: refuses tags that don't point at a commit on `main`, then builds, tests and packs. It has no publishing
   credentials.
2. **publish**: runs in the `nuget-release` environment, downloads the packages and pushes them. It's the only job
   that can obtain a NuGet key, and it runs no project code.

Publishing uses nuget.org **trusted publishing** when the repository variable `NUGET_USER` (your nuget.org username)
is set. Otherwise it falls back to the `NUGET_API_KEY` secret.

One-time setup:

- nuget.org → *Account → Trusted Publishing → Add policy*: owner `shazmodan`, repository `SecretServer.Configuration`,
  workflow `release.yml`, environment `nuget-release`.
- GitHub → *Settings → Environments → nuget-release*: add yourself as a required reviewer, and limit deployment to
  `v*` tags. Required reviewers on private repositories need a paid GitHub plan; on public repositories they're free.
- All actions are pinned to commit SHAs. Update the pins deliberately, not automatically.
