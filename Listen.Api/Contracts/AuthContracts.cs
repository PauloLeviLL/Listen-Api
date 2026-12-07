namespace Listen.Api.Contracts;

public record RegisterRequest(string Name, string Email, string Password);

public record LoginRequest(string Email, string Password);

public record GoogleLoginRequest(string IdToken);

public record UserProfileResponse(
    Guid Id,
    string Name,
    string Email,
    string? AvatarUrl,
    bool HasGoogleLinked
);

public record AuthResponse(
    string AccessToken,
    DateTime ExpiresAtUtc,
    UserProfileResponse User
);