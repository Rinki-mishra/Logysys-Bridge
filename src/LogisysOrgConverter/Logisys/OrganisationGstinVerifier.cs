using LogisysOrgConverter.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace LogisysOrgConverter.Logisys;

public sealed record GstinVerifySummary(int Organisations, int Verified, int Cleared, int Failed, string Message);

/// <summary>
/// Softlink Reg tab -> GSTIN row -> Verify. The Excel import already wrote the GSTIN, so this
/// checks it against Softlink's own verification and REMOVES it when it does not come back valid,
/// rather than leaving an unverified registration number on a live organisation.
/// Only organisations created in this run are touched.
/// </summary>
public sealed class OrganisationGstinVerifier
{
    private readonly AppDbContext _db;
    private readonly LogisysBrowserSession _browser;
    private readonly ILogger<OrganisationGstinVerifier> _logger;

    public OrganisationGstinVerifier(
        AppDbContext db,
        LogisysBrowserSession browser,
        ILogger<OrganisationGstinVerifier> logger)
    {
        _db = db;
        _browser = browser;
        _logger = logger;
    }

    public async Task<GstinVerifySummary> VerifyAsync(Guid runId, string? onlyName, CancellationToken cancellationToken)
    {
        // GSTIN is an India-only registration, so the Overseas template never carries one.
        var query = _db.RunRows.Where(row =>
            row.RunId == runId
            && row.ImportStatus == ImportStatuses.Created
            && row.Template == RowTemplates.India
            && row.GstinVerifyStatus == null);

        if (!string.IsNullOrWhiteSpace(onlyName))
        {
            query = query.Where(row => row.OrganisationName == onlyName);
        }

        var candidates = await query.OrderBy(row => row.SourceRowNumber).ToListAsync(cancellationToken);

        // Only organisations that actually have a GSTIN. Checking the stored cells avoids opening
        // an Organization Master just to discover the Reg tab is empty.
        var rows = candidates.Where(row => HasGstin(row.CellsJson)).ToList();
        var withoutGstin = candidates.Count - rows.Count;
        if (withoutGstin > 0)
        {
            _logger.LogInformation(
                "GSTIN verify: skipping {Count} created organisation(s) with no GSTIN.", withoutGstin);
        }

        if (rows.Count == 0)
        {
            return new GstinVerifySummary(0, 0, 0, 0,
                "No created organisations with a GSTIN to verify.");
        }

        var verified = 0;
        var cleared = 0;
        var failed = 0;

        await _browser.RunAsync(async (page, token) =>
        {
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await VerifyOneAsync(page, row.OrganisationName, token);
                    row.GstinVerifyStatus = outcome.Status;
                    row.GstinVerifyMessage = outcome.Message;
                    switch (outcome.Status)
                    {
                        case GstinStatuses.Verified: verified++; break;
                        case GstinStatuses.Cleared: cleared++; break;
                        case GstinStatuses.NoGstin: break;
                        default: failed++; break;
                    }

                    _logger.LogInformation("{Organisation}: GSTIN {Status} - {Message}",
                        row.OrganisationName, outcome.Status, outcome.Message);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is LogisysException or PlaywrightException)
                {
                    failed++;
                    row.GstinVerifyStatus = GstinStatuses.Failed;
                    row.GstinVerifyMessage = FirstLine(ex.Message);
                    _logger.LogWarning(ex, "GSTIN verification failed for {Organisation}.", row.OrganisationName);
                }

                await _db.SaveChangesAsync(token);
                await SoftlinkOrgNavigation.CloseOrgMasterPagesAsync(page.Context);
            }

            return true;
        }, cancellationToken);

        return new GstinVerifySummary(
            rows.Count, verified, cleared, failed,
            $"GSTIN: {verified} verified, {cleared} cleared (not verified), {failed} failed (of {rows.Count}).");
    }

    /// <summary>True when the stored cells carry a GSTIN for this organisation.</summary>
    private static bool HasGstin(string? cellsJson)
    {
        if (string.IsNullOrWhiteSpace(cellsJson))
        {
            // Older runs stored no cells - fall back to checking in Softlink rather than skipping.
            return true;
        }

        try
        {
            var cells = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(cellsJson);
            return cells is not null
                && cells.TryGetValue("REG-GSTIN", out var gstin)
                && !string.IsNullOrWhiteSpace(gstin);
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    private async Task<(string Status, string Message)> VerifyOneAsync(
        IPage listOrMaster, string organisationName, CancellationToken cancellationToken)
    {
        var master = await SoftlinkOrgNavigation.OpenOrganisationAsync(
            listOrMaster, _browser.BaseUrl, organisationName, cancellationToken);
        master.SetDefaultTimeout(60_000);

        if (!await OpenRegTabAsync(master))
        {
            throw new LogisysException("The Reg tab did not open on Organization Master.");
        }

        var gstin = await ReadGstinAsync(master);
        if (string.IsNullOrWhiteSpace(gstin))
        {
            return (GstinStatuses.NoGstin, "No GSTIN on the Reg tab; nothing to verify.");
        }

        if (!await ClickVerifyAsync(master))
        {
            throw new LogisysException($"The Verify link was not found for GSTIN {gstin}.");
        }

        var result = await ReadVerifyResultAsync(master, cancellationToken);
        if (IsValid(result))
        {
            return (GstinStatuses.Verified, $"GSTIN {gstin} verified by Softlink ({result}).");
        }

        // Not verified: remove it rather than leave an unchecked number on a live organisation.
        if (await ClearGstinAsync(master))
        {
            return (GstinStatuses.Cleared,
                $"GSTIN {gstin} did not verify ({Describe(result)}); removed from the Reg tab.");
        }

        return (GstinStatuses.Failed,
            $"GSTIN {gstin} did not verify ({Describe(result)}) and could not be cleared - it is still on the organisation.");
    }

    // Softlink marks a good GSTIN with "Valid" next to Verify. Anything else is NOT a pass:
    // a blank or unknown result must never be treated as verified.
    private static bool IsValid(string? result) =>
        !string.IsNullOrWhiteSpace(result)
        && result.Trim().Equals("Valid", StringComparison.OrdinalIgnoreCase);

    private static string Describe(string? result) =>
        string.IsNullOrWhiteSpace(result) ? "no result shown" : "result: " + result.Trim();

    private static async Task<bool> OpenRegTabAsync(IPage page)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                var state = await page.EvaluateAsync<string>("""
                    () => {
                      const norm = (t) => (t || '').replace(/\s+/g, ' ').trim();
                      const strip = [...document.querySelectorAll('[id^="tsMainItem"]')];
                      const reg = strip.find(el => norm(el.textContent) === 'Reg');
                      if (!reg) return 'missing';
                      if ((reg.className || '').includes('linkOn')) return 'open';
                      if (typeof tsMain_Handler === 'undefined' || !tsMain_Handler) return 'noHandler';
                      // One click only - extra clicks re-post and land back on General.
                      reg.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, view: window }));
                      return 'clicked';
                    }
                    """);
                if (state == "open")
                {
                    return true;
                }
            }
            catch (PlaywrightException)
            {
            }

            await page.WaitForTimeoutAsync(600);
        }

        return false;
    }

    /// <summary>Reads the Registration No on the GSTIN row of the Reg grid.</summary>
    private static async Task<string?> ReadGstinAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string?>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim();
                  for (const tr of document.querySelectorAll('tr')) {
                    const cells = [...tr.children];
                    if (!cells.length) continue;
                    if (norm(cells[0].textContent).toUpperCase() !== 'GSTIN') continue;
                    for (const cell of cells.slice(1)) {
                      const input = cell.querySelector('input');
                      const text = norm(input ? input.value : cell.textContent);
                      if (/^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][0-9A-Z]Z[0-9A-Z]$/i.test(text)) return text;
                    }
                  }
                  return null;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    private static async Task<bool> ClickVerifyAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  for (const tr of document.querySelectorAll('tr')) {
                    const cells = [...tr.children];
                    if (!cells.length) continue;
                    if (norm(cells[0].textContent) !== 'gstin') continue;
                    const link = [...tr.querySelectorAll('a, input[type="button"], button, span')]
                      .find(el => norm(el.value || el.textContent) === 'verify' && !el.disabled);
                    if (!link) return false;
                    link.scrollIntoView({ block: 'center', inline: 'nearest' });
                    link.click();
                    return true;
                  }
                  return false;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>Waits for the word Softlink puts beside Verify (e.g. "Valid").</summary>
    private static async Task<string?> ReadVerifyResultAsync(IPage page, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await page.WaitForTimeoutAsync(500);
            try
            {
                var result = await page.EvaluateAsync<string?>("""
                    () => {
                      const norm = (t) => (t || '').replace(/\s+/g, ' ').trim();
                      for (const tr of document.querySelectorAll('tr')) {
                        const cells = [...tr.children];
                        if (!cells.length) continue;
                        if (norm(cells[0].textContent).toUpperCase() !== 'GSTIN') continue;
                        const row = norm(tr.textContent);
                        const after = row.split(/verify/i)[1];
                        return after ? norm(after) : '';
                      }
                      return null;
                    }
                    """);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    return result;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return null;
    }

    /// <summary>Edit -> blank the GSTIN registration number -> Save &amp; Close.</summary>
    private static async Task<bool> ClearGstinAsync(IPage page)
    {
        try
        {
            await page.EvaluateAsync("""
                () => {
                  const btn = document.getElementById('TaskButtons1_dvEdit');
                  if (btn && !btn.disabled && !btn.classList.contains('aspNetDisabled')) btn.click();
                }
                """);
            await page.WaitForTimeoutAsync(1_500);

            var cleared = await page.EvaluateAsync<bool>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim();
                  for (const tr of document.querySelectorAll('tr')) {
                    const cells = [...tr.children];
                    if (!cells.length) continue;
                    if (norm(cells[0].textContent).toUpperCase() !== 'GSTIN') continue;
                    for (const input of tr.querySelectorAll('input[type="text"], input:not([type])')) {
                      if (!/^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][0-9A-Z]Z[0-9A-Z]$/i.test((input.value || '').trim())) continue;
                      input.focus();
                      input.value = '';
                      input.dispatchEvent(new Event('input', { bubbles: true }));
                      input.dispatchEvent(new Event('change', { bubbles: true }));
                      input.blur();
                      return true;
                    }
                  }
                  return false;
                }
                """);
            if (!cleared)
            {
                return false;
            }

            await page.WaitForTimeoutAsync(800);
            return await page.EvaluateAsync<bool>("""
                () => {
                  const save = document.getElementById('TaskButtons1_dvSaveClose')
                    || document.getElementById('TaskButtons1_dvSave');
                  if (!save || save.disabled || save.classList.contains('aspNetDisabled')) return false;
                  save.click();
                  return true;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static string FirstLine(string value) =>
        (value ?? string.Empty).Split('\n')[0].Trim();
}

public static class GstinStatuses
{
    public const string Verified = "Verified";
    public const string Cleared = "Cleared";
    public const string NoGstin = "NoGstin";
    public const string Failed = "Failed";
}
