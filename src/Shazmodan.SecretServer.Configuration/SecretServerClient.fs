namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Collections.ObjectModel
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// A secret read from Secret Server. <see cref="Fields"/> maps field slugs (case-insensitive) to values.
[<Sealed>]
type Secret internal (id: int, name: string, fields: IReadOnlyDictionary<string, string>, fileFields: HashSet<string>) =
    /// The secret's numeric ID.
    member _.Id = id
    /// The secret's name.
    member _.Name = name
    /// Field slug to value. File attachment fields are not included.
    member _.Fields = fields
    /// Slugs of file attachment fields, which are not supported.
    member internal _.FileFields = fileFields
    /// Shows the ID and name only, never field values.
    override _.ToString() = String.Format("Secret {0} ({1})", id, name)

/// Builds the exceptions the client throws. Kept outside task { } on purpose.
module internal ClientErrors =

    let private hint (secretId: int) (detail: string) (accessComment: string) =
        let d = detail.ToLowerInvariant()

        if d.Contains "comment" && String.IsNullOrWhiteSpace accessComment then
            sprintf " Secret %d requires a comment: set SecretServer:AccessComment." secretId
        elif d.Contains "checkout" || d.Contains "check out" || d.Contains "approval" || d.Contains "doublelock" then
            sprintf " Secrets that require checkout, approval or DoubleLock are not supported (secret %d)." secretId
        else
            ""

    /// Maps transport failures to SecretServerException; anything else passes through unchanged.
    let translate (secretId: int) (ct: CancellationToken) (ex: exn) : exn =
        match ex with
        | :? OperationCanceledException when ct.IsCancellationRequested -> ex
        | :? TaskCanceledException ->
            SecretServerException(sprintf "Timed out reading secret %d from Secret Server." secretId, Nullable secretId, ex)
        | :? HttpRequestException as hre when
            hre.HttpRequestError = HttpRequestError.ConfigurationLimitExceeded
            || ex.Message.Contains("buffer size", StringComparison.OrdinalIgnoreCase)
            ->
            SecretServerException(
                sprintf "The response for secret %d was larger than the 4 MB limit; check SecretServer:Url." secretId,
                Nullable secretId,
                ex
            )
        | :? HttpRequestException ->
            SecretServerException(
                sprintf "Could not reach Secret Server reading secret %d: %s" secretId ex.Message,
                Nullable secretId,
                ex
            )
        | _ -> ex

    /// The exception for an unsuccessful HTTP status. Only HTTP 404 counts as "not found".
    let forStatus (secretId: int) (status: HttpStatusCode) (body: string) (accessComment: string) : exn =
        let detail = HttpErrors.describe body
        let code = int status

        let reason =
            match status with
            | HttpStatusCode.Unauthorized -> "authentication was rejected"
            | HttpStatusCode.Forbidden -> "access denied"
            | HttpStatusCode.NotFound -> "not found"
            | _ when code >= 300 && code < 400 -> "unexpected redirect; check SecretServer:Url"
            | s -> s.ToString()

        let message =
            sprintf
                "Could not read secret %d: HTTP %d, %s%s.%s"
                secretId
                code
                reason
                (if detail = "" then "" else " (" + detail + ")")
                (hint secretId detail accessComment)

        if status = HttpStatusCode.NotFound then
            SecretNotFoundException(message, secretId) :> exn
        else
            SecretServerException(message, Nullable secretId, null) :> exn

