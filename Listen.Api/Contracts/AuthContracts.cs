using System.Text.Json.Serialization;

namespace Listen.Api.Contracts;

public sealed record RegisterRequest(
    string? Name,
    string? DisplayName,
    string? Email,
    string? Password,
    string? ConfirmPassword,
    string? Username = null
)
{
    [JsonIgnore]
    public string ResolvedName =>
        !string.IsNullOrWhiteSpace(Name) ? Name : (DisplayName ?? string.Empty);
}

public sealed record LoginRequest(
    string? Email,
    string? Password
);

public sealed record GoogleLoginRequest(string IdToken);

public sealed record UserProfileResponse(
    Guid Id,
    string Username,
    string Name,
    string DisplayName,
    string Email,
    string? AvatarUrl,
    bool HasGoogleLinked,
    bool HasPassword
);

public sealed record AuthResponse(
    string AccessToken,
    DateTime ExpiresAtUtc,
    UserProfileResponse User
);
