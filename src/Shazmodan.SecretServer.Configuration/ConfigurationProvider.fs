namespace Shazmodan.SecretServer.Configuration

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Logging.Abstractions

/// Loads secrets into configuration. Reads its settings and placeholders from the sources registered before it.
[<Sealed>]
type internal SecretServerConfigurationProvider
    (buildUpstream: unit -> IConfigurationRoot, configure: Action<SecretServerOptions>) =
    inherit ConfigurationProvider()

    let sync = obj ()
    let mutable client: SecretServerClient option = None
    let mutable logger: ILogger = NullLogger.Instance
    let mutable timer: Timer = null
    let mutable reloadInterval = Nullable<TimeSpan>()
    let mutable reloading = 0
    let mutable disposed = false

    let readOptions (upstream: IConfiguration) =
        let o = SecretServerOptions.FromConfiguration(upstream.GetSection SecretServerOptions.SectionName)

        if not (isNull configure) then
            configure.Invoke o

        o

    /// Reads upstream config, resolves secrets and returns the new data.
    let resolveAsync (ct: CancellationToken) : Task<Dictionary<string, string>> =
        task {
            let upstream = buildUpstream ()

            try
                let options = readOptions upstream

                // The client (HTTP connection and token cache) is created once, from the first settings read.
                if client.IsNone then
                    OptionsValidation.validateOrThrow options
                    client <- Some(new SecretServerClient(options))
                    reloadInterval <- options.ReloadInterval

                    if not (isNull options.LoggerFactory) then
                        logger <- options.LoggerFactory.CreateLogger("Shazmodan.SecretServer.Configuration")
                else
                    // Mappings are re-read on reload; validate them again.
                    OptionsValidation.validateOrThrow options

                let pairs =
                    upstream.AsEnumerable()
                    |> Seq.filter (fun kv -> not (isNull kv.Value))
                    |> List.ofSeq

                let c = client.Value

                return!
                    Resolver.resolveAsync logger (fun id token -> c.GetSecretAsync(id, token)) pairs options.Secrets ct
            finally
                match upstream with
                | :? IDisposable as d -> d.Dispose()
                | _ -> ()
        }

    let toData (d: Dictionary<string, string>) : IDictionary<string, string> =
        Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase) :> IDictionary<string, string>

    let sameData (a: IDictionary<string, string>) (b: IDictionary<string, string>) =
        a.Count = b.Count
        && a
           |> Seq.forall (fun kv ->
               match b.TryGetValue kv.Key with
               | true, v -> String.Equals(v, kv.Value, StringComparison.Ordinal)
               | _ -> false)

    member private this.ReloadTick() =
        if Interlocked.Exchange(&reloading, 1) = 0 then
            task {
                try
                    try
                        let! data = resolveAsync CancellationToken.None
                        let fresh = toData data

                        if not (sameData fresh this.CurrentData) then
                            this.ReplaceData fresh
                    with ex ->
                        logger.LogWarning(
                            "Reloading secrets from Secret Server failed; keeping the last good values. {Reason}",
                            ex.Message
                        )
                finally
                    Interlocked.Exchange(&reloading, 0) |> ignore
            }
            |> ignore

    member private this.CurrentData: IDictionary<string, string> = this.Data
    /// Swaps in new data and notifies change-token listeners (IOptionsMonitor etc.).
    member private this.ReplaceData(d: IDictionary<string, string>) =
        this.Data <- d
        this.OnReload()

    /// Fetches secrets. Called by the configuration system; blocks until done, and throws on failure.
    override this.Load() =
        let data =
            Task.Run<Dictionary<string, string>>(fun () -> resolveAsync CancellationToken.None).GetAwaiter().GetResult()

        this.Data <- toData data

        lock sync (fun () ->
            if isNull timer && not disposed && reloadInterval.HasValue then
                let interval = reloadInterval.Value
                timer <- new Timer((fun _ -> this.ReloadTick()), null, interval, interval))

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () ->
                disposed <- true

                if not (isNull timer) then
                    timer.Dispose()
                    timer <- null)

            client |> Option.iter (fun c -> (c :> IDisposable).Dispose())

/// Configuration source for Secret Server. Added by <c>AddSecretServer</c>.
[<Sealed>]
type internal SecretServerConfigurationSource(configure: Action<SecretServerOptions>) =
    interface IConfigurationSource with
        member this.Build(builder: IConfigurationBuilder) =
            // Only sources registered before this one are visible to it.
            let earlier =
                builder.Sources
                |> Seq.takeWhile (fun s -> not (obj.ReferenceEquals(s, this)))
                |> Seq.filter (fun s -> not (s :? SecretServerConfigurationSource))
                |> List.ofSeq

            let properties = builder.Properties |> Seq.map (fun kv -> kv.Key, kv.Value) |> List.ofSeq

            let buildUpstream () =
                let b = ConfigurationBuilder()

                for (k, v) in properties do
                    b.Properties[k] <- v

                for s in earlier do
                    b.Add s |> ignore

                b.Build()

            new SecretServerConfigurationProvider(buildUpstream, configure) :> IConfigurationProvider
