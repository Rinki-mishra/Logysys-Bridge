using System.Globalization;
using LogisysOrgConverter.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace LogisysOrgConverter.Logisys;

public sealed record AddressUpdateSummary(int Organisations, int Added, int Failed, string Message);

/// <summary>
/// For the current run's address-update rows that have a city and country:
/// open the organisation, Edit, branch New, fill, branch Update, then Account Info.
/// Cash On Delivery is ticked only when Credit Limit is 0 and Unlimited is clear.
/// Save &amp; Close stores the branch. A finished row is not opened again.
/// </summary>
public sealed class OrganisationAddressUpdater
{
    private readonly AppDbContext _db;
    private readonly LogisysBrowserSession _browser;
    private readonly ILogger<OrganisationAddressUpdater> _logger;

    public OrganisationAddressUpdater(
        AppDbContext db,
        LogisysBrowserSession browser,
        ILogger<OrganisationAddressUpdater> logger)
    {
        _db = db;
        _browser = browser;
        _logger = logger;
    }

    public async Task<AddressUpdateSummary> ApplyAsync(Guid runId, CancellationToken cancellationToken)
    {
        var pending = await _db.RunRows
            .Where(row => row.RunId == runId
                && row.Status == RowStatuses.Update
                && row.AddressUpdateStatus == null)
            .OrderBy(row => row.SourceRowNumber)
            .ToListAsync(cancellationToken);

        var rows = pending
            .Where(row => HasText(row.City) && HasText(row.Country))
            .ToList();
        if (rows.Count == 0)
        {
            return new AddressUpdateSummary(0, 0, 0,
                "Address updates: no pending organisation with a city and country.");
        }

        return await _browser.RunAsync((page, token) => ApplyRowsAsync(page, rows, token), cancellationToken);
    }

    /// <summary>
    /// Next free branch name. "New Delhi" stays "New Delhi" until that name is already
    /// in the list, then "New Delhi 1", "New Delhi 2", and so on. Comparison ignores case and extra spaces.
    /// </summary>
    public static string NextBranchName(string requested, IEnumerable<string> existingNames)
    {
        var display = (requested ?? string.Empty).Trim();
        var wanted = Compact(display);
        if (wanted.Length == 0)
        {
            throw new LogisysException("Address update has no branch name.");
        }

        var used = new HashSet<string>(existingNames.Select(Compact).Where(name => name.Length > 0), StringComparer.Ordinal);
        if (!used.Contains(wanted))
        {
            return display;
        }

        for (var number = 1; number < 100; number++)
        {
            var candidate = display + " " + number.ToString(CultureInfo.InvariantCulture);
            if (!used.Contains(Compact(candidate)))
            {
                return candidate;
            }
        }

        throw new LogisysException($"Every numbered branch name for \"{display}\" is already in use.");
    }

