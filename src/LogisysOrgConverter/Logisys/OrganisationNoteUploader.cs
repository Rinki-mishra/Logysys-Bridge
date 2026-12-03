using System.Text.RegularExpressions;
using LogisysOrgConverter.Conversion;
using LogisysOrgConverter.Data;
using LogisysOrgConverter.GoogleDrive;
using LogisysOrgConverter.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace LogisysOrgConverter.Logisys;

public sealed record NoteUploadSummary(int Organisations, int Attached, int Skipped, int Failed, string Message);

public sealed class OrganisationNoteUploader
{
    private static readonly Regex NonAlpha = new("[^A-Z0-9]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly AppDbContext _db;
    private readonly LogisysBrowserSession _browser;
    private readonly LogisysOptions _options;
    private readonly GoogleDriveAccess _drive;
    private readonly GoogleBrowserSession _googleBrowser;
    private readonly ILogger<OrganisationNoteUploader> _logger;

    public OrganisationNoteUploader(
        AppDbContext db,
        LogisysBrowserSession browser,
        IOptions<LogisysOptions> options,
        GoogleDriveAccess drive,
        GoogleBrowserSession googleBrowser,
        ILogger<OrganisationNoteUploader> logger)
    {
        _db = db;
        _browser = browser;
        _options = options.Value;
        _drive = drive;
        _googleBrowser = googleBrowser;
        _logger = logger;
    }

    public Task<NoteUploadSummary> AttachAsync(Guid runId, CancellationToken cancellationToken) =>
        AttachAsync(runId, onlyName: null, cancellationToken);

    public async Task<NoteUploadSummary> AttachAsync(Guid runId, string? onlyName, CancellationToken cancellationToken)
    {
        // Only organisations created in this run that have not had a notes attempt yet.
        // Already-created rows (Attached or Failed) are left unchanged. Updates are excluded
        // because those organisations already exist in Softlink.
        var query = _db.RunRows
            .Where(row => row.RunId == runId
                && row.DocumentsJson != null
                && row.DocumentsJson != "[]"
                && row.ImportStatus == ImportStatuses.Created
                && row.NotesUploadStatus == null);

        List<ConversionRunRow> rows;
        if (!string.IsNullOrWhiteSpace(onlyName))
        {
            var key = NonAlpha.Replace(onlyName.ToUpperInvariant(), string.Empty);
            var all = await query.OrderBy(row => row.SourceRowNumber).ToListAsync(cancellationToken);
            rows = all.Where(row => NonAlpha.Replace(row.OrganisationName.ToUpperInvariant(), string.Empty)
                .Contains(key, StringComparison.Ordinal)).ToList();
        }
        else
        {
            rows = await query.OrderBy(row => row.SourceRowNumber).ToListAsync(cancellationToken);
        }

        if (rows.Count == 0)
        {
            return new NoteUploadSummary(0, 0, 0, 0,
                string.IsNullOrWhiteSpace(onlyName)
                    ? "No Created organisations with form documents are waiting for Notes. Mark the Logi-Sys import result first (Created), then Attach."
                    : $"No Created organisation matching \"{onlyName.Trim()}\" with documents waiting for Notes.");
        }

        var useApi = _drive.IsConfigured && await _drive.GetConnectionAsync(cancellationToken) is not null;
        if (!useApi && !_googleBrowser.HasSignedIn)
        {
            return new NoteUploadSummary(rows.Count, 0, 0, rows.Count,
                "Google Drive files cannot be downloaded yet. Open Load spreadsheet from mail once (so GoogleSession is signed in), or connect Google Drive, then Attach again.");
        }

        // Download all Drive files in one GoogleSession pass, then Softlink Notes upload.
        // (Opening Edge once per file was why Attach sat on "downloading Drive files".)
        // Softlink Notes: every Drive document linked on the form row (KYC, PAN, GST, TAN, IEC, etc.).
        var rowDocs = rows
            .Select(row => (Row: row, Documents: FormDocuments.Read(row.DocumentsJson)))
            .Where(item => item.Documents.Count > 0)
            .ToList();
        var fileIds = rowDocs
            .SelectMany(item =>
            {
                var done = PreviouslyAttachedLabels(item.Row.NotesUploadMessage, item.Documents);
                return item.Documents.Where(doc => !done.Contains(doc.Label, StringComparer.OrdinalIgnoreCase));
            })
            .Select(doc => GoogleDriveAccess.FileId(doc.Link))
            .Where(id => id is not null)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

        _logger.LogInformation("Attach: downloading {Count} Google Drive file(s) for {Orgs} organisation(s).", fileIds.Count, rowDocs.Count);

        Dictionary<string, (string Name, string MimeType, byte[] Content)> downloaded = new(StringComparer.Ordinal);
        if (fileIds.Count > 0)
        {
            if (useApi)
            {
                foreach (var fileId in fileIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var file = await _drive.DownloadAsync(fileId, cancellationToken);
                        downloaded[fileId] = (file.Name, file.MimeType, file.Content);
                    }
                    catch (Exception ex) when (ex is GoogleDriveException or HttpRequestException or TaskCanceledException or TimeoutException)
                    {
                        _logger.LogWarning(ex, "Could not download Drive file {FileId} via API.", fileId);
                    }
                }
            }
            else
            {
                foreach (var pair in await _googleBrowser.DownloadDriveFilesAsync(fileIds, cancellationToken))
                {
                    downloaded[pair.Key] = pair.Value;
                }
            }
        }

        var prepared = new List<(ConversionRunRow Row, List<(FormDocument Doc, string Path)> Files, List<string> Already)>();
        var skipped = 0;
        var failed = 0;
        foreach (var (row, documents) in rowDocs)
        {
            // A partial attach stays Failed so the organisation is retried. Skip labels that
            // already landed, or the retry attaches KYC a second time and then fails the rest again.
            var already = PreviouslyAttachedLabels(row.NotesUploadMessage, documents);
            if (already.Count > 0)
            {
                _logger.LogInformation(
                    "{Organisation}: {Count} note(s) already attached ({Labels}); uploading the rest.",
                    row.OrganisationName,
                    already.Count,
                    string.Join(", ", already));
            }

            var files = new List<(FormDocument Doc, string Path)>();
            foreach (var document in documents)
            {
                if (already.Contains(document.Label, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var fileId = GoogleDriveAccess.FileId(document.Link);
                if (fileId is null || !downloaded.TryGetValue(fileId, out var file))
                {
                    skipped++;
                    continue;
                }

                if (file.Content.Length > _options.MaxAttachmentBytes)
                {
                    _logger.LogWarning("{Label} is {Size} bytes; Softlink allows {Max}.", document.Label, file.Content.Length, _options.MaxAttachmentBytes);
                    skipped++;
                    continue;
                }

                var extension = ExtensionFor(file.Name, file.MimeType);
                var path = Path.Combine(Path.GetTempPath(), "logisys-note-" + Guid.NewGuid().ToString("N") + extension);
                await File.WriteAllBytesAsync(path, file.Content, cancellationToken);
                files.Add((document, path));
            }

            if (files.Count == 0)
            {
                if (already.Count == documents.Count)
                {
                    row.NotesUploadStatus = "Attached";
                    row.NotesUploadMessage =
                        $"{already.Count} note(s) attached ({string.Join(", ", already)}) at {DateTime.UtcNow:u}.";
                    await _db.SaveChangesAsync(cancellationToken);
                    continue;
                }

                row.NotesUploadStatus = "Failed";
                row.NotesUploadMessage = already.Count == 0
                    ? "No document could be downloaded from Google Drive (or each file was over Softlink's 2 MB limit)."
                    : $"{already.Count} of {documents.Count} note(s) attached ({string.Join(", ", already)}); remaining documents could not be downloaded from Google Drive (or each file was over Softlink's 2 MB limit) at {DateTime.UtcNow:u}.";
                failed++;
                await _db.SaveChangesAsync(cancellationToken);
                continue;
            }

            prepared.Add((row, files, already));
        }

        if (prepared.Count == 0)
        {
            return new NoteUploadSummary(rows.Count, 0, skipped, failed,
                failed == 0 && skipped == 0
                    ? "Notes already attached. Softlink Notes was not opened."
                    : $"No documents ready to attach (skipped {skipped}, failed {failed}). Softlink Notes was not opened. Files over 2 MB cannot be attached; Load spreadsheet from mail if Drive downloads failed.");
        }

        _logger.LogInformation("Attach: {Ready} organisation(s) ready for Softlink Notes upload.", prepared.Count);

        return await _browser.RunAsync(async (page, token) =>
        {
            var attached = 0;
            try
            {
                foreach (var (row, files, already) in prepared)
                {
                    token.ThrowIfCancellationRequested();
                    page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                    if (await LogisysBrowserSession.IsLoginPageAsync(page))
                    {
                        foreach (var (_, path) in files)
                        {
                            TryDelete(path);
                        }

                        throw new LogisysException(
                            "Softlink returned to Login after you signed in (session dropped). In the open Edge window type Security Code, Log In, Submit for Gurugram, leave Edge open, then Attach again immediately.");
                    }

                    try
                    {
                        page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                        await DismissOpenNoteDialogsAsync(page);
                        var master = await SoftlinkOrgNavigation.OpenOrganisationAsync(
                            page, _browser.BaseUrl, row.OrganisationName, token);
                        master = await SoftlinkOrgNavigation.FindOrganizationMasterPageAsync(master, row.OrganisationName)
                            ?? master;
                        master.SetDefaultTimeout(60_000);
                        await master.BringToFrontAsync();
                        await DismissOpenNoteDialogsAsync(master);
                        await OpenNotesTabAsync(master);
                        // Keep per-file outcomes. A failure on the second note used to throw out of
                        // this loop, discarding the first note's success and reporting the whole
                        // organisation as Failed even though a file had actually been attached.
                        var attachedLabels = new List<string>(already);
                        var failedLabels = new List<string>();
                        foreach (var (document, path) in files)
                        {
                            try
                            {
                                await AddNoteWithAttachmentAsync(master, document.Label, path);
                                attached++;
                                attachedLabels.Add(document.Label);
                            }
                            catch (LogisysException ex)
                            {
                                failedLabels.Add($"{document.Label} ({FirstLine(ex.Message)})");
                            }
                            catch (PlaywrightException ex)
                            {
                                failedLabels.Add($"{document.Label} ({FirstLine(ex.Message)})");
                            }
                            finally
                            {
                                TryDelete(path);
                            }
                        }

                        // Partial stays Failed so the organisation is retried, but the message now
                        // says what actually landed (including notes kept from an earlier attempt).
                        var accounted = attachedLabels.Count + failedLabels.Count;
                        row.NotesUploadStatus = failedLabels.Count == 0 ? "Attached" : "Failed";
                        row.NotesUploadMessage = failedLabels.Count == 0
                            ? $"{attachedLabels.Count} note(s) attached ({string.Join(", ", attachedLabels)}) at {DateTime.UtcNow:u}."
                            : $"{attachedLabels.Count} of {accounted} note(s) attached"
                              + (attachedLabels.Count > 0 ? $" ({string.Join(", ", attachedLabels)})" : string.Empty)
                              + $"; failed: {string.Join("; ", failedLabels)} at {DateTime.UtcNow:u}.";
                        await TryCloseOrgMasterAsync(master);
                        // Always drop the Master tab so the next organisation cannot reuse it.
                        await SoftlinkOrgNavigation.CloseOrgMasterPagesAsync(page.Context);
                        page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                    }
                    catch (Exception ex) when (ex is LogisysException or PlaywrightException or GoogleDriveException or TimeoutException)
                    {
                        foreach (var (_, path) in files)
                        {
                            TryDelete(path);
                        }

                        var onLogin = false;
                        try
                        {
                            page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                            await DismissOpenNoteDialogsAsync(page);
                            onLogin = ex.Message.Contains("signed out", StringComparison.OrdinalIgnoreCase)
                                || ex.Message.Contains("Login", StringComparison.OrdinalIgnoreCase)
                                || await LogisysBrowserSession.IsLoginPageAsync(page);
                        }
                        catch (PlaywrightException)
                        {
                        }

                        if (onLogin)
                        {
                            failed++;
                            row.NotesUploadStatus = "Failed";
                            row.NotesUploadMessage = FirstLine(ex.Message);
                            await _db.SaveChangesAsync(token);
                            throw new LogisysException(
                                "Softlink returned to the Login page, so Attach stopped. Sign in again in the open Edge window (Security Code + Log In + Submit), leave it open, then Attach immediately.");
                        }

                        failed++;
                        row.NotesUploadStatus = "Failed";
                        row.NotesUploadMessage = FirstLine(ex.Message);
                        _logger.LogWarning(ex, "Could not attach notes for {Organisation}.", row.OrganisationName);
                        try
                        {
                            await _browser.CaptureAsync(page, row.OrganisationName);
                        }
                        catch (PlaywrightException)
                        {
                        }
                    }

                    await _db.SaveChangesAsync(token);
                    page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                }
            }
            catch (Exception)
            {
                throw;
            }

            return new NoteUploadSummary(rows.Count, attached, skipped, failed,
                $"Organisations {rows.Count}: attached {attached} file(s), skipped {skipped}, failed {failed}.");
        }, cancellationToken);
    }

    private async Task<string?> DownloadToTempAsync(
        FormDocument document,
        bool useApi,
        CancellationToken cancellationToken)
    {
        if (GoogleDriveAccess.FileId(document.Link) is not { } fileId)
        {
            return null;
        }

        try
        {
            string name;
            string mime;
            byte[] content;
            if (useApi)
            {
                var file = await _drive.DownloadAsync(fileId, cancellationToken);
                name = file.Name;
                mime = file.MimeType;
                content = file.Content;
            }
            else
            {
                var file = await _googleBrowser.DownloadDriveFileAsync(fileId, cancellationToken);
                name = file.Name;
                mime = file.MimeType;
                content = file.Content;
            }

            if (content.Length > _options.MaxAttachmentBytes)
            {
                _logger.LogWarning("{Label} is {Size} bytes; Softlink allows {Max}.", document.Label, content.Length, _options.MaxAttachmentBytes);
                return null;
            }

            var extension = ExtensionFor(name, mime);
            var path = Path.Combine(Path.GetTempPath(), "logisys-note-" + Guid.NewGuid().ToString("N") + extension);
            await File.WriteAllBytesAsync(path, content, cancellationToken);
            return path;
        }
        catch (Exception ex) when (ex is GoogleDriveException or FormSheetException or HttpRequestException or TaskCanceledException or TimeoutException or PlaywrightException)
        {
            _logger.LogWarning(ex, "Could not download {Label} from Drive.", document.Label);
            return null;
        }
    }

    // Softlink Organization Master: Notes is the second-to-last main tab (notepad icon after KYC, before Globe).
    // Always click Notes for the current master — do not trust a leftover Notes pane from another org.
    // reopen: after a note is saved Softlink posts back to General. Click the Notes tab again even
    // when an earlier check thought it was open.
    private static async Task OpenNotesTabAsync(IPage page, bool reopen = false)
    {
        if (!reopen && await NotesGridReadyAsync(page))
        {
            return;
        }

        if (await ClickSecondToLastMasterTabAsync(page))
        {
            await page.WaitForTimeoutAsync(700);
            if (await WaitForNotesGridAsync(page))
            {
                return;
            }
        }

        if (await NotesGridReadyAsync(page))
        {
            return;
        }

        var candidates = new[]
        {
            page.GetByTitle("Notes", new PageGetByTitleOptions { Exact = false }),
            page.Locator("[title*='Note' i], [aria-label*='Note' i]"),
            page.GetByRole(AriaRole.Tab, new PageGetByRoleOptions { NameRegex = new Regex("note", RegexOptions.IgnoreCase) })
        };

        foreach (var locator in candidates)
        {
            if (await locator.CountAsync() == 0)
            {
                continue;
            }

            try
            {
                await locator.First.ClickAsync(new LocatorClickOptions { Timeout = 5_000, Force = true });
                await page.WaitForTimeoutAsync(1_000);
                if (await NotesGridReadyAsync(page))
                {
                    return;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        throw new LogisysException(
            "The Notes tab (second-to-last tab after KYC) was not found on Organization Master.");
    }

    private static async Task<bool> ClickSecondToLastMasterTabAsync(IPage page)
    {
        foreach (var frame in page.Frames)
        {
            try
            {
                var clicked = await frame.EvaluateAsync<bool>("""
                    () => {
                      const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                      const kycNodes = [...document.querySelectorAll('a, span, td, li, div')].filter(n =>
                        norm(n.textContent) === 'kyc' && n.children.length < 3);
                      for (const kyc of kycNodes) {
                        const row = kyc.parentElement;
                        if (!row) continue;
                        const tabs = [...row.children].filter(c => {
                          const style = window.getComputedStyle(c);
                          return style.display !== 'none' && style.visibility !== 'hidden' && c.offsetParent !== null;
                        });
                        if (tabs.length < 3) continue;
                        // Last = Globe, second-to-last = Notes (notepad icon).
                        const notes = tabs[tabs.length - 2];
                        notes.click();
                        return true;
                      }
                      return false;
                    }
                    """);
                if (clicked)
                {
                    return true;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return false;
    }

    private static async Task<bool> WaitForNotesGridAsync(IPage page)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (await NotesGridReadyAsync(page))
            {
                return true;
            }

            await page.WaitForTimeoutAsync(250);
        }

        return false;
    }

    private static async Task<bool> NotesGridReadyAsync(IPage page)
    {
        // The words "Created By", "Notes" and "New" exist on General (the branch grid and the
        // tab label) even when the Notes pane is hidden. Only the visible Notes grid counts.
        foreach (var frame in page.Frames.ToList())
        {
            try
            {
                if (await frame.EvaluateAsync<bool>("""
                    () => {
                      const grid = document.getElementById('NotesControl1_dgNotes');
                      return !!(grid && grid.offsetParent);
                    }
                    """))
                {
                    return true;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return false;
    }

    private static async Task AddNoteWithAttachmentAsync(IPage page, string label, string filePath)
    {
        // Softlink Notes: #NotesControl1_btnNew → iframe UploadAttachment.aspx
        // (#txtNotes, #fuAttachment Choose File, #btnUpload Save).
        // Save is <input type=submit> — Playwright's click waits for navigation and often hits 30s;
        // use a DOM click instead, then wait for the iframe to unload.
        await DismissOpenNoteDialogsAsync(page);

        // Saving a note is a postback, and Softlink snaps the master back to General afterwards.
        // Click the Notes tab again before every New, including the first note of a retry.
        await OpenNotesTabAsync(page, reopen: true);

        // After saving a note Softlink posts back and re-renders the Notes grid. Clicking New while
        // that is in flight produced no dialog at all. Wait for the previous dialog to be gone first.
        for (var settle = 0; settle < 20; settle++)
        {
            var stillOpen = false;
            foreach (var frame in page.Frames.ToList())
            {
                if (!(frame.Url ?? string.Empty).Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var notes = frame.Locator("#txtNotes");
                    if (await notes.CountAsync() > 0 && await notes.First.IsVisibleAsync())
                    {
                        stillOpen = true;
                    }
                }
                catch (PlaywrightException)
                {
                }
            }

            if (!stillOpen)
            {
                break;
            }

            await page.WaitForTimeoutAsync(250);
        }

        await page.WaitForTimeoutAsync(600);

        try
        {
            if (!await ClickNotesNewAsync(page))
            {
                throw new LogisysException(
                    "No Notes New control opened the Add Note dialog. "
                    + await DescribeNotesNewStateAsync(page));
            }
        }
        catch (PlaywrightException ex)
        {
            throw new LogisysException("Notes → New timed out: " + FirstLine(ex.Message));
        }

        IFrame dialog;
        try
        {
            dialog = await WaitForUploadAttachmentFrameAsync(page)
                ?? throw new LogisysException(
                    "The Add Note / Upload Attachment dialog did not open after Notes → New. "
                    + await DescribeNoteDialogStateAsync(page));
        }
        catch (PlaywrightException ex)
        {
            throw new LogisysException("Waiting for Add Note dialog timed out: " + FirstLine(ex.Message));
        }

        try
        {
            var notes = dialog.Locator("#txtNotes");
            if (await notes.CountAsync() > 0)
            {
                await notes.First.FillAsync(label, new LocatorFillOptions { Timeout = 10_000 });
            }

            // Optional predefined note "Init" (DOM click — avoids actionability waits).
            await dialog.EvaluateAsync("""
                () => { const el = document.querySelector('#lnk_Init'); if (el) el.click(); }
                """);

            var file = dialog.Locator("#fuAttachment, input[name='fuAttachment'], input[type='file']");
            if (await file.CountAsync() == 0)
            {
                throw new LogisysException("The Attachment Choose File box (#fuAttachment) was not found on Add Note.");
            }

            await file.First.SetInputFilesAsync(filePath);
            await page.WaitForTimeoutAsync(500);

            var saved = await dialog.EvaluateAsync<bool>("""
                () => {
                  const b = document.querySelector('#btnUpload');
                  if (!b) return false;
                  b.click();
                  return true;
                }
                """);
            if (!saved)
            {
                throw new LogisysException("The Save button was not found on the Add Note dialog.");
            }
        }
        catch (PlaywrightException ex)
        {
            throw new LogisysException("Add Note attach/save failed: " + FirstLine(ex.Message));
        }

        // Softlink does NOT unload the dialog iframe after Save - it keeps one frame and hides
        // and clears it (observed: uploadFrames=1, notes=1, visible=False, value=""). Waiting for
        // the frame to disappear therefore always ran the full 10s and then clicked Close on an
        // already-hidden dialog, once per note. Wait for it to stop being VISIBLE instead.
        for (var i = 0; i < 40; i++)
        {
            if (!await NoteDialogVisibleAsync(page))
            {
                return;
            }

            await page.WaitForTimeoutAsync(250);
        }

        // Still open — try Close so the next note/org is not blocked.
        await DismissOpenNoteDialogsAsync(page);
    }

    private static async Task DismissOpenNoteDialogsAsync(IPage page)
    {
        // Softlink keeps one UploadAttachment frame and hides it after Save. Forcing
        // #lpopEmbedWin_container to display:none left that inline style in place, so the
        // next New opened the dialog inside a container Playwright could never see.
        // Close only a dialog that is actually on screen, and leave the container's style alone.
        if (!await NoteDialogVisibleAsync(page))
        {
            return;
        }

        foreach (var frame in page.Frames.ToList())
        {
            try
            {
                var url = frame.Url ?? string.Empty;
                if (!url.Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var notes = frame.Locator("#txtNotes");
                if (await notes.CountAsync() == 0 || !await notes.First.IsVisibleAsync())
                {
                    continue;
                }

                await frame.EvaluateAsync("""
                    () => {
                      const close = document.querySelector('#btnClose');
                      if (close) close.click();
                    }
                    """);
            }
            catch (PlaywrightException)
            {
            }
        }

        await page.WaitForTimeoutAsync(400);
    }

    private static async Task TryCloseOrgMasterAsync(IPage master)
    {
        try
        {
            if (master.IsClosed)
            {
                return;
            }

            var url = master.Url ?? string.Empty;
            if (!url.Contains("OrganizationMaster", StringComparison.OrdinalIgnoreCase)
                && !await SoftlinkOrgNavigation.IsOrgMasterOpenAsync(master))
            {
                return;
            }

            var closed = await master.EvaluateAsync<bool>("""
                () => {
                  const buttons = [...document.querySelectorAll('input[type="button"], input[type="submit"], button, a')];
                  const label = (b) => ((b.value || b.textContent || '').replace(/\s+/g,' ').trim().toLowerCase());
                  const close = buttons.find(b => {
                    const text = label(b);
                    return (text === 'close' || text === 'save & close' || text === 'save and close')
                      && !b.disabled && !b.classList.contains('aspNetDisabled');
                  });
                  if (!close) return false;
                  close.click();
                  return true;
                }
                """);
            if (closed)
            {
                await master.WaitForTimeoutAsync(1_000);
            }

            if (!master.IsClosed)
            {
                await master.CloseAsync();
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    // Why the 2nd..nth Add Note dialog never appears: report what frames exist, whether a
    // notes box is present but hidden, and whether the New control is still on screen.
    private static async Task<string> DescribeNoteDialogStateAsync(IPage page)
    {
        try
        {
            var frames = new List<string>();
            foreach (var frame in page.Frames.ToList())
            {
                var url = frame.Url ?? string.Empty;
                if (!url.Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var notes = frame.Locator("#txtNotes");
                    var count = await notes.CountAsync();
                    var visible = count > 0 && await notes.First.IsVisibleAsync();
                    var value = count > 0 ? await notes.First.InputValueAsync() : string.Empty;
                    frames.Add($"[notes={count},visible={visible},value=\"{value}\",detached={frame.IsDetached}]");
                }
                catch (PlaywrightException ex)
                {
                    frames.Add("[unreadable: " + FirstLine(ex.Message) + "]");
                }
            }

            var page_state = await page.EvaluateAsync<string>("""
                () => {
                  const norm = t => (t || '').replace(/\s+/g, ' ').trim();
                  const bits = [];
                  bits.push('url=' + location.pathname);
                  bits.push('frames=' + window.frames.length);
                  const neu = [...document.querySelectorAll('a, input, button, td, span')]
                      .filter(e => /^new$/i.test(norm(e.value || e.textContent)));
                  bits.push('newControls=' + neu.length);
                  bits.push('newVisible=' + neu.filter(e => !!e.offsetParent).length);
                  const grid = document.getElementById('NotesControl1_dgNotes');
                  bits.push('notesGrid=' + (grid ? (grid.offsetParent ? 'visible' : 'hidden') : 'absent'));
                  bits.push('notesRows=' + (grid ? grid.querySelectorAll('tr').length : 0));
                  return bits.join(' ');
                }
                """);

            return $"uploadFrames={frames.Count} {string.Join(" ", frames)} {page_state}";
        }
        catch (PlaywrightException ex)
        {
            return "state unreadable: " + FirstLine(ex.Message);
        }
    }

    private static async Task<IFrame?> WaitForUploadAttachmentFrameAsync(IPage page)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var frame = FindUploadAttachmentFrame(page);
            if (frame is not null)
            {
                try
                {
                    // A dismissed dialog from the previous note keeps #fuAttachment and #txtNotes
                    // in the DOM, so presence alone matched that stale frame and every fill failed
                    // as "element is not visible". Require the dialog to actually be on screen.
                    var file = frame.Locator("#fuAttachment, input[type='file']");
                    var notes = frame.Locator("#txtNotes");
                    // Keep the caller's tolerance for a dialog without a notes box: only
                    // insist on visibility when #txtNotes is actually there.
                    if (await file.CountAsync() > 0
                        && (await notes.CountAsync() == 0 || await notes.First.IsVisibleAsync()))
                    {
                        return frame;
                    }
                }
                catch (PlaywrightException)
                {
                }
            }

            await page.WaitForTimeoutAsync(250);
        }

        // Only hand back a frame whose dialog is visible; otherwise the caller reports
        // "dialog did not open", which is clearer than a 10s fill timeout on a hidden box.
        var last = FindUploadAttachmentFrame(page);
        if (last is null)
        {
            return null;
        }

        try
        {
            var lastNotes = last.Locator("#txtNotes");
            if (await lastNotes.CountAsync() == 0 || await lastNotes.First.IsVisibleAsync())
            {
                return last;
            }
        }
        catch (PlaywrightException)
        {
        }

        return null;
    }

    private static IFrame? FindUploadAttachmentFrame(IPage page)
    {
        foreach (var frame in page.Frames)
        {
            var url = frame.Url ?? string.Empty;
            if (url.Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
            {
                return frame;
            }
        }

        return null;
    }

    /// <summary>True once an Upload Attachment dialog is on screen with an editable notes box.</summary>
    private static async Task<bool> NoteDialogVisibleAsync(IPage page)
    {
        foreach (var frame in page.Frames.ToList())
        {
            if (!(frame.Url ?? string.Empty).Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var notes = frame.Locator("#txtNotes");
                if (await notes.CountAsync() > 0 && await notes.First.IsVisibleAsync())
                {
                    return true;
                }
            }
            catch (PlaywrightException)
            {
            }
        }

        return false;
    }

    /// <summary>
    /// Inventory of what the page offers when no "New" opens the dialog: which candidates exist,
    /// what they are, and whether a dialog frame is present but hidden.
    /// </summary>
    private static async Task<string> DescribeNotesNewStateAsync(IPage page)
    {
        try
        {
            var inventory = await page.EvaluateAsync<string>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim();
                  const low = (t) => norm(t).toLowerCase();
                  const all = [...document.querySelectorAll(
                    'a.GridLinkButton_Add, a, span, td, button, input[type="button"], input[type="submit"]')];
                  const news = all.filter(n => low(n.value || n.textContent) === 'new');
                  const describe = (n) => (n.tagName
                      + (n.id ? '#' + n.id : '')
                      + (n.offsetParent ? '' : '(hidden)')
                      + (n.disabled || n.classList.contains('aspNetDisabled') ? '(disabled)' : ''));
                  const grid = document.getElementById('NotesControl1_dgNotes');
                  const bits = [];
                  bits.push('newTotal=' + news.length);
                  bits.push('newList=[' + news.slice(0, 6).map(describe).join(' , ') + ']');
                  bits.push('btnNew=' + (document.getElementById('NotesControl1_btnNew') ? 'present' : 'absent'));
                  bits.push('notesGrid=' + (grid ? (grid.offsetParent ? 'visible' : 'hidden') : 'absent'));
                  bits.push('notesRows=' + (grid ? grid.querySelectorAll('tr').length : 0));
                  bits.push('frames=' + window.frames.length);
                  return bits.join(' ');
                }
                """);

            var dialogs = new List<string>();
            foreach (var frame in page.Frames.ToList())
            {
                if (!(frame.Url ?? string.Empty).Contains("UploadAttachment", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var notes = frame.Locator("#txtNotes");
                    var count = await notes.CountAsync();
                    var visible = count > 0 && await notes.First.IsVisibleAsync();
                    dialogs.Add($"[notes={count},visible={visible}]");
                }
                catch (PlaywrightException)
                {
                    dialogs.Add("[unreadable]");
                }
            }

            return $"{inventory} uploadFrames={dialogs.Count} {string.Join(" ", dialogs)}";
        }
        catch (PlaywrightException ex)
        {
            return "state unreadable: " + FirstLine(ex.Message);
        }
    }

    private static async Task<bool> ClickNotesNewAsync(IPage page)
    {
        // After the first note, General's branch grid also shows a visible "New". Clicking that
        // one does not open Add Note. Only the Notes grid button does, and only once the dialog
        // box is actually visible (Softlink reuses a hidden UploadAttachment frame).
        foreach (var frame in page.Frames.ToList())
        {
            bool clicked;
            try
            {
                clicked = await frame.EvaluateAsync<bool>("""
                    () => {
                      const button = document.getElementById('NotesControl1_btnNew');
                      if (!button || button.disabled || button.classList.contains('aspNetDisabled')) return false;
                      button.scrollIntoView({ block: 'center', inline: 'nearest' });
                      button.click();
                      return true;
                    }
                    """);
            }
            catch (PlaywrightException)
            {
                continue;
            }

            if (!clicked)
            {
                continue;
            }

            for (var wait = 0; wait < 16; wait++)
            {
                await page.WaitForTimeoutAsync(250);
                if (await NoteDialogVisibleAsync(page))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task<bool> ClickButtonAsync(IPage page, string name)
    {
        var button = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = name, Exact = true });
        if (await button.CountAsync() == 0 || !await button.First.IsVisibleAsync() || await button.First.IsDisabledAsync())
        {
            return false;
        }

        await button.First.ClickAsync();
        return true;
    }

    private static async Task<bool> ClickTextAsync(IPage page, string text)
    {
        var locator = page.GetByText(text, new PageGetByTextOptions { Exact = true });
        if (await locator.CountAsync() == 0 || !await locator.First.IsVisibleAsync())
        {
            locator = page.GetByText(text, new PageGetByTextOptions { Exact = false });
        }

        if (await locator.CountAsync() == 0 || !await locator.First.IsVisibleAsync())
        {
            return false;
        }

        await locator.First.ClickAsync();
        return true;
    }

    private static string ExtensionFor(string name, string mime)
    {
        var ext = Path.GetExtension(name);
        if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 8)
        {
            return ext;
        }

        return mime.ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            "application/msword" => ".doc",
            _ => ".bin"
        };
    }

    private static string Key(string value) => NonAlpha.Replace(value.ToUpperInvariant(), string.Empty);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private static List<string> PreviouslyAttachedLabels(string? message, IReadOnlyList<FormDocument> documents)
    {
        var attached = new List<string>();
        if (string.IsNullOrWhiteSpace(message))
        {
            return attached;
        }

        var match = Regex.Match(
            message,
            @"note\(s\) attached \((?<labels>[^)]*)\)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return attached;
        }

        var recorded = match.Groups["labels"].Value
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var document in documents)
        {
            if (recorded.Contains(document.Label))
            {
                attached.Add(document.Label);
            }
        }

        return attached;
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] : line;
    }
}
