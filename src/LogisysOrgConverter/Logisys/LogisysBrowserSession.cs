using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;

namespace LogisysOrgConverter.Logisys;

public sealed class LogisysException : Exception
{
    public LogisysException(string message) : base(message)
    {
    }
}

// One Softlink Edge for the whole flow:
// 1) Logisys:Headless starts a signed-in profile with --headless=new (no window).
// 2) The Security Code still opens a normal visible Edge.
// 3) Attach connects over CDP and leaves that Edge running when the run finishes.
public sealed class LogisysBrowserSession : IAsyncDisposable
{
    private const int DebugPort = 9333;

    private readonly LogisysOptions _options;
    private readonly ILogger<LogisysBrowserSession> _logger;
    private readonly string _profileDir;
    private readonly string _markerPath;
    private readonly string _debugFolder;
    private readonly LogisysOrgConverter.Logging.LogisysBrowserSessionAccessor _contextAccessor;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool? _edgeHeadless;
    private bool _viewportHooked;

    public LogisysBrowserSession(
        IOptions<LogisysOptions> options,
        IWebHostEnvironment environment,
        LogisysOrgConverter.Logging.LogisysBrowserSessionAccessor contextAccessor,
        ILogger<LogisysBrowserSession> logger)
    {
        _options = options.Value;
        _logger = logger;
        _contextAccessor = contextAccessor;
        _profileDir = Path.Combine(environment.ContentRootPath, "SoftlinkSession");
        _markerPath = Path.Combine(_profileDir, ".signed-in");
        _debugFolder = Path.Combine(environment.ContentRootPath, "App_Data", "softlink-debug");
    }

    public string BaseUrl => (_options.BaseUrl ?? string.Empty).TrimEnd('/');

