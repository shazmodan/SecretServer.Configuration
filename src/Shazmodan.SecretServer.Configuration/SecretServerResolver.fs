namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Collections.ObjectModel
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions

/// <summary>
/// Resolves <c>${secretserver:&lt;id&gt;:&lt;field&gt;}</c> placeholders and explicit mappings without
/// <c>AddSecretServer</c>, using the same rules as the configuration provider.
/// Create one per application and reuse it (it caches its access token); dispose it when done.
/// </summary>
/// <remarks>
/// Only resolve trusted text, including every value of a key/value set or configuration. Any placeholder in the input is resolved for any secret the account can read, so text an
/// outside party can influence could be used to read secrets. Don't show <see cref="SecretServerException"/> messages
/// to untrusted callers (they list secret IDs and field names). Key/value results contain every input key, including
/// any credentials passed in; treat them as secret.
/// </remarks>
[<Sealed>]
type SecretServerResolver(options: SecretServerOptions) =
    do
        if isNull options then
            nullArg (nameof options)

    // Created before the client, so a throwing logger factory can't leak the client's HttpClient.
    let logger: ILogger =
        match options.LoggerFactory with
        | null -> NullLogger.Instance
        | factory -> factory.CreateLogger("Shazmodan.SecretServer.Configuration")

    // The client validates the options and throws SecretServerException when they're invalid.
    let client = new SecretServerClient(options)

    let fetch (id: int) (ct: CancellationToken) = client.GetSecretAsync(id, ct)

    /// Stands in for a configuration key in error messages about a single string.
    [<Literal>]
    let InputKey = "(input string)"

    let resolveString (value: string) (ct: CancellationToken) : Task<string> =
        if isNull value then
            nullArg (nameof value)

        if not (Placeholders.mentionsPlaceholder value) then
            Task.FromResult value
        else
            task {
                let! resolved = Resolver.resolveAsync logger fetch [ KeyValuePair(InputKey, value) ] [] ct
                return resolved[InputKey]
            }

    let resolveSet (values: KeyValuePair<string, string> list) (ct: CancellationToken) =
        task {
            let! overrides = Resolver.resolveAsync logger fetch values options.Secrets ct
            let result = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)

            for kv in values do
                result[kv.Key] <- kv.Value

            for kv in overrides do
                result[kv.Key] <- kv.Value

            return ReadOnlyDictionary(result) :> IReadOnlyDictionary<string, string>
        }

    let nonNull (values: KeyValuePair<string, string> seq) =
        values |> Seq.filter (fun kv -> not (isNull kv.Key) && not (isNull kv.Value)) |> List.ofSeq

    /// Returns the string with every placeholder replaced. Explicit mappings don't apply to a single string.
    member _.ResolveAsync(value: string) : Task<string> = resolveString value CancellationToken.None

    /// Returns the string with every placeholder replaced. Explicit mappings don't apply to a single string.
    member _.ResolveAsync(value: string, cancellationToken: CancellationToken) : Task<string> =
        resolveString value cancellationToken

    /// Returns the complete set: every input key with placeholders replaced, plus keys from explicit mappings
    /// (which win). Keys are case-insensitive; entries with null values are dropped.
    member this.ResolveAsync(values: IEnumerable<KeyValuePair<string, string>>) : Task<IReadOnlyDictionary<string, string>> =
        this.ResolveAsync(values, CancellationToken.None)

    /// Returns the complete set: every input key with placeholders replaced, plus keys from explicit mappings
    /// (which win). Keys are case-insensitive; entries with null values are dropped.
    member _.ResolveAsync
        (values: IEnumerable<KeyValuePair<string, string>>, cancellationToken: CancellationToken)
        : Task<IReadOnlyDictionary<string, string>> =
        if isNull values then
            nullArg (nameof values)

        resolveSet (nonNull values) cancellationToken

    /// Same as the key/value overload, reading every value from the configuration.
    member this.ResolveAsync(configuration: IConfiguration) : Task<IReadOnlyDictionary<string, string>> =
        this.ResolveAsync(configuration, CancellationToken.None)

    /// Same as the key/value overload, reading every value from the configuration.
    member _.ResolveAsync
        (configuration: IConfiguration, cancellationToken: CancellationToken)
        : Task<IReadOnlyDictionary<string, string>> =
        if isNull configuration then
            nullArg (nameof configuration)

        resolveSet (nonNull (configuration.AsEnumerable())) cancellationToken

    interface IDisposable with
        member _.Dispose() = (client :> IDisposable).Dispose()
