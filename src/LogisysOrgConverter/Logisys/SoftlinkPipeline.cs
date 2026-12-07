using LogisysOrgConverter.Data;
using LogisysOrgConverter.Notifications;

namespace LogisysOrgConverter.Logisys;

public sealed record SoftlinkPipelineSummary(
    string Message,
    OrgImportSummary? Import,
    ImportLogSummary? IndiaCreated,
    ImportLogSummary? OverseasCreated,
    SoftlinkFinishSummary? Finish,
    LedgerLinkSummary? Ledger);

/// <summary>
/// Phase A orchestrator: runs the same Softlink steps as the run-page buttons, in order.
/// Does not change upload / Created / COD / Notes / G/L logic. Address-update branches run after Finish.
/// </summary>
public sealed class SoftlinkPipeline
{
    private readonly OrganisationImportUploader _import;
    private readonly NotificationStore _notifications;
    private readonly SoftlinkOrganisationFinisher _finish;
    private readonly OrganisationAddressUpdater _address;
    private readonly OrganisationLedgerLinker _ledger;
    private readonly OrganisationGstinVerifier _gstin;
    private readonly OrganisationCreatedNotifier _createdNotice;

    public SoftlinkPipeline(
        OrganisationImportUploader import,
        NotificationStore notifications,
        SoftlinkOrganisationFinisher finish,
        OrganisationAddressUpdater address,
        OrganisationLedgerLinker ledger,
        OrganisationGstinVerifier gstin,
        OrganisationCreatedNotifier createdNotice)
    {
        _import = import;
        _notifications = notifications;
        _finish = finish;
        _address = address;
        _ledger = ledger;
        _gstin = gstin;
        _createdNotice = createdNotice;
    }

    /// <summary>
    /// Same order as manual Softlink work today:
    /// Upload Organisations → Mark all created (India, then Overseas, no error log)
    /// → Finish (COD + Notes) → address-update branches → Link India G/L.
    /// Emails are not sent here (same as not clicking Send emails).
    /// </summary>
    public async Task<SoftlinkPipelineSummary> RunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var import = await _import.UploadAsync(runId, cancellationToken);

        // Same as run page "Mark all created" with no Softlink error log (logText null).
        ImportLogSummary? indiaCreated = null;
        ImportLogSummary? overseasCreated = null;
        if (import.IndiaUploaded)
        {
            indiaCreated = await _notifications.ApplyImportResultAsync(
                runId, RowTemplates.India, logText: null, cancellationToken);
        }

        if (import.OverseasUploaded)
        {
            overseasCreated = await _notifications.ApplyImportResultAsync(
                runId, RowTemplates.Overseas, logText: null, cancellationToken);
        }

        var finish = await _finish.FinishAsync(runId, onlyName: null, cancellationToken);
        // Existing organisations only. New-org create, COD, Notes and G/L are unchanged.
        var address = await _address.ApplyAsync(runId, cancellationToken);
        var ledger = await _ledger.LinkAsync(runId, onlyName: null, cancellationToken);

        // Softlink Reg tab: verify the GSTIN the Excel import wrote, and clear it when it does
        // not come back valid. Only organisations created in this run are touched.
        var gstin = await _gstin.VerifyAsync(runId, onlyName: null, cancellationToken);

        // Last: announce each organisation created in this run, now that COD, Notes, G/L
        // and GSTIN have all been attempted for it.
        var createdNotice = await _createdNotice.NotifyAsync(runId, cancellationToken);

        var parts = new List<string> { import.Message };
        if (indiaCreated is not null)
        {
            parts.Add($"India Created: {indiaCreated.Created} created, {indiaCreated.Failed} failed.");
        }

        if (overseasCreated is not null)
        {
            parts.Add($"Overseas Created: {overseasCreated.Created} created, {overseasCreated.Failed} failed.");
        }

        parts.Add(finish.Message);
        parts.Add(address.Message);
        parts.Add(ledger.Message);
        parts.Add(gstin.Message);
        parts.Add(createdNotice.Message);

        return new SoftlinkPipelineSummary(
            string.Join(" ", parts),
            import,
            indiaCreated,
            overseasCreated,
            finish,
            ledger);
    }
}
