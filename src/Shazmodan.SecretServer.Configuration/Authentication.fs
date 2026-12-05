namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Internal view of an authentication method.
type internal IAuth =
    /// Path of the REST API relative to the Secret Server base URL, without leading or trailing slash.
    abstract ApiPath: string
    /// Returns a bearer token, or null when the method authenticates at the transport level (Windows).
    abstract GetTokenAsync: http: HttpClient * cancellationToken: CancellationToken -> Task<string>
    /// Forgets the given token if it is still the cached one, so the next call fetches a fresh token.
    /// Comparing first means concurrent requests rejected with the same token trigger only one refetch.
    abstract Invalidate: rejectedToken: string -> unit

[<AutoOpen>]
module internal Rethrow =
    /// Rethrows an exception preserving its stack trace; usable inside task { } handlers.
    let rethrow (ex: exn) : 'a =
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()
        Unchecked.defaultof<'a>

module internal HttpErrors =

    let private maxLength = 300

    let truncate (s: string) =
        if isNull s then ""
        elif s.Length <= maxLength then s
        else s.Substring(0, maxLength) + "..."

    /// Extracts the error code and message Secret Server or an OAuth server puts in an error body.
    /// Only well-known error fields are read; the raw body is never echoed.
    let describe (body: string) : string =
        try
            use doc = JsonDocument.Parse(body)
            let root = doc.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                ""
            else
                let str (name: string) =
                    match root.TryGetProperty name with
                    | true, p when p.ValueKind = JsonValueKind.String -> Some(p.GetString())
                    | _ -> None

                [ str "errorCode"; str "error"; str "message"; str "error_description" ]
                |> List.choose id
                |> List.distinct
                |> String.concat ": "
                |> truncate
        with _ ->
            ""

