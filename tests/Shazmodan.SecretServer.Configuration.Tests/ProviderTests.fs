module ProviderTests

open System
open System.Net
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Xunit
open Fakes
open Shazmodan.SecretServer.Configuration

let private server () =
    let s = new FakeSecretServer()
    s.AddSecret(1234, "Main DB", [ field "username" "db-user"; field "password" "db-pass" ])
    s.AddSecret(42, "SMTP", [ field "host" "smtp.example.test"; field "password" "smtp-pass" ])
    s

[<Fact>]
let ``resolves a whole-value placeholder`` () =
    let s = server ()
    let config = build s (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ])
    Assert.Equal("db-pass", config["Db:Password"])

[<Fact>]
let ``resolves placeholders embedded in a connection string`` () =
    let s = server ()

    let config =
        build
            s
            (passwordSettings
             @ [ "ConnectionStrings:Main",
                 "Server=db;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};" ])

    Assert.Equal("Server=db;User Id=db-user;Password=db-pass;", config["ConnectionStrings:Main"])

[<Fact>]
let ``field slugs are case-insensitive`` () =
    let s = server ()
    let config = build s (passwordSettings @ [ "Db:Password", "${secretserver:1234:PASSWORD}" ])
    Assert.Equal("db-pass", config["Db:Password"])

[<Fact>]
let ``each secret is fetched once and one token is used`` () =
    let s = server ()

    build
        s
        (passwordSettings
         @ [ "A", "${secretserver:1234:username}"
             "B", "${secretserver:1234:password}"
             "C", "${secretserver:42:host}" ])
    |> ignore

    Assert.Equal(2, s.SecretRequests.Length)
    Assert.Single(s.TokenRequests) |> ignore

[<Fact>]
let ``values without placeholders are untouched`` () =
    let s = server ()
    let config = build s (passwordSettings @ [ "Plain", "hello"; "Escaped", "$${secretserver:1:x}" ])
    Assert.Equal("hello", config["Plain"])
    Assert.Equal("${secretserver:1:x}", config["Escaped"])
    Assert.Empty(s.SecretRequests)

[<Fact>]
let ``placeholders inside the SecretServer section are not resolved`` () =
    let s = server ()
    let config = build s (passwordSettings @ [ "SecretServer:AccessComment", "${secretserver:1234:password}" ])
    Assert.Empty(s.SecretRequests)
    Assert.Equal("${secretserver:1234:password}", config["SecretServer:AccessComment"])

[<Fact>]
let ``missing secret fails startup naming the secret and key`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "Db:Password", "${secretserver:999:password}" ]) |> ignore)

    Assert.Contains("999", ex.Message)
    Assert.Contains("Db:Password", ex.Message)
    Assert.Equal(Nullable 999, ex.SecretId)

[<Fact>]
let ``all failures are reported together`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "A", "${secretserver:998:password}"; "B", "${secretserver:999:password}" ])
            |> ignore)

    Assert.Contains("998", ex.Message)
    Assert.Contains("999", ex.Message)

[<Fact>]
let ``missing field fails and lists the available fields`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "Db:Password", "${secretserver:1234:pin}" ]) |> ignore)

    Assert.Contains("'pin'", ex.Message)
    Assert.Contains("username, password", ex.Message)

[<Fact>]
let ``error messages never contain secret values or credentials`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build
                s
                (passwordSettings
                 @ [ "Ok", "${secretserver:1234:password}"; "Bad", "${secretserver:1234:pin}" ])
            |> ignore)

    for secretText in [ "db-pass"; "db-user"; "app-password"; "token-1" ] do
        Assert.DoesNotContain(secretText, ex.ToString())

[<Fact>]
let ``optional placeholder resolves to empty with a warning`` () =
    let s = server ()
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig s logs (passwordSettings @ [ "Feature:Key", "key=${secretserver:999:apikey?}" ]) ignore

    Assert.Equal("key=", config["Feature:Key"])
    let warning = Assert.Single(logs.Warnings)
    Assert.Contains("999", warning)
    Assert.Contains("Feature:Key", warning)

[<Fact>]
let ``file attachment fields are rejected`` () =
    let s = server ()
    s.AddSecret(7, "Cert", [ { Slug = "certificate"; Value = ""; IsFile = true } ])

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "Cert", "${secretserver:7:certificate}" ]) |> ignore)

    Assert.Contains("file attachment", ex.Message)

