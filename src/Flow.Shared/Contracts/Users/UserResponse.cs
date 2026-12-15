namespace Flow.Shared.Contracts.Users;

/// <summary>Role и Status — из Flow.Api (не из токена); IsActive = Status != Deactivated, оставлен для совместимости.</summary>
public sealed record UserResponse(
    Guid Id,
    string Username,
    string Email,
    string FirstName,
    string LastName,
    string FullName,
    string? AvatarUrl,
    string? JobTitle,
    string? Bio,
    string? PhoneNumber,
    IReadOnlyList<UserLinkResponse> Links,
    bool IsActive,
    DateTime CreatedAt,
    UserRole Role,
    UserStatus Status,
    DateTime? StatusChangedAt)
{
    /// <summary>Только при создании с включённой почтой. true означает, что SMTP принял приглашение.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? InvitationSent { get; init; }
}
