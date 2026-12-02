namespace AvantRD.Web.Services;

public sealed class AdminOptions
{
    public const string SectionName = "Admin";

    public string Username { get; set; } = "";

    // Format: PBKDF2-SHA256$<iterations>$<salt base64>$<hash base64>
    public string PasswordHash { get; set; } = "";
}
