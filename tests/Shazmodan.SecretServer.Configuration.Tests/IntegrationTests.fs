/// Tests against a real Secret Server. They run only when SECRETSERVER_TEST_URL and SECRETSERVER_TEST_SECRET_ID
/// are set; otherwise they are skipped. See CONTRIBUTING.md for the variables.
module IntegrationTests

open System
open System.Collections.Generic
open Microsoft.Extensions.Configuration
open Xunit

let private env name =
    match Environment.GetEnvironmentVariable name with
    | null
    | "" -> None
    | v -> Some v

let private settings () =
    match env "SECRETSERVER_TEST_URL", env "SECRETSERVER_TEST_SECRET_ID" with
    | Some url, Some secretId ->
        let pairs =
            [ "SecretServer:Url", Some url
              "SecretServer:Auth:Type", env "SECRETSERVER_TEST_AUTH_TYPE" |> Option.orElse (Some "Password")
              "SecretServer:Auth:Username", env "SECRETSERVER_TEST_USERNAME"
              "SecretServer:Auth:Password", env "SECRETSERVER_TEST_PASSWORD"
              "SecretServer:Auth:Domain", env "SECRETSERVER_TEST_DOMAIN"
              "SecretServer:Auth:PlatformUrl", env "SECRETSERVER_TEST_PLATFORM_URL"
              "SecretServer:Auth:ClientId", env "SECRETSERVER_TEST_CLIENT_ID"
              "SecretServer:Auth:ClientSecret", env "SECRETSERVER_TEST_CLIENT_SECRET"
              "SecretServer:AccessComment", env "SECRETSERVER_TEST_ACCESS_COMMENT" ]
            |> List.choose (fun (k, v) -> v |> Option.map (fun v -> KeyValuePair(k, v)))

        Some(pairs, int secretId, env "SECRETSERVER_TEST_FIELD" |> Option.defaultValue "password")
    | _ -> None

[<Fact>]
let ``resolves a placeholder from a real Secret Server`` () =
    match settings () with
    | None -> Assert.Skip "Set SECRETSERVER_TEST_URL and SECRETSERVER_TEST_SECRET_ID to run integration tests."
    | Some(pairs, secretId, field) ->
        let config =
            ConfigurationBuilder()
                .AddInMemoryCollection(pairs @ [ KeyValuePair("Probe", sprintf "${secretserver:%d:%s}" secretId field) ])
                .AddSecretServer()
                .Build()

        Assert.False(String.IsNullOrEmpty config["Probe"], "the field resolved to an empty value")
