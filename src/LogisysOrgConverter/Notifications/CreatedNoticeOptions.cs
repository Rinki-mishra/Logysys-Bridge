namespace LogisysOrgConverter.Notifications;

/// <summary>
/// The fixed-recipient "organisation created" announcement. Separate from the requester email
/// in <see cref="EmailOptions"/>, which still goes to whoever raised the form.
/// </summary>
public sealed class CreatedNoticeOptions
{
    public const string Section = "CreatedNotice";

    public bool Enabled { get; set; } = true;

    /// <summary>Comma or semicolon separated. All are addressed on the same mail.</summary>
    public string Recipients { get; set; } = string.Empty;

    public string SubjectPrefix { get; set; } = "Organisation created: ";
}