    public static string Compact(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return string.Join(' ', value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
    }

    private async Task<AddressUpdateSummary> ApplyRowsAsync(
        IPage page,
        List<ConversionRunRow> rows,
        CancellationToken cancellationToken)
    {
        var added = 0;
        var failed = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            page = await LogisysBrowserSession.EnsureLivePageAsync(page);
            if (await LogisysBrowserSession.IsLoginPageAsync(page))
            {
                throw new LogisysException(
                    "Softlink is on Login. Finish captcha + Log In + Submit, leave Edge open, then run again.");
            }

            try
            {
                var master = await SoftlinkOrgNavigation.OpenOrganisationAsync(
                    page, _browser.BaseUrl, row.OrganisationName, cancellationToken);
                var branchName = await AddBranchAsync(master, row);
                var cod = await ApplyCodAndSaveAsync(master);
                row.AddressUpdateStatus = "Done";
                row.AddressUpdateMessage = $"Branch \"{branchName}\" added. {cod} ({DateTime.UtcNow:u}).";
                added++;
                _logger.LogInformation(
                    "Address update {Organisation}: branch {Branch}. {Cod}",
                    row.OrganisationName, branchName, cod);
            }
            catch (Exception ex) when (ex is LogisysException or PlaywrightException or TimeoutException)
            {
                var onLogin = false;
                try
                {
                    page = await LogisysBrowserSession.EnsureLivePageAsync(page);
                    onLogin = ex.Message.Contains("Login", StringComparison.OrdinalIgnoreCase)
                        || await LogisysBrowserSession.IsLoginPageAsync(page);
                }
                catch (PlaywrightException)
                {
                }

                if (onLogin)
                {
                    row.AddressUpdateStatus = "Failed";
                    row.AddressUpdateMessage = FirstLine(ex.Message);
                    await _db.SaveChangesAsync(cancellationToken);
                    throw new LogisysException(
                        "Softlink returned to Login. Sign in again, leave Edge open, then run again.");
                }

                failed++;
                row.AddressUpdateStatus = "Failed";
                row.AddressUpdateMessage = FirstLine(ex.Message);
                _logger.LogWarning(ex, "Address update failed for {Organisation}.", row.OrganisationName);
                try
                {
                    await _browser.CaptureAsync(page, "address-" + row.OrganisationName);
                }
                catch (PlaywrightException)
                {
                }

                try
                {
                    await SoftlinkOrgNavigation.CloseOrgMasterPagesAsync(page.Context, keep: page);
                }
                catch (PlaywrightException)
                {
                }
            }

            await _db.SaveChangesAsync(cancellationToken);
            page = await LogisysBrowserSession.EnsureLivePageAsync(page);
        }

        return new AddressUpdateSummary(rows.Count, added, failed,
            $"Address updates: {added} branches added, {failed} failed (of {rows.Count}).");
    }

    private async Task<string> AddBranchAsync(IPage master, ConversionRunRow row)
    {
        await master.BringToFrontAsync();
        if (!await WaitForMasterAsync(master))
        {
            throw new LogisysException(
                "Organization Master did not finish loading, so the branch form could not be opened.");
        }

        if (!await EnsureEditingAsync(master))
        {
            throw new LogisysException("Could not click Edit on Organization Master.");
        }

        var requested = FirstText(row.BranchName, row.City);
        var existing = await ReadBranchNamesAsync(master);
        var branchName = NextBranchName(requested, existing);
        _logger.LogInformation(
            "Address update {Organisation}: branches already there [{Existing}]; creating {Branch}.",
            row.OrganisationName,
            existing.Count == 0 ? "(none read)" : string.Join(", ", existing),
            branchName);

        if (!await ClickBranchActionAsync(master, "new") && !await ClickGeneralThenNewAsync(master))
        {
            throw new LogisysException(
                "Could not click the branch New button (the one beside Update and Delete).");
        }

        if (!await WaitForClearedBranchAsync(master))
        {
            throw new LogisysException("Branch New did not clear the branch form.");
        }

        await FillAsync(master, "branchName", branchName);
        await FillAsync(master, "address1", row.BranchAddress1);
        await FillAsync(master, "address2", row.BranchAddress2);
        await FillAsync(master, "address3", row.BranchAddress3);
        await FillLookupAsync(master, "country", row.Country);
        await FillLookupAsync(master, "state", row.State);
        await FillLookupAsync(master, "city", row.City);
        await FillAsync(master, "postal", row.PostalCode);
        await FillAsync(master, "telephone", row.Telephone);

        if (!await ClickBranchActionAsync(master, "update"))
        {
            throw new LogisysException("Could not click the branch Update button beside Cancel and Delete.");
        }

        if (!await WaitUntilBranchListedAsync(master, branchName))
        {
            throw new LogisysException($"Branch \"{branchName}\" did not appear in the branch list after Update.");
        }

        return branchName;
    }

