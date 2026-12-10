using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Listen.Api.Infrastructure.Security;

public sealed record ValidatedJwtConfig(
    string Secret,
    string Issuer,
    string Audience,
    SymmetricSecurityKey SigningKey,
    SigningCredentials SigningCredentials
);

public static class JwtConfiguration
{
    public const int MinimumSecretLength = 32;
    public const string DefaultIssuer = "Listen.Api";
    public const string DefaultAudience = "Listen.Clients";

    public static ValidatedJwtConfig LoadAndValidate(IConfiguration configuration)
    {
        var secret = configuration["Auth:JwtSecret"];
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim().Length < MinimumSecretLength)
        {
            throw new InvalidOperationException(
                $"Configuração inválida ou ausente: 'Auth:JwtSecret' (ou variável de ambiente 'Auth__JwtSecret') deve ter pelo menos {MinimumSecretLength} caracteres.");
        }

        var normalizedSecret = secret.Trim();
        var issuer = string.IsNullOrWhiteSpace(configuration["Auth:Issuer"])
            ? DefaultIssuer
            : configuration["Auth:Issuer"]!.Trim();
        var audience = string.IsNullOrWhiteSpace(configuration["Auth:Audience"])
            ? DefaultAudience
            : configuration["Auth:Audience"]!.Trim();

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(normalizedSecret));
        var signingCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        return new ValidatedJwtConfig(
            normalizedSecret,
            issuer,
            audience,
            signingKey,
            signingCredentials
        );
    }
}