    public string UserName => (_options.UserName ?? string.Empty).Trim();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl);

    public bool HasSignedIn => File.Exists(_markerPath);

    public bool PrefersHeadless => _options.Headless;

    public string DebugFolder => _debugFolder;

    // Starts a visible Softlink Edge for the Security Code. Does not use Playwright.
    public string OpenSignInWindow()
    {
        if (!IsConfigured)
        {
            throw new LogisysException("Logisys:BaseUrl is not set in appsettings.");
        }

        Directory.CreateDirectory(_profileDir);
        if (PortOpen(DebugPort) && !EdgeIsHeadless())
        {
            var whoOpen = string.IsNullOrWhiteSpace(UserName) ? "your Softlink User Id" : UserName;
            return $"Softlink Edge is already open. Finish Security Code + Log In + Submit for Gurugram in that window, leave it open, then click Attach documents. Signed in as {whoOpen} when credentials are configured.";
        }

        // A hidden Edge holds the same profile, so it has to close before a visible window can open.
        StopSoftlinkEdge();
        WaitForPortClosed();
        StartEdge(headless: false);
        var who = string.IsNullOrWhiteSpace(UserName) ? "your Softlink User Id" : UserName;
        return $"Softlink Edge opened. Sign in as {who}, type the Security Code, click Log In, Submit for Gurugram, then leave that Edge window open and click Attach documents. Do not close Edge.";
    }

    public void MarkSignedIn()
    {
        Directory.CreateDirectory(_profileDir);
        File.WriteAllText(_markerPath, DateTime.UtcNow.ToString("o"));
    }

    /// <summary>
    /// Opens Softlink Edge (same as the old Sign-in button) if needed, waits for the debug port,
    /// then waits for Security Code + Log In + company Submit — so automation does not require
    /// Edge to be left open beforehand.
    /// </summary>
    public async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new LogisysException("Logisys:BaseUrl is not set in appsettings.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_profileDir);
            Directory.CreateDirectory(_debugFolder);
            await EnsureEdgeOpenAsync(cancellationToken);
            var page = await ConnectAndWaitForSignInAsync(cancellationToken);
            MarkSignedIn();
            _logger.LogInformation("Softlink session ready at {Url}", page.Url);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> RunAsync<T>(Func<IPage, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new LogisysException("Logisys:BaseUrl is not set in appsettings.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_profileDir);
            Directory.CreateDirectory(_debugFolder);

            try
            {
                await EnsureEdgeOpenAsync(cancellationToken);
                var page = await ConnectAndWaitForSignInAsync(cancellationToken);
                MarkSignedIn();
                // Never close Edge here — ConnectOverCDP does not own the process; leave the window open.
                return await work(page, cancellationToken);
            }
            catch (PlaywrightException ex) when (IsClosed(ex))
            {
                _browser = null;
                throw ClosedWindow();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureEdgeOpenAsync(CancellationToken cancellationToken)
    {
        if (await PortOpenAsync(DebugPort, cancellationToken))
        {
            // A signed-in window left over from a headed run would keep Logi-Sys on screen.
            if (_options.Headless && HasSignedIn && !EdgeIsHeadless())
            {
                _logger.LogInformation("Closing the visible Softlink Edge so this signed-in run can continue without a window.");
                await ReleaseBrowserAsync();
                StopSoftlinkEdge();
                await WaitForPortClosedAsync(cancellationToken);
            }

            if (await PortOpenAsync(DebugPort, cancellationToken))
            {
                _logger.LogInformation(
                    EdgeIsHeadless()
                        ? "Reusing the headless Softlink Edge already running."
                        : "Reusing the Softlink Edge window already open.");
                return;
            }
        }

        // No captcha any more: sign-in is fully automated, so headless does not depend on
        // having signed in before.
        var headless = _options.Headless;
        if (headless)
        {
            _logger.LogInformation("Opening headless Softlink Edge. A window appears only if the Security Code is required.");
        }
        else if (_options.Headless)
        {
            _logger.LogInformation("Opening a visible Softlink Edge for the first Security Code sign-in.");
        }
        else
        {
            _logger.LogInformation("Opening Softlink Edge for Security Code + Log In.");
        }

        StartEdge(headless);
        var startup = headless
            ? TimeSpan.FromSeconds(30)
            : TimeSpan.FromMinutes(Math.Max(1, _options.LoginWaitMinutes));
        if (await WaitForPortAsync(cancellationToken, startup))
        {
            return;
        }

        if (!headless)
        {
            throw EdgeDidNotOpen();
        }

        _logger.LogWarning("Headless Softlink Edge did not open. Starting a visible window instead.");
        await ReleaseBrowserAsync();
        StopSoftlinkEdge();
        await WaitForPortClosedAsync(cancellationToken);
        StartEdge(headless: false);
        if (!await WaitForPortAsync(cancellationToken, TimeSpan.FromMinutes(Math.Max(1, _options.LoginWaitMinutes))))
        {
            throw EdgeDidNotOpen();
        }
    }

    private async Task<IPage> ConnectAndWaitForSignInAsync(CancellationToken cancellationToken)
    {
        var page = await AttachSoftlinkPageAsync();

        // Logi-Sys no longer asks for a Security Code, so a headless Edge can sign in on its own.
        // The old code closed the hidden Edge here and opened a window for the captcha.

        var context = page.Context;

        // Softlink sometimes bounces back to Login when Attach connects. Wait in the same
        // window for you to sign in again — do not navigate away or autofill captcha.
        if (await IsLoginPageAsync(page))
        {
            page = await PickSoftlinkPageAsync(context);
            await page.BringToFrontAsync();
        }

        if (await IsLoginPageAsync(page))
        {
            var minutes = Math.Max(1, _options.LoginWaitMinutes);

            // Logi-Sys is single-session. When the account is already signed in elsewhere it asks,
            // via a native confirm(), whether to kill the other session. Playwright DISMISSES
            // dialogs when nothing is listening, so confirm() returned false ("keep the other
            // session") and sign-in silently stayed on Login. Answer it instead.
            void OnLoginDialog(object? sender, IDialog dialog)
            {
                _ = AnswerLoginDialogAsync(dialog);
            }

            page.Dialog += OnLoginDialog;
            try
            {
            await TryFillLoginCredentialsAsync(page, focusSecurityCode: false);
            _logger.LogInformation(
                "Softlink is on Login; signing in as {UserName}. Waiting up to {Minutes} minute(s).",
                UserName,
                minutes);
            await page.WaitForTimeoutAsync(500);
            if (!await TryClickLogInAsync(page))
            {
                _logger.LogWarning("The Log In button was not found on the Softlink login page.");
            }

            var deadline = DateTime.UtcNow.AddMinutes(minutes);
            var lastFill = DateTime.UtcNow;
            while (DateTime.UtcNow < deadline && await IsLoginPageAsync(page))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var better = await PickSoftlinkPageAsync(context);
                if (!await IsLoginPageAsync(better))
                {
                    page = better;
                    await page.BringToFrontAsync();
                    break;
                }

                // Sign-in succeeds into a company/branch step that is STILL served from /Login,
                // so IsLoginPageAsync stays true and this loop kept running. Clicking Log In again
                // there just resets the screen - submit the company instead.
                if (await IsCompanySelectionAsync(page))
                {
                    _logger.LogInformation("Logi-Sys company/branch step reached; submitting.");
                    await TrySubmitCompanyAsync(page);
                    await page.WaitForTimeoutAsync(1_500);
                    continue;
                }

                // Softlink sometimes clears the form; refill and submit again every few seconds.
                if ((DateTime.UtcNow - lastFill).TotalSeconds >= 6)
                {
                    await TryFillLoginCredentialsAsync(page, focusSecurityCode: false);
                    await page.WaitForTimeoutAsync(400);
                    await TryClickLogInAsync(page);
                    lastFill = DateTime.UtcNow;
                }

                await page.WaitForTimeoutAsync(2_000);
            }
            }
            finally
            {
                page.Dialog -= OnLoginDialog;
            }
        }

        if (await IsLoginPageAsync(page))
        {
            await CaptureAsync(page, "still-on-login");
            throw new LogisysException(
                "Softlink is still on Login. User Id and Password are filled from config when set — type the Security Code, click Log In, Submit for Gurugram, and leave Edge open.");
        }

        // Only the company/branch screen has these dropdowns. Default.aspx is already signed in.
        await TrySubmitCompanyAsync(page);
        if (await IsLoginPageAsync(page))
        {
            throw new LogisysException(
                "Softlink sign-in did not finish. Complete Log In and Submit in the Edge window the service opened, leave it open, and the pipeline will continue.");
        }

        return page;
    }

    public static bool IsClosedError(Exception ex) =>
        ex.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
        || ex.GetType().Name.Contains("TargetClosed", StringComparison.OrdinalIgnoreCase);

    // Save & Close closes Organization Master; pick another live Softlink tab for the next org / Notes.
    public static async Task<IPage> EnsureLivePageAsync(IPage page)
    {
        try
        {
            if (!page.IsClosed)
            {
                return page;
            }
        }
        catch (PlaywrightException)
        {
        }

        return await PickSoftlinkPageAsync(page.Context);
    }

    public static async Task<IPage> PickSoftlinkPageAsync(IBrowserContext context)
    {
        var pages = context.Pages.Where(candidate =>
        {
            try
            {
                return !candidate.IsClosed;
            }
            catch (PlaywrightException)
            {
                return false;
            }
        }).ToList();
        if (pages.Count == 0)
        {
            return await context.NewPageAsync();
        }

        // Prefer a signed-in Softlink tab (home / org master), never a Login tab if another exists.
        foreach (var page in pages)
        {
            var url = page.Url ?? string.Empty;
            if (IsLoginUrl(url))
            {
                continue;
            }

            if (url.Contains("NewHomePage", StringComparison.OrdinalIgnoreCase)
                || url.Contains("OrganizationMaster", StringComparison.OrdinalIgnoreCase)
                || url.Contains("Default.aspx", StringComparison.OrdinalIgnoreCase)
                || url.Contains("mylogisys.com", StringComparison.OrdinalIgnoreCase))
            {
                return page;
            }
        }

        return pages.FirstOrDefault(page => !IsLoginUrl(page.Url)) ?? pages[0];
    }

    public static async Task<bool> IsLoginPageAsync(IPage page)
    {
        // Only the real Softlink Login screen — home/org pages can contain other user/password fields.
        if (IsLoginUrl(page.Url))
        {
            return true;
        }

        try
        {
            var security = page.GetByPlaceholder("Security Code");
            return await security.CountAsync() > 0 && await security.First.IsVisibleAsync();
        }
        catch (PlaywrightException)
        {
            return IsLoginUrl(page.Url);
        }
    }

    /// <summary>
    /// Fills Softlink User Id + Password from Logisys options. Does not touch Security Code (captcha).
    /// </summary>
    private async Task TryFillLoginCredentialsAsync(IPage page, bool focusSecurityCode = true)
    {
        var userName = UserName;
        var password = (_options.Password ?? string.Empty);
        if (string.IsNullOrWhiteSpace(userName) && string.IsNullOrWhiteSpace(password))
        {
            return;
        }

        try
        {
            if (!await IsLoginPageAsync(page))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(userName))
            {
                var user = page.GetByPlaceholder("User Id");
                if (await user.CountAsync() > 0 && await user.First.IsVisibleAsync())
                {
                    var current = await user.First.InputValueAsync();
                    if (!string.Equals(current, userName, StringComparison.Ordinal))
                    {
                        await user.First.FillAsync(userName);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(password))
            {
                var pass = page.GetByPlaceholder("Password", new PageGetByPlaceholderOptions { Exact = true });
                if (await pass.CountAsync() == 0)
                {
                    pass = page.Locator("input[type='password']:visible");
                }

                if (await pass.CountAsync() > 0 && await pass.First.IsVisibleAsync())
                {
                    var current = await pass.First.InputValueAsync();
                    if (!string.Equals(current, password, StringComparison.Ordinal))
                    {
                        await pass.First.FillAsync(password);
                    }
                }
            }

            // Leave focus on Security Code so the operator only types the captcha - but ONLY on
            // the first pass. The refill loop runs every 4s, and stealing focus on every pass
            // interrupted the operator mid-captcha and could fire validation that refreshed it.
            if (focusSecurityCode)
            {
                var security = page.GetByPlaceholder("Security Code");
                if (await security.CountAsync() > 0 && await security.First.IsVisibleAsync())
                {
                    await security.First.FocusAsync();
                }

                _logger.LogInformation(
                    "Filled Softlink login fields for {UserName}; enter Security Code and click Log In.",
                    string.IsNullOrWhiteSpace(userName) ? "(password only)" : userName);
            }
        }
        catch (PlaywrightException ex)
        {
            _logger.LogDebug(ex, "Could not autofill Softlink User Id / Password.");
        }
    }

    /// <summary>Clicks the Logi-Sys Log In button. One click only - the page is a React form
    /// whose own handler does the sign-in; extra clicks just re-submit.</summary>
    private static async Task<bool> TryClickLogInAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const btn = document.getElementById('btnLogin')
                    || [...document.querySelectorAll('button, input[type="submit"], input[type="button"], a')]
                         .find(b => ['log in', 'login', 'sign in', 'signin'].includes(norm(b.value || b.textContent)));
                  if (!btn || btn.disabled) return false;
                  btn.click();
                  return true;
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>
    /// Answers Logi-Sys sign-in dialogs. Accepts the "kill the other session" confirm so an
    /// unattended run can take over the single allowed session; anything unexpected is dismissed.
    /// </summary>
    private async Task AnswerLoginDialogAsync(IDialog dialog)
    {
        try
        {
            var message = (dialog.Message ?? string.Empty).Replace("\n", " ").Trim();
            var takeOver = message.Contains("another web portal", StringComparison.OrdinalIgnoreCase)
                || message.Contains("kill the other session", StringComparison.OrdinalIgnoreCase)
                || (message.Contains("session", StringComparison.OrdinalIgnoreCase)
                    && message.Contains("continue", StringComparison.OrdinalIgnoreCase));

            if (takeOver)
            {
                _logger.LogInformation("Logi-Sys asked: \"{Message}\" - accepting to take over the session.", message);
                await dialog.AcceptAsync();
                return;
            }

            _logger.LogInformation("Dismissing unexpected Logi-Sys dialog: \"{Message}\"", message);
            await dialog.DismissAsync();
        }
        catch (PlaywrightException ex)
        {
            _logger.LogDebug(ex, "Could not answer a Logi-Sys dialog.");
        }
    }

    /// <summary>
    /// True on the post-sign-in company/branch screen ("Hi {name}" + Submit). It lives on the
    /// same /Login URL as the sign-in form, so the URL alone cannot tell them apart.
    /// </summary>
    private static async Task<bool> IsCompanySelectionAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<bool>("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const vis = (el) => !!el && !!el.offsetParent;
                  // The dashboard also has a Submit and no login form, so "signed in" alone
                  // is not enough - this screen is the only one with a company dropdown.
                  const hasChoice = document.querySelectorAll('.react-select__control').length > 0
                                 || [...document.querySelectorAll('select')].some(vis);
                  if (!hasChoice) return false;
                  const all = [...document.querySelectorAll('button, input[type="submit"], input[type="button"], a')];
                  const submit = all.find(b => norm(b.value || b.textContent) === 'submit' && vis(b) && !b.disabled);
                  if (!submit) return false;
                  // The credentials form is gone once sign-in has succeeded.
                  const login = all.find(b => ['log in', 'login'].includes(norm(b.value || b.textContent)) && vis(b));
                  return !login && !vis(document.getElementById('txtUserId'));
                }
                """);
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    /// <summary>
    /// Chooses a value on the post-sign-in Company / Branch screen. Handles a native select and a
    /// custom dropdown, and reports which path worked so a failure is visible in the log.
    /// </summary>
    private async Task<string> SelectLoginChoiceAsync(IPage page, string wanted)
    {
        // 1. Native <select>: set the value and fire the events the page listens for.
        try
        {
            var viaSelect = await page.EvaluateAsync<string>("""
                (wanted) => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const want = norm(wanted);
                  for (const sel of document.querySelectorAll('select')) {
                    if (!sel.offsetParent) continue;
                    const opt = [...sel.options].find(o => norm(o.textContent) === want || norm(o.value) === want);
                    if (!opt) continue;
                    if (norm(sel.value) === norm(opt.value)) return 'already selected';
                    sel.value = opt.value;
                    sel.dispatchEvent(new Event('input', { bubbles: true }));
                    sel.dispatchEvent(new Event('change', { bubbles: true }));
                    return 'selected in dropdown';
                  }
                  return '';
                }
                """, wanted);
            if (!string.IsNullOrEmpty(viaSelect))
            {
                return viaSelect;
            }
        }
        catch (PlaywrightException)
        {
        }

        // 2. react-select (UAT). Playwright actions are unusable on this control:
        //    .react-select__input-container overlays it, so clicks are intercepted and spin until
        //    the timeout. Do the whole thing in the page instead - set the input through React's
        //    native value setter (a plain .value assignment is swallowed by the controlled input),
        //    let it filter, then click the option. The result carries a trace so a miss says why.
        try
        {
            var outcome = await page.EvaluateAsync<string>("""
                async (wanted) => {
                  const log = [];
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const want = norm(wanted);
                  // Labels carry stray punctuation ("Inc." vs "Inc"), so keep a
                  // letters-and-digits form to compare against as well.
                  const loose = (t) => norm(t).replace(/[^a-z0-9 ]+/g, '').replace(/\s+/g, ' ').trim();
                  const wantLoose = loose(wanted);
                  const sleep = (ms) => new Promise(r => setTimeout(r, ms));

                  // React tracks the input's value internally; assigning .value directly is
                  // reverted on the next render. Go through the prototype setter it watches.
                  const setValue = (el, v) => {
                    const d = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
                    d.set.call(el, v);
                    el.dispatchEvent(new Event('input', { bubbles: true }));
                  };

                  const controls = [...document.querySelectorAll('.react-select__control')];
                  log.push('controls=' + controls.length);
                  if (!controls.length) {
                    const seen = [...document.querySelectorAll('[class*="control"], [class*="select"]')]
                      .slice(0, 12).map(e => e.tagName.toLowerCase() + '.' + String(e.className));
                    return 'MISS | no .react-select__control | saw=' + JSON.stringify(seen);
                  }

                  const shown = (control) => {
                    const el = control.querySelector('.react-select__single-value');
                    return el ? norm(el.textContent) : '';
                  };
                  const matches = (text) => text === want || loose(text) === wantLoose;

                  const choose = (option) => {
                    option.scrollIntoView({ block: 'center' });
                    option.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, view: window }));
                    option.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true, view: window }));
                    option.click();
                  };
                  const optionMatches = (option, text, looseText) => {
                    const n = norm(option.textContent);
                    const l = loose(option.textContent);
                    return n === text || l === looseText || n.includes(text) || l.includes(looseText);
                  };

                  for (let i = 0; i < controls.length; i++) {
                    const control = controls[i];
                    const current = shown(control);
                    if (matches(current)) return 'already selected at control ' + i;

                    const input = control.querySelector('input');
                    if (!input) { log.push(i + ':no input (disabled)'); continue; }

                    const previousLabel = (control.querySelector('.react-select__single-value')?.textContent || '').trim();
                    input.focus();
                    setValue(input, wanted);
                    await sleep(900);
                    let options = [...document.querySelectorAll('.react-select__option')];
                    log.push(i + ':full="' + wanted + '" -> ' + options.length + (current ? ' (was "' + current + '")' : ''));

                    // The list filters on a substring, so a shorter prefix can only match
                    // more. Step the prefix back one word at a time until rows appear.
                    const words = String(wanted).trim().split(/\s+/);
                    for (let take = words.length - 1; take >= 1 && !options.length; take--) {
                      const prefix = words.slice(0, take).join(' ');
                      setValue(input, prefix);
                      await sleep(1100);
                      options = [...document.querySelectorAll('.react-select__option')];
                      log.push(i + ':prefix="' + prefix + '" -> ' + options.length);
                    }

                    const hit = options.find(o => optionMatches(o, want, wantLoose));
                    if (hit) {
                      choose(hit);
                      await sleep(500);
                      const after = shown(control);
                      if (matches(after)) {
                        return 'picked at control ' + i + ' | ' + log.join(' | ');
                      }
                      log.push(i + ':click did not stick, shows="' + after + '"');
                    } else if (options.length) {
                      log.push(i + ':saw=' + JSON.stringify(
                        options.slice(0, 8).map(o => (o.textContent || '').trim())));
                    }

                    // This list does not contain the value. Put back what the box showed
                    // (Company must stay selected while Branch is chosen).
                    if (previousLabel) {
                      setValue(input, previousLabel);
                      await sleep(700);
                      const back = [...document.querySelectorAll('.react-select__option')]
                        .find(o => optionMatches(o, norm(previousLabel), loose(previousLabel)));
                      if (back) choose(back);
                      else input.blur();
                      await sleep(300);
                      log.push(i + ':restored "' + previousLabel + '"');
                    } else {
                      setValue(input, '');
                      input.blur();
                      await sleep(250);
                    }
                  }

                  return 'MISS | ' + log.join(' | ');
                }
                """, wanted);

            if (outcome is not null
                && (outcome.StartsWith("picked", StringComparison.Ordinal)
                    || outcome.StartsWith("already selected", StringComparison.Ordinal)))
            {
                await page.WaitForTimeoutAsync(700);
                return outcome;
            }

            _logger.LogWarning("react-select could not set \"{Wanted}\". {Trace}", wanted, outcome);
            // The dropdown is React. A Playwright click hits the input overlay and waits until
            // timeout, which is what stopped sign-in. Retry the React path instead.
            if (outcome is not null && outcome.StartsWith("MISS | controls=", StringComparison.Ordinal))
            {
                return "NOT FOUND - the list did not offer \"" + wanted + "\".";
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return "NOT SET (react-select) - " + ex.Message.Split('\n')[0].Trim();
        }

        // 3. Older custom dropdown: open whichever control is not already showing the value, then
        //    click the matching option. Short timeouts - one stuck opener must not eat the whole
        //    60s page timeout and starve every control after it.
        try
        {
            var option = page.GetByText(wanted, new PageGetByTextOptions { Exact = true });
            if (await option.CountAsync() > 0 && await option.First.IsVisibleAsync())
            {
                await option.First.ClickAsync(new LocatorClickOptions { Timeout = 8_000 });
                return "clicked option directly";
            }

            var openers = page.Locator("[role='combobox'], .select2-selection, input[readonly], div[class*='select'], span[class*='select']");
            var count = Math.Min(await openers.CountAsync(), 8);
            for (var i = 0; i < count; i++)
            {
                var opener = openers.Nth(i);
                if (!await opener.IsVisibleAsync())
                {
                    continue;
                }

                try
                {
                    await opener.ClickAsync(new LocatorClickOptions { Timeout = 8_000 });
                }
                catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
                {
                    continue;
                }

                await page.WaitForTimeoutAsync(600);
                option = page.GetByText(wanted, new PageGetByTextOptions { Exact = true });
                if (await option.CountAsync() > 0 && await option.First.IsVisibleAsync())
                {
                    await option.First.ClickAsync(new LocatorClickOptions { Timeout = 8_000 });
                    return $"opened dropdown {i} and clicked the option";
                }

                await page.Keyboard.PressAsync("Escape");
            }
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return "NOT SET - " + ex.Message.Split('\n')[0].Trim();
        }

        return "NOT FOUND - the value is not on this screen";
    }

    /// <summary>
    /// Picks Company then Branch on the post-sign-in screen and submits. Both configured values
    /// MUST be set: if either cannot be selected this throws rather than submitting, because
    /// signing in under whatever company Logi-Sys preselected would run the whole pipeline
    /// against the wrong organisation data.
    /// </summary>
    private async Task TrySubmitCompanyAsync(IPage page)
    {
        // Home (Default.aspx) has no company dropdown. Selecting there used to fail sign-in
        // after Company and Branch had already been chosen on the login screen.
        if (!await IsCompanySelectionAsync(page))
        {
            _logger.LogInformation("Company/branch screen is not showing; sign-in continues.");
            return;
        }

        const int attempts = 3;
        var missing = new List<string>();

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            missing.Clear();
            try
            {
                // Pick Company then Branch - the defaults are whatever Logi-Sys preselects,
                // which on UAT is a different company entirely.
                if (!string.IsNullOrWhiteSpace(_options.Company))
                {
                    var how = await SelectLoginChoiceAsync(page, _options.Company);
                    _logger.LogInformation("Login company \"{Company}\": {How}.", _options.Company, how);
                    if (how.StartsWith("NOT ", StringComparison.Ordinal))
                    {
                        missing.Add($"Company \"{_options.Company}\"");
                    }

                    // Changing Company repopulates Branch from the server - give it time before
                    // the Branch control is read, or the old list is still on screen.
                    await page.WaitForTimeoutAsync(2_500);
                }

                if (!string.IsNullOrWhiteSpace(_options.Branch))
                {
                    var how = await SelectLoginChoiceAsync(page, _options.Branch);
                    _logger.LogInformation("Login branch \"{Branch}\": {How}.", _options.Branch, how);
                    if (how.StartsWith("NOT ", StringComparison.Ordinal))
                    {
                        missing.Add($"Branch \"{_options.Branch}\"");
                    }

                    await page.WaitForTimeoutAsync(800);
                }
            }
            catch (PlaywrightException ex)
            {
                missing.Add("the company/branch screen did not respond (" + ex.Message.Split('\n')[0].Trim() + ")");
            }

            if (missing.Count == 0)
            {
                break;
            }

            if (attempt < attempts)
            {
                _logger.LogWarning(
                    "Company/branch not set on attempt {Attempt} of {Attempts}: {Missing}. Retrying.",
                    attempt, attempts, string.Join(", ", missing));
                await page.WaitForTimeoutAsync(2_000);
            }
        }

        // Hard stop. Submitting here would sign in under the preselected company, and every
        // later step (upload, COD, Notes, G/L, GSTIN) would act on the wrong company's data.
        if (missing.Count > 0)
        {
            throw new LogisysException(
                "Logi-Sys sign-in stopped: " + string.Join(" and ", missing)
                + " could not be selected on the company/branch screen after " + attempts
                + " attempts. Nothing was submitted, so no organisation work has run.");
        }

        try
        {
            var submit = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Submit" });
            if (await submit.CountAsync() > 0 && await submit.First.IsVisibleAsync() && !await submit.First.IsDisabledAsync())
            {
                await submit.First.ClickAsync();
                await page.WaitForTimeoutAsync(2_000);
                return;
            }

            // Not every build renders Submit with a button role - fall back to a DOM click.
            await page.EvaluateAsync("""
                () => {
                  const norm = (t) => (t || '').replace(/\s+/g, ' ').trim().toLowerCase();
                  const el = [...document.querySelectorAll('button, input[type="submit"], input[type="button"], a')]
                    .find(b => norm(b.value || b.textContent) === 'submit' && !!b.offsetParent && !b.disabled);
                  if (el) el.click();
                }
                """);
            await page.WaitForTimeoutAsync(2_000);
        }
        catch (PlaywrightException ex)
        {
            throw new LogisysException(
                "Company and branch were selected but Submit failed: " + ex.Message.Split('\n')[0].Trim());
        }
    }

    private async Task<IPage> AttachSoftlinkPageAsync()
    {
        _playwright ??= await Playwright.CreateAsync();
        _browser ??= await _playwright.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{DebugPort}");

        IBrowserContext context;
        try
        {
            context = _browser.Contexts.Count > 0 ? _browser.Contexts[0] : await _browser.NewContextAsync();
        }
        catch (PlaywrightException)
        {
            _browser = null;
            _browser = await _playwright.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{DebugPort}");
            context = _browser.Contexts.Count > 0 ? _browser.Contexts[0] : await _browser.NewContextAsync();
        }

        // Hand the live context to the recorder so it can film from sign-in onwards.
        _contextAccessor.Current = context;
        await WidenHeadlessPagesAsync(context);

        var page = await PickSoftlinkPageAsync(context);
        page.SetDefaultTimeout(60_000);
        await page.BringToFrontAsync();
        _logger.LogInformation("Softlink using tab {Url}", page.Url);
        return page;
    }

    // Headless Edge defaults to a small viewport. Softlink's tab strip and footer
    // were built against a desktop window, so give every page the same size.
    private async Task WidenHeadlessPagesAsync(IBrowserContext context)
    {
        if (!EdgeIsHeadless())
        {
            return;
        }

        if (!_viewportHooked)
        {
            _viewportHooked = true;
            context.Page += (_, opened) => _ = WidenAsync(opened);
        }

        foreach (var opened in context.Pages)
        {
            await WidenAsync(opened);
        }
    }

    private static async Task WidenAsync(IPage page)
    {
        try
        {
            if (!page.IsClosed)
            {
                await page.SetViewportSizeAsync(1920, 1080);
            }
        }
        catch (PlaywrightException)
        {
        }
    }

    private void StartEdge(bool headless)
    {
        Directory.CreateDirectory(_profileDir);
        var edge = FindEdge() ?? throw new LogisysException("Microsoft Edge was not found.");
        var windowArgs = headless
            ? "--headless=new --window-size=1920,1080"
            : "--start-maximized";
        var args = string.Join(' ',
            $"--remote-debugging-port={DebugPort}",
            "--remote-allow-origins=*",
            $"--user-data-dir=\"{_profileDir}\"",
            "--no-first-run",
            "--no-default-browser-check",
            windowArgs,
            $"\"{BaseUrl}/Login\"");
        if (Process.Start(new ProcessStartInfo { FileName = edge, Arguments = args, UseShellExecute = false }) is null)
        {
            throw new LogisysException("Microsoft Edge could not be started.");
        }

        RememberEdgeMode(headless);
        _logger.LogInformation(headless
            ? "Started headless Softlink Edge on port {Port}."
            : "Started visible Softlink Edge on port {Port}.", DebugPort);
    }

    private async Task ReleaseBrowserAsync()
    {
        _contextAccessor.Current = null;
        _viewportHooked = false;
        _edgeHeadless = null;
        var browser = _browser;
        _browser = null;
        if (browser is null)
        {
            return;
        }

        try
        {
            await browser.CloseAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Closing the Playwright connection before restarting Edge.");
        }
    }

    private async Task<bool> WaitForPortAsync(CancellationToken cancellationToken, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline && !await PortOpenAsync(DebugPort, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(1_000, cancellationToken);
        }

        return await PortOpenAsync(DebugPort, cancellationToken);
    }

    private async Task WaitForPortClosedAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && await PortOpenAsync(DebugPort, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(400, cancellationToken);
        }

        if (await PortOpenAsync(DebugPort, cancellationToken))
        {
            StopSoftlinkEdge();
        }

        await Task.Delay(500, cancellationToken);
    }

    private void WaitForPortClosed()
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && PortOpen(DebugPort))
        {
            Thread.Sleep(300);
        }
    }

    private bool EdgeIsHeadless()
    {
        if (_edgeHeadless is bool cached)
        {
            return cached;
        }

        var headless = QueryEdgeHeadless();
        _edgeHeadless = headless;
        return headless;
    }

    private void RememberEdgeMode(bool headless) => _edgeHeadless = headless;

    private bool QueryEdgeHeadless()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments =
                    "-NoProfile -Command \"" +
                    "$rows = @(Get-CimInstance Win32_Process -Filter \\\"Name='msedge.exe'\\\" | " +
                    "Where-Object { $_.CommandLine -match 'remote-debugging-port=" + DebugPort + "' }); " +
                    "if ($rows | Where-Object { $_.CommandLine -match 'headless' }) { 'yes' } else { 'no' }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(8_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Timed out checking whether Softlink Edge is headless.");
                }

                return false;
            }

            return output.Contains("yes", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not tell whether Softlink Edge is headless.");
            return false;
        }
    }

    private LogisysException EdgeDidNotOpen()
    {
        var minutes = Math.Max(1, _options.LoginWaitMinutes);
        return new LogisysException(
            $"Softlink Edge did not open within {minutes} minute(s). When Edge opens, enter Security Code, click Log In, Submit for Gurugram, and leave that window open.");
    }

    private void StopSoftlinkEdge()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments =
                    $"-NoProfile -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='msedge.exe'\\\" | Where-Object {{ $_.CommandLine -match 'SoftlinkSession|remote-debugging-port={DebugPort}' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi)?.WaitForExit(10_000);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not stop prior Softlink Edge processes.");
        }
    }

    private static bool PortOpen(int port)
    {
        try
        {
            using var client = new TcpClient();
            client.Connect("127.0.0.1", port);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return false;
        }
    }

    private static async Task<bool> PortOpenAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync("127.0.0.1", port, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or HttpRequestException or IOException)
        {
            return false;
        }
    }

    private static string? FindEdge()
    {
        var paths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        };
        return paths.FirstOrDefault(File.Exists);
    }

    private static bool IsClosed(PlaywrightException ex) => IsClosedError(ex);

    private static LogisysException ClosedWindow() =>
        new("Softlink Edge was closed while Attach was running. Click Sign in to Softlink again, finish login, leave Edge open, then Attach. Do not close Edge.");

    private static bool IsLoginUrl(string url) =>
        url.Contains("/Login", StringComparison.OrdinalIgnoreCase)
        || url.Contains("login.aspx", StringComparison.OrdinalIgnoreCase);

    public async Task CaptureAsync(IPage page, string label)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Sanitize(label);
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(_debugFolder, stamp + ".png"),
                FullPage = true
            });
            await File.WriteAllTextAsync(Path.Combine(_debugFolder, stamp + ".html"), await page.ContentAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save Softlink debug capture for {Label}.", label);
        }
    }

    private static string Sanitize(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').Take(40).ToArray();
        return new string(chars);
    }

    public ValueTask DisposeAsync()
    {
        // Do not call Browser.CloseAsync — over CDP that can kill Softlink Edge.
        _browser = null;
        try
        {
            _playwright?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Playwright dispose.");
        }

        _playwright = null;
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}

