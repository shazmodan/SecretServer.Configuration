module Fakes

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging
open Shazmodan.SecretServer.Configuration

let BaseUrl = "https://ss.example.test/SecretServer"
let PlatformUrl = "https://tenant.example.test"

type Field =
    { Slug: string
      Value: string
      IsFile: bool }

let field slug value = { Slug = slug; Value = value; IsFile = false }

type RecordedRequest =
    { Method: string
      Path: string
      Query: string
      Authorization: string
      Form: Map<string, string> }

/// An in-memory Secret Server. Tokens are "token-1", "token-2"... and every issued token is valid
/// unless revoked.
type FakeSecretServer() =
    inherit HttpMessageHandler()

    let secrets = ConcurrentDictionary<int, string * Field list>()
    let requests = ConcurrentQueue<RecordedRequest>()
    let validTokens = ConcurrentDictionary<string, bool>()
    let errors = ConcurrentDictionary<int, HttpStatusCode * string>()
    let mutable tokenCounter = 0
    let mutable failEverything = false
    let mutable rejectAllBearer = false
    let mutable delay = TimeSpan.Zero
    let mutable active = 0
    let mutable maxActive = 0
    let huge = ConcurrentDictionary<int, bool>()

    let json (status: HttpStatusCode) (body: obj) =
        let r = new HttpResponseMessage(status)
        r.Content <- new StringContent(JsonSerializer.Serialize body, Encoding.UTF8, "application/json")
        r

    member _.AddSecret(id: int, name: string, fields: Field list) = secrets[id] <- (name, fields)
    member _.SetError(id: int, status: HttpStatusCode, errorCode: string) = errors[id] <- (status, errorCode)
    member _.RevokeAllTokens() = validTokens.Clear()
    member _.FailEverything with get () = failEverything and set v = failEverything <- v
    /// Every bearer token is rejected on the secrets endpoint, even fresh ones.
    member _.RejectAllBearer with get () = rejectAllBearer and set v = rejectAllBearer <- v
    /// Delay applied to every secrets request.
    member _.Delay with get () = delay and set v = delay <- v
    /// The most secrets requests that were in flight at the same time.
    member _.MaxConcurrentSecretRequests = maxActive
    /// Secret responds with a body larger than any real secret.
    member _.SetHugeResponse(id: int) = huge[id] <- true
    member _.Requests = List.ofSeq requests
    member this.SecretRequests = this.Requests |> List.filter (fun r -> r.Path.Contains "/secrets/")
    member this.TokenRequests = this.Requests |> List.filter (fun r -> r.Path.Contains "token")

    override this.SendAsync(request, ct) =
        task {
            if request.RequestUri.AbsolutePath.Contains "/secrets/" then
                let now = Threading.Interlocked.Increment(&active)
                let mutable observed = maxActive

                while now > observed
                      && Threading.Interlocked.CompareExchange(&maxActive, now, observed) <> observed do
                    observed <- maxActive

                try
                    if delay > TimeSpan.Zero then
                        do! Task.Delay(delay, ct)

                    return! this.Core(request, ct)
                finally
                    Threading.Interlocked.Decrement(&active) |> ignore
            else
                return! this.Core(request, ct)
        }

    member private _.Core(request: HttpRequestMessage, ct: Threading.CancellationToken) : Task<HttpResponseMessage> =
        task {
            let! form =
                match request.Content with
                | null -> Task.FromResult Map.empty
                | c ->
                    task {
                        let! text = c.ReadAsStringAsync(ct)

                        return
                            text.Split('&', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.map (fun p ->
                                let i = p.IndexOf '='
                                WebUtility.UrlDecode(p.Substring(0, i)), WebUtility.UrlDecode(p.Substring(i + 1)))
                            |> Map.ofArray
                    }

            let uri = request.RequestUri
            let auth = match request.Headers.Authorization with null -> null | a -> a.ToString()

            requests.Enqueue
                { Method = request.Method.Method
                  Path = uri.AbsolutePath
                  Query = uri.Query
                  Authorization = auth
                  Form = form }

            if failEverything then
                raise (HttpRequestException("connection refused"))

            let issueToken () =
                tokenCounter <- tokenCounter + 1
                let t = sprintf "token-%d" tokenCounter
                validTokens[t] <- true
                json HttpStatusCode.OK {| access_token = t; token_type = "bearer"; expires_in = 1200 |}

            let path = uri.AbsolutePath

            match request.Method.Method, path with
            | "POST", "/SecretServer/oauth2/token" ->
                if form.TryFind "grant_type" = Some "password"
                   && form.TryFind "username" = Some "app"
                   && form.TryFind "password" = Some "app-password" then
                    return issueToken ()
                else
                    return json HttpStatusCode.BadRequest {| error = "invalid_grant" |}
            | "POST", "/identity/api/oauth2/token/xpmplatform" ->
                if form.TryFind "grant_type" = Some "client_credentials"
                   && form.TryFind "client_id" = Some "svc"
                   && form.TryFind "client_secret" = Some "svc-secret"
                   && form.TryFind "scope" = Some "xpmheadless" then
                    return issueToken ()
                else
                    return json HttpStatusCode.Unauthorized {| error = "invalid_client" |}
            | "GET", p when p.Contains "/secrets/" ->
                let windows = p.StartsWith("/SecretServer/winauthwebservices/api/v1/secrets/")
                let bearer = p.StartsWith("/SecretServer/api/v1/secrets/")

                let authorized =
                    (windows && isNull auth)
                    || (bearer
                        && not rejectAllBearer
                        && not (isNull auth)
                        && auth.StartsWith "Bearer "
                        && validTokens.ContainsKey(auth.Substring 7))

                if not (windows || bearer) then
                    return json HttpStatusCode.NotFound {| message = "no route" |}
                elif not authorized then
                    return json HttpStatusCode.Unauthorized {| errorCode = "API_AuthenticationFailed"; message = "Authentication failed." |}
                else
                    let id = Int32.Parse(p.Substring(p.LastIndexOf '/' + 1))

                    match errors.TryGetValue id with
                    | true, (status, code) -> return json status {| errorCode = code; message = "Server said no." |}
                    | _ ->
                        match secrets.TryGetValue id with
                        | true, _ when huge.ContainsKey id ->
                            let r = new HttpResponseMessage(HttpStatusCode.OK)
                            r.Content <- new StringContent(String('x', 5 * 1024 * 1024))
                            return r
                        | true, (name, fields) ->
                            let items =
                                fields
                                |> List.map (fun f ->
                                    {| slug = f.Slug
                                       fieldName = f.Slug
                                       itemValue = (if f.IsFile then "*** Not Valid For Display ***" else f.Value)
                                       isFile = f.IsFile |})

                            return json HttpStatusCode.OK {| id = id; name = name; items = items |}
                        | _ -> return json HttpStatusCode.NotFound {| errorCode = "API_AccessDenied"; message = "Access Denied" |}
            | _ -> return json HttpStatusCode.NotFound {| message = "no route" |}
        }

/// Collects log entries.
type LogEntry = { Level: LogLevel; Message: string }

type CapturingLoggerFactory() =
    let entries = ConcurrentQueue<LogEntry>()

    member _.Entries = List.ofSeq entries
    member this.Warnings = this.Entries |> List.filter (fun e -> e.Level = LogLevel.Warning) |> List.map _.Message

    interface ILoggerFactory with
        member _.AddProvider(_) = ()
        member _.Dispose() = ()

        member _.CreateLogger(_) =
            { new ILogger with
                member _.BeginScope(_) = null
                member _.IsEnabled(_) = true

                member _.Log(level, _, state, ex, formatter) =
                    entries.Enqueue { Level = level; Message = formatter.Invoke(state, ex) } }

let passwordSettings =
    [ "SecretServer:Url", BaseUrl
      "SecretServer:Auth:Type", "Password"
      "SecretServer:Auth:Username", "app"
      "SecretServer:Auth:Password", "app-password" ]

/// Builds configuration from in-memory values plus the Secret Server provider using the fake server.
let buildConfig (server: FakeSecretServer) (logs: CapturingLoggerFactory) (values: (string * string) list) (extra: SecretServerOptions -> unit) =
    ConfigurationBuilder()
        .AddInMemoryCollection(values |> List.map (fun (k, v) -> KeyValuePair(k, v)))
        .AddSecretServer(fun o ->
            o.HttpMessageHandlerFactory <- Func<HttpMessageHandler>(fun () -> server)
            o.LoggerFactory <- logs
            extra o)
        .Build()

let build server values = buildConfig server (new CapturingLoggerFactory()) values ignore