module internal TokenResponse =

    /// Reads access_token and expires_in from a successful token response.
    /// Kept outside task { } because try/with inside a task state machine produced invalid IL.
    let parse (description: string) (body: string) : string * TimeSpan =
        let parsed =
            try
                use doc = JsonDocument.Parse(body)
                let root = doc.RootElement

                let t =
                    match root.TryGetProperty "access_token" with
                    | true, p when p.ValueKind = JsonValueKind.String -> p.GetString()
                    | _ -> null

                let seconds =
                    match root.TryGetProperty "expires_in" with
                    | true, p when p.ValueKind = JsonValueKind.Number -> p.GetDouble()
                    | true, p when p.ValueKind = JsonValueKind.String ->
                        match Double.TryParse(p.GetString(), Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
                        | true, d -> d
                        | _ -> 300.0
                    | _ -> 300.0

                Ok(t, seconds)
            with ex ->
                Error ex

        match parsed with
        | Error ex -> raise (SecretServerException(sprintf "%s returned an unexpected response." description, ex))
        | Ok(t, _) when String.IsNullOrEmpty t ->
            raise (SecretServerException(sprintf "%s returned no access token." description))
        | Ok(t, seconds) ->
            let seconds = if Double.IsFinite seconds && seconds > 0.0 then min seconds 86400.0 else 300.0
            t, TimeSpan.FromSeconds seconds

    /// Checks the status code, then parses. Errors carry only the OAuth error fields, never the request.
    let read (description: string) (status: HttpStatusCode) (body: string) : string * TimeSpan =
        let code = int status

        if code < 200 || code > 299 then
            let detail = HttpErrors.describe body

            raise (
                SecretServerException(
                    sprintf
                        "%s failed: HTTP %d %O%s"
                        description
                        code
                        status
                        (if detail = "" then "" else " (" + detail + ")")
                )
            )

        parse description body

type internal CachedToken = { Value: string; ExpiresAt: DateTimeOffset }

/// Fetches and caches OAuth2 access tokens from a token endpoint.
type internal TokenAuth(apiPath: string, tokenUri: Uri, form: KeyValuePair<string, string> list, description: string) =
    let gate = new SemaphoreSlim(1, 1)

    // One immutable record swapped atomically, so readers never see a token with another token's expiry.
    [<VolatileField>]
    let mutable cached: CachedToken option = None

    let valid () =
        match cached with
        | Some c when DateTimeOffset.UtcNow < c.ExpiresAt -> Some c.Value
        | _ -> None

    let fetchAsync (http: HttpClient) (ct: CancellationToken) =
        task {
            use request = new HttpRequestMessage(HttpMethod.Post, tokenUri)
            request.Content <- new FormUrlEncodedContent(form)
            use! response = http.SendAsync(request, ct)
            let! body = response.Content.ReadAsStringAsync(ct)
            let accessToken, lifetime = TokenResponse.read description response.StatusCode body

            // Refresh up to a minute early (half the lifetime for very short-lived tokens).
            let margin = TimeSpan.FromSeconds(min 60.0 (lifetime.TotalSeconds / 2.0))

            cached <-
                Some
                    { Value = accessToken
                      ExpiresAt = DateTimeOffset.UtcNow + lifetime - margin }

            return accessToken
        }

    interface IAuth with
        member _.ApiPath = apiPath

        member _.GetTokenAsync(http, ct) =
            task {
                match valid () with
                | Some t -> return t
                | None ->
                    do! gate.WaitAsync(ct)

                    try
                        match valid () with
                        | Some t -> return t
                        | None -> return! fetchAsync http ct
                    finally
                        gate.Release() |> ignore
            }

        member _.Invalidate(rejectedToken) =
            match cached with
            | Some c when String.Equals(c.Value, rejectedToken, StringComparison.Ordinal) -> cached <- None
            | _ -> ()

/// Windows integrated auth: credentials travel at the transport level (Negotiate), so there is no token.
type internal WindowsAuth() =
    interface IAuth with
        member _.ApiPath = "winauthwebservices/api/v1"
        member _.GetTokenAsync(_, _) = Task.FromResult<string>(null)
        member _.Invalidate(_) = ()

/// Adapts a user-supplied authenticator.
type internal CustomAuth(inner: ISecretServerAuthenticator) =
    interface IAuth with
        member _.ApiPath = "api/v1"

        member _.GetTokenAsync(_, ct) =
            task {
                let! t = inner.GetAccessTokenAsync(ct)

                if String.IsNullOrEmpty t then
                    raise (SecretServerException("The custom ISecretServerAuthenticator returned no access token."))

                return t
            }

        member _.Invalidate(_) = ()

module internal Auth =

    let private trimBase (url: string) = url.TrimEnd('/')

    let create (o: SecretServerOptions) : IAuth =
        if not (isNull o.Authenticator) then
            CustomAuth(o.Authenticator) :> IAuth
        else
            let a = o.Auth

            match a.Type with
            | SecretServerAuthType.Password ->
                let form =
                    [ yield KeyValuePair("grant_type", "password")
                      yield KeyValuePair("username", a.Username)
                      yield KeyValuePair("password", a.Password)
                      if not (String.IsNullOrWhiteSpace a.Domain) then
                          yield KeyValuePair("domain", a.Domain) ]

                TokenAuth("api/v1", Uri(trimBase o.Url + "/oauth2/token"), form, "Secret Server password authentication")
                :> IAuth
            | SecretServerAuthType.Platform ->
                let form =
                    [ KeyValuePair("grant_type", "client_credentials")
                      KeyValuePair("client_id", a.ClientId)
                      KeyValuePair("client_secret", a.ClientSecret)
                      KeyValuePair("scope", "xpmheadless") ]

                TokenAuth(
                    "api/v1",
                    Uri(trimBase a.PlatformUrl + "/identity/api/oauth2/token/xpmplatform"),
                    form,
                    "Delinea Platform authentication"
                )
                :> IAuth
            | SecretServerAuthType.Windows -> WindowsAuth() :> IAuth
            | t -> raise (SecretServerException(sprintf "Unsupported SecretServer:Auth:Type '%O'." t))

    /// The default HTTP handler. Redirects are not followed so credentials are never sent somewhere unexpected.
    let createHandler (o: SecretServerOptions) (baseUri: Uri) : HttpMessageHandler =
        match o.HttpMessageHandlerFactory with
        | null ->
            let h =
                new SocketsHttpHandler(
                    AllowAutoRedirect = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes 5.0
                )

            if isNull o.Authenticator && not (isNull o.Auth) && o.Auth.Type = SecretServerAuthType.Windows then
                // Scope the Windows identity to the configured Secret Server only.
                let credentials = CredentialCache()
                let origin = Uri(baseUri.GetLeftPart UriPartial.Authority)
                credentials.Add(origin, "Negotiate", CredentialCache.DefaultNetworkCredentials)
                credentials.Add(origin, "NTLM", CredentialCache.DefaultNetworkCredentials)
                h.Credentials <- credentials
                h.PreAuthenticate <- true

            h :> HttpMessageHandler
        | factory ->
            match factory.Invoke() with
            | null -> raise (SecretServerException("SecretServer HttpMessageHandlerFactory returned null."))
            | h -> h
