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

The README is packed as the package page on nuget.org and can't be changed for a published version, so make sure it's
ready before tagging.

Pushing a `v*` tag runs `.github/workflows/release.yml`:

1. **build**: refuses tags that don't point at a commit on `main`, then builds, tests and packs. It has no publishing
   credentials.
2. **publish**: runs in the `nuget` environment, downloads the packages and pushes them. It's the only job
   that can obtain a NuGet key, and it runs no project code.

Publishing uses nuget.org **trusted publishing**, so no API key is stored anywhere. The publish job exchanges a
short-lived GitHub token for a temporary nuget.org key.

The push fails if the version already exists. If the package was published but its symbols (`.snupkg`) weren't, re-running
the job won't help: upload the `.snupkg` from the run's `packages` artifact by hand, or release a new version.

One-time setup:

- nuget.org → *Account → Trusted Publishing → Add policy*: owner `shazmodan`, repository `SecretServer.Configuration`,
  workflow `release.yml`, environment `nuget`.
- GitHub → *Settings → Environments → nuget*: add yourself as a required reviewer, and limit deployment to
  `v*` tags.
- GitHub → *Settings → Rules → Rulesets*: add an active tag ruleset for `v*` that restricts creating, updating and
  deleting tags and blocks force pushes, with only repository admins allowed to bypass it. Without it, anyone with
  write access could start a release from a commit that isn't on `main`.
- GitHub → *Settings → Environments → nuget*: add a secret `NUGET_USER` with your nuget.org username (not your email
  address).
- All actions are pinned to commit SHAs. Update the pins deliberately, not automatically.
