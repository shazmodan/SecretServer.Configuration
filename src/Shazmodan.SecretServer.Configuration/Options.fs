namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Globalization
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging

/// How the package authenticates to Secret Server.
type SecretServerAuthType =
    /// Not set. Startup fails unless a custom <see cref="ISecretServerAuthenticator"/> is configured.
    | Unspecified = 0
    /// OAuth2 password grant against <c>{Url}/oauth2/token</c> (on-prem and classic Secret Server Cloud).
    | Password = 1
    /// Windows integrated authentication (Negotiate/Kerberos) via <c>{Url}/winauthwebservices/</c>. On-prem only.
    | Windows = 2
    /// Delinea Platform client credentials (service user) for Cloud tenants on the Delinea Platform.
    | Platform = 3

/// Supplies bearer tokens for Secret Server's REST API. Implement this to plug in your own authentication.
[<AllowNullLiteral>]
type ISecretServerAuthenticator =
    /// Returns a bearer access token for <c>{Url}/api/v1</c>. Implementations should cache tokens themselves.
    abstract GetAccessTokenAsync: cancellationToken: CancellationToken -> Task<string>

/// Thrown when Secret Server settings are invalid or a secret cannot be resolved.
/// Messages contain secret IDs, field slugs and configuration keys, never secret values or credentials.
type SecretServerException(message: string, secretId: Nullable<int>, innerException: exn) =
    inherit Exception(message, innerException)

    /// Creates an exception with a message.
    new(message: string) = SecretServerException(message, Nullable(), null)

    /// Creates an exception with a message and the inner exception that caused it.
    new(message: string, innerException: exn) = SecretServerException(message, Nullable(), innerException)

    /// The secret involved, when the failure concerns exactly one secret.
    member _.SecretId = secretId

/// The secret or field does not exist (as opposed to authentication, permission or network failures).
/// Only this kind of failure is tolerated by optional placeholders and mappings.
type internal SecretNotFoundException(message: string, secretId: int) =
    inherit SecretServerException(message, Nullable secretId, null)

/// Credentials and settings for the chosen <see cref="SecretServerAuthType"/>.
[<Sealed; AllowNullLiteral>]
type SecretServerAuthOptions() =
    /// The authentication method. Required unless a custom authenticator is set.
    member val Type = SecretServerAuthType.Unspecified with get, set
    /// Password auth: the user or application account name.
    member val Username: string = null with get, set
    /// Password auth: the password.
    member val Password: string = null with get, set
    /// Password auth: optional Active Directory domain.
    member val Domain: string = null with get, set
    /// Platform auth: the Delinea Platform tenant URL, e.g. <c>https://mytenant.delinea.app</c>.
    member val PlatformUrl: string = null with get, set
    /// Platform auth: the service user's client ID.
    member val ClientId: string = null with get, set
    /// Platform auth: the service user's client secret.
    member val ClientSecret: string = null with get, set

/// Maps the fields of one secret to configuration keys explicitly.
/// Values produced by a mapping take precedence over placeholders for the same key.
[<Sealed; AllowNullLiteral>]
type SecretMapping() =
    /// The secret's numeric ID.
    member val SecretId = 0 with get, set

    /// When set, every field of the secret becomes <c>{Prefix}:{fieldSlug}</c>.
    member val Prefix: string = null with get, set

    /// Field slug to full configuration key, e.g. <c>password</c> to <c>ConnectionStrings:Password</c>.
    /// Takes precedence over <see cref="Prefix"/> for the listed fields.
    member val Fields: IDictionary<string, string> =
        Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) :> IDictionary<string, string> with get, set

    /// When true, a failure to read this secret logs a warning instead of failing startup.
    member val Optional = false with get, set

