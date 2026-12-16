using System.Text.RegularExpressions;

namespace Listen.Api.Domain;

public static partial class UsernameRules
{
    public const int MinimumLength = 3;
    public const int MaximumLength = 40;

    private static readonly Regex Pattern = new(
        @"^[a-z0-9][a-z0-9_]{1,38}[a-z0-9]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string Normalize(string username) => username.ToLowerInvariant();

    public static bool IsValid(string username) =>
        username.Length is >= MinimumLength and <= MaximumLength &&
        Pattern.IsMatch(username);

    public static string ForUserId(Guid userId) => $"user_{userId:N}";
}
