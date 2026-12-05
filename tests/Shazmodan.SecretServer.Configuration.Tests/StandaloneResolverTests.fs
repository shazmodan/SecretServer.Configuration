module StandaloneResolverTests

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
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

let private options (s: FakeSecretServer) (logs: CapturingLoggerFactory) (configure: SecretServerOptions -> unit) =
    let o = SecretServerOptions(Url = BaseUrl)
    o.Auth.Type <- SecretServerAuthType.Password
    o.Auth.Username <- "app"
    o.Auth.Password <- "app-password"
    o.HttpMessageHandlerFactory <- Func<HttpMessageHandler>(fun () -> s)
    o.LoggerFactory <- logs
    configure o
    o

let private resolver s = new SecretServerResolver(options s (new CapturingLoggerFactory()) ignore)

let private pairs (items: (string * string) list) =
    items |> List.map (fun (k, v) -> KeyValuePair(k, v))

// ---- Strings ----

[<Fact>]
let ``resolves placeholders embedded in a string with one fetch per secret`` () =
    task {
        let s = server ()
        use r = resolver s
        let! value = r.ResolveAsync "Server=db;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};"
        Assert.Equal("Server=db;User Id=db-user;Password=db-pass;", value)
        Assert.Single(s.SecretRequests) |> ignore
    }

[<Fact>]
let ``a string without placeholders is returned unchanged with no requests`` () =
    task {
        let s = server ()
        use r = resolver s
        let! value = r.ResolveAsync "just text, $5 and ${other}"
        Assert.Equal("just text, $5 and ${other}", value)
        Assert.Empty(s.Requests)
    }

[<Fact>]
let ``a missing required secret throws naming the secret and the input, without values`` () =
    task {
        let s = server ()
        use r = resolver s

        let! ex =
            Assert.ThrowsAsync<SecretServerException>(fun () ->
                r.ResolveAsync "a=${secretserver:1234:password};b=${secretserver:999:password}" :> Task)

        Assert.Contains("999", ex.Message)
        Assert.Contains("(input string)", ex.Message)
        Assert.DoesNotContain("db-pass", ex.ToString())
    }

[<Fact>]
let ``optional placeholder tolerates not-found but not access denied`` () =
    task {
        let s = server ()
        use r = resolver s
        let! value = r.ResolveAsync "key=${secretserver:999:apikey?}"
        Assert.Equal("key=", value)

        s.SetError(42, HttpStatusCode.Forbidden, "API_AccessDenied")
        let! _ = Assert.ThrowsAsync<SecretServerException>(fun () -> r.ResolveAsync "${secretserver:42:password?}" :> Task)
        ()
    }

[<Fact>]
let ``a malformed placeholder throws before any request`` () =
    task {
        let s = server ()
        use r = resolver s
        let! _ = Assert.ThrowsAsync<SecretServerException>(fun () -> r.ResolveAsync "${secretserver:abc:password}" :> Task)
        Assert.Empty(s.Requests)
    }

// ---- Key/value sets ----

[<Fact>]
let ``key-value sets come back complete, with mappings winning and a warning`` () =
    task {
        let s = server ()
        let logs = new CapturingLoggerFactory()

        use r =
            new SecretServerResolver(
                options s logs (fun o -> o.Secrets.Add(SecretMapping(SecretId = 42, Prefix = "Smtp")))
            )

        let! resolved =
            r.ResolveAsync(
                pairs
                    [ "Plain", "hello"
                      "Db:Password", "${secretserver:1234:password}"
                      "Smtp:password", "${secretserver:1234:password}"
                      "SecretServer:AccessComment", "${secretserver:1234:password}" ]
            )

        Assert.Equal("hello", resolved["Plain"])
        Assert.Equal("db-pass", resolved["Db:Password"])
        Assert.Equal("smtp-pass", resolved["smtp:PASSWORD"]) // mapping wins; keys are case-insensitive
        Assert.Equal("smtp.example.test", resolved["Smtp:host"]) // mapped key added
        Assert.Equal("${secretserver:1234:password}", resolved["SecretServer:AccessComment"]) // own section untouched
        let warning = Assert.Single(logs.Warnings)
        Assert.Contains("Smtp:password", warning)
        Assert.DoesNotContain("smtp-pass", warning)
    }

