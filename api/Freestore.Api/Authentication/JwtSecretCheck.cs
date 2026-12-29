namespace Freestore.Api.Authentication;

/// <summary>
/// Refuses to start a host that signs login tokens with a key anyone can know. <c>Jwt:SecretKey</c> signs the
/// administrator's token, and appsettings.json ships a development value that is written in this repository, so
/// outside Development a host that still has it (or has none, or a short one) would let anyone who has read the
/// repository sign their own superadmin token.
/// <para>
/// Development is exempt, so <c>dotnet run</c> keeps working without setup. The Dockerfile sets Production, and
/// ASP.NET treats an unset environment as Production, so a deployment is checked unless it says otherwise.
/// </para>
/// </summary>
public static class JwtSecretCheck
{
    /// <summary>The value appsettings.json ships. A test keeps it equal to the file, so editing one without the other fails.</summary>
    public const string ShippedDevelopmentKey = "Freestore-Super-Secret-Key-For-Development-Only-Change-In-Production-Min32Chars";

    public const int MinimumLength = 32;

    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment())
        {
            return;
        }

        var secret = configuration["Jwt:SecretKey"];
        string? problem = null;

        if (string.IsNullOrWhiteSpace(secret))
        {
            problem = "is not set";
        }
        else if (secret == ShippedDevelopmentKey)
        {
            problem = "is the development value that ships in this repository";
        }
        else if (secret.Length < MinimumLength)
        {
            problem = $"is shorter than {MinimumLength} characters";
        }

        if (problem != null)
        {
            throw new InvalidOperationException(
                $"Jwt:SecretKey {problem}, and this host is not running in Development. It signs the login tokens, so anyone " +
                $"who knows it can act as an administrator. Set it to a random value of at least {MinimumLength} characters " +
                "(environment variable Jwt__SecretKey, for example from `openssl rand -base64 48`).");
        }
    }
}
