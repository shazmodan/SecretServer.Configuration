var builder = WebApplication.CreateBuilder(args);

// Optional: see the provider's warnings (e.g. a mapping overriding a key) during startup.
using var startupLogging = LoggerFactory.Create(logging => logging.AddConsole());

// Call this LAST. It resolves ${secretserver:...} placeholders found in every configuration source added
// before it (appsettings.json, appsettings.{Environment}.json, user-secrets, environment variables, command line).
builder.Configuration.AddSecretServer(options => options.LoggerFactory = startupLogging);

builder.Services.Configure<SmtpSettings>(builder.Configuration.GetSection("Smtp"));

var app = builder.Build();

// Never return real secrets from an endpoint; this only shows that resolution happened.
app.MapGet("/", (IConfiguration config) => new
{
    ConnectionStringResolved = !config.GetConnectionString("Main")!.Contains("${secretserver"),
    SmtpHost = config["Smtp:Host"],
});

app.Run();

public sealed class SmtpSettings
{
    public string Host { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}
