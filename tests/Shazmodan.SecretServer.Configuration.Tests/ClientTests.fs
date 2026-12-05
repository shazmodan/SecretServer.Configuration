module ClientTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Xunit
open Microsoft.Extensions.Configuration
open Fakes
open Shazmodan.SecretServer.Configuration

let private options (server: FakeSecretServer) (configure: SecretServerOptions -> unit) =
    let o = SecretServerOptions(Url = BaseUrl)
    o.HttpMessageHandlerFactory <- Func<HttpMessageHandler>(fun () -> server)
    configure o
    o

let private passwordAuth (o: SecretServerOptions) =
    o.Auth.Type <- SecretServerAuthType.Password
    o.Auth.Username <- "app"
    o.Auth.Password <- "app-password"

let private server () =
    let s = new FakeSecretServer()
    s.AddSecret(1, "Thing", [ field "username" "u"; field "password" "p" ])
    s

[<Fact>]
let ``password grant posts the expected form`` () =
    task {
        let s = server ()
        use client = new SecretServerClient(options s passwordAuth)
        let! secret = client.GetSecretAsync 1
        Assert.Equal("p", secret.Fields["password"])
        let tokenRequest = Assert.Single(s.TokenRequests)
        Assert.Equal("/SecretServer/oauth2/token", tokenRequest.Path)
        Assert.Equal(Some "password", tokenRequest.Form.TryFind "grant_type")
        Assert.Equal("Bearer token-1", (List.last s.Requests).Authorization)
    }

[<Fact>]
let ``password grant sends the domain when set`` () =
    task {
        let s = server ()

        use client =
            new SecretServerClient(
                options s (fun o ->
                    passwordAuth o
                    o.Auth.Domain <- "CORP")
            )

        let! _ = client.GetSecretAsync 1
        Assert.Equal(Some "CORP", (List.head s.TokenRequests).Form.TryFind "domain")
    }

[<Fact>]
let ``platform auth uses the xpmplatform endpoint with client credentials`` () =
    task {
        let s = server ()

        use client =
            new SecretServerClient(
                options s (fun o ->
                    o.Auth.Type <- SecretServerAuthType.Platform
                    o.Auth.PlatformUrl <- PlatformUrl + "/"
                    o.Auth.ClientId <- "svc"
                    o.Auth.ClientSecret <- "svc-secret")
            )

        let! value = client.GetFieldAsync(1, "username")
        Assert.Equal("u", value)
        let tokenRequest = Assert.Single(s.TokenRequests)
        Assert.Equal("/identity/api/oauth2/token/xpmplatform", tokenRequest.Path)
        Assert.Equal(Some "xpmheadless", tokenRequest.Form.TryFind "scope")
    }