[<Fact>]
let ``malformed placeholder fails before any network call`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "Db:Password", "${secretserver:abc:password}" ]) |> ignore)

    Assert.Contains("Db:Password", ex.Message)
    Assert.Empty(s.Requests)

// ---- Explicit mappings ----

[<Fact>]
let ``mapping with a prefix maps every field`` () =
    let s = server ()

    let config =
        build s (passwordSettings @ [ "SecretServer:Secrets:0:SecretId", "42"; "SecretServer:Secrets:0:Prefix", "Smtp" ])

    Assert.Equal("smtp.example.test", config["Smtp:host"])
    Assert.Equal("smtp-pass", config["Smtp:password"])

[<Fact>]
let ``mapping fields go to the keys given`` () =
    let s = server ()

    let config =
        build
            s
            (passwordSettings
             @ [ "SecretServer:Secrets:0:SecretId", "1234"
                 "SecretServer:Secrets:0:Fields:password", "ConnectionStrings:DbPassword" ])

    Assert.Equal("db-pass", config["ConnectionStrings:DbPassword"])
    Assert.Null(config["username"])

[<Fact>]
let ``mapping beats a placeholder for the same key and logs a warning`` () =
    let s = server ()
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig
            s
            logs
            (passwordSettings
             @ [ "Smtp:password", "${secretserver:1234:password}"
                 "SecretServer:Secrets:0:SecretId", "42"
                 "SecretServer:Secrets:0:Prefix", "Smtp" ])
            ignore

    Assert.Equal("smtp-pass", config["Smtp:password"])
    let warning = Assert.Single(logs.Warnings)
    Assert.Contains("Smtp:password", warning)
    Assert.Contains("42", warning)
    Assert.DoesNotContain("smtp-pass", warning)

[<Fact>]
let ``mapping that overrides a plain appsettings value logs a warning`` () =
    let s = server ()
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig
            s
            logs
            (passwordSettings
             @ [ "Smtp:host", "localhost"
                 "SecretServer:Secrets:0:SecretId", "42"
                 "SecretServer:Secrets:0:Prefix", "Smtp" ])
            ignore

    Assert.Equal("smtp.example.test", config["Smtp:host"])
    Assert.Contains(logs.Warnings, fun w -> w.Contains "Smtp:host")

[<Fact>]
let ``mappings can be added in code`` () =
    let s = server ()

    let config =
        buildConfig s (new CapturingLoggerFactory()) passwordSettings (fun o ->
            o.Secrets.Add(SecretMapping(SecretId = 42, Prefix = "Mail")))

    Assert.Equal("smtp-pass", config["Mail:password"])

[<Fact>]
let ``optional mapping failure is a warning`` () =
    let s = server ()
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig
            s
            logs
            (passwordSettings
             @ [ "SecretServer:Secrets:0:SecretId", "999"
                 "SecretServer:Secrets:0:Prefix", "X"
                 "SecretServer:Secrets:0:Optional", "true" ])
            ignore

    Assert.Null(config["X:password"])
    Assert.Single(logs.Warnings) |> ignore

[<Fact>]
let ``required mapping failure fails startup`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "SecretServer:Secrets:0:SecretId", "999"; "SecretServer:Secrets:0:Prefix", "X" ])
            |> ignore)

    Assert.Contains("999", ex.Message)

[<Fact>]
let ``mapping without prefix or fields is a settings error`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "SecretServer:Secrets:0:SecretId", "42" ]) |> ignore)

    Assert.Contains("Prefix", ex.Message)

// ---- Settings validation ----

[<Fact>]
let ``missing auth type fails with the valid choices`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () -> build s [ "SecretServer:Url", BaseUrl ] |> ignore)

    Assert.Contains("Password, Windows, Platform", ex.Message)

[<Fact>]
let ``unknown auth type fails`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s [ "SecretServer:Url", BaseUrl; "SecretServer:Auth:Type", "Kerberos" ] |> ignore)

    Assert.Contains("Auth:Type", ex.Message)

[<Fact>]
let ``http url is rejected unless allowed`` () =
    let s = server ()
    let settings = passwordSettings |> List.map (fun (k, v) -> k, (if k = "SecretServer:Url" then "http://ss.example.test" else v))
    let ex = Assert.Throws<SecretServerException>(fun () -> build s settings |> ignore)
    Assert.Contains("http://", ex.Message)

[<Fact>]
let ``password auth requires username and password`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s [ "SecretServer:Url", BaseUrl; "SecretServer:Auth:Type", "Password" ] |> ignore)

    Assert.Contains("Username", ex.Message)
    Assert.Contains("Password", ex.Message)