    private async Task<string> ApplyCodAndSaveAsync(IPage master)
    {
        if (!await ClickAccountInfoAsync(master))
        {
            throw new LogisysException("Account Info did not open after the branch was added.");
        }

        if (!await ClickCustomerAsync(master))
        {
            throw new LogisysException("Could not open Account Info → Customer.");
        }

        await master.WaitForTimeoutAsync(600);
        string codNote;
        if (await HasCreditOrUnlimitedAsync(master))
        {
            codNote = "Cash On Delivery left unchanged because Credit Limit or Unlimited is set.";
        }
        else
        {
            var tick = await TickCodIfClearAsync(master);
            codNote = tick switch
            {
                "already" => "Cash On Delivery was already checked.",
                "checked" => "Cash On Delivery checked.",
                _ => throw new LogisysException("Cash On Delivery was not found on Account Info → Customer.")
            };
        }

        if (!await ClickSaveCloseAsync(master))
        {
            throw new LogisysException("Save & Close was not available after the branch update.");
        }

        return codNote;
    }

    private async Task<bool> ClickGeneralThenNewAsync(IPage page)
    {
        await EvalBoolAsync(page, """
            () => {
              if (typeof tsMain_Handler === 'undefined' || !tsMain_Handler) return false;
              const norm = (n) => (n.innerText || n.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
              const li = [...document.querySelectorAll('[id^="tsMainItem"]')].find(n => norm(n) === 'general');
              if (!li) return false;
              li.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, view: window }));
              return true;
            }
            """);
        await page.WaitForTimeoutAsync(700);
        return await ClickBranchActionAsync(page, "new");
    }

    private async Task<List<string>> ReadBranchNamesAsync(IPage page)
    {
        var raw = await EvalStringAsync(page, BranchJs, "names", "");
        if (string.IsNullOrWhiteSpace(raw) || raw == "no-panel" || !raw.StartsWith("names:", StringComparison.Ordinal))
        {
            return [];
        }

        return raw["names:".Length..].Split('\u001f', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<bool> ClickBranchActionAsync(IPage page, string action) =>
        (await EvalStringAsync(page, BranchJs, action, "")) == "ok";

    private async Task<bool> WaitForClearedBranchAsync(IPage page)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var state = await EvalStringAsync(page, BranchJs, "cleared", "");
            if (state == "yes")
            {
                return true;
            }

            await page.WaitForTimeoutAsync(250);
        }

        return false;
    }