[<Fact>]
let ``platform auth requires its settings`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            new SecretServerClient(options s (fun o -> o.Auth.Type <- SecretServerAuthType.Platform)) |> ignore)

    Assert.Contains("PlatformUrl", ex.Message)
    Assert.Contains("ClientId", ex.Message)
    Assert.Contains("ClientSecret", ex.Message)

[<Fact>]
let ``windows auth uses the winauth path without a bearer token`` () =
    task {
        let s = server ()
        use client = new SecretServerClient(options s (fun o -> o.Auth.Type <- SecretServerAuthType.Windows))
        let! secret = client.GetSecretAsync 1
        Assert.Equal("u", secret.Fields["username"])
        let request = Assert.Single(s.Requests)
        Assert.Equal("/SecretServer/winauthwebservices/api/v1/secrets/1", request.Path)
        Assert.Null(request.Authorization)
    }

type private StaticAuthenticator(token: string) =
    member val Calls = 0 with get, set

    interface ISecretServerAuthenticator with
        member this.GetAccessTokenAsync(_) =
            this.Calls <- this.Calls + 1
            Task.FromResult token

[<Fact>]
let ``custom authenticator supplies the bearer token`` () =
    task {
        let s = server ()

        // Get a valid token from the fake by using password auth once.
        use bootstrap = new SecretServerClient(options s passwordAuth)
        let! _ = bootstrap.GetSecretAsync 1

        let custom = StaticAuthenticator("token-1")
        use client = new SecretServerClient(options s (fun o -> o.Authenticator <- custom))
        let! secret = client.GetSecretAsync 1
        Assert.Equal("p", secret.Fields["password"])
        Assert.Equal(1, custom.Calls)
    }

[<Fact>]
let ``expired token is refreshed once on 401`` () =
    task {
        let s = server ()
        use client = new SecretServerClient(options s passwordAuth)
        let! _ = client.GetSecretAsync 1
        s.RevokeAllTokens()
        let! secret = client.GetSecretAsync 1
        Assert.Equal("p", secret.Fields["password"])
        Assert.Equal(2, s.TokenRequests.Length)
    }

[<Fact>]
let ``access comment is sent as autoComment`` () =
    task {
        let s = server ()

        use client =
            new SecretServerClient(
                options s (fun o ->
                    passwordAuth o
                    o.AccessComment <- "Read by MyApp")
            )

        let! _ = client.GetSecretAsync 1
        Assert.Equal("?autoComment=Read%20by%20MyApp", (List.last s.SecretRequests).Query)
    }

[<Fact>]
let ``comment-required error suggests AccessComment`` () =
    task {
        let s = server ()
        s.SetError(1, HttpStatusCode.BadRequest, "API_CommentRequired")
        use client = new SecretServerClient(options s passwordAuth)
        let! ex = Assert.ThrowsAsync<SecretServerException>(fun () -> client.GetSecretAsync 1 :> Task)
        Assert.Contains("AccessComment", ex.Message)
        Assert.Equal(Nullable 1, ex.SecretId)
    }

[<Fact>]
let ``checkout-required error says it is unsupported`` () =
    task {
        let s = server ()
        s.SetError(1, HttpStatusCode.BadRequest, "API_CheckoutRequired")
        use client = new SecretServerClient(options s passwordAuth)
        let! ex = Assert.ThrowsAsync<SecretServerException>(fun () -> client.GetSecretAsync 1 :> Task)
        Assert.Contains("not supported", ex.Message)
    }

[<Fact>]
let ``secret ToString does not reveal values`` () =
    task {
        let s = server ()
        use client = new SecretServerClient(options s passwordAuth)
        let! secret = client.GetSecretAsync 1
        Assert.Equal("Secret 1 (Thing)", secret.ToString())
    }

[<Fact>]
let ``options bind from configuration`` () =
    let config =
        Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(
                [ "SecretServer:Url", BaseUrl
                  "SecretServer:Auth:Type", "platform"
                  "SecretServer:Auth:PlatformUrl", PlatformUrl
                  "SecretServer:Auth:ClientId", "svc"
                  "SecretServer:Auth:ClientSecret", "svc-secret"
                  "SecretServer:ReloadInterval", "00:15:00"
                  "SecretServer:Timeout", "00:00:10"
                  "SecretServer:AccessComment", "hi" ]
                |> List.map (fun (k, v) -> System.Collections.Generic.KeyValuePair(k, v))
            )
            .Build()

    let o = SecretServerOptions.FromConfiguration(config.GetSection "SecretServer")
    Assert.Equal(SecretServerAuthType.Platform, o.Auth.Type)
    Assert.Equal(Nullable(TimeSpan.FromMinutes 15.0), o.ReloadInterval)
    Assert.Equal(TimeSpan.FromSeconds 10.0, o.Timeout)
    Assert.Equal("hi", o.AccessComment)

[<Fact>]
let ``invalid timespans are reported`` () =
    let config =
        Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection([ System.Collections.Generic.KeyValuePair("SecretServer:ReloadInterval", "soon") ])
            .Build()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            SecretServerOptions.FromConfiguration(config.GetSection "SecretServer") |> ignore)

    Assert.Contains("SecretServer:ReloadInterval", ex.Message)

[<Fact>]
let ``a second 401 after a fresh token fails without more retries`` () =
    task {
        let s = server ()
        s.RejectAllBearer <- true
        use client = new SecretServerClient(options s passwordAuth)
        let! ex = Assert.ThrowsAsync<SecretServerException>(fun () -> client.GetSecretAsync 1 :> Task)
        Assert.Contains("authentication was rejected", ex.Message)
        Assert.Equal(2, s.TokenRequests.Length)
        Assert.Equal(2, s.SecretRequests.Length)
    }

[<Fact>]
let ``handler factory returning null is a clear error`` () =
    let s = server ()

    let ex =
        Assert.Throws<SecretServerException>(fun () ->
            new SecretServerClient(
                options s (fun o ->
                    passwordAuth o
                    o.HttpMessageHandlerFactory <- Func<HttpMessageHandler>(fun () -> null))
            )
            |> ignore)

    Assert.Contains("HttpMessageHandlerFactory", ex.Message)

[<Fact>]
let ``oversized responses are rejected`` () =
    task {
        let s = server ()
        s.SetHugeResponse 1
        use client = new SecretServerClient(options s passwordAuth)
        let! ex = Assert.ThrowsAsync<SecretServerException>(fun () -> client.GetSecretAsync 1 :> Task)
        Assert.Contains("4 MB limit", ex.Message)
    }

[<Fact>]
let ``windows credentials are scoped to the configured host`` () =
    let o = SecretServerOptions(Url = BaseUrl)
    o.Auth.Type <- SecretServerAuthType.Windows
    use handler = Auth.createHandler o (Uri(BaseUrl + "/")) :?> SocketsHttpHandler
    let credentials = handler.Credentials :?> CredentialCache
    Assert.NotNull(credentials.GetCredential(Uri BaseUrl, "Negotiate"))
    Assert.Null(credentials.GetCredential(Uri "https://attacker.example.test/", "Negotiate"))
    Assert.False(handler.AllowAutoRedirect)

[<Fact>]
let ``not-found is distinguished from other failures`` () =
    task {
        let s = server ()
        use client = new SecretServerClient(options s passwordAuth)
        let! notFound = Assert.ThrowsAnyAsync<SecretServerException>(fun () -> client.GetSecretAsync 404 :> Task)
        Assert.IsType<SecretNotFoundException>(notFound) |> ignore
        s.SetError(1, HttpStatusCode.Forbidden, "API_AccessDenied")
        let! denied = Assert.ThrowsAsync<SecretServerException>(fun () -> client.GetSecretAsync 1 :> Task)
        Assert.Equal(typeof<SecretServerException>, denied.GetType())
    }
