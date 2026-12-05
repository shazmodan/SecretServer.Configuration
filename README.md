# Shazmodan.SecretServer.Configuration

> **Unofficial.** This project is not affiliated with, endorsed by, or supported by Delinea.
> "Secret Server" is a product of Delinea Inc.

Keep secrets out of `appsettings.json`. Put a placeholder like `${secretserver:1234:password}` where the secret
would have gone, and this package swaps in the real value from Delinea Secret Server when your app starts.
Your code keeps reading `IConfiguration`, `IOptions<T>` and connection strings exactly as before.

- Works with **.NET 8, .NET 10 and .NET 11**, from **C# and F#**.
- Secret Server **on-prem** and **Secret Server Cloud** (including tenants on the Delinea Platform).
- Authentication: **username/password**, **Windows integrated** (your domain login), or **Delinea Platform** service user.
- Secrets live only in memory. Nothing is written to disk.

## Contents

- [Quick start](#quick-start)
- [Resolving secrets](#resolving-secrets)
  - [Placeholders](#1-placeholders)
  - [Explicit mappings](#2-explicit-mappings)
  - [When both set the same key](#3-when-both-set-the-same-key)
  - [Which configuration is scanned](#4-which-configuration-is-scanned)
  - [What happens when something fails](#5-what-happens-when-something-fails)
- [Authentication](#authentication)
- [All settings](#all-settings)
- [Reloading rotated secrets](#reloading-rotated-secrets)
- [Logging](#logging)
- [Using it without AddSecretServer](#using-it-without-addsecretserver)
- [Reading secrets in code](#reading-secrets-in-code)
- [Using it before it's on nuget.org](#using-it-before-its-on-nugetorg)
- [Security notes](#security-notes)
- [Limitations](#limitations)

## Quick start

**1. Install**

```sh
dotnet add package Shazmodan.SecretServer.Configuration
```

Not on nuget.org yet, or want to try unreleased changes? See [Using it before it's on nuget.org](#using-it-before-its-on-nugetorg).

**2. Point it at Secret Server and use placeholders** (`appsettings.json`)

```json
{
  "SecretServer": {
    "Url": "https://secretserver.example.com/SecretServer",
    "Auth": { "Type": "Password" }
  },
  "ConnectionStrings": {
    "Main": "Server=db;Database=App;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};"
  }
}
```

Give the credentials through environment variables (or `dotnet user-secrets` locally), never in the file:

```sh
SecretServer__Auth__Username=my-app-account
SecretServer__Auth__Password=...
```

**3. Add the provider, last**

C#:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddSecretServer();   // last, after every other configuration source

var connectionString = builder.Configuration.GetConnectionString("Main");
// -> "Server=db;Database=App;User Id=app_user;Password=<real password>;"
```

F#:

```fsharp
let builder = WebApplication.CreateBuilder(args)
builder.Configuration.AddSecretServer() |> ignore   // last, after every other configuration source
```

That's it.

**Namespaces.** `AddSecretServer` lives in `Microsoft.Extensions.Configuration`. ASP.NET Core C# projects import
that automatically. Elsewhere add `using Microsoft.Extensions.Configuration;` (C#) or
`open Microsoft.Extensions.Configuration` (F#). Types like `SecretServerOptions`, `SecretMapping`,
`SecretServerClient` and `SecretServerException` are in `Shazmodan.SecretServer.Configuration`.

## Resolving secrets

There are two ways to say which secrets go where. You can use either one or both together.

| | Placeholders | Explicit mappings |
|---|---|---|
| Where you write it | In the value, anywhere in your configuration | In the `SecretServer:Secrets` list |
| Good for | Single values, connection strings | Pulling in a whole secret, or overriding a placeholder |
| Example | `"Password": "${secretserver:1234:password}"` | `{ "SecretId": 42, "Prefix": "Smtp" }` |

### 1. Placeholders

A placeholder names **one field of one secret**:

```
${secretserver:<secretId>:<fieldSlug>}
```

- **`secretId`** is the secret's numeric ID, shown in its URL when you open it in Secret Server
  (e.g. `.../app/#/secrets/1234/general` is `1234`).
- **`fieldSlug`** is the field's slug, such as `username`, `password`, `url` or `notes`. You can see a template's
  slugs under *Admin → Secret Templates → (template) → Fields*. Slugs are case-insensitive.

**Whole value:**

```json
{ "Smtp": { "Password": "${secretserver:42:password}" } }
```

`Smtp:Password` becomes the secret's password.

**Inside a longer value.** A value can contain any number of placeholders, mixed with ordinary text:

```json
{
  "ConnectionStrings": {
    "Main": "Server=db;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};"
  }
}
```

Becomes `Server=db;User Id=app_user;Password=s3cr3t;`. Secret 1234 is fetched **once**, however many placeholders
use it.

**Optional placeholders.** Add `?` after the slug:

```json
{ "Features": { "BetaApiKey": "${secretserver:77:api-key?}" } }
```

If secret 77 **doesn't exist** (HTTP 404) or has **no `api-key` field**, startup carries on: the placeholder becomes
an empty string and a warning is logged. Any other failure still stops startup, even with `?`: wrong credentials,
access denied, or Secret Server being unreachable. That way an outage or a revoked permission can't quietly turn a
password into an empty string. Without `?`, every failure stops startup (see [failures](#5-what-happens-when-something-fails)).

**Writing the literal text.** To get the text `${secretserver:...}` itself, double the dollar sign:
`$${secretserver:1:x}` becomes `${secretserver:1:x}`.

**Malformed placeholders fail startup** instead of being passed through, so a typo can't silently become a broken
password. These are all errors: `${secretserver:abc:password}` (ID is not a number), `${secretserver:1234}` (no
field), `${secretserver:1234:password` (no closing brace).

### 2. Explicit mappings

List secrets under `SecretServer:Secrets` to map their fields to configuration keys without writing placeholders.

**Every field under a prefix:**

```json
{
  "SecretServer": {
    "Secrets": [
      { "SecretId": 42, "Prefix": "Smtp" }
    ]
  }
}
```

If secret 42 has the fields `host`, `username` and `password`, you get `Smtp:host`, `Smtp:username` and `Smtp:password`.
These bind straight onto a class with `builder.Services.Configure<SmtpSettings>(builder.Configuration.GetSection("Smtp"))`
(binding is case-insensitive).

**Chosen fields to chosen keys:**

```json
{
  "SecretServer": {
    "Secrets": [
      {
        "SecretId": 1234,
        "Fields": {
          "username": "Database:User",
          "password": "Database:Password"
        }
      }
    ]
  }
}
```

Only the listed fields are mapped, each to the full key you give. You can combine `Prefix` and `Fields`: listed fields
go to their own keys, the rest go under the prefix.

**Optional mappings.** `"Optional": true` turns a missing secret (HTTP 404) or missing field into a warning. As
with placeholders, authentication, permission and network failures still stop startup.

**From code:**

```csharp
using Shazmodan.SecretServer.Configuration;

builder.Configuration.AddSecretServer(options =>
    options.Secrets.Add(new SecretMapping { SecretId = 42, Prefix = "Smtp" }));
```

### 3. When both set the same key

**The explicit mapping wins**, and a warning is logged (if you [configured logging](#logging)), so overrides are never
silent. The same goes for any plain value from appsettings that a mapping replaces:

```json
{
  "Smtp": { "Password": "${secretserver:1234:password}" },
  "SecretServer": {
    "Secrets": [ { "SecretId": 42, "Fields": { "password": "Smtp:Password" } } ]
  }
}
```

`Smtp:Password` ends up as secret **42**'s password, and secret 1234 isn't even fetched for that key, because the
mapping replaces it. The log says:

```
warn: Secret Server mapping for secret 42 overrides configuration key Smtp:Password
```

Warnings name the secret ID and the key, never the value.

### 4. Which configuration is scanned

`AddSecretServer()` looks at **every configuration source added before it**, and only those. That's why it goes last.

With `WebApplication.CreateBuilder` / `Host.CreateApplicationBuilder`, by the time your code runs these are already
registered, so placeholders in all of them are resolved:

1. `appsettings.json`
2. `appsettings.{Environment}.json`
3. User secrets (Development)
4. Environment variables
5. Command-line arguments

Placeholders in a source added **after** `AddSecretServer()` are left as they are.

The `SecretServer` section itself is **never** scanned. The provider's own settings (URL, credentials) can't come from
Secret Server.

Normal configuration precedence still applies to where a placeholder comes from. If an environment variable overrides
an appsettings value, only the environment variable's value is resolved.

### 5. What happens when something fails

| Situation | Result |
|---|---|
| Secret Server unreachable, secret missing, no access, field missing | **Startup fails** with a `SecretServerException` listing **every** problem at once, each with its secret ID and configuration key |
| Secret doesn't exist (HTTP 404) or field missing, and the placeholder ends with `?` or the mapping has `"Optional": true` | Empty value (placeholder) or nothing mapped, plus a warning |
| Malformed placeholder, or invalid `SecretServer` settings | Startup fails before any network call |
| A [reload](#reloading-rotated-secrets) fails | The last good values are kept and a warning is logged |

Example startup error:

```
Shazmodan.SecretServer.Configuration.SecretServerException: Failed to resolve secrets from Secret Server:
 - Configuration key 'ConnectionStrings:Main': Could not read secret 1234: HTTP 403, access denied (API_AccessDenied: Access Denied).
 - Configuration key 'Smtp:Password': Secret 42 has no field 'pasword'. Available fields: host, username, password.
```

Error messages and logs contain secret IDs, field slugs and keys. **They never contain secret values, tokens or
credentials.**

## Authentication

Set `SecretServer:Auth:Type`. It is required, and the package never guesses. A common setup is Windows auth in
`appsettings.Development.json` and password auth on servers.

### Password (on-prem and Secret Server Cloud)

```json
{ "SecretServer": { "Url": "https://secretserver.example.com/SecretServer", "Auth": { "Type": "Password" } } }
```

```sh
SecretServer__Auth__Username=my-app-account
SecretServer__Auth__Password=...
SecretServer__Auth__Domain=CORP          # optional, for AD accounts
```

Use a dedicated *application account* for servers. Locally, developers can use their own account through
`dotnet user-secrets set "SecretServer:Auth:Password" "..."`.

### Windows (on-prem only)

```json
{ "SecretServer": { "Url": "https://secretserver.example.com/SecretServer", "Auth": { "Type": "Windows" } } }
```

Uses the identity the app runs as: your login on a developer machine, or the app pool / service account
(e.g. a gMSA) on a server. Nothing is stored. Requires Secret Server's Windows-authentication web services
(`/winauthwebservices`) to be enabled. On Linux and macOS it should also work when a Kerberos ticket is available
(`kinit`), through .NET's Negotiate support. That path hasn't been tested yet.

### Delinea Platform (Cloud tenants on the Platform)

```json
{
  "SecretServer": {
    "Url": "https://mytenant.secretservercloud.com",
    "Auth": { "Type": "Platform", "PlatformUrl": "https://mytenant.delinea.app" }
  }
}
```

```sh
SecretServer__Auth__ClientId=...
SecretServer__Auth__ClientSecret=...
```

Uses a Platform *service user* (OAuth client credentials).

### Your own authentication

```csharp
builder.Configuration.AddSecretServer(options =>
    options.Authenticator = new MyTokenProvider());   // implements ISecretServerAuthenticator
```

## All settings

All settings live under `SecretServer` and can come from any earlier configuration source. `AddSecretServer(options => ...)`
runs after they are read, so code wins.

| Key | Default | Meaning |
|---|---|---|
| `Url` | required | Secret Server base URL. Must be `https://` |
| `Auth:Type` | required | `Password`, `Windows` or `Platform` |
| `Auth:Username`, `Auth:Password`, `Auth:Domain` | | Password auth |
| `Auth:PlatformUrl`, `Auth:ClientId`, `Auth:ClientSecret` | | Platform auth |
| `AccessComment` | none | Comment sent for secrets with *Require Comment* enabled. It travels in the URL, so it can show up in web server and proxy logs: don't put anything sensitive in it |
| `ReloadInterval` | none | e.g. `00:15:00`, at most one day. See [reloading](#reloading-rotated-secrets) |
| `Timeout` | `00:00:30` | Per HTTP request, at most `00:10:00` |
| `AllowInsecureHttp` | `false` | Allow an `http://` URL. Leave this off outside of testing |
| `Secrets` | empty | [Explicit mappings](#2-explicit-mappings) |

Time spans use the `hh:mm:ss` format. A bare number such as `30` is rejected rather than read as 30 days.

Code-only options: `Authenticator`, `LoggerFactory`, `HttpMessageHandlerFactory` (proxy or certificate settings;
with Windows auth your handler must set its own credentials).

## Reloading rotated secrets

By default secrets are read once, at startup. To pick up rotated passwords while the app runs:

```json
{ "SecretServer": { "ReloadInterval": "00:15:00" } }
```

Changed values raise configuration change tokens, so `IOptionsMonitor<T>` and `IConfiguration` see the new values.
`IOptions<T>` and connection strings your code read once at startup won't change. A failed reload keeps the last good
values and logs a warning.

Each reload re-reads placeholders and `SecretServer:Secrets` from the earlier sources. The connection settings
(`Url`, `Auth`, `Timeout`, `ReloadInterval`, `AccessComment`) are read once at startup. Changing them requires a
restart.

## Logging

The provider runs before dependency injection exists, so it can't use your app's logging automatically. Give it a
logger factory to see its warnings:

```csharp
using var startupLogging = LoggerFactory.Create(logging => logging.AddConsole());
builder.Configuration.AddSecretServer(options => options.LoggerFactory = startupLogging);
```

Without one, it stays silent and reports problems only through exceptions.

## Using it without AddSecretServer

You don't have to plug the package into `builder.Configuration`. `SecretServerResolver` applies the same rules on
its own: placeholders, optional `?`, explicit mappings, error handling. Use it in console tools, scripts, tests, or
anywhere you have a string or a set of settings and no configuration builder.

Settings are the same `SecretServerOptions` as everywhere else. Build them in code, or read them from configuration
with `SecretServerOptions.FromConfiguration(...)`.

**Resolve one string (C#)**

```csharp
using Shazmodan.SecretServer.Configuration;

var options = new SecretServerOptions
{
    Url = "https://secretserver.example.com/SecretServer",
    Auth = { Type = SecretServerAuthType.Windows },
};

using var resolver = new SecretServerResolver(options);

string connectionString = await resolver.ResolveAsync(
    "Server=db;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};");
// -> "Server=db;User Id=app_user;Password=<real password>;"
```

**Resolve one string (F#)**

```fsharp
open Shazmodan.SecretServer.Configuration

let options = SecretServerOptions(Url = "https://secretserver.example.com/SecretServer")
options.Auth.Type <- SecretServerAuthType.Windows

use resolver = new SecretServerResolver(options)

let connectionString =
    resolver.ResolveAsync("Server=db;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};")
    |> Async.AwaitTask
    |> Async.RunSynchronously
```

**Resolve a whole set of settings (C#)**, e.g. a dictionary you loaded yourself:

```csharp
var settings = new Dictionary<string, string>
{
    ["Smtp:Host"]     = "smtp.example.com",
    ["Smtp:Password"] = "${secretserver:42:password}",
    ["Api:Key"]       = "${secretserver:77:api-key?}",   // optional
};

IReadOnlyDictionary<string, string> resolved = await resolver.ResolveAsync(settings);
// resolved["Smtp:Host"]     == "smtp.example.com"   (unchanged)
// resolved["Smtp:Password"] == "<real password>"
// resolved["Api:Key"]       == "" if secret 77 doesn't exist
```

**Resolve a whole set of settings (F#)**

```fsharp
let settings =
    dict [ "Smtp:Host", "smtp.example.com"
           "Smtp:Password", "${secretserver:42:password}" ]

let resolved = resolver.ResolveAsync(settings).Result
printfn "%s" resolved["Smtp:Host"]
```

You can also pass any `IConfiguration`: `await resolver.ResolveAsync(configuration)`.

Explicit mappings from `options.Secrets` are applied to key/value sets exactly as in the provider. Their keys are
added to the result, and they win over placeholders with a warning. A single string has no keys, so mappings don't
apply there.

**What you get back:**
- Key/value sets come back **complete**: every key you passed in, with placeholders replaced, plus the mapped keys.
  (`AddSecretServer` adds only the keys it changes, because the configuration system merges them for you.)
- Failures throw `SecretServerException` and list every problem, exactly as described in
  [What happens when something fails](#5-what-happens-when-something-fails).

**Only resolve text you trust.** The resolver replaces any placeholder it finds, for any secret the account can
read. That applies to every value in a key/value set or `IConfiguration` you pass in, not just single strings.
Never pass it text an outside party can influence, such as user input, request headers, webhook bodies or
user-supplied templates. Someone could write `${secretserver:<id>:password}` into it and read back the result. Don't
show `SecretServerException` messages to untrusted callers either: they list secret IDs and field names. Give the
account access to only the secrets the app needs.

**The result is as sensitive as the secrets in it.** A key/value result holds every key you passed in. That includes
`SecretServer:Auth:*` credentials if your `IConfiguration` had them. Don't log or serialize the whole set.

**Reuse one resolver.** It holds an HTTP connection and caches its access token, so create it once and dispose it
when you're done. To fetch a single field by ID with no placeholders, `SecretServerClient.GetFieldAsync` still
works (see [Reading secrets in code](#reading-secrets-in-code)).

## Reading secrets in code

For on-demand lookups, use `SecretServerClient` directly:

```csharp
using var client = new SecretServerClient(
    SecretServerOptions.FromConfiguration(builder.Configuration.GetSection("SecretServer")));

string apiKey = await client.GetFieldAsync(77, "api-key");
Secret secret = await client.GetSecretAsync(1234);   // secret.Fields["password"]
```

Create one client and reuse it. It caches its access token.

## Using it before it's on nuget.org

You can use the package from a local copy of this repository, for example before the first release or to try
unreleased changes. Both ways below start from a clone:

```sh
git clone https://github.com/shazmodan/SecretServer.Configuration.git
```

Building or packing the library needs the .NET 11 SDK (it builds the .NET 8 and 10 versions too). Your app only
needs the SDK for its own target. While the repository is private, cloning it needs access to it.

### Option A: reference the project directly (quickest)

Point your app at the library's project file. Your app then builds the library from source, and code changes show
up on the next build.

```sh
dotnet add reference ../SecretServer.Configuration/src/Shazmodan.SecretServer.Configuration/Shazmodan.SecretServer.Configuration.fsproj
```

This works from both C# and F# projects (the [samples](#samples) do exactly this). Use it while developing; it ties
your app to the folder layout on your machine.

### Option B: build a package into a local folder (closest to the real thing)

Your app installs it like any NuGet package, so switching to nuget.org later is a one-line change.

**1. Pack it** with a version of your choosing:

```sh
cd SecretServer.Configuration
dotnet pack src/Shazmodan.SecretServer.Configuration -c Release -o /path/to/local-packages -p:MinVerVersionOverride=0.1.0-local.1
```

**2. Add the folder as a package source.** Create a `nuget.config` next to your app's project (or solution) file:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="local" value="/path/to/local-packages" />
  </packageSources>
  <packageSourceMapping>
    <!-- Everything comes from nuget.org... -->
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
    <!-- ...except this package, which comes only from your folder. -->
    <packageSource key="local">
      <package pattern="Shazmodan.SecretServer.Configuration" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

If you already have a `nuget.config`, add the `local` source and its `packageSourceMapping` entry to it.

The mapping matters: without it, NuGet may take a package with the same ID and version from nuget.org instead of
your folder, and anyone could publish one there. Keep the folder on your own machine and keep this `nuget.config`
out of source control; to share builds with a team, use a feed only trusted people can write to.

**3. Install it:**

```sh
dotnet add package Shazmodan.SecretServer.Configuration --version 0.1.0-local.1
```

Everything else works as described in this README.

**Updating it:** pack again with a **new** version (`0.1.0-local.2`, and so on) and run `dotnet add package` with that
version. NuGet caches packages by version, so repacking under the same version keeps giving you the old one (if you did, run
`dotnet nuget locals global-packages --clear`).

**When it's on nuget.org:** remove the `local` source and its mapping from `nuget.config` (or delete the file) and install the
released version: `dotnet add package Shazmodan.SecretServer.Configuration`.

## Security notes

- **Every configuration source before `AddSecretServer()` is trusted.** The provider takes `SecretServer:Url`,
  `Auth:PlatformUrl` and credentials from them and sends credentials (including your Windows identity) to that URL.
  Anyone who can set an environment variable or command-line argument for your app can redirect those credentials,
  or plant a placeholder in a key your app exposes. Protect those sources the same way you'd protect a secret.
  If they aren't fully trusted, set `Url` in code:
  `AddSecretServer(o => o.Url = "https://secretserver.example.com/SecretServer")`.
- **`SecretServerResolver` resolves whatever text it's given.** Only pass it trusted text (see
  [Using it without AddSecretServer](#using-it-without-addsecretserver)).
- **Resolved values are ordinary configuration.** Anything that dumps `IConfiguration` (debug endpoints,
  `GetDebugView()`, logging the whole configuration, exception pages showing configuration) will show the real
  secrets. Don't expose those in production.
- `https://` is required, redirects are never followed, and responses over 4 MB are rejected.
- Windows credentials are only offered to the configured Secret Server host.

## Limitations

- Secrets that require **checkout**, **approval** or **DoubleLock** are not supported. They fail with a clear error.
- **File attachment** fields are not supported.
- Secrets are referenced by **numeric ID** only, not by folder path or name.
- The Delinea Platform flow follows Delinea's published documentation, but hasn't been tested against a live
  Platform tenant yet. Reports welcome.

## Samples

- [`samples/CSharpWebApi`](https://github.com/shazmodan/SecretServer.Configuration/tree/main/samples/CSharpWebApi): ASP.NET Core minimal API with placeholders, a mapping and per-environment auth.
- [`samples/FSharpConsole`](https://github.com/shazmodan/SecretServer.Configuration/tree/main/samples/FSharpConsole): F# console app, including on-demand lookups with `SecretServerClient`.

## License

[MIT](https://github.com/shazmodan/SecretServer.Configuration/blob/main/LICENSE)
