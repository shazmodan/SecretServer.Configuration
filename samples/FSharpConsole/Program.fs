open System
open Microsoft.Extensions.Configuration
open Shazmodan.SecretServer.Configuration

[<EntryPoint>]
let main _ =
    let config =
        ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json")
            .AddEnvironmentVariables()
            // Last: resolves placeholders from the JSON file and environment variables above.
            .AddSecretServer(fun options -> options.AccessComment <- "Read by FSharpConsole sample")
            .Build()

    let connectionString = config.GetConnectionString "Main"
    printfn "Connection string resolved: %b" (not (connectionString.Contains "${secretserver"))

    // For on-demand lookups, use the client directly.
    use client = new SecretServerClient(SecretServerOptions.FromConfiguration(config.GetSection "SecretServer"))
    let apiKey = client.GetFieldAsync(77, "api-key").GetAwaiter().GetResult()
    printfn "Fetched an API key of length %d" apiKey.Length

    // Without AddSecretServer: resolve placeholders in any string with the same rules.
    use resolver = new SecretServerResolver(SecretServerOptions.FromConfiguration(config.GetSection "SecretServer"))

    let reportingConnection =
        resolver.ResolveAsync("Server=reports;User Id=${secretserver:1234:username};Password=${secretserver:1234:password};")
        |> Async.AwaitTask
        |> Async.RunSynchronously

    printfn "Reporting connection string resolved: %b" (not (reportingConnection.Contains "${secretserver"))
    0
