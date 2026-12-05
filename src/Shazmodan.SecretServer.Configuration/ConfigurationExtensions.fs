namespace Microsoft.Extensions.Configuration

open System
open System.Runtime.CompilerServices
open Shazmodan.SecretServer.Configuration

/// Extension methods for adding Secret Server to configuration.
[<Extension; AbstractClass; Sealed>]
type SecretServerConfigurationExtensions =

    /// <summary>
    /// Resolves <c>${secretserver:&lt;id&gt;:&lt;field&gt;}</c> placeholders, and the explicit mappings in
    /// <c>SecretServer:Secrets</c>, using Secret Server. Settings are read from the <c>SecretServer</c> section of the
    /// configuration sources registered <b>before</b> this call, so call it last.
    /// </summary>
    [<Extension>]
    static member AddSecretServer(builder: IConfigurationBuilder) : IConfigurationBuilder =
        if isNull builder then
            nullArg (nameof builder)

        builder.Add(SecretServerConfigurationSource(null))

    /// <summary>
    /// Same as <see cref="AddSecretServer(IConfigurationBuilder)"/>, and then lets code adjust the settings
    /// read from configuration (values set in code win).
    /// </summary>
    [<Extension>]
    static member AddSecretServer(builder: IConfigurationBuilder, configure: Action<SecretServerOptions>) : IConfigurationBuilder =
        if isNull builder then
            nullArg (nameof builder)

        if isNull configure then
            nullArg (nameof configure)

        builder.Add(SecretServerConfigurationSource(configure))