[<Fact>]
let ``wrong credentials fail with the OAuth error and no password`` () =
    let s = server ()
    let settings = passwordSettings |> List.map (fun (k, v) -> k, (if k = "SecretServer:Auth:Password" then "wrong-pw" else v))

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (settings @ [ "A", "${secretserver:1234:password}" ]) |> ignore)

    Assert.Contains("invalid_grant", ex.Message)
    Assert.DoesNotContain("wrong-pw", ex.ToString())

[<Fact>]
let ``code settings override configuration`` () =
    let s = server ()

    let config =
        buildConfig
            s
            (new CapturingLoggerFactory())
            [ "SecretServer:Url", "https://wrong.example.test"; "A", "${secretserver:1234:password}" ]
            (fun o ->
                o.Url <- BaseUrl
                o.Auth.Type <- SecretServerAuthType.Password
                o.Auth.Username <- "app"
                o.Auth.Password <- "app-password")

    Assert.Equal("db-pass", config["A"])

[<Fact>]
let ``unreachable server fails startup`` () =
    let s = server ()
    s.FailEverything <- true

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "A", "${secretserver:1234:password}" ]) |> ignore)

    Assert.Contains("1234", ex.Message)

[<Fact>]
let ``sources added after AddSecretServer are not resolved`` () =
    let s = server ()

    let config =
        ConfigurationBuilder()
            .AddInMemoryCollection(passwordSettings |> List.map (fun (k, v) -> Collections.Generic.KeyValuePair(k, v)))
            .AddSecretServer(fun o -> o.HttpMessageHandlerFactory <- Func<_>(fun () -> s :> Net.Http.HttpMessageHandler))
            .AddInMemoryCollection([ Collections.Generic.KeyValuePair("Late", "${secretserver:1234:password}") ])
            .Build()

    Assert.Equal("${secretserver:1234:password}", config["Late"])

[<Fact>]
let ``works with ConfigurationManager as used by WebApplication and HostApplicationBuilder`` () =
    let s = server ()
    use manager = new ConfigurationManager()

    manager.AddInMemoryCollection(
        (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ])
        |> List.map (fun (k, v) -> Collections.Generic.KeyValuePair(k, v))
    )
    |> ignore

    manager.AddSecretServer(fun o -> o.HttpMessageHandlerFactory <- Func<_>(fun () -> s :> Net.Http.HttpMessageHandler))
    |> ignore

    Assert.Equal("db-pass", manager["Db:Password"])

// ---- Reload ----

let private waitUntil (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 10.0

    while not (condition ()) && DateTime.UtcNow < deadline do
        Thread.Sleep 25

    Assert.True(condition (), "condition not met within 10 seconds")

[<Fact>]
let ``reload picks up rotated secrets and fires change tokens`` () =
    let s = server ()

    let config =
        buildConfig s (new CapturingLoggerFactory()) (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ]) (fun o ->
            o.ReloadInterval <- Nullable(TimeSpan.FromMilliseconds 100.0))

    Assert.Equal("db-pass", config["Db:Password"])
    use changed = new ManualResetEventSlim(false)
    config.GetReloadToken().RegisterChangeCallback((fun _ -> changed.Set()), null) |> ignore

    s.AddSecret(1234, "Main DB", [ field "username" "db-user"; field "password" "rotated" ])
    // The data is swapped before the change token fires, so wait for both.
    waitUntil (fun () -> config["Db:Password"] = "rotated" && changed.IsSet)
    (box config :?> IDisposable).Dispose()

[<Fact>]
let ``failed reload keeps the last good values and warns`` () =
    let s = server ()
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig s logs (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ]) (fun o ->
            o.ReloadInterval <- Nullable(TimeSpan.FromMilliseconds 100.0))

    s.FailEverything <- true
    waitUntil (fun () -> logs.Warnings |> List.exists (fun w -> w.Contains "keeping the last good values"))
    Assert.Equal("db-pass", config["Db:Password"])
    (box config :?> IDisposable).Dispose()

[<Fact>]
let ``reload ticks never overlap`` () =
    let s = server ()

    let config =
        buildConfig s (new CapturingLoggerFactory()) (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ]) (fun o ->
            o.ReloadInterval <- Nullable(TimeSpan.FromMilliseconds 20.0))

    s.Delay <- TimeSpan.FromMilliseconds 200.0
    waitUntil (fun () -> s.SecretRequests.Length >= 3)
    Assert.Equal(1, s.MaxConcurrentSecretRequests)
    (box config :?> IDisposable).Dispose()