[<Fact>]
let ``null values in a key-value set are dropped`` () =
    task {
        let s = server ()
        use r = resolver s
        let! resolved = r.ResolveAsync(pairs [ "A", "x"; "B", null ])
        Assert.True(resolved.ContainsKey "A")
        Assert.False(resolved.ContainsKey "B")
    }

[<Fact>]
let ``IConfiguration input gives the same result as key-value input`` () =
    task {
        let s = server ()
        use r = resolver s
        let items = [ "Plain", "hello"; "Db:Password", "${secretserver:1234:password}" ]
        let config = ConfigurationBuilder().AddInMemoryCollection(pairs items).Build()
        let! fromConfig = r.ResolveAsync(config :> IConfiguration)
        let! fromPairs = r.ResolveAsync(pairs items)
        Assert.Equal("db-pass", fromConfig["Db:Password"])
        Assert.Equal("hello", fromConfig["Plain"])
        Assert.Equal<string>(fromPairs |> Seq.map (fun kv -> kv.Key + "=" + kv.Value) |> Seq.sort, fromConfig |> Seq.map (fun kv -> kv.Key + "=" + kv.Value) |> Seq.sort)
    }

[<Fact>]
let ``one resolver reuses its access token across calls`` () =
    task {
        let s = server ()
        use r = resolver s
        let! _ = r.ResolveAsync "${secretserver:1234:password}"
        let! _ = r.ResolveAsync(pairs [ "A", "${secretserver:42:password}" ])
        Assert.Single(s.TokenRequests) |> ignore
    }

// ---- Arguments ----

[<Fact>]
let ``null arguments throw ArgumentNullException`` () =
    let s = server ()
    use r = resolver s
    Assert.Throws<ArgumentNullException>(fun () -> r.ResolveAsync(null: string) |> ignore) |> ignore

    Assert.Throws<ArgumentNullException>(fun () ->
        r.ResolveAsync(null: IEnumerable<KeyValuePair<string, string>>) |> ignore)
    |> ignore

    Assert.Throws<ArgumentNullException>(fun () -> r.ResolveAsync(null: IConfiguration) |> ignore) |> ignore

[<Fact>]
let ``invalid options fail in the constructor`` () =
    let ex =
        Assert.Throws<SecretServerException>(fun () -> new SecretServerResolver(SecretServerOptions()) |> ignore)

    Assert.Contains("Url", ex.Message)

// ---- Review follow-ups ----

[<Fact>]
let ``explicit mappings are not applied to a single string`` () =
    task {
        let s = server ()

        use r =
            new SecretServerResolver(
                options s (new CapturingLoggerFactory()) (fun o -> o.Secrets.Add(SecretMapping(SecretId = 42, Prefix = "Smtp")))
            )

        let! value = r.ResolveAsync "${secretserver:1234:password}"
        Assert.Equal("db-pass", value)
        Assert.DoesNotContain(s.SecretRequests, fun req -> req.Path.EndsWith "/42")
    }

[<Fact>]
let ``cancellation tokens are passed through`` () =
    task {
        let s = server ()
        use r = resolver s
        use cts = new System.Threading.CancellationTokenSource()
        cts.Cancel()

        let! _ =
            Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
                r.ResolveAsync("${secretserver:1234:password}", cts.Token) :> Task)

        let! _ =
            Assert.ThrowsAnyAsync<OperationCanceledException>(fun () ->
                r.ResolveAsync(pairs [ "A", "${secretserver:1234:password}" ], cts.Token) :> Task)

        ()
    }
