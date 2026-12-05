namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

/// Turns placeholders and explicit mappings into configuration key/value pairs.
module internal Resolver =

    /// At most this many secrets are requested from Secret Server at the same time.
    [<Literal>]
    let MaxConcurrentFetches = 4

    let private isOwnSection (key: string) =
        let name = SecretServerOptions.SectionName

        key.Equals(name, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)

    /// Why a single field could not be produced. `Tolerable` problems (the secret or field does not exist) may be
    /// skipped by optional placeholders and mappings; everything else (auth, permissions, network) always fails.
    type private Problem =
        | Tolerable of string
        | Fatal of string

    let private fieldProblem (secretId: int) (field: string) (secret: Secret) =
        if secret.FileFields.Contains field then
            Fatal(sprintf "Field '%s' of secret %d is a file attachment, which is not supported." field secretId)
        else
            Tolerable(
                sprintf
                    "Secret %d has no field '%s'. Available fields: %s."
                    secretId
                    field
                    (if secret.Fields.Count = 0 then "(none)" else String.Join(", ", secret.Fields.Keys))
            )

    let private fetchProblem (ex: exn) =
        match ex with
        | :? SecretNotFoundException -> Tolerable ex.Message
        | _ -> Fatal ex.Message

    /// Fetches each ID once, with bounded concurrency. Failures are captured per ID.
    let private fetchAll
        (fetch: int -> CancellationToken -> Task<Secret>)
        (ids: int list)
        (ct: CancellationToken)
        : Task<IDictionary<int, Result<Secret, exn>>> =
        task {
            use gate = new SemaphoreSlim(MaxConcurrentFetches)

            let one (id: int) : Task<int * Result<Secret, exn>> =
                task {
                    do! gate.WaitAsync(ct)

                    try
                        try
                            let! secret = fetch id ct
                            return id, Ok secret
                        with ex ->
                            match ex with
                            | :? OperationCanceledException when ct.IsCancellationRequested -> return rethrow ex
                            | _ -> return id, Error ex
                    finally
                        gate.Release() |> ignore
                }

            let! results = ids |> List.map one |> Task.WhenAll
            return dict results
        }

    let private refsOf (segments: Segment list) =
        segments
        |> List.choose (function
            | Ref r -> Some r
            | Literal _ -> None)

    /// Resolves everything. `upstream` is every key/value pair from the configuration sources registered before
    /// the provider. Returns the keys to override. Throws SecretServerException listing every problem at once.
    let resolveAsync
        (logger: ILogger)
        (fetch: int -> CancellationToken -> Task<Secret>)
        (upstream: KeyValuePair<string, string> seq)
        (mappings: SecretMapping seq)
        (ct: CancellationToken)
        : Task<Dictionary<string, string>> =
        task {
            let errors = ResizeArray<string>()
            let failedIds = HashSet<int>()
            let upstreamKeys = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            let placeholderValues = ResizeArray<string * Segment list>()

            let warn (message: string) (args: obj array) = logger.LogWarning(message, args)

            // 1. Find and parse placeholders. The provider's own settings section is never scanned.
            for kv in upstream do
                upstreamKeys.Add kv.Key |> ignore

                if not (isOwnSection kv.Key) && Placeholders.mentionsPlaceholder kv.Value then
                    match Placeholders.parse kv.Value with
                    | Ok segments -> placeholderValues.Add((kv.Key, segments))
                    | Error e -> errors.Add(sprintf "Configuration key '%s': %s." kv.Key e)

            if errors.Count > 0 then
                raise (SecretServerException("Invalid Secret Server placeholders:\n - " + String.Join("\n - ", errors)))

            let mappings = mappings |> Seq.filter (isNull >> not) |> List.ofSeq

            // 2. Explicit mappings first: they win, so any placeholder they override never needs fetching.
            let! mappingSecrets = fetchAll fetch (mappings |> List.map _.SecretId |> List.distinct) ct
            let mapped = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

            for m in mappings do
                let report (problem: Problem) =
                    match problem with
                    | Tolerable message when m.Optional ->
                        warn
                            "Optional Secret Server mapping for secret {SecretId} skipped: {Reason}"
                            [| box m.SecretId; box message |]
                    | Tolerable message
                    | Fatal message ->
                        failedIds.Add m.SecretId |> ignore
                        errors.Add(sprintf "Mapping for secret %d: %s" m.SecretId message)

                match mappingSecrets[m.SecretId] with
                | Error ex -> report (fetchProblem ex)
                | Ok secret ->
                    let assignments = ResizeArray<string * string>()
                    let explicitFields = HashSet<string>(StringComparer.OrdinalIgnoreCase)

                    if not (isNull m.Fields) then
                        for KeyValue(field, key) in m.Fields do
                            explicitFields.Add field |> ignore

                            match secret.Fields.TryGetValue field with
                            | true, v -> assignments.Add((key, v))
                            | _ -> report (fieldProblem m.SecretId field secret)

                    if not (String.IsNullOrWhiteSpace m.Prefix) then
                        let prefix = m.Prefix.TrimEnd(':')

                        for KeyValue(field, v) in secret.Fields do
                            if explicitFields.Contains field then
                                ()
                            elif field.Contains ":" then
                                // A slug with ':' would create keys outside "{Prefix}:{slug}".
                                warn
                                    "Skipped field {Field} of secret {SecretId}: its slug contains ':'"
                                    [| box field; box m.SecretId |]
                            else
                                assignments.Add((prefix + ":" + field, v))

                    for (key, v) in assignments do
                        if mapped.ContainsKey key then
                            warn
                                "Secret Server mapping for secret {SecretId} overrides key {Key} already set by another mapping"
                                [| box m.SecretId; box key |]
                        elif upstreamKeys.Contains key then
                            warn
                                "Secret Server mapping for secret {SecretId} overrides configuration key {Key}"
                                [| box m.SecretId; box key |]

                        mapped[key] <- v

            // 3. Placeholders whose key no mapping took over.
            let pending =
                placeholderValues
                |> Seq.filter (fun (key, _) -> not (mapped.ContainsKey key))
                |> List.ofSeq

            let placeholderIds =
                pending
                |> List.collect (fun (_, segments) -> refsOf segments |> List.map _.SecretId)
                |> List.distinct
                |> List.filter (fun id -> not (mappingSecrets.ContainsKey id))

            let! placeholderSecrets = fetchAll fetch placeholderIds ct

            let secretFor (id: int) =
                match mappingSecrets.TryGetValue id with
                | true, r -> r
                | _ -> placeholderSecrets[id]

            let result = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

            for (key, segments) in pending do
                let resolve (r: PlaceholderRef) =
                    let outcome =
                        match secretFor r.SecretId with
                        | Error ex -> Error(fetchProblem ex)
                        | Ok secret ->
                            match secret.Fields.TryGetValue r.Field with
                            | true, v -> Ok v
                            | _ -> Error(fieldProblem r.SecretId r.Field secret)

                    match outcome with
                    | Ok v -> v
                    | Error(Tolerable message) when r.Optional ->
                        warn
                            "Optional Secret Server placeholder for secret {SecretId} field {Field} in key {Key} resolved to empty: {Reason}"
                            [| box r.SecretId; box r.Field; box key; box message |]

                        ""
                    | Error(Tolerable message)
                    | Error(Fatal message) ->
                        failedIds.Add r.SecretId |> ignore
                        errors.Add(sprintf "Configuration key '%s': %s" key message)
                        ""

                result[key] <- Placeholders.render resolve segments

            for KeyValue(key, v) in mapped do
                result[key] <- v

            if errors.Count > 0 then
                let single =
                    if failedIds.Count = 1 then
                        Nullable(Seq.head failedIds)
                    else
                        Nullable()

                raise (
                    SecretServerException(
                        "Failed to resolve secrets from Secret Server:\n - " + String.Join("\n - ", errors),
                        single,
                        null
                    )
                )

            return result
        }