[<Fact>]
let ``disposing the configuration stops reloading`` () =
    let s = server ()

    let config =
        buildConfig s (new CapturingLoggerFactory()) (passwordSettings @ [ "Db:Password", "${secretserver:1234:password}" ]) (fun o ->
            o.ReloadInterval <- Nullable(TimeSpan.FromMilliseconds 30.0))

    waitUntil (fun () -> s.SecretRequests.Length >= 2)
    (box config :?> IDisposable).Dispose()
    Thread.Sleep 100 // let an in-flight tick finish
    let afterDispose = s.SecretRequests.Length
    Thread.Sleep 300
    Assert.Equal(afterDispose, s.SecretRequests.Length)

// ---- Review follow-ups ----

[<Fact>]
let ``a mapping that takes over a key means its placeholder is never fetched`` () =
    let s = server ()
    s.SetError(555, HttpStatusCode.InternalServerError, "Boom")

    let config =
        build
            s
            (passwordSettings
             @ [ "Smtp:password", "${secretserver:555:password}"
                 "SecretServer:Secrets:0:SecretId", "42"
                 "SecretServer:Secrets:0:Prefix", "Smtp" ])

    Assert.Equal("smtp-pass", config["Smtp:password"])
    Assert.DoesNotContain(s.SecretRequests, fun r -> r.Path.EndsWith "/555")

[<Fact>]
let ``secrets are fetched with bounded concurrency`` () =
    let s = server ()
    let values = [ for id in 1000..1011 -> sprintf "K%d" id, sprintf "${secretserver:%d:password}" id ]

    for id in 1000..1011 do
        s.AddSecret(id, "S", [ field "password" "x" ])

    s.Delay <- TimeSpan.FromMilliseconds 50.0
    build s (passwordSettings @ values) |> ignore
    Assert.Equal(12, s.SecretRequests.Length)
    Assert.InRange(s.MaxConcurrentSecretRequests, 1, 4)

[<Fact>]
let ``optional placeholder still fails on access denied`` () =
    let s = server ()
    s.SetError(1234, HttpStatusCode.Forbidden, "API_AccessDenied")

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            build s (passwordSettings @ [ "A", "${secretserver:1234:password?}" ]) |> ignore)

    Assert.Contains("access denied", ex.Message)

[<Fact>]
let ``optional placeholder still fails when the server is unreachable`` () =
    let s = server ()
    s.FailEverything <- true

    Assert.Throws<SecretServerException>(fun () ->
        build s (passwordSettings @ [ "A", "${secretserver:1234:password?}" ]) |> ignore)
    |> ignore

[<Fact>]
let ``optional placeholder tolerates a missing field`` () =
    let s = server ()
    let config = build s (passwordSettings @ [ "A", "${secretserver:1234:pin?}" ])
    Assert.Equal("", config["A"])

[<Fact>]
let ``optional mapping still fails on access denied`` () =
    let s = server ()
    s.SetError(42, HttpStatusCode.Forbidden, "API_AccessDenied")

    Assert.Throws<SecretServerException>(fun () ->
        build
            s
            (passwordSettings
             @ [ "SecretServer:Secrets:0:SecretId", "42"
                 "SecretServer:Secrets:0:Prefix", "Smtp"
                 "SecretServer:Secrets:0:Optional", "true" ])
        |> ignore)
    |> ignore

[<Fact>]
let ``prefix mapping skips slugs containing a colon`` () =
    let s = server ()
    s.AddSecret(9, "Odd", [ field "ok" "1"; field "evil:key" "2" ])
    let logs = new CapturingLoggerFactory()

    let config =
        buildConfig
            s
            logs
            (passwordSettings @ [ "SecretServer:Secrets:0:SecretId", "9"; "SecretServer:Secrets:0:Prefix", "P" ])
            ignore

    Assert.Equal("1", config["P:ok"])
    Assert.Null(config["P:evil:key"])
    Assert.Contains(logs.Warnings, fun w -> w.Contains "evil:key")

[<Theory>]
[<InlineData("SecretServer:Timeout", "30")>]
[<InlineData("SecretServer:ReloadInterval", "900")>]
[<InlineData("SecretServer:Timeout", "00:30:00")>]
[<InlineData("SecretServer:ReloadInterval", "2.00:00:00")>]
let ``out-of-range or bare-number time spans are settings errors`` (key: string, value: string) =
    let s = server ()
    let ex = Assert.Throws<SecretServerException>(fun () -> build s (passwordSettings @ [ key, value ]) |> ignore)
    Assert.Contains(key, ex.Message)

[<Fact>]
let ``out-of-range timeout set in code is a settings error`` () =
    let s = server ()

    Assert.Throws<SecretServerException>(fun () ->
        buildConfig s (new CapturingLoggerFactory()) passwordSettings (fun o -> o.Timeout <- TimeSpan.FromDays 30.0)
        |> ignore)
    |> ignore