/// Settings for the Secret Server configuration provider and client.
[<Sealed; AllowNullLiteral>]
type SecretServerOptions() =

    /// The configuration section the provider reads its settings from.
    static member SectionName = "SecretServer"

    /// Base URL of Secret Server, e.g. <c>https://secretserver.example.com/SecretServer</c>
    /// or <c>https://mytenant.secretservercloud.com</c>.
    member val Url: string = null with get, set

    /// Authentication settings.
    member val Auth = SecretServerAuthOptions() with get, set

    /// A custom authenticator. When set, <see cref="Auth"/> is ignored.
    member val Authenticator: ISecretServerAuthenticator = null with get, set

    /// Comment sent when reading secrets that have "Require Comment" enabled.
    member val AccessComment: string = null with get, set

    /// When set, secrets are fetched again on this interval. A failed reload keeps the last good values.
    member val ReloadInterval = Nullable<TimeSpan>() with get, set

    /// Timeout for each HTTP request. Default 30 seconds.
    member val Timeout = TimeSpan.FromSeconds 30.0 with get, set

    /// Allows <c>http://</c> URLs. Off by default because credentials and secrets would travel unencrypted.
    member val AllowInsecureHttp = false with get, set

    /// Explicit secret-to-key mappings. They take precedence over placeholders.
    member val Secrets: IList<SecretMapping> = List<SecretMapping>() :> IList<SecretMapping> with get, set

    /// Optional logger factory. Without one the provider is silent and reports problems only through exceptions.
    member val LoggerFactory: ILoggerFactory = null with get, set

    /// Optional factory for the HTTP handler, e.g. to configure a proxy or certificates.
    /// With Windows auth, a custom handler must set its own credentials.
    member val HttpMessageHandlerFactory: Func<HttpMessageHandler> = null with get, set

    /// Reads options from a configuration section (normally <c>SecretServer</c>).
    static member FromConfiguration(section: IConfiguration) : SecretServerOptions =
        if isNull section then
            nullArg (nameof section)

        let o = SecretServerOptions()
        let errors = ResizeArray<string>()

        let value (s: IConfiguration) (key: string) =
            match s[key] with
            | null -> None
            | v when String.IsNullOrWhiteSpace v -> None
            | v -> Some v

        let path (s: IConfiguration) (key: string) =
            match s with
            | :? IConfigurationSection as cs -> cs.Path + ":" + key
            | _ -> key

        value section "Url" |> Option.iter (fun v -> o.Url <- v)
        value section "AccessComment" |> Option.iter (fun v -> o.AccessComment <- v)

        // A bare number would parse as days ("30" = 30 days), which is never what anyone means, so require hh:mm:ss.
        let parseTimeSpan key (apply: TimeSpan -> unit) =
            value section key
            |> Option.iter (fun v ->
                match TimeSpan.TryParse(v, CultureInfo.InvariantCulture) with
                | true, t when v.Contains ":" -> apply t
                | _ -> errors.Add(sprintf "'%s' must be a time span like 00:15:00 (hh:mm:ss)." (path section key)))

        parseTimeSpan "ReloadInterval" (fun t -> o.ReloadInterval <- Nullable t)
        parseTimeSpan "Timeout" (fun t -> o.Timeout <- t)

        value section "AllowInsecureHttp"
        |> Option.iter (fun v ->
            match Boolean.TryParse v with
            | true, b -> o.AllowInsecureHttp <- b
            | _ -> errors.Add(sprintf "'%s' must be true or false." (path section "AllowInsecureHttp")))

        let auth = section.GetSection "Auth"

        value auth "Type"
        |> Option.iter (fun v ->
            match Enum.TryParse<SecretServerAuthType>(v, true) with
            | true, t when t <> SecretServerAuthType.Unspecified && Enum.IsDefined(typeof<SecretServerAuthType>, t) ->
                o.Auth.Type <- t
            | _ ->
                errors.Add(
                    sprintf "'%s' must be one of Password, Windows or Platform." (path auth "Type")
                ))

        value auth "Username" |> Option.iter (fun v -> o.Auth.Username <- v)
        value auth "Password" |> Option.iter (fun v -> o.Auth.Password <- v)
        value auth "Domain" |> Option.iter (fun v -> o.Auth.Domain <- v)
        value auth "PlatformUrl" |> Option.iter (fun v -> o.Auth.PlatformUrl <- v)
        value auth "ClientId" |> Option.iter (fun v -> o.Auth.ClientId <- v)
        value auth "ClientSecret" |> Option.iter (fun v -> o.Auth.ClientSecret <- v)

        for child in section.GetSection("Secrets").GetChildren() do
            let m = SecretMapping()

            match value child "SecretId" with
            | Some v ->
                match Int32.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture) with
                | true, id -> m.SecretId <- id
                | _ -> errors.Add(sprintf "'%s' must be a positive whole number." (path child "SecretId"))
            | None -> ()

            value child "Prefix" |> Option.iter (fun v -> m.Prefix <- v)

            value child "Optional"
            |> Option.iter (fun v ->
                match Boolean.TryParse v with
                | true, b -> m.Optional <- b
                | _ -> errors.Add(sprintf "'%s' must be true or false." (path child "Optional")))

            for field in child.GetSection("Fields").GetChildren() do
                if not (String.IsNullOrWhiteSpace field.Value) then
                    m.Fields[field.Key] <- field.Value

            o.Secrets.Add m

        if errors.Count > 0 then
            raise (SecretServerException("Invalid Secret Server settings:\n - " + String.Join("\n - ", errors)))

        o

