namespace Commerce.Domain.Users;

public enum UserRole
{
    Admin,
    Customer
}

public sealed class UserAccount
{
    public Guid Id { get; init; }
    public required string Username { get; init; }
    public string PasswordHash { get; set; } = string.Empty;
    public UserRole Role { get; init; }
    public bool IsActive { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    public static string? NormalizeUsername(string? username)
    {
        var trimmed = username?.Trim();
        if (trimmed is null || trimmed.Length is < 1 or > 64)
        {
            return null;
        }

        foreach (var character in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
            {
                return null;
            }
        }

        return trimmed.ToLowerInvariant();
    }
}