    private async Task<bool> WaitUntilBranchListedAsync(IPage page, string branchName)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var state = await EvalStringAsync(page, BranchJs, "committed", branchName);
            if (state is "listed" or "selected")
            {
                return true;
            }

            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 2_000 });
            }
            catch (TimeoutException)
            {
            }
            catch (PlaywrightException)
            {
            }

            await page.WaitForTimeoutAsync(400);
        }

        return false;
    }

    private async Task FillAsync(IPage page, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var text = value.Trim();
        var result = await EvalStringAsync(page, BranchJs, "fill", key + "\u001f" + text);
        if (result == "ok")
        {
            return;
        }

        throw new LogisysException(FillFailure(key, text, result));
    }

    private async Task FillLookupAsync(IPage page, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var text = value.Trim();
        string result;
        try
        {
            result = await EvalStringAsync(page, BranchJs, "fill", key + "\u001f" + text);
        }
        catch (PlaywrightException)
        {
            result = "posted";
        }

        try
        {
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 8_000 });
        }
        catch (TimeoutException)
        {
        }
        catch (PlaywrightException)
        {
        }

        await page.WaitForTimeoutAsync(500);
        try
        {
            await EvalStringAsync(page, BranchJs, "pick", key + "\u001f" + text);
        }
        catch (PlaywrightException)
        {
        }

        await page.WaitForTimeoutAsync(400);
        var shown = await EvalStringAsync(page, BranchJs, "read", key);
        if (shown.StartsWith("value:", StringComparison.Ordinal) && Compact(shown["value:".Length..]) == Compact(text))
        {
            return;
        }

        throw new LogisysException(FillFailure(key, text, result == "ok" ? "value-not-kept:" + shown : result));
    }

    private static string FillFailure(string key, string value, string result) => result switch
    {
        "not-in-list" => $"\"{value}\" is not in the {FieldLabel(key)} list on the branch form.",
        "no-field" or "no-panel" => $"Could not find the {FieldLabel(key)} field on the branch form.",
        _ => $"Could not fill {FieldLabel(key)} \"{value}\" on the branch form ({result})."
    };

    private static string FieldLabel(string key) => key switch
    {
        "branchName" => "branch name",
        "address1" => "address line 1",
        "address2" => "address line 2",
        "address3" => "address line 3",
        "postal" => "postal code",
        "telephone" => "telephone",
        _ => key
    };

    private static async Task<bool> WaitForMasterAsync(IPage page)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await EvalBoolAsync(page, """
                () => typeof tsMain_Handler !== 'undefined' && !!tsMain_Handler
                  && !!(document.getElementById('TaskButtons1_dvEdit')
                    || document.getElementById('TaskButtons1_dvSaveClose')
                    || document.getElementById('TaskButtons1_dvClose'))
                """))
            {
                return true;
            }

            await page.WaitForTimeoutAsync(250);
        }

        return false;
    }

    private static async Task<bool> EnsureEditingAsync(IPage page)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await IsEditingAsync(page))
            {
                return true;
            }

            await EvalBoolAsync(page, """
                () => {
                  const btn = document.getElementById('TaskButtons1_dvEdit');
                  if (!btn || btn.disabled || btn.classList.contains('aspNetDisabled')) return false;
                  btn.scrollIntoView({ block: 'center', inline: 'nearest' });
                  btn.click();
                  return true;
                }
                """);
            try
            {
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 15_000 });
            }
            catch (TimeoutException)
            {
            }
            catch (PlaywrightException)
            {
            }

            await page.WaitForTimeoutAsync(800);
        }

        return await IsEditingAsync(page);
    }

    private static async Task<bool> IsEditingAsync(IPage page) =>
        await EvalBoolAsync(page, """
            () => {
              const edit = document.getElementById('TaskButtons1_dvEdit');
              const save = document.getElementById('TaskButtons1_dvSave')
                || document.getElementById('TaskButtons1_dvSaveClose');
              if (!edit || !save) return false;
              const editOff = edit.disabled || edit.classList.contains('aspNetDisabled');
              const saveOn = !save.disabled && !save.classList.contains('aspNetDisabled');
              return editOff && saveOn;
            }
            """);

    private static async Task<bool> ClickAccountInfoAsync(IPage page)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (await AccountInfoActiveAsync(page))
            {
                return true;
            }

            await EvalBoolAsync(page, """
                () => {
                  if (typeof tsMain_Handler === 'undefined' || !tsMain_Handler) return false;
                  const norm = (n) => (n.innerText || n.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const li = [...document.querySelectorAll('[id^="tsMainItem"]')].find(n => norm(n) === 'account info')
                    || document.getElementById('tsMainItem6');
                  if (!li) return false;
                  li.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, view: window }));
                  return true;
                }
                """);
            await page.WaitForTimeoutAsync(900);
        }

        return await AccountInfoActiveAsync(page);
    }

    private static async Task<bool> AccountInfoActiveAsync(IPage page) =>
        await EvalBoolAsync(page, """
            () => {
              const norm = (n) => (n.innerText || n.textContent || '').replace(/\s+/g, ' ').trim().toLowerCase();
              const li = [...document.querySelectorAll('[id^="tsMainItem"]')].find(n => norm(n) === 'account info')
                || document.getElementById('tsMainItem6');
              return !!(li && (li.className || '').toString().includes('linkOn'));
            }
            """);

    private static async Task<bool> ClickCustomerAsync(IPage page)
    {
        if (await EvalBoolAsync(page, """
            () => {
              const li = document.getElementById('tabCustVendAccInfoItem1');
              if (!li) return false;
              li.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, view: window }));
              return true;
            }
            """))
        {
            return true;
        }

        return await EvalBoolAsync(page, """
            () => {
              const el = [...document.querySelectorAll('a, span, td, li, div, label')].find(n => {
                const t = (n.textContent || '').replace(/\s+/g, ' ').trim();
                return t === 'Customer' && n.children.length < 3;
              });
              if (!el) return false;
              el.click();
              return true;
            }
            """);
    }

    private static async Task<bool> HasCreditOrUnlimitedAsync(IPage page)
    {
        var result = await EvalStringAsync(page, """
            (request) => {
              const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
              const nodes = [...document.querySelectorAll('label, span, td, div, th')];
              const creditLabel = nodes.find(n => norm(n.textContent) === 'credit limit' && (n.textContent || '').length < 40);
              let amountText = '';
              if (creditLabel) {
                const root = creditLabel.closest('tr, td, div, label') || creditLabel.parentElement;
                const input = root && root.querySelector
                  ? root.querySelector('input:not([type="checkbox"]):not([type="hidden"])')
                  : null;
                const box = input
                  || document.evaluate("following::input[not(@type='checkbox') and not(@type='hidden')][1]", creditLabel, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
                if (box) amountText = (box.value || box.getAttribute('value') || '').trim();
              }
              const unlimitedLabel = nodes.find(n => norm(n.textContent) === 'unlimited' && (n.textContent || '').length < 40);
              if (!creditLabel && !unlimitedLabel) return 'no-panel';
              let unlimited = false;
              if (unlimitedLabel) {
                const scope = unlimitedLabel.closest('label, td, tr, div') || unlimitedLabel.parentElement;
                const cb = (scope && scope.querySelector('input[type="checkbox"]'))
                  || document.evaluate("preceding::input[@type='checkbox'][1]", unlimitedLabel, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue
                  || document.evaluate("following::input[@type='checkbox'][1]", unlimitedLabel, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
                unlimited = !!(cb && (cb.checked || cb.getAttribute('checked') != null));
              }
              const cleaned = (amountText || '').replace(/,/g, '').replace(/[^\d.\-]/g, '');
              const amount = cleaned === '' ? 0 : Number.parseFloat(cleaned);
              if (Number.isFinite(amount) && Math.abs(amount) > 0.00001) return 'limit';
              if (unlimited) return 'unlimited';
              return 'clear';
            }
            """, "credit", "");
        return result is "limit" or "unlimited";
    }

    private static async Task<string> TickCodIfClearAsync(IPage page)
    {
        return await EvalStringAsync(page, """
            (request) => {
              const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
              const label = [...document.querySelectorAll('label, span, td, div')].find(n => norm(n.textContent) === 'cash on delivery' && (n.textContent || '').length < 40);
              if (!label) return 'no-panel';
              const scope = label.closest('label, td, tr, div') || label.parentElement;
              const box = (scope && scope.querySelector('input[type="checkbox"]'))
                || document.evaluate("preceding::input[@type='checkbox'][1]", label, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue
                || document.evaluate("following::input[@type='checkbox'][1]", label, null, XPathResult.FIRST_ORDERED_NODE_TYPE, null).singleNodeValue;
              if (!box) return 'missing';
              if (box.checked) return 'already';
              box.click();
              return box.checked ? 'checked' : 'missing';
            }
            """, "cod", "");
    }

    private static async Task<bool> ClickSaveCloseAsync(IPage page)
    {
        try
        {
            var clicked = await EvalBoolAsync(page, """
                () => {
                  const btn = document.getElementById('TaskButtons1_dvSaveClose')
                    || document.getElementById('TaskButtons1_dvSave');
                  if (!btn || btn.disabled || btn.classList.contains('aspNetDisabled')) return false;
                  btn.scrollIntoView({ block: 'center', inline: 'nearest' });
                  btn.click();
                  return true;
                }
                """);
            if (!clicked)
            {
                return false;
            }

            try
            {
                await page.WaitForTimeoutAsync(800);
            }
            catch (PlaywrightException ex) when (LogisysBrowserSession.IsClosedError(ex))
            {
            }

            return true;
        }
        catch (PlaywrightException ex) when (LogisysBrowserSession.IsClosedError(ex))
        {
            return true;
        }
    }

    private static async Task<string> EvalStringAsync(IPage page, string script, string action, string value)
    {
        string? last = null;
        foreach (var frame in page.Frames)
        {
            try
            {
                var result = await frame.EvaluateAsync<string>(script, new { action, value });
                if (!string.IsNullOrEmpty(result) && result != "no-panel")
                {
                    return result;
                }

                last = result;
            }
            catch (PlaywrightException)
            {
            }
        }

        return last ?? "no-panel";
    }

    private static async Task<bool> EvalBoolAsync(IPage page, string script)
    {
        foreach (var frame in page.Frames)
        {
            try
            {
                if (await frame.EvaluateAsync<bool>(script))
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

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    private static string FirstText(params string?[] values) =>
        values.FirstOrDefault(HasText)?.Trim() ?? string.Empty;

    private static string FirstLine(string message)
    {
        var line = message.Split('\n', 2)[0].Trim();
        return line.Length <= 500 ? line : line[..500];
    }

    // One script for the branch panel. The C# side passes { action, value }.
    // value for fill/pick/read/committed is "key<unit separator>text" or just the branch name.
    private const string BranchJs = """
        (request) => {
          const action = (request && request.action) || '';
          const payload = (request && request.value) || '';
          const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase().replace(/[:*]/g, '').trim();
          const clean = (t) => (t || '').replace(/\s+/g, ' ').trim();
          const visible = (el) => {
            if (!el) return false;
            const style = getComputedStyle(el);
            if (style.display === 'none' || style.visibility === 'hidden') return false;
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          };
          const buttonText = (el) => clean(el.value || el.innerText || el.textContent).toLowerCase();
          const excluded = (el) => {
            const id = el.id || '';
            return id.startsWith('TaskButtons') || id.startsWith('NotesControl');
          };
          const isButton = (el) => {
            const type = (el.type || '').toLowerCase();
            return type === 'button' || type === 'submit' || type === 'reset' || el.tagName === 'BUTTON';
          };
          const buttons = () => [...document.querySelectorAll('input[type="button"], input[type="submit"], button, a')]
            .filter(el => visible(el) && !el.disabled && !el.classList.contains('aspNetDisabled') && !excluded(el));
          const labeled = (name) => buttons().filter(el => buttonText(el) === name);
          const center = (el) => {
            const rect = el.getBoundingClientRect();
            return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
          };
          const distance = (a, b) => {
            const ca = center(a);
            const cb = center(b);
            return Math.hypot(ca.x - cb.x, ca.y - cb.y);
          };
          const cluster = (want) => {
            const updates = labeled('update');
            const deletes = labeled('delete');
            const partners = want === 'update' ? labeled('cancel') : labeled('new').concat(labeled('cancel'));
            const targets = want === 'update' ? updates : labeled(want);
            let best = null;
            let bestScore = 1e9;
            for (const target of targets) {
              for (const partner of partners) {
                for (const del of deletes) {
                  const score = distance(target, partner) + distance(partner, del) + distance(target, del);
                  if (score < bestScore) {
                    bestScore = score;
                    best = target;
                  }
                }
              }
            }
            return bestScore < 900 ? best : null;
          };
          const anchor = () => cluster('update') || cluster('new') || cluster('cancel');
          const panelOf = (button) => {
            let el = button.parentElement;
            for (let depth = 0; depth < 12 && el; depth++) {
              const text = norm(el.innerText || '');
              if (text.includes('country') && text.includes('address') && !el.querySelector('#TaskButtons1_dvEdit')) {
                return el;
              }
              el = el.parentElement;
            }
            return button.parentElement || document.body;
          };
          const fields = {
            branchName: { ids: ['txtBranchName', 'txtBranchNm'], labels: ['branch name', 'name'] },
            address1: { ids: ['txtAddress1', 'txtBranchAdd1', 'txtAdd1', 'txtAddress'], labels: ['address', 'address 1', 'address1', 'branch address', 'address line 1'] },
            address2: { ids: ['txtAddress2', 'txtBranchAdd2', 'txtAdd2'], labels: ['address 2', 'address2', 'address line 2'] },
            address3: { ids: ['txtAddress3', 'txtBranchAdd3', 'txtAdd3'], labels: ['address 3', 'address3', 'address line 3'] },
            country: { ids: ['ddlCountry', 'txtCountry'], labels: ['country'] },
            state: { ids: ['ddlState', 'txtState', 'ddlBranchState'], labels: ['state', 'state / province', 'province'] },
            city: { ids: ['txtCity', 'ddlCity'], labels: ['city'] },
            postal: { ids: ['txtPostalCode', 'txtPinCode', 'txtPin', 'txtZip'], labels: ['postal code', 'pin code', 'pincode', 'zip code', 'zip', 'postal', 'pin'] },
            telephone: { ids: ['txtTelephone', 'txtTelNo', 'txtPhone', 'txtTelephoneNo', 'txtTel'], labels: ['telephone', 'telephone no', 'phone', 'phone no', 'tel', 'mobile'] }
          };
          const idMatch = (current, want) => current === want || current.endsWith('_' + want);
          const byId = (panel, ids) => {
            const all = [...panel.querySelectorAll('input, select, textarea')];
            for (const id of ids) {
              const want = id.toLowerCase();
              const el = all.find(node => idMatch((node.id || '').toLowerCase(), want) && visible(node) && !isButton(node) && node.type !== 'hidden');
              if (el) return el;
            }
            return null;
          };
          const controlNear = (label) => {
            const row = label.closest('tr');
            if (row) {
              const inputs = [...row.querySelectorAll('input, select, textarea')]
                .filter(el => !isButton(el) && el.type !== 'hidden' && el.type !== 'checkbox' && !label.contains(el));
              if (inputs.length) return inputs[0];
            }
            const cell = label.closest('td');
            if (cell && cell.nextElementSibling) {
              const el = [...cell.nextElementSibling.querySelectorAll('input, select, textarea')]
                .find(node => !isButton(node) && node.type !== 'hidden' && node.type !== 'checkbox');
              if (el) return el;
            }
            return null;
          };
          const byLabel = (panel, labels) => {
            const nodes = [...panel.querySelectorAll('td, th, label, span, div')];
            for (const want of labels) {
              const label = nodes.find(node => {
                const text = norm(node.innerText || node.textContent);
                return text === want && (node.innerText || '').length <= 40;
              });
              if (!label) continue;
              const el = controlNear(label);
              if (el && visible(el)) return el;
            }
            return null;
          };
          const findControl = (panel, key) => {
            const spec = fields[key];
            if (!spec) return null;
            return byId(panel, spec.ids) || byLabel(panel, spec.labels);
          };
          const readControl = (el) => {
            if (!el) return '';
            if (el.tagName === 'SELECT') return clean((el.options[el.selectedIndex] || {}).text || '');
            return clean(el.value || '');
          };
          const splitPayload = () => {
            const cut = payload.indexOf('\u001f');
            if (cut < 0) return { key: payload, text: '' };
            return { key: payload.slice(0, cut), text: payload.slice(cut + 1) };
          };
          const button = anchor();
          if (!button && action !== 'credit') return 'no-panel';
          const panel = button ? panelOf(button) : document.body;
          const listNames = (includeInput) => {
            const names = [];
            const push = (text) => {
              const value = clean(text);
              if (!value || value.length > 80) return;
              const low = value.toLowerCase();
              if (['new', 'update', 'delete', 'cancel', '--select--', 'select', '-select-', ''].includes(low)) return;
              names.push(value);
            };
            const nameInput = findControl(panel, 'branchName');
            const left = nameInput ? nameInput.getBoundingClientRect().left : button.getBoundingClientRect().left;
            const root = panel.parentElement || panel;
            for (const sel of root.querySelectorAll('select')) {
              const id = (sel.id || '').toLowerCase();
              if (id.includes('country') || id.includes('state') || id.includes('city')) continue;
              if (sel.options.length > 25) continue;
              const rect = sel.getBoundingClientRect();
              const listLike = sel.size > 1 || sel.multiple || (rect.left + rect.width) <= left + 8;
              if (!listLike) continue;
              for (const option of sel.options) push(option.text);
            }
            const skip = new Set(['new', 'update', 'delete', 'cancel', 'address', 'address 1', 'address 2', 'address 3', 'country', 'state', 'city', 'name', 'branch name', 'postal code', 'pin code', 'telephone', 'phone', 'fax', 'email', 'e-mail', 'sales person', 'save', 'save & close', 'edit', 'close', 'general', 'account info']);
            for (const el of root.querySelectorAll('option, a, td, li, div, span')) {
              if (el.children.length > 2) continue;
              const rect = el.getBoundingClientRect();
              if (rect.width < 24 || rect.height < 10 || rect.height > 36) continue;
              if (rect.right > left - 1) continue;
              const text = clean(el.innerText || el.textContent);
              if (!text || text.length > 80 || skip.has(text.toLowerCase())) continue;
              push(text);
            }
            if (includeInput && nameInput) push(readControl(nameInput));
            return [...new Set(names)];
          };
          if (action === 'names') return 'names:' + listNames(true).join('\u001f');
          if (action === 'new' || action === 'update') {
            const target = cluster(action);
            if (!target) return 'no-panel';
            target.scrollIntoView({ block: 'center', inline: 'nearest' });
            target.click();
            return 'ok';
          }
          if (action === 'cleared') {
            const cancel = cluster('cancel');
            const nameInput = findControl(panel, 'branchName');
            if (cancel && nameInput && clean(nameInput.value || '') === '') return 'yes';
            return 'no';
          }
          if (action === 'committed') {
            const want = norm(payload);
            if (listNames(false).some(name => norm(name) === want)) return 'listed';
            const cancel = labeled('cancel').length > 0;
            const created = labeled('new').length > 0;
            const nameInput = findControl(panel, 'branchName');
            if (!cancel && created && nameInput && norm(readControl(nameInput)) === want) return 'selected';
            return 'no';
          }
          const parts = splitPayload();
          const control = findControl(panel, parts.key);
          if (!control) return 'no-field';
          if (action === 'read') return 'value:' + readControl(control);
          if (action === 'pick') {
            const want = norm(parts.text);
            const box = control.getBoundingClientRect();
            const item = [...document.querySelectorAll('li, td, a, div, span, option')].find(node => {
              if (node === control || !visible(node)) return false;
              if (norm(node.innerText || node.textContent) !== want) return false;
              const rect = node.getBoundingClientRect();
              if (rect.height < 8 || rect.height > 42 || rect.width < 20) return false;
              return Math.abs(rect.top - box.bottom) < 240 && Math.abs(rect.left - box.left) < 240;
            });
            if (!item) return 'none';
            item.click();
            return 'ok';
          }
          if (action === 'fill') {
            if (control.tagName === 'SELECT') {
              const want = norm(parts.text);
              const options = [...control.options];
              let option = options.find(item => norm(item.text) === want || norm(item.value) === want);
              if (!option && want.length >= 4) {
                option = options.find(item => norm(item.text).includes(want));
              }
              if (!option) return 'not-in-list';
              control.value = option.value;
              control.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            }
            const proto = control.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value');
            if (setter && setter.set) setter.set.call(control, parts.text);
            else control.value = parts.text;
            control.dispatchEvent(new Event('input', { bubbles: true }));
            control.dispatchEvent(new Event('change', { bubbles: true }));
            return 'ok';
          }
          return 'no-panel';
        }
        """;
}
