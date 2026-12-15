
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Google.Apis.Auth;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public class AuthService(
    ListenDbContext db,
    IConfiguration configuration,
    ValidatedJwtConfig jwtConfig)
{
    private static readonly EmailAddressAttribute EmailValidator = new();

    public async Task<(AuthResponse? Response, string? Error)> RegisterAsync(
        RegisterRequest? request,
        CancellationToken ct)
    {
        if (request is null)
            return (null, "Dados de cadastro não informados.");

        var name = request.ResolvedName.Trim();
        var email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
        var password = request.Password ?? string.Empty;
        var userId = Guid.NewGuid();
        var username = string.IsNullOrWhiteSpace(request.Username)
            ? UsernameRules.ForUserId(userId)
            : UsernameRules.Normalize(request.Username.Trim());

        if (string.IsNullOrWhiteSpace(name) || name.Length < 2)
            return (null, "Informe um nome com pelo menos 2 caracteres.");

        if (name.Length > 120)
            return (null, "O nome pode ter no máximo 120 caracteres.");

        if (!UsernameRules.IsValid(username))
            return (null, "O username deve ter de 3 a 40 caracteres, começar e terminar com letra ou número e conter apenas letras, números ou _.");

        if (!IsValidEmail(email))
            return (null, "Informe um endereço de e-mail válido.");

        var passwordError = ValidatePassword(password);

        if (passwordError is not null)
            return (null, passwordError);

        if (request.ConfirmPassword is not null &&
            !string.Equals(password, request.ConfirmPassword, StringComparison.Ordinal))
        {
            return (null, "A confirmação de senha não confere.");
        }

        var exists = await db.Users.AnyAsync(u => u.Email == email, ct);

        if (exists)
            return (null, "Já existe uma conta cadastrada com este e-mail.");

        if (await db.Users.AnyAsync(u => u.Username == username, ct))
            return (null, "Este username já está em uso.");

        var user = new User
        {
            Id = userId,
            Username = username,
            Name = name,
            Email = email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password)
        };

        db.Users.Add(user);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return (null, "O e-mail ou username já está em uso.");
        }

        return (CreateAuthResponse(user), null);
    }

    public async Task<(AuthResponse? Response, string? Error)> LoginAsync(
        LoginRequest? request,
        CancellationToken ct)
    {
        if (request is null)
            return (null, "Informe seu e-mail e senha.");

        var email = (request.Email ?? string.Empty).Trim().ToLowerInvariant();
        var password = request.Password ?? string.Empty;

        if (!IsValidEmail(email) || string.IsNullOrWhiteSpace(password))
            return (null, "Informe um e-mail e uma senha válidos.");

        var user = await db.Users.FirstOrDefaultAsync(
            u => u.Email == email,
            ct);

        if (user is null)
            return (null, "E-mail ou senha inválidos.");

        if (string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            return !string.IsNullOrWhiteSpace(user.GoogleSubjectId)
                ? (null, "Esta conta foi criada com o Google. Entre usando o botão Continuar com Google.")
                : (null, "E-mail ou senha inválidos.");
        }

        var validPassword = BCrypt.Net.BCrypt.Verify(
            password,
            user.PasswordHash);

        if (!validPassword)
            return (null, "E-mail ou senha inválidos.");

        return (CreateAuthResponse(user), null);
    }

    public async Task<(AuthResponse? Response, string? Error)> LoginWithGoogleAsync(
        GoogleLoginRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.IdToken))
            return (null, "Token do Google não informado.");

        var clientId = configuration["Auth:GoogleClientId"];

        if (string.IsNullOrWhiteSpace(clientId))
            return (null, "Auth:GoogleClientId não configurado na API.");

        GoogleJsonWebSignature.Payload payload;

        try
        {
            var settings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = [clientId]
            };

            payload = await GoogleJsonWebSignature.ValidateAsync(
                request.IdToken,
                settings);
        }
        catch
        {
            return (null, "Token do Google inválido ou expirado.");
        }

        if (string.IsNullOrWhiteSpace(payload.Subject) ||
            string.IsNullOrWhiteSpace(payload.Email))
        {
            return (null, "O Google não retornou os dados necessários para autenticação.");
        }

        var email = payload.Email.Trim().ToLowerInvariant();

        if (!IsValidEmail(email))
            return (null, "O Google retornou um endereço de e-mail inválido.");

        var user = await db.Users.FirstOrDefaultAsync(
            u => u.GoogleSubjectId == payload.Subject || u.Email == email,
            ct);

        if (user is null)
        {
            user = new User
            {
                Username = UsernameRules.ForUserId(Guid.NewGuid()),
                Name = string.IsNullOrWhiteSpace(payload.Name)
                    ? email.Split('@')[0]
                    : payload.Name.Trim(),
                Email = email,
                GoogleSubjectId = payload.Subject,
                AvatarUrl = payload.Picture
            };

            db.Users.Add(user);
        }
        else
        {
            user.GoogleSubjectId ??= payload.Subject;

            if (string.IsNullOrWhiteSpace(user.AvatarUrl) &&
                !string.IsNullOrWhiteSpace(payload.Picture))
            {
                user.AvatarUrl = payload.Picture;
            }
        }

        await db.SaveChangesAsync(ct);

        return (CreateAuthResponse(user), null);
    }

    public async Task<UserProfileResponse?> GetProfileAsync(
        Guid userId,
        CancellationToken ct)
    {
        var user = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        return user is null ? null : MapProfile(user);
    }

    private static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 200)
            return false;

        var atIndex = email.IndexOf('@');

        if (atIndex <= 0 || atIndex != email.LastIndexOf('@'))
            return false;

        var domain = email[(atIndex + 1)..];

        if (!domain.Contains('.') ||
            domain.StartsWith('.') ||
            domain.EndsWith('.'))
        {
            return false;
        }

        return EmailValidator.IsValid(email);
    }

    private static string? ValidatePassword(string password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
            return "A senha deve ter pelo menos 6 caracteres.";

        if (password.Length > 128)
            return "A senha deve ter no máximo 128 caracteres.";

        if (!password.Any(char.IsLetter) ||
            !password.Any(char.IsDigit))
        {
            return "A senha deve conter pelo menos uma letra e um número.";
        }

        return null;
    }

    private AuthResponse CreateAuthResponse(User user)
    {
        var expiresAt = DateTime.UtcNow.AddDays(30);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, user.Email),
            new Claim(ClaimTypes.Name, user.Name)
        };

        var token = new JwtSecurityToken(
            issuer: jwtConfig.Issuer,
            audience: jwtConfig.Audience,
            claims: claims,
            expires: expiresAt,
            signingCredentials: jwtConfig.SigningCredentials);

        var encodedToken = new JwtSecurityTokenHandler()
            .WriteToken(token);

        return new AuthResponse(
            encodedToken,
            expiresAt,
            MapProfile(user));
    }

    private static UserProfileResponse MapProfile(User user) =>
        new(
            user.Id,
            user.Username,
            user.Name,
            user.Name,
            user.Email,
            user.AvatarUrl,
            !string.IsNullOrWhiteSpace(user.GoogleSubjectId),
            !string.IsNullOrWhiteSpace(user.PasswordHash));
}