/// A minimal client for reading secrets from Secret Server's REST API.
/// Create one per application and reuse it; dispose it when done.
[<Sealed>]
type SecretServerClient(options: SecretServerOptions) =
    do
        if isNull options then
            nullArg (nameof options)

        OptionsValidation.validateOrThrow options

    let auth = Auth.create options
    let baseUri = Uri(options.Url.TrimEnd('/') + "/")
    let accessComment = options.AccessComment
    let http = new HttpClient(Auth.createHandler options baseUri, true)

    do
        http.Timeout <- options.Timeout
        // Secrets are small; never buffer an arbitrarily large (possibly hostile) response.
        http.MaxResponseContentBufferSize <- int64 (4 * 1024 * 1024)

    let parseSecret (secretId: int) (body: string) =
        try
            use doc = JsonDocument.Parse(body)
            let root = doc.RootElement

            let name =
                match root.TryGetProperty "name" with
                | true, p when p.ValueKind = JsonValueKind.String -> p.GetString()
                | _ -> ""

            let fields = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            let fileFields = HashSet<string>(StringComparer.OrdinalIgnoreCase)

            match root.TryGetProperty "items" with
            | true, items when items.ValueKind = JsonValueKind.Array ->
                for item in items.EnumerateArray() do
                    let str (n: string) =
                        match item.TryGetProperty n with
                        | true, p when p.ValueKind = JsonValueKind.String -> p.GetString()
                        | _ -> null

                    let isFile =
                        match item.TryGetProperty "isFile" with
                        | true, p when p.ValueKind = JsonValueKind.True -> true
                        | _ -> false

                    match str "slug" with
                    | null
                    | "" -> ()
                    | slug when isFile -> fileFields.Add slug |> ignore
                    | slug -> fields[slug] <- (match str "itemValue" with null -> "" | v -> v)
            | _ -> ()

            Secret(secretId, name, ReadOnlyDictionary(fields), fileFields)
        with
        | :? SecretServerException -> reraise ()
        | ex ->
            raise (
                SecretServerException(
                    sprintf "Secret Server returned an unexpected response for secret %d." secretId,
                    Nullable secretId,
                    ex
                )
            )

    let getSecretAsync (secretId: int) (ct: CancellationToken) : Task<Secret> =
        task {
            if secretId <= 0 then
                raise (ArgumentOutOfRangeException(nameof secretId, "Secret IDs are positive numbers."))

            let query =
                if String.IsNullOrWhiteSpace accessComment then
                    ""
                else
                    "?autoComment=" + Uri.EscapeDataString accessComment

            let uri = Uri(baseUri, sprintf "%s/secrets/%d%s" auth.ApiPath secretId query)

            let send () =
                task {
                    let! token = auth.GetTokenAsync(http, ct)
                    let request = new HttpRequestMessage(HttpMethod.Get, uri)

                    if not (isNull token) then
                        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)

                    try
                        let! response = http.SendAsync(request, ct)
                        return struct (token, response)
                    finally
                        request.Dispose()
                }

            let sendWrapped () =
                task {
                    try
                        return! send ()
                    with ex ->
                        return rethrow (ClientErrors.translate secretId ct ex)
                }

            let! struct (usedToken, first) = sendWrapped ()

            // A cached token may have expired early; retry once with a fresh token. Only the token that was
            // rejected is discarded, so concurrent requests do not each fetch a new one.
            let! struct (_, response) =
                if first.StatusCode = HttpStatusCode.Unauthorized && not (isNull usedToken) then
                    first.Dispose()
                    auth.Invalidate usedToken
                    sendWrapped ()
                else
                    Task.FromResult(struct (usedToken, first))

            use response = response
            let! body = response.Content.ReadAsStringAsync(ct)

            if response.IsSuccessStatusCode then
                return parseSecret secretId body
            else
                return raise (ClientErrors.forStatus secretId response.StatusCode body accessComment)
        }

    /// Reads a secret with all its fields.
    member _.GetSecretAsync(secretId: int) : Task<Secret> =
        getSecretAsync secretId CancellationToken.None

    /// Reads a secret with all its fields.
    member _.GetSecretAsync(secretId: int, cancellationToken: CancellationToken) : Task<Secret> =
        getSecretAsync secretId cancellationToken

    /// Reads one field of a secret by its slug (e.g. <c>password</c>).
    member this.GetFieldAsync(secretId: int, fieldSlug: string) : Task<string> =
        this.GetFieldAsync(secretId, fieldSlug, CancellationToken.None)

    /// Reads one field of a secret by its slug (e.g. <c>password</c>).
    member _.GetFieldAsync(secretId: int, fieldSlug: string, cancellationToken: CancellationToken) : Task<string> =
        task {
            if String.IsNullOrWhiteSpace fieldSlug then
                raise (ArgumentException("A field slug is required.", nameof fieldSlug))

            let! secret = getSecretAsync secretId cancellationToken

            match secret.Fields.TryGetValue fieldSlug with
            | true, v -> return v
            | _ ->
                return
                    raise (
                        SecretNotFoundException(
                            sprintf
                                "Secret %d has no field '%s'. Available fields: %s."
                                secretId
                                fieldSlug
                                (String.Join(", ", secret.Fields.Keys)),
                            secretId
                        )
                    )
        }

    interface IDisposable with
        member _.Dispose() = http.Dispose()
