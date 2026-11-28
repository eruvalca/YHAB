using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Aspire.Hosting.Testing;
using Microsoft.Playwright;
using Shouldly;
using Xunit;
using YHAB.Testing;

namespace YHAB.PlaywrightTests;

[SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "xUnit requires public test classes for discovery.")]
[Collection<BrowserAppHostDefinition>]
public sealed class BudgetWorkflowTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1440)]
    [InlineData(390)]
    [Trait("Category", "BrowserSmoke")]
    public async Task ManualPlanPurchaseUndoAndReportsAgreeAsync(int width)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        await using var builder = await TestAppHost.CreateAsync(timeout.Token);
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("yhab", timeout.Token);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.GetEndpoint("yhab", "https").ToString(),
            IgnoreHTTPSErrors = true,
            ViewportSize = new() { Width = width, Height = 960 },
        });
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = true });
        var page = await context.NewPageAsync();
        var errors = new ConcurrentQueue<string>();
        page.PageError += (_, error) => errors.Enqueue(error);
        try
        {
            await RegisterAndLoginAsync(page);
            await CreatePlanAsync(page);
            await VerifyWheelScrollingAsync(page);
            await VerifyBudgetLayoutAsync(page, width);
            await VerifyCategoryEditorLayoutAsync(page);
            await VerifyApiGuardsAsync(page);
            await AddAccountAndAssignAsync(page);
            await VerifyPlanBoardAddTransactionAsync(page);
            await VerifyStickySummaryAsync(page, width);
            await VerifyAccountEditorClearsTheDockAsync(page);
            var planUrl = page.Url;
            await PurchaseAsync(page, width);
            await page.GotoAsync(planUrl);
            await page.Locator(".workspace[data-interactive='true']").WaitForAsync();
            await page.Locator(".hero-amount").Filter(new() { HasText = "$700.00" }).WaitForAsync();
            var groceries = page.Locator(".budget-table .category-row").Filter(new() { Has = page.GetByRole(AriaRole.Button, new() { Name = "Groceries", Exact = true }) });
            (await groceries.Locator(".available-pill").InnerTextAsync()).ShouldBe("$292.23");
            await ClearPlanFocusAsync(page);
            await page.Keyboard.PressAsync("Control+z");
            await groceries.Locator(".available-pill").Filter(new() { HasText = "$225.00" }).WaitForAsync();
            await page.Keyboard.PressAsync("Control+z");
            await groceries.Locator(".available-pill").Filter(new() { HasText = "$300.00" }).WaitForAsync();
            await Button(page, "Redo").ClickAsync();
            await groceries.Locator(".available-pill").Filter(new() { HasText = "$225.00" }).WaitForAsync();
            await Button(page, "Redo").ClickAsync();
            await groceries.Locator(".available-pill").Filter(new() { HasText = "$292.23" }).WaitForAsync();
            (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth")).ShouldBeTrue();
            await page.ScreenshotAsync(new() { Path = Path.Combine(AppContext.BaseDirectory, "TestResults", $"budget-{width}-light.png"), FullPage = true });
            await page.Locator("[data-theme-select]").SelectOptionAsync("dark");
            await page.WaitForFunctionAsync("document.body.dataset.theme === 'dark'");
            await VerifyBudgetLayoutAsync(page, width);
            await page.ScreenshotAsync(new() { Path = Path.Combine(AppContext.BaseDirectory, "TestResults", $"budget-{width}-dark.png"), FullPage = true });
            await OpenPlanNavigationAsync(page);
            await page.Locator(".plan-drawer").GetByRole(AriaRole.Link, new() { Name = "Reflect", Exact = true }).ClickAsync();
            await page.GetByRole(AriaRole.Heading, new() { Name = "Reflect", Exact = true }).WaitForAsync();
            await page.WaitForFunctionAsync("document.body.dataset.theme === 'dark'");
            var spending = page.Locator(".spending-row").Filter(new() { HasText = "Groceries" });
            (await spending.Locator("strong").InnerTextAsync()).ShouldBe("$7.77");
            await VerifyPayeeRenameUndoAsync(page);
            errors.ShouldBeEmpty();
        }
        finally
        {
            foreach (var error in errors)
            {
                output.WriteLine(error);
            }

            var artifacts = Path.Combine(AppContext.BaseDirectory, "TestResults", $"budget-{width}-{Guid.NewGuid():N}");
            await BrowserArtifacts.CaptureAsync(page, context, artifacts, output.WriteLine);
        }
    }

    [Theory]
    [InlineData(390)]
    [InlineData(320)]
    public async Task TappingAvailableMovesMoneyOutOfTheCategoryAsync(int width)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        await using var builder = await TestAppHost.CreateAsync(timeout.Token);
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("yhab", timeout.Token);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.GetEndpoint("yhab", "https").ToString(),
            IgnoreHTTPSErrors = true,
            ViewportSize = new() { Width = width, Height = 960 },
            HasTouch = true,
        });
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = true });
        var page = await context.NewPageAsync();
        try
        {
            await RegisterAndLoginAsync(page);
            await CreatePlanAsync(page);
            await AddAccountAsync(page);
            var amount = Input(page, "Assign to Groceries");
            await amount.FillAsync("125");
            await amount.PressAsync("Tab");
            await page.Locator(".hero-amount").Filter(new() { HasText = "$875.00" }).WaitForAsync();

            // A touch tap on the balance opens the move-money flow, so a phone
            // never needs a minus key to take money back out of a category.
            // Center the row first: a control resting under a sticky header can
            // be scrolled clear between focus and click, which drops the tap.
            var pill = page.Locator("button.available-pill[aria-label='$125.00 available in Groceries. Move money.']");
            await pill.EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
            await pill.TapAsync();
            var popover = page.Locator("fluent-popover-b[opened='true']");
            await using var dialogHandle = await page.WaitForFunctionAsync("""
                () => {
                    const hosts = [...document.querySelectorAll('fluent-popover-b')];
                    const host = hosts.find(item => item.getAttribute('opened') === 'true');
                    const panel = host?.shadowRoot?.querySelector('[part="dialog"]');
                    if (!panel) { return null; }
                    const rect = panel.getBoundingClientRect();
                    return [rect.x, rect.width];
                }
                """);
            var dialog = (await dialogHandle.JsonValueAsync<double[]>()).ShouldNotBeNull();
            dialog[0].ShouldBeGreaterThanOrEqualTo(0);
            (dialog[0] + dialog[1]).ShouldBeLessThanOrEqualTo(width + 1);
            (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth")).ShouldBeTrue();
            var amountLabel = popover.Locator("fluent-field").Filter(new() { Has = page.GetByText("Amount", new() { Exact = true }) }).Locator("label[slot='label']");
            (await amountLabel.BoundingBoxAsync()).ShouldNotBeNull().Width.ShouldBeGreaterThan(20);
            var moveAmount = popover.Locator("fluent-field").Filter(new() { Has = page.GetByText("Amount", new() { Exact = true }) }).Locator("input");
            await moveAmount.ClickAsync();
            await page.Keyboard.TypeAsync("25");
            await page.WaitForFunctionAsync("""
                () => {
                    const popover = document.querySelector("fluent-popover-b[opened='true']");
                    const button = popover && [...popover.querySelectorAll('fluent-button')].find(item => item.textContent.trim() === 'Move money');
                    return !!button && !button.hasAttribute('disabled');
                }
                """);
            await popover.Locator("fluent-button").Filter(new() { HasTextRegex = new Regex("^\\s*Move money\\s*$", RegexOptions.None, TimeSpan.FromSeconds(1)) }).TapAsync();
            await page.Locator(".hero-amount").Filter(new() { HasText = "$900.00" }).WaitForAsync();
            (await amount.InputValueAsync()).ShouldBe("100.00");
        }
        finally
        {
            var artifacts = Path.Combine(AppContext.BaseDirectory, "TestResults", $"budget-touch-move-{width}-{Guid.NewGuid():N}");
            await BrowserArtifacts.CaptureAsync(page, context, artifacts, output.WriteLine);
        }
    }

    internal const string TestPassword = "Local-test-Only!7926";

    internal static async Task<string> RegisterAsync(IPage page, Uri? origin = null)
    {
        string Address(string path) => origin is null ? path : new Uri(origin, path).AbsoluteUri;
        var email = $"budget-{Guid.NewGuid():N}@example.test";
        await page.GotoAsync(Address("/Account/Register"));
        await page.GetByLabel("Email", new() { Exact = true }).FillAsync(email);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(TestPassword);
        await page.GetByLabel("Confirm Password", new() { Exact = true }).FillAsync(TestPassword);
        await page.GetByRole(AriaRole.Button, new() { Name = "Create your account", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "Make room for what matters.", Exact = true }).WaitForAsync();
        page.Url.ShouldEndWith("/plans");
        return email;
    }

    internal static async Task RegisterAndLoginAsync(IPage page, Uri? origin = null)
    {
        string Address(string path) => origin is null ? path : new Uri(origin, path).AbsoluteUri;
        var anonymousPlans = await page.APIRequest.GetAsync(Address("/api/plans"), new() { IgnoreHTTPSErrors = true });
        anonymousPlans.Status.ShouldBe(401);
        await anonymousPlans.DisposeAsync();
        var email = await RegisterAsync(page, origin);
        await using (var plans = await page.APIRequest.GetAsync(Address("/api/plans"), new() { IgnoreHTTPSErrors = true }))
        {
            plans.Status.ShouldBe(200);
        }
        // A later password login must also work while the email remains unverified.
        await page.Context.ClearCookiesAsync();
        await page.GotoAsync(Address("/Account/Login"));
        await page.GetByLabel("Email", new() { Exact = true }).FillAsync(email);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(TestPassword);
        await page.GetByRole(AriaRole.Button, new() { Name = "Log in", Exact = true }).ClickAsync();
        await page.Locator(".welcome h1").WaitForAsync();
    }

    private static async Task CreatePlanAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Link, new() { Name = "Open your plans" }).ClickAsync();
        await page.GetByLabel("Plan name", new() { Exact = true }).FillAsync("A little breathing room");
        await page.GetByRole(AriaRole.Button, new() { Name = "Create your plan" }).ClickAsync();
        await page.Locator(".workspace[data-interactive='true']").WaitForAsync();
        (await page.Locator(".hero-amount").InnerTextAsync()).ShouldBe("$0.00");
    }

    private static async Task VerifyApiGuardsAsync(IPage page)
    {
        var planPath = new Uri(page.Url).AbsolutePath;
        var planResponse = await page.APIRequest.GetAsync($"/api{planPath}");
        planResponse.Status.ShouldBe(200);
        planResponse.Headers["cache-control"].ShouldBe("no-cache, no-store");
        planResponse.Headers["pragma"].ShouldBe("no-cache");
        var plan = (await planResponse.JsonAsync()).ShouldNotBeNull();
        var version = plan.GetProperty("version").GetInt64();
        var workspace = await page.APIRequest.GetAsync($"/api{planPath}/workspace");
        try
        {
            workspace.Status.ShouldBe(200);
            workspace.Headers["cache-control"].ShouldBe("no-cache, no-store");
            var combined = (await workspace.JsonAsync()).ShouldNotBeNull();
            combined.GetProperty("view").GetProperty("catalog").GetProperty("version").GetInt64().ShouldBe(version);
            combined.GetProperty("month").GetProperty("readyToAssign").GetDecimal().ShouldBe(0);
        }
        finally { await workspace.DisposeAsync(); }
        var invalidMonth = await page.APIRequest.GetAsync($"/api{planPath}/workspace?month=1999-12-31");
        try { invalidMonth.Status.ShouldBe(400); }
        finally { await invalidMonth.DisposeAsync(); }
        var withoutToken = await page.APIRequest.PutAsync($"/api{planPath}/settings", new()
        {
            DataObject = new { version, name = "Must not change", notes = "" },
        });
        withoutToken.Status.ShouldBe(400);
        var tokenResponse = await page.APIRequest.GetAsync("/api/plans/token");
        tokenResponse.Headers["cache-control"].ShouldBe("no-cache, no-store");
        tokenResponse.Headers["pragma"].ShouldBe("no-cache");
        var token = (await tokenResponse.JsonAsync()).ShouldNotBeNull().GetProperty("token").GetString().ShouldNotBeNull();
        var stale = await page.APIRequest.PutAsync($"/api{planPath}/settings", new()
        {
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-CSRF-TOKEN"] = token },
            DataObject = new { version = version - 1, name = "Must not change", notes = "" },
        });
        stale.Status.ShouldBe(409);
        var unchanged = (await (await page.APIRequest.GetAsync($"/api{planPath}")).JsonAsync()).ShouldNotBeNull();
        unchanged.GetProperty("name").GetString().ShouldBe("A little breathing room");
        unchanged.GetProperty("version").GetInt64().ShouldBe(version);
    }

    private static async Task VerifyTextUndoOwnershipAsync(IPage page)
    {
        var planPath = new Uri(page.Url).AbsolutePath.Split("/accounts", StringSplitOptions.None)[0];
        var endpoint = $"/api{planPath}";
        var before = (await (await page.APIRequest.GetAsync(endpoint)).JsonAsync()).ShouldNotBeNull();
        var payee = Input(page, "Payee");
        await payee.FocusAsync();
        await payee.PressSequentiallyAsync("Text belongs to this field");
        await page.EvaluateAsync("""
            () => {
                window.historyKeyEvents = [];
                document.addEventListener('keydown', event => {
                    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'z')
                        window.historyKeyEvents.push(event.defaultPrevented);
                });
            }
            """);
        await payee.PressAsync("Control+z");
        (await payee.InputValueAsync()).ShouldBeEmpty();
        await payee.PressAsync("Meta+z");
        (await page.EvaluateAsync<bool[]>("window.historyKeyEvents")).ShouldBe([false, false]);
        var after = (await (await page.APIRequest.GetAsync(endpoint)).JsonAsync()).ShouldNotBeNull();
        after.GetProperty("version").GetInt64().ShouldBe(before.GetProperty("version").GetInt64());
        after.GetProperty("transactions").GetArrayLength().ShouldBe(before.GetProperty("transactions").GetArrayLength());
    }

    internal static async Task AddAccountAsync(IPage page)
    {
        await OpenPlanNavigationAsync(page);
        await Button(page, "Add account").ClickAsync();
        await VerifyEditorFocusAsync(page);
        await VerifyDropdownChromeAsync(page);
        await Input(page, "Account name").FillAsync("Everyday checking");
        await Input(page, "Opening balance").FillAsync("800 + 200");
        await SaveAccountAsync(page, "$1,000.00");
    }

    // The phone layout pins the editor's actions to the bottom of the viewport, so
    // the button can be scrolled clear between focus and click and the click is
    // dropped before it ever reaches the editor. Settle the scroll before clicking,
    // then retry only while nothing was sent: a dropped click leaves the editor
    // open with no saving status, no alert, and an unchanged balance.
    private static async Task SaveAccountAsync(IPage page, string balance)
    {
        var save = Button(page, "Save account");
        var hero = page.Locator(".hero-amount").Filter(new() { HasText = balance });
        await save.EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
        await save.ClickAsync();
        if (await IsVisibleWithinAsync(hero, TimeSpan.FromSeconds(5)))
        {
            return;
        }

        var idle = page.Locator(".workspace-status").Filter(new() { HasText = "All changes saved" });
        var rejected = page.Locator(".notice[role='alert']");
        if (await save.CountAsync() > 0 && await idle.CountAsync() > 0 && await rejected.CountAsync() == 0)
        {
            await save.ClickAsync();
        }

        await hero.WaitForAsync();
    }

    private static async Task<bool> IsVisibleWithinAsync(ILocator locator, TimeSpan timeout)
    {
        try
        {
            await locator.WaitForAsync(new() { Timeout = (float)timeout.TotalMilliseconds });
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("Timeout", StringComparison.Ordinal))
        {
            return false;
        }
    }

    // Fluent's immediate binding is debounced, so typed text reaches the draft guard only after the
    // field blurs. Tab commits it the way a person does, before the key that asks the guard to run.
    private static async Task EscapeDirtyDraftAsync(IPage page, string payee)
    {
        await page.Keyboard.PressAsync("Tab");
        var typed = await Input(page, "Payee").InputValueAsync();
        await page.Keyboard.PressAsync("Escape");
        var prompt = page.Locator("[role='alertdialog']").Filter(new() { HasText = "Discard your unsaved changes?" });
        try
        {
            await prompt.WaitForAsync(new() { Timeout = 20_000 });
        }
        catch (TimeoutException exception)
        {
            throw new InvalidOperationException(await DescribeMissingDraftGuardAsync(page, payee, typed), exception);
        }
        catch (PlaywrightException exception) when (exception.Message.Contains("Timeout", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(await DescribeMissingDraftGuardAsync(page, payee, typed), exception);
        }
    }

    private static async Task<string> DescribeMissingDraftGuardAsync(IPage page, string payee, string typed)
        => string.Join(
            " | ",
            "Escape did not open the discard prompt",
            $"expected='{payee}' committed='{typed}'",
            $"editors={await page.Locator(".editor-surface").CountAsync()}",
            $"dialogs='{string.Join('/', await page.Locator("[role='alertdialog']").AllInnerTextsAsync())}'",
            $"status='{string.Join('/', await page.Locator(".workspace-status").AllInnerTextsAsync())}'",
            $"focus='{await page.EvaluateAsync<string>("() => `${document.activeElement?.tagName}.${document.activeElement?.className}`")}'");

    private static async Task AddAccountAndAssignAsync(IPage page)
    {
        await AddAccountAsync(page);
        await Input(page, "Assign to Groceries").FillAsync("250 + 50");
        await Input(page, "Assign to Groceries").PressAsync("Tab");
        await page.Locator(".hero-amount").Filter(new() { HasText = "$700.00" }).WaitForAsync();
        await VerifyAmountEditingAsync(page);
        // Committing an assignment selects the category, and its open editor owns the board's own
        // actions, so close it before the workflow continues.
        await CloseCategoryEditorAsync(page);
    }

    private static async Task CloseCategoryEditorAsync(IPage page)
    {
        var close = page.Locator(".editor-surface fluent-button[aria-label='Close editor']");
        if (await close.CountAsync() == 0) { return; }
        await close.ClickAsync();
        await page.Locator(".editor-surface").WaitForAsync(new() { State = WaitForSelectorState.Detached });
    }

    // The keyboard flow and draft guard span Fluent's shadow DOM and a real
    // plan refresh, so they need a browser rather than the headless component suite.
    [Fact]
    [Trait("Category", "BrowserSmoke")]
    public async Task EditorKeepsDraftsAndSavesWithEnterAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        await using var builder = await TestAppHost.CreateAsync(timeout.Token);
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("yhab", timeout.Token);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.GetEndpoint("yhab", "https").ToString(),
            IgnoreHTTPSErrors = true,
            ViewportSize = new() { Width = 1440, Height = 960 },
        });
        await context.Tracing.StartAsync(new() { Screenshots = true, Snapshots = true, Sources = true });
        var page = await context.NewPageAsync();
        var errors = new ConcurrentQueue<string>();
        page.PageError += (_, error) => errors.Enqueue(error);
        try
        {
            await RegisterAndLoginAsync(page);
            await CreatePlanAsync(page);
            await AddAccountAsync(page);
            await OpenPlanNavigationAsync(page);
            await NavigateToRegisterAsync(page);

            // Page actions follow the heading in DOM order for assistive technology.
            (await page.EvaluateAsync<bool>("""
                () => {
                    const heading = document.querySelector('.workspace h1');
                    const actions = document.querySelector('.workspace-toolbar');
                    return Boolean(heading && actions && (heading.compareDocumentPosition(actions) & Node.DOCUMENT_POSITION_FOLLOWING));
                }
                """)).ShouldBeTrue();

            // Escape guards a dirty draft instead of discarding it.
            await Button(page, "+ Add transaction").ClickAsync();
            await VerifyEditorFocusAsync(page);
            await Input(page, "Payee").PressSequentiallyAsync("Draft payee");
            await EscapeDirtyDraftAsync(page, "Draft payee");
            await Button(page, "Keep editing").ClickAsync();
            await page.Locator("[role='alertdialog']").WaitForAsync(new() { State = WaitForSelectorState.Detached });
            (await Input(page, "Payee").InputValueAsync()).ShouldBe("Draft payee");

            // Refresh keeps the open draft, and Enter in the amount saves it.
            await Button(page, "Refresh").ClickAsync();
            await page.WaitForFunctionAsync("() => document.querySelector('.workspace')?.getAttribute('aria-busy') === 'false'");
            (await Input(page, "Payee").InputValueAsync()).ShouldBe("Draft payee");
            await page.Locator(".transaction-more > summary").ClickAsync();
            var direction = page.GetByRole(AriaRole.Combobox, new() { Name = "Money direction", Exact = true });
            await direction.ClickAsync();
            await page.Locator("fluent-option[text='Inflow']").ClickAsync();
            await Input(page, "Inflow").FillAsync("12.50");
            await Input(page, "Inflow").PressAsync("Enter");
            await page.Locator(".register-table tbody tr").Filter(new()
            {
                Has = page.GetByRole(AriaRole.Button, new() { Name = "Draft payee", Exact = true }),
            }).WaitForAsync();
            await page.Locator(".editor-surface").WaitForAsync(new() { State = WaitForSelectorState.Detached });

            // Discarding the guard finally closes a dirty draft.
            await Button(page, "+ Add transaction").ClickAsync();
            await VerifyEditorFocusAsync(page);
            await Input(page, "Payee").PressSequentiallyAsync("Discarded payee");
            await EscapeDirtyDraftAsync(page, "Discarded payee");
            await Button(page, "Discard changes").ClickAsync();
            await page.Locator(".editor-surface").WaitForAsync(new() { State = WaitForSelectorState.Detached });
            (await page.Locator(".register-table tbody tr").Filter(new()
            {
                Has = page.GetByRole(AriaRole.Button, new() { Name = "Discarded payee", Exact = true }),
            }).CountAsync()).ShouldBe(0);
            errors.ShouldBeEmpty();
        }
        finally
        {
            foreach (var error in errors)
            {
                output.WriteLine(error);
            }

            var artifacts = Path.Combine(AppContext.BaseDirectory, "TestResults", $"editor-drafts-{Guid.NewGuid():N}");
            await BrowserArtifacts.CaptureAsync(page, context, artifacts, output.WriteLine);
        }
    }

    [Fact]
    [Trait("Category", "BrowserSmoke")]
    public async Task CategoryComboboxFiltersAndSelectsByKeyboardAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        await using var builder = await TestAppHost.CreateAsync(timeout.Token);
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.StartAsync(timeout.Token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("yhab", timeout.Token);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync(new()
        {
            BaseURL = app.GetEndpoint("yhab", "https").ToString(),
            IgnoreHTTPSErrors = true,
            ViewportSize = new() { Width = 1440, Height = 960 },
        });
        var page = await context.NewPageAsync();
        await RegisterAndLoginAsync(page);
        await CreatePlanAsync(page);
        await AddAccountAsync(page);
        await NavigateToRegisterAsync(page);
        await Button(page, "+ Add transaction").ClickAsync();
        await VerifyEditorFocusAsync(page);
        await Input(page, "Payee").FillAsync("Keyboard market");
        await Input(page, "Outflow").FillAsync("12.50");

        var categoryInput = Input(page, "Category");
        await categoryInput.ClickAsync();
        await categoryInput.FillAsync("Gro");
        // The type-ahead filter runs on the server, so wait for the narrowed list
        // instead of reading the options that were already on screen.
        await page.WaitForFunctionAsync("""
            () => [...document.querySelectorAll('fluent-dropdown[placeholder="Choose a category"]')].some(dropdown => {
                const options = [...dropdown.querySelectorAll('fluent-option')];
                return options.length === 1 && options[0].textContent?.trim() === 'Groceries';
            })
            """);
        var categoryHost = categoryInput.Locator("xpath=ancestor::fluent-dropdown[1]");
        (await categoryHost.Locator("fluent-option").AllTextContentsAsync()).ShouldBe(["Groceries"]);
        await categoryInput.PressAsync("ArrowDown");
        await categoryInput.PressAsync("Enter");
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll('fluent-field')].some(field => field.querySelector('label')?.textContent === 'Category' && field.querySelector('input')?.value === 'Groceries')");

        await Button(page, "Save transaction").ClickAsync();
        var transaction = page.Locator(".register-table tbody tr").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = "Keyboard market", Exact = true }),
        });
        await transaction.WaitForAsync();
        (await transaction.Locator(".category-label").TextContentAsync() ?? "").ShouldContain("Groceries");
    }

    private static async Task PurchaseAsync(IPage page, int width)
    {
        await OpenPlanNavigationAsync(page);
        await NavigateToRegisterAsync(page);
        await VerifyRegisterAlignmentAsync(page);
        var docked = await VerifyFloatingAddTransactionAsync(page, width);
        await Button(page, "+ Add transaction").ClickAsync();
        await VerifyEditorFocusAsync(page);
        await page.Locator(".transaction-more > summary").ClickAsync();
        if (docked)
        {
            // An open editor owns the screen, so the docked shortcut steps aside
            // instead of covering the form it opened.
            (await Button(page, "+ Add transaction").IsVisibleAsync()).ShouldBeFalse();
        }
        await VerifyMobileTransactionEntryAsync(page, width);
        await VerifyDropdownChromeAsync(page);
        await VerifyTextUndoOwnershipAsync(page);
        await Input(page, "Payee").FillAsync("Neighborhood market");
        await Input(page, "Outflow").FillAsync("50 + 25");
        var categoryInput = Input(page, "Category");
        (await categoryInput.GetAttributeAsync("placeholder")).ShouldBe("Choose a category");
        (await categoryInput.InputValueAsync()).ShouldBeEmpty();
        (await Button(page, "Save transaction").GetAttributeAsync("disabled")).ShouldNotBeNull();
        var direction = page.GetByRole(AriaRole.Combobox, new() { Name = "Money direction", Exact = true });
        await direction.ClickAsync();
        await page.Locator("fluent-option[text='Inflow']").ClickAsync();
        await categoryInput.WaitForAsync();
        // An inflow needs no spending category: the editor selects Ready to assign
        // for it so the money still lands somewhere in the plan. Fluent does not
        // paint the input text for that choice, so the selected option is the
        // contract; the build before this fix selected Dining out here instead.
        await page.WaitForFunctionAsync("""
            () => [...document.querySelectorAll('fluent-dropdown[placeholder="Choose a category"]')].some(dropdown => {
                const selected = [...dropdown.querySelectorAll('fluent-option')].filter(option => option.hasAttribute('selected'));
                return selected.length === 1 && selected[0].textContent?.trim() === 'Inflow: Ready to assign';
            })
            """);
        await direction.ClickAsync();
        await page.Locator("fluent-option[text='Outflow']").ClickAsync();
        (await categoryInput.GetAttributeAsync("placeholder")).ShouldBe("Choose a category");
        await page.WaitForFunctionAsync("() => document.activeElement?.id === 'transaction-category-error'");
        (await page.EvaluateAsync<bool>("() => document.activeElement?.id === 'transaction-category-error'")).ShouldBeTrue();
        await categoryInput.ClickAsync();
        (await page.Locator("fluent-option[text='Inflow: Ready to assign']").CountAsync()).ShouldBe(0);
        await page.Locator("fluent-option[text='Groceries']").ClickAsync();
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll('fluent-button')].some(button => button.textContent?.trim() === 'Save transaction' && !button.hasAttribute('disabled'))");
        (await Button(page, "Save transaction").GetAttributeAsync("disabled")).ShouldBeNull();
        await Button(page, "Save transaction").ClickAsync();
        var transaction = page.Locator(".register-table tbody tr").Filter(new()
        {
            Has = page.GetByRole(AriaRole.Button, new() { Name = "Neighborhood market", Exact = true }),
        });
        await transaction.WaitForAsync();
        var transactionRow = (await transaction.BoundingBoxAsync()).ShouldNotBeNull();
        transactionRow.Height.ShouldBeLessThanOrEqualTo(width <= 700 ? 64 : 48);
        if (width <= 700)
        {
            (await page.Locator(".register-table").EvaluateAsync<bool>("table => table.scrollWidth <= table.clientWidth")).ShouldBeTrue();
            (await transaction.Locator(".mobile-meta").InnerTextAsync()).ShouldContain("Groceries");
            var selection = transaction.Locator("fluent-checkbox");
            await selection.WaitForAsync();
            (await selection.IsVisibleAsync()).ShouldBeTrue();
            (await transaction.Locator("td:nth-child(5)").InnerTextAsync()).ShouldContain("Outflow");
        }
        var edit = transaction.GetByRole(AriaRole.Button, new() { Name = "Neighborhood market", Exact = true });
        await edit.ClickAsync();
        if (width > 700)
        {
            await page.Locator(".register-table tbody tr[data-active='true']").WaitForAsync();
            (await page.Locator(".transaction-editing-row").CountAsync()).ShouldBe(0);
            await edit.ClickAsync();
        }
        await Input(page, "Outflow").FillAsync("7.77");
        await Button(page, "Save transaction").ClickAsync();
        await transaction.Locator("td.money").Filter(new() { HasText = "$7.77" }).WaitForAsync();
        await Button(page, "+ Add transaction").ClickAsync();
        await VerifyEditorFocusAsync(page);
        // Fluent copies the datalist into its shadow root. Check the list bound to
        // the native input, not both the source list and the component's copy.
        (await Input(page, "Payee").EvaluateAsync<string[]>("input => Array.from(input.list?.options ?? [], option => option.value)"))
            .ShouldBe(["Neighborhood market"]);
        await Button(page, "Cancel").ClickAsync();
    }

    private static async Task VerifyPayeeRenameUndoAsync(IPage page)
    {
        await OpenPlanNavigationAsync(page);
        await page.GetByRole(AriaRole.Link, new() { Name = "Plan settings", Exact = true }).ClickAsync();
        await page.GetByLabel("Existing payee", new() { Exact = true }).SelectOptionAsync("Neighborhood market");
        await page.GetByLabel("New name", new() { Exact = true }).FillAsync("Community market");
        await page.GetByRole(AriaRole.Button, new() { Name = "Rename payee", Exact = true }).ClickAsync();
        await page.Locator(".notice[data-kind='success']").Filter(new() { HasText = "Payee renamed." }).WaitForAsync();
        await OpenPlanNavigationAsync(page);
        await page.Locator(".account-nav-link").Filter(new() { HasText = "Everyday checking" }).ClickAsync();
        await page.Locator(".workspace[data-interactive='true']").WaitForAsync();
        await page.Locator(".register-table").GetByRole(AriaRole.Button, new() { Name = "Community market", Exact = true }).WaitForAsync();
        await Button(page, "Undo").ClickAsync();
        await page.Locator(".register-table").GetByRole(AriaRole.Button, new() { Name = "Neighborhood market", Exact = true }).WaitForAsync();
        await Button(page, "Redo").ClickAsync();
        await page.Locator(".register-table").GetByRole(AriaRole.Button, new() { Name = "Community market", Exact = true }).WaitForAsync();
        await Button(page, "+ Add transaction").ClickAsync();
        (await Input(page, "Payee").EvaluateAsync<string[]>("input => Array.from(input.list?.options ?? [], option => option.value)"))
            .ShouldBe(["Community market"]);
        await Button(page, "Cancel").ClickAsync();
    }

    private static async Task VerifyEditorFocusAsync(IPage page)
    {
        await page.WaitForFunctionAsync("document.activeElement?.matches('.editor-surface h2') === true");
        var heading = (await page.Locator(".editor-surface h2").BoundingBoxAsync()).ShouldNotBeNull();
        heading.Y.ShouldBeGreaterThanOrEqualTo(0);
        (heading.Y + heading.Height).ShouldBeLessThanOrEqualTo((await page.EvaluateAsync<int>("innerHeight")));
    }

    // Phones get the numeric keyboard for amounts and keep the editor's title and
    // primary action on screen, so rework of the phone layout cannot regress
    // silently behind the desktop assertions.
    private static async Task VerifyMobileTransactionEntryAsync(IPage page, int width)
    {
        if (width >= 700)
        {
            return;
        }
        var amount = Input(page, "Outflow");
        // Fluent renders `inputmode` on the host element only; the shared UI
        // initializer is what puts it on the native control the phone reads.
        (await amount.EvaluateAsync<string?>("input => input.getAttribute('inputmode')")).ShouldBe("decimal");
        var field = (await page.Locator(".editor-surface .amount-input").First.BoundingBoxAsync()).ShouldNotBeNull();
        field.Height.ShouldBeGreaterThanOrEqualTo(40);
        var surface = (await page.Locator(".editor-surface").BoundingBoxAsync()).ShouldNotBeNull();
        var viewport = await page.EvaluateAsync<int>("innerHeight");
        if (surface.Height <= viewport)
        {
            return;
        }
        await page.EvaluateAsync("() => window.scrollBy({ top: Math.round(innerHeight / 2), behavior: 'instant' })");
        var heading = (await page.Locator(".editor-surface h2").BoundingBoxAsync()).ShouldNotBeNull();
        heading.Y.ShouldBeGreaterThanOrEqualTo(0);
        (heading.Y + heading.Height).ShouldBeLessThanOrEqualTo(viewport);
        var save = (await Button(page, "Save transaction").BoundingBoxAsync()).ShouldNotBeNull();
        save.Y.ShouldBeGreaterThanOrEqualTo(0);
        (save.Y + save.Height).ShouldBeLessThanOrEqualTo(viewport);
        await page.EvaluateAsync("() => window.scrollBy({ top: Math.round(-innerHeight / 2), behavior: 'instant' })");
    }

    internal static ILocator Input(IPage page, string label) => page.Locator("fluent-field")
        .Filter(new() { Has = page.GetByText(label, new() { Exact = true }) }).Locator("input");

    private static async Task OpenPlanNavigationAsync(IPage page)
    {
        var summary = page.Locator(".plan-drawer > summary");
        if (await summary.IsVisibleAsync() && await page.Locator(".plan-drawer").GetAttributeAsync("open") is null)
        {
            await summary.ClickAsync();
        }
    }

    // Plan links use enhanced navigation, so the outgoing page stays interactive until the
    // replacement is patched in, and the board renders the same "+ Add transaction" action.
    // enhancedload marks that patch as complete; clicking before it arrives is dropped along
    // with the page it landed on. The register's own heading then proves the new page is live.
    private static async Task NavigateToRegisterAsync(IPage page)
    {
        await page.EvaluateAsync<string>("""
            () => {
                window.yhabEnhancedLoads = 0;
                Blazor.addEventListener('enhancedload', () => { window.yhabEnhancedLoads++; });
                return 'armed';
            }
            """);
        await page.GetByRole(AriaRole.Link, new() { Name = "All transactions", Exact = true }).ClickAsync();
        await page.WaitForFunctionAsync("() => window.yhabEnhancedLoads > 0");
        await page.Locator(".workspace[data-interactive='true']")
            .GetByRole(AriaRole.Heading, new() { Name = "All transactions", Exact = true })
            .WaitForAsync();
    }

    // Move focus and any open selection away from the amount fields. A phone hides
    // the summary heading visually, so aim at the band's own padding: the one part
    // of it that is not a control at either width.
    private static Task ClearPlanFocusAsync(IPage page) =>
        page.Locator(".budget-summary").ClickAsync(new() { Position = new() { X = 4, Y = 4 } });

    private static async Task VerifyWheelScrollingAsync(IPage page)
    {
        await ClearPlanFocusAsync(page);
        await page.Keyboard.PressAsync("Control+Home");
        await page.SetViewportSizeAsync(await page.EvaluateAsync<int>("innerWidth"), 640);
        await page.WaitForFunctionAsync("scrollY === 0");
        await page.Mouse.MoveAsync((await page.EvaluateAsync<int>("innerWidth")) - 40, 500);
        await page.Mouse.WheelAsync(0, 900);
        await page.WaitForFunctionAsync("scrollY > 100");
        await page.Mouse.WheelAsync(0, 10000);
        await page.WaitForFunctionAsync("scrollY + innerHeight >= document.documentElement.scrollHeight - 2");
        await page.SetViewportSizeAsync(await page.EvaluateAsync<int>("innerWidth"), 960);
    }

    private static async Task VerifyCategoryEditorLayoutAsync(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Groceries", Exact = true }).ClickAsync();
        await VerifyEditorFocusAsync(page);
        await page.Locator(".category-options > summary").ClickAsync();
        var checkboxes = page.Locator(".editor-surface fluent-checkbox");
        (await checkboxes.CountAsync()).ShouldBe(2);
        foreach (var checkbox in await checkboxes.AllAsync())
        {
            var box = (await checkbox.BoundingBoxAsync()).ShouldNotBeNull();
            box.Width.ShouldBeLessThanOrEqualTo(24);
            box.Height.ShouldBeLessThanOrEqualTo(24);
        }
        (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth")).ShouldBeTrue();
        await Button(page, "Close").ClickAsync();
    }

    private static async Task VerifyAmountEditingAsync(IPage page)
    {
        var amount = Input(page, "Assign to Groceries");
        var original = (await amount.ElementHandleAsync()).ShouldNotBeNull();
        await amount.ClickAsync();
        (await amount.EvaluateAsync<bool>("input => input.selectionStart === 0 && input.selectionEnd === input.value.length")).ShouldBeTrue();
        await amount.PressAsync("Backspace");
        await amount.PressAsync("Tab");
        await page.Locator(".hero-amount").Filter(new() { HasText = "$1,000.00" }).WaitForAsync();
        (await amount.InputValueAsync()).ShouldBe("0.00");
        (await original.EvaluateAsync<bool>("input => input.isConnected")).ShouldBeTrue();
        await amount.ClickAsync();
        await amount.PressAsync("Backspace");
        await amount.PressAsync("Tab");
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll('fluent-field')].find(field => field.querySelector('label')?.textContent === 'Assign to Groceries')?.querySelector('fluent-text-input')?.shadowRoot?.querySelector('input')?.value === '0.00'");
        // A zero balance has nothing to move, so the assignment field is the last
        // focusable control before the next row.
        (await page.Locator("fluent-button[aria-label='Change the sign of Assign to Groceries']").CountAsync()).ShouldBe(0);
        // Committing the assignment selects the category, and the compact layout renders
        // its panel between the rows. Close it and restart from the field so the table's
        // own keyboard order is what this section checks. Focusing the field must not click
        // it: a click selects the row and would reopen the panel in the middle of the tab order.
        await CloseCategoryEditorAsync(page);
        await amount.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        var move = page.GetByRole(AriaRole.Button, new() { Name = "Move Utilities", Exact = true });
        (await move.EvaluateAsync<bool>("button => document.activeElement === button.closest('.sortable-item')")).ShouldBeTrue();
        await page.Keyboard.PressAsync("Tab");
        (await move.EvaluateAsync<bool>("button => document.activeElement === button")).ShouldBeTrue();
        await page.Keyboard.PressAsync("Shift+Tab");
        await page.Keyboard.PressAsync("Shift+Tab");
        // Return to the roving amount stop, then move to the next category.
        await page.Keyboard.PressAsync("ArrowDown");
        var next = Input(page, "Assign to Utilities");
        (await next.EvaluateAsync<bool>("input => input.getRootNode().activeElement === input && input.selectionStart === 0 && input.selectionEnd === input.value.length")).ShouldBeTrue();
        (await page.Locator(".budget-table [role='alert']").CountAsync()).ShouldBe(0);
        await amount.ClickAsync();
        await page.Keyboard.TypeAsync("300");
        await amount.PressAsync("Tab");
        await page.Locator(".hero-amount").Filter(new() { HasText = "$700.00" }).WaitForAsync();
        (await amount.InputValueAsync()).ShouldBe("300.00");

        // Money leaves a category through its Available pill rather than a
        // negative assignment, so the Assigned field stays positive-only.
        await page.Locator("button.available-pill[aria-label='$300.00 available in Groceries. Move money.']").ClickAsync();
        var popover = page.Locator("fluent-popover-b[opened='true']");
        (await popover.Locator("h2").InnerTextAsync()).ShouldBe("Move money");
        var moveAmount = popover.Locator("fluent-field").Filter(new() { Has = page.GetByText("Amount", new() { Exact = true }) }).Locator("input");
        await moveAmount.ClickAsync();
        await page.Keyboard.TypeAsync("125");
        await page.WaitForFunctionAsync("""
            () => {
                const popover = document.querySelector("fluent-popover-b[opened='true']");
                const button = popover && [...popover.querySelectorAll('fluent-button')].find(item => item.textContent.trim() === 'Move money');
                return !!button && !button.hasAttribute('disabled');
            }
            """);
        await popover.Locator("fluent-button").Filter(new() { HasTextRegex = new Regex("^\\s*Move money\\s*$", RegexOptions.None, TimeSpan.FromSeconds(1)) }).ClickAsync();
        await page.Locator(".hero-amount").Filter(new() { HasText = "$825.00" }).WaitForAsync();
        (await Input(page, "Assign to Groceries").InputValueAsync()).ShouldBe("175.00");

        // Restore the assignment the rest of the workflow expects.
        await amount.FillAsync("300");
        await amount.PressAsync("Tab");
        await page.Locator(".hero-amount").Filter(new() { HasText = "$700.00" }).WaitForAsync();
        await original.DisposeAsync();
    }

    private static async Task VerifyStickySummaryAsync(IPage page, int width)
    {
        await page.SetViewportSizeAsync(width, 640);
        var amount = page.Locator(".budget-table .category-row fluent-text-input input").Last;
        await amount.FillAsync("700");
        await amount.PressAsync("Tab");
        await page.Locator(".hero-amount").Filter(new() { HasText = "$0.00" }).WaitForAsync();
        // The committed assignment selects the category; its editor changes the layout under test.
        await CloseCategoryEditorAsync(page);
        // The browser's default focus scroll does not account for the sticky
        // summary. Position the field near the bottom of the viewport before
        // measuring; the assertion below still requires it to clear the summary.
        await amount.EvaluateAsync("element => element.scrollIntoView({ block: 'end' })");
        var summary = (await page.Locator(".budget-summary").BoundingBoxAsync()).ShouldNotBeNull();
        if (width < 1000)
        {
            var tabs = (await page.Locator(".plan-page-tabs").BoundingBoxAsync()).ShouldNotBeNull();
            tabs.Y.ShouldBeInRange(-1, 1);
            summary.Y.ShouldBeInRange(tabs.Y + tabs.Height - 1, tabs.Y + tabs.Height + 16);
        }
        else
        {
            summary.Y.ShouldBeInRange(0, 16);
        }
        // Only the month, the amount to assign, and the actions stay pinned; the
        // totals and tools scroll away beneath it, so the band stays a thin strip.
        summary.Height.ShouldBeLessThan(width < 768 ? 200 : 130);
        (await amount.BoundingBoxAsync()).ShouldNotBeNull().Y.ShouldBeGreaterThan(summary.Y + summary.Height);
        await amount.FocusAsync();
        await page.Keyboard.PressAsync("Shift+Tab");
        await page.Keyboard.PressAsync("Shift+Tab");
        (await page.EvaluateAsync<double>("() => { let element = document.activeElement; while (element.shadowRoot?.activeElement) element = element.shadowRoot.activeElement; return element.getBoundingClientRect().top - document.querySelector('.budget-summary').getBoundingClientRect().bottom; }")).ShouldBeGreaterThan(0);
        await Button(page, "Undo").ClickAsync();
        await page.Locator(".hero-amount").Filter(new() { HasText = "$700.00" }).WaitForAsync();
        // Today unmounts once the current month arrives, so a keyboard activation
        // has to hand focus to the pager instead of dropping it on the document.
        await page.Locator("fluent-button[aria-label='Next month']").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await page.Locator(".month-today").WaitForAsync();
        // The quiet text action still has to keep the documented phone target.
        (await page.Locator(".month-today").BoundingBoxAsync()).ShouldNotBeNull()
            .Height.ShouldBeGreaterThanOrEqualTo(width < 1000 ? 40 : 32);
        await page.Locator(".month-today").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await page.WaitForFunctionAsync("""
            () => document.activeElement === document.querySelector('.month-navigation fluent-button[aria-label="Previous month"]')
            """);
        await page.SetViewportSizeAsync(width, 960);
    }

    // The register outgrows a phone screen, so its primary action docks to the
    // viewport instead of scrolling away with the page heading. That is styling
    // rather than state, so only a browser can check it.
    private static async Task<bool> VerifyFloatingAddTransactionAsync(IPage page, int width)
    {
        if (width >= 1000)
        {
            return false;
        }

        var add = Button(page, "+ Add transaction");
        await page.Locator(".register-results[aria-busy='false']").WaitForAsync();
        (await page.Locator(".add-transaction-dock").EvaluateAsync<string>("dock => getComputedStyle(dock).position")).ShouldBe("fixed");
        // Both screens dock the same action, so the shortcut keeps the same appearance on each.
        (await add.EvaluateAsync<string?>("button => button.getAttribute('appearance')")).ShouldBe("primary");
        var docked = (await add.BoundingBoxAsync()).ShouldNotBeNull();
        var viewport = await page.EvaluateAsync<int>("innerHeight");
        docked.Y.ShouldBeGreaterThan(viewport / 2f);
        (docked.Y + docked.Height).ShouldBeLessThanOrEqualTo(viewport);
        // A floating primary action has to stay a touch target rather than fall
        // back to the shared 40px standard button.
        docked.Height.ShouldBeGreaterThanOrEqualTo(44);
        (await HasOpaqueFillAsync(add)).ShouldBeTrue("the docked shortcut must have an opaque fill");
        await page.EvaluateAsync("() => window.scrollBy({ top: 600, behavior: 'instant' })");
        var scrolled = (await add.BoundingBoxAsync()).ShouldNotBeNull();
        Math.Abs(scrolled.Y - docked.Y).ShouldBeLessThan(1);
        // At the very bottom of the page the site footer shares this band. A docked
        // action painted under it still looks available while swallowing every tap.
        await page.EvaluateAsync("() => window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'instant' })");
        (await add.EvaluateAsync<bool>("""
            button => {
                const box = button.getBoundingClientRect();
                const top = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
                const dock = button.closest('.add-transaction-dock');
                return !!top && !!dock && dock.contains(top);
            }
            """)).ShouldBe(true, "the docked action must be the tap target, even where the footer sits");
        await page.EvaluateAsync("() => window.scrollTo({ top: 0, behavior: 'instant' })");
        return true;
    }

    // The plan board is where a plan opens, so recording a transaction must not
    // require a detour through the transactions page first.
    private static async Task VerifyPlanBoardAddTransactionAsync(IPage page)
    {
        var boardUrl = page.Url;
        var add = Button(page, "+ Add transaction");
        if (await page.EvaluateAsync<int>("innerWidth") < 1000)
        {
            // Docking keeps the sticky summary from growing a fourth action row, and the
            // shortcut has to match the one the transactions page docks.
            (await add.EvaluateAsync<string>("button => getComputedStyle(button).position")).ShouldBe("fixed");
            (await add.EvaluateAsync<string?>("button => button.getAttribute('appearance')")).ShouldBe("primary");
            // Both screens dock the same action, so the shortcut must look the same on each.
            (await HasOpaqueFillAsync(add)).ShouldBeTrue("the docked shortcut must have an opaque fill");
        }
        await add.ClickAsync();
        await page.Locator(".register-table .transaction-editing-row").WaitForAsync();
        await VerifyEditorFocusAsync(page);
        (await page.Locator(".editor-surface h2").InnerTextAsync()).ShouldBe("Add transaction");
        (await page.EvaluateAsync<string>("new URL(location.href).pathname")).ShouldEndWith("/accounts");
        (await page.Locator(".register-table tbody > tr").First.GetAttributeAsync("class")).ShouldNotBeNull().ShouldContain("transaction-editing-row");
        (await page.Locator(".transaction-editor-inline").CountAsync()).ShouldBe(1);
        if (await page.EvaluateAsync<int>("innerWidth") < 700)
        {
            var fields = (await page.Locator(".transaction-ledger-fields").BoundingBoxAsync()).ShouldNotBeNull();
            fields.Width.ShouldBeLessThanOrEqualTo(await page.EvaluateAsync<int>("innerWidth"));
        }
        await Button(page, "Cancel").ClickAsync();
        await page.WaitForFunctionAsync("() => !document.querySelector('.editor-surface')");
        await page.GotoAsync(boardUrl);
        await page.Locator(".workspace[data-interactive='true'] .budget-summary").WaitForAsync();
    }

    // The account editor pins Save and Cancel to the bottom of a phone screen, which is
    // exactly where the docked shortcut sits, so the dock has to step aside.
    private static async Task VerifyAccountEditorClearsTheDockAsync(IPage page)
    {
        var width = await page.EvaluateAsync<int>("innerWidth");
        if (width >= 1000)
        {
            return;
        }

        await OpenPlanNavigationAsync(page);
        await page.Locator(".plan-navigation fluent-button")
            .Filter(new() { HasTextRegex = new Regex("^\\s*Add account\\s*$", RegexOptions.None, TimeSpan.FromSeconds(1)) })
            .ClickAsync();
        await VerifyEditorFocusAsync(page);
        (await page.Locator(".board-add-transaction").EvaluateAsync<string>("button => getComputedStyle(button).display")).ShouldBe("none");
        await page.SetViewportSizeAsync(width, 640);
        var cancel = Button(page, "Cancel");
        await cancel.EvaluateAsync("button => button.scrollIntoView({ block: 'end' })");
        (await cancel.EvaluateAsync<bool>("""
            button => {
                const box = button.getBoundingClientRect();
                const top = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
                return !!top && (top === button || button.contains(top));
            }
            """)).ShouldBe(true, "the account editor's actions must stay tappable");
        await page.SetViewportSizeAsync(width, 960);
        await cancel.ClickAsync();
        await page.WaitForFunctionAsync("() => !document.querySelector('.editor-surface')");
    }

    // Fluent paints the button face inside its shadow root, so read the control a
    // person actually sees rather than the host element. Only a fully opaque alpha
    // proves the list behind the dock cannot show through it.
    private static Task<bool> HasOpaqueFillAsync(ILocator button) =>
        button.EvaluateAsync<bool>("""
            button => {
                const control = button.shadowRoot?.querySelector('[part="control"]') ?? button;
                const fill = getComputedStyle(control).backgroundColor;
                const alpha = fill.startsWith('rgb(') ? 1 : Number.parseFloat(fill.slice(fill.lastIndexOf(',') + 1));
                return alpha === 1;
            }
            """);

    private static async Task VerifyRegisterAlignmentAsync(IPage page)
    {
        if ((await page.EvaluateAsync<int>("innerWidth")) < 1000)
        {
            return;
        }
        var search = (await page.Locator(".table-toolbar fluent-text-input").BoundingBoxAsync()).ShouldNotBeNull();
        foreach (var dropdown in await page.Locator(".table-toolbar fluent-dropdown").AllAsync())
        {
            var box = (await dropdown.BoundingBoxAsync()).ShouldNotBeNull();
            Math.Abs(search.Y - box.Y).ShouldBeLessThan(1);
        }
    }

    private static async Task VerifyDropdownChromeAsync(IPage page)
    {
        foreach (var dropdown in await page.Locator(".editor-surface fluent-dropdown").AllAsync())
        {
            // Fluent's inner border has its own minimum width. Checking only
            // document/host overflow misses a border protruding into card padding.
            (await dropdown.EvaluateAsync<bool>("host => host.shadowRoot.querySelector('.control').getBoundingClientRect().right <= host.getBoundingClientRect().right + 1")).ShouldBeTrue();
        }
        var controls = page.Locator("fluent-dropdown > button[slot='control']");
        (await controls.CountAsync()).ShouldBeGreaterThan(0);
        foreach (var control in await controls.AllAsync())
        {
            (await control.EvaluateAsync<string>("element => getComputedStyle(element).borderTopWidth")).ShouldBe("0px");
            (await control.EvaluateAsync<string>("element => getComputedStyle(element).padding")).ShouldBe("0px");
            (await control.EvaluateAsync<bool>("element => element.getBoundingClientRect().height >= parseFloat(getComputedStyle(element).lineHeight)")).ShouldBeTrue();
        }
    }

    private static async Task VerifyBudgetLayoutAsync(IPage page, int width)
    {
        await VerifyDropdownChromeAsync(page);
        // Native category actions must retain their link-like appearance after
        // scoping the global button styles away from Fluent's slotted controls.
        (await page.Locator(".category-link").First.EvaluateAsync<string>("element => getComputedStyle(element).borderTopWidth")).ShouldBe("0px");
        (await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth")).ShouldBeTrue();
        if (width >= 1000)
        {
            var refresh = (await Button(page, "Refresh").BoundingBoxAsync()).ShouldNotBeNull();
            var status = (await page.Locator(".workspace-status").BoundingBoxAsync()).ShouldNotBeNull();
            Math.Abs(refresh.Y + refresh.Height / 2 - status.Y - status.Height / 2).ShouldBeLessThan(1);
            // The totals and the plan tools share one slim line under the band; a stack
            // that claims the full width would push the tools onto a row of its own.
            var totals = (await page.Locator(".budget-meta .budget-totals").BoundingBoxAsync()).ShouldNotBeNull();
            var tools = (await page.Locator(".budget-meta .workspace-toolbar").BoundingBoxAsync()).ShouldNotBeNull();
            Math.Abs(totals.Y + totals.Height / 2 - tools.Y - tools.Height / 2).ShouldBeLessThan(4);
            var filter = (await page.Locator(".table-toolbar fluent-dropdown").BoundingBoxAsync()).ShouldNotBeNull();
            var addCategory = (await Button(page, "+ Category").BoundingBoxAsync()).ShouldNotBeNull();
            Math.Abs(filter.Y + filter.Height - addCategory.Y - addCategory.Height).ShouldBeLessThanOrEqualTo(4);
        }
        await page.GetByRole(AriaRole.Combobox, new() { Name = "View", Exact = true }).ClickAsync();
        await page.Locator("fluent-option[text='Hidden']").ClickAsync();
        await page.GetByRole(AriaRole.Heading, new() { Name = "No categories match this view" }).WaitForAsync();
        await page.GetByRole(AriaRole.Combobox, new() { Name = "View", Exact = true }).ClickAsync();
        await page.Locator("fluent-option[text='All categories']").ClickAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Groceries", Exact = true }).WaitForAsync();
    }

    // Fluent v5 declares its button role through ElementInternals, which role locators cannot inspect.
    internal static ILocator Button(IPage page, string label) => page.Locator("fluent-button")
        .Filter(new() { HasTextRegex = new Regex($"^\\s*{Regex.Escape(label)}\\s*$", RegexOptions.None, TimeSpan.FromSeconds(1)) });
}
