using LogisysOrgConverter.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LogisysOrgConverter.Notifications;

public sealed record CreatedNoticeSummary(int Sent, int Failed, string Message);

/// <summary>
/// Announces each organisation created in a run to a fixed list of people, one mail per
/// organisation, sent from Email:FromAddress. Runs at the end of the Softlink pipeline so the
/// announcement only goes out once COD, Notes, G/L and GSTIN have been attempted.
/// A row is marked only when its mail actually leaves, so a failure is retried on the next run.
/// </summary>
public sealed class OrganisationCreatedNotifier
{
    private readonly AppDbContext _db;
    private readonly MailDelivery _delivery;
    private readonly CreatedNoticeOptions _options;
    private readonly ILogger<OrganisationCreatedNotifier> _logger;

    public OrganisationCreatedNotifier(
        AppDbContext db,
        MailDelivery delivery,
        IOptions<CreatedNoticeOptions> options,
        ILogger<OrganisationCreatedNotifier> logger)
    {
        _db = db;
        _delivery = delivery;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<CreatedNoticeSummary> NotifyAsync(Guid runId, CancellationToken cancellationToken)
    {
        var recipients = Recipients();
        if (!_options.Enabled)
        {
            return new CreatedNoticeSummary(0, 0, "Created-organisation notice is switched off.");
        }

        if (recipients.Count == 0)
        {
            _logger.LogWarning("CreatedNotice:Recipients is empty; no creation notice was sent.");
            return new CreatedNoticeSummary(0, 0, "Created-organisation notice has no recipients.");
        }

        var rows = await _db.RunRows
            .Where(row => row.RunId == runId
                && row.ImportStatus == ImportStatuses.Created
                && row.CreatedNoticeSentAtUtc == null)
            .OrderBy(row => row.SourceRowNumber)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return new CreatedNoticeSummary(0, 0, "No newly created organisations to announce.");
        }

        var sent = 0;
        var failed = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = (row.OrganisationName ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                continue;
            }

            var draft = new EmailDraft(
                recipients[0],
                RecipientName: null,
                Subject: (_options.SubjectPrefix + name).Trim(),
                Body: $"This organization \"{name}\" has been successfully created."
                    + Environment.NewLine + Environment.NewLine
                    + "Thanks and regards",
                Organisations: [],
                AlsoTo: recipients.Skip(1).ToList());

            var result = await _delivery.SendAsync(draft, cancellationToken);
            if (result.Succeeded)
            {
                sent++;
                row.CreatedNoticeSentAtUtc = DateTime.UtcNow;
                row.CreatedNoticeStatus = "Sent (" + result.Delivery + ")";
                _logger.LogInformation(
                    "Creation notice for {Organisation} sent to {Recipients} via {Delivery}.",
                    name, string.Join(", ", recipients), result.Delivery);
            }
            else
            {
                failed++;
                // Leave CreatedNoticeSentAtUtc null so the next run tries this one again.
                row.CreatedNoticeStatus = "Failed: " + (result.Error ?? "unknown error");
                _logger.LogWarning(
                    "Creation notice for {Organisation} failed via {Delivery}: {Error}",
                    name, result.Delivery, result.Error);
            }

            await _db.SaveChangesAsync(cancellationToken);
        }

        return new CreatedNoticeSummary(
            sent, failed,
            $"Creation notice: {sent} sent, {failed} failed (of {rows.Count}).");
    }

    private List<string> Recipients() =>
        (_options.Recipients ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