/// Validation of options before any network call is made.
module internal OptionsValidation =

    let MaxTimeout = TimeSpan.FromMinutes 10.0
    let MaxReloadInterval = TimeSpan.FromDays 1.0

    let private checkUrl (name: string) (url: string) (allowHttp: bool) (errors: ResizeArray<string>) =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, u when u.Scheme = Uri.UriSchemeHttps -> ()
        | true, u when u.Scheme = Uri.UriSchemeHttp && allowHttp -> ()
        | true, u when u.Scheme = Uri.UriSchemeHttp ->
            errors.Add(sprintf "%s uses http://. Use https://, or set AllowInsecureHttp to true if you really mean it." name)
        | _ -> errors.Add(sprintf "%s must be an absolute https:// URL." name)

    let validate (o: SecretServerOptions) : string list =
        let errors = ResizeArray<string>()

        if String.IsNullOrWhiteSpace o.Url then
            errors.Add "SecretServer:Url is required."
        else
            checkUrl "SecretServer:Url" o.Url o.AllowInsecureHttp errors

        if o.Timeout <= TimeSpan.Zero || o.Timeout > MaxTimeout then
            errors.Add "SecretServer:Timeout must be greater than zero and at most 00:10:00."

        if o.ReloadInterval.HasValue
           && (o.ReloadInterval.Value <= TimeSpan.Zero || o.ReloadInterval.Value > MaxReloadInterval) then
            errors.Add "SecretServer:ReloadInterval must be positive and at most 1.00:00:00 (one day) when set."

        if isNull o.Authenticator then
            let a = if isNull o.Auth then SecretServerAuthOptions() else o.Auth

            let required (key: string) (v: string) =
                if String.IsNullOrWhiteSpace v then
                    errors.Add(sprintf "SecretServer:Auth:%s is required for Auth:Type %O." key a.Type)

            match a.Type with
            | SecretServerAuthType.Password ->
                required "Username" a.Username
                required "Password" a.Password
            | SecretServerAuthType.Windows -> ()
            | SecretServerAuthType.Platform ->
                required "PlatformUrl" a.PlatformUrl
                required "ClientId" a.ClientId
                required "ClientSecret" a.ClientSecret

                if not (String.IsNullOrWhiteSpace a.PlatformUrl) then
                    checkUrl "SecretServer:Auth:PlatformUrl" a.PlatformUrl o.AllowInsecureHttp errors
            | _ ->
                errors.Add
                    "SecretServer:Auth:Type is required. Valid values: Password, Windows, Platform (or set a custom Authenticator in code)."

        if not (isNull o.Secrets) then
            o.Secrets
            |> Seq.iteri (fun i m ->
                if isNull m then
                    errors.Add(sprintf "SecretServer:Secrets:%d is null." i)
                else
                    if m.SecretId <= 0 then
                        errors.Add(sprintf "SecretServer:Secrets:%d:SecretId must be a positive number." i)

                    let hasFields = not (isNull m.Fields) && m.Fields.Count > 0

                    if String.IsNullOrWhiteSpace m.Prefix && not hasFields then
                        errors.Add(sprintf "SecretServer:Secrets:%d needs a Prefix, Fields, or both." i))

        List.ofSeq errors

    let validateOrThrow (o: SecretServerOptions) =
        match validate o with
        | [] -> ()
        | errors -> raise (SecretServerException("Invalid Secret Server settings:\n - " + String.Join("\n - ", errors)))
