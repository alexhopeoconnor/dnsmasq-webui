using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace DnsmasqWebUI.BrowserTests;

/// <summary>
/// Browser-to-dnsmasq workflows. These are deliberately black-box tests: the caller starts an
/// isolated harness and supplies optional DNS/fault controls through environment variables.
/// </summary>
[Collection(BrowserAcceptanceCollection.Name)]
public sealed class DnsmasqBrowserAcceptanceTests : BrowserScenarioTest
{
    [BrowserFact]
    public Task Rapid_status_to_hosts_navigation_while_logs_module_is_pending_keeps_the_circuit_usable() =>
        RunScenarioAsync(async () =>
        {
            const string routePattern = "**/js/logs.js";
            var importRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseImport = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await Page.RouteAsync(routePattern, async route =>
            {
                importRequested.TrySetResult();
                try
                {
                    await releaseImport.Task.WaitAsync(Settings.Timeout);
                }
                catch (TimeoutException)
                {
                    return;
                }

                await route.ContinueAsync();
            });

            try
            {
                await NavigateAsync("");
                await importRequested.Task.WaitAsync(Settings.Timeout);

                // Leave the module import pending while the same circuit navigates away from the
                // status page, then complete it after the Hosts route has rendered.
                await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
                await WaitForHeadingAsync("Hosts Configuration");

                var logsModuleResponse = Page.WaitForResponseAsync(routePattern);
                releaseImport.TrySetResult();
                await logsModuleResponse.WaitAsync(Settings.Timeout);

                // A healthy circuit must still process server-rendered Hosts edits after the
                // late module response completes.
                var addHost = Page.GetByTitle("Add a new host entry");
                await Expect(addHost).ToBeVisibleAsync();
                await addHost.ClickAsync();
                var editor = Page.Locator("tr.hosts-row--editing");
                await Expect(editor).ToBeVisibleAsync();
                await Page.GetByRole(AriaRole.Group, new() { Name = "Save or finish editing this row", Exact = true })
                    .GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true })
                    .ClickAsync();
                await Expect(editor).ToBeHiddenAsync();
                await Expect(addHost).ToBeVisibleAsync();
                await Expect(Page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
            }
            finally
            {
                releaseImport.TrySetResult();
                await Page.UnrouteAsync(routePattern);
            }
        });

    [BrowserFact]
    public Task Managed_hosts_can_be_created_edited_and_deleted_through_the_UI() =>
        RunScenarioAsync(async () =>
        {
            const string firstAddress = "192.0.2.201";
            const string secondAddress = "192.0.2.202";
            var host = NewTestHost();

            await NavigateAsync("hosts");
            await WaitForHeadingAsync("Hosts Configuration");

            await Page.GetByTitle("Add a new host entry").ClickAsync();
            await FillCurrentHostEditorAsync(firstAddress, host);
            await CommitCurrentHostRowAsync();
            await SaveEffectiveConfigAsync();
            await VerifyDnsAsync(host, firstAddress);

            await SelectManagedHostAsync(host);
            await Page.GetByRole(AriaRole.Group, new() { Name = "Managed hosts row actions", Exact = true })
                .GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true })
                .ClickAsync();
            await FillCurrentHostEditorAsync(secondAddress, host);
            await CommitCurrentHostRowAsync();
            await SaveEffectiveConfigAsync();
            await VerifyDnsAsync(host, secondAddress);

            await SelectManagedHostAsync(host);
            await Page.GetByRole(AriaRole.Group, new() { Name = "Managed hosts row actions", Exact = true })
                .GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true })
                .ClickAsync();
            var removeDialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Remove host entries", Exact = true });
            await removeDialog.WaitForAsync();
            await removeDialog.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).ClickAsync();
            await SaveEffectiveConfigAsync();

            await ManagedHostRows(host).WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Hidden
            });
            Xunit.Assert.Equal(0, await ManagedHostRows(host).CountAsync());
            await VerifyDnsAbsentAsync(host);
        });

    [BrowserFact]
    public Task Mx_defaults_preserve_all_inputs_and_a_config_save_applies_them() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");

            var mxTarget = Page.GetByLabel("mx-target", new() { Exact = true });
            if (await mxTarget.IsDisabledAsync())
            {
                throw new InvalidOperationException(
                    "The isolated fixture does not expose an editable managed mx-target option.");
            }

            // Entering edit mode first exercises the direct editor path. Applying from view mode is
            // covered by the staged-draft scenario below.
            var editButton = Page.GetByTitle("Edit effective config", new() { Exact = true });
            if (await editButton.CountAsync() > 0 && await editButton.IsVisibleAsync())
                await editButton.ClickAsync();

            var target = $"mx-{Guid.NewGuid():N}.browser.test";
            await mxTarget.FillAsync(target);
            var localMx = Page.GetByRole(AriaRole.Checkbox, new() { Name = "localmx", Exact = true });
            var selfMx = Page.GetByRole(AriaRole.Checkbox, new() { Name = "selfmx", Exact = true });
            var localExpected = await ToggleIfEditableAsync(localMx);
            var selfExpected = await ToggleIfEditableAsync(selfMx);

            await Page.GetByRole(AriaRole.Button, new() { Name = "Apply MX defaults", Exact = true }).ClickAsync();
            Xunit.Assert.Equal(target, await mxTarget.InputValueAsync());
            if (localExpected.HasValue)
                Xunit.Assert.Equal(localExpected.Value, await localMx.IsCheckedAsync());
            if (selfExpected.HasValue)
                Xunit.Assert.Equal(selfExpected.Value, await selfMx.IsCheckedAsync());

            await SaveEffectiveConfigAsync();
            await VerifyConfigAppliedAsync();
        });

    [BrowserFact]
    public Task Managed_configuration_record_save_restarts_dnsmasq_and_answers_queries() =>
        RunScenarioAsync(async () =>
        {
            const string address = "192.0.2.221";
            var host = NewTestHost();

            await StageHostRecordAsync(host, address);

            await SaveEffectiveConfigAsync();
            await VerifyConfigAppliedAsync();
            await VerifyDnsAsync(host, address);

            var record = Page.Locator("#dns-common-table tbody tr")
                .Filter(new LocatorFilterOptions { HasTextString = host });
            await record.WaitForAsync();
            await record.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).ClickAsync();
            await SaveEffectiveConfigAsync();
            await VerifyDnsAbsentAsync(host);
        });

    [BrowserFact]
    public Task DNS_DHCP_and_Host_changes_can_be_staged_across_pages_and_saved_together() =>
        RunScenarioAsync(async () =>
        {
            const string address = "192.0.2.230";
            // Direct and proxy workflows intentionally reuse one disposable daemon. Give this
            // staged option a real but unique address so a prior successful workflow cannot
            // make an exact-text assertion ambiguous in the later public-proxy pass.
            var optionId = Guid.NewGuid().ToByteArray();
            var dhcpOption = $"option:ntp-server,192.0.{(optionId[0] % 254) + 1}.{(optionId[1] % 254) + 1}";
            var host = NewTestHost();

            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");
            var mxTarget = Page.GetByLabel("mx-target", new() { Exact = true });
            if (await mxTarget.IsDisabledAsync())
            {
                throw new InvalidOperationException(
                    "The isolated fixture does not expose an editable managed mx-target option.");
            }

            await mxTarget.FillAsync($"cross-page-{Guid.NewGuid():N}.browser.test");
            await Page.GetByRole(AriaRole.Button, new() { Name = "Apply MX defaults", Exact = true }).ClickAsync();

            await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("Hosts Configuration");
            await Page.GetByTitle("Add a new host entry").ClickAsync();
            await FillCurrentHostEditorAsync(address, host);
            await CommitCurrentHostRowAsync();

            await Page.GetByRole(AriaRole.Link, new() { Name = "DHCP", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("DHCP Configuration");
            var dhcpOptions = Page.Locator("section").Filter(new LocatorFilterOptions
            {
                Has = Page.GetByRole(AriaRole.Heading, new() { Name = "DHCP options", Exact = true })
            });
            await dhcpOptions.GetByPlaceholder("option:router,192.168.1.1", new() { Exact = true }).FillAsync(dhcpOption);
            await dhcpOptions.GetByRole(AriaRole.Button, new() { Name = "Append", Exact = true }).ClickAsync();
            await dhcpOptions.GetByText(dhcpOption, new() { Exact = true }).Last.WaitForAsync();
            await Page.GetByRole(AriaRole.Status).WaitForAsync();

            await SaveEffectiveConfigAsync();
            await VerifyConfigAppliedAsync();
            await VerifyDnsAsync(host, address);
        });

    [BrowserFact]
    public Task Failed_apply_restores_the_previous_files_and_live_DNS_answers() =>
        RunScenarioAsync(async () =>
        {
            const string address = "192.0.2.240";
            const string baselineName = "startup-overlay.smoke.test";
            const string baselineAddress = "192.0.2.61";
            var host = NewTestHost();

            await StageHostRecordAsync(host, address);
            await RequireConfiguredCommandAsync(
                Settings.ApplyFailureCommand,
                "DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND");

            await OpenSaveDialogAsync();
            var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true });
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            var failureAlert = dialog.Locator(".ec-save-modal-alert-text");
            await failureAlert.WaitForAsync();
            Xunit.Assert.Contains(
                "restart command failed, and the changes were restored automatically",
                await failureAlert.InnerTextAsync(),
                StringComparison.OrdinalIgnoreCase);

            await VerifyDnsAbsentAsync(host);
            await VerifyDnsAsync(baselineName, baselineAddress);
        });

    [BrowserFact]
    public Task Failed_manual_restore_recovers_the_immediately_previous_files_and_DNS_answers() =>
        RunScenarioAsync(async () =>
        {
            var rejectedHost = NewTestHost();
            var currentHost = NewTestHost();
            const string address = "192.0.2.241";
            await ControlManualRestoreFixtureAsync("snapshot", currentHost, address);
            try
            {
                await StageHostRecordAsync(rejectedHost, "192.0.2.242");
                await RequireConfiguredCommandAsync(Settings.ApplyFailureCommand + " --block-file-recovery",
                    "DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND");
                await OpenSaveDialogAsync();
                var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true });
                await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
                await Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Restore backups", Exact = true })).ToBeVisibleAsync();

                // Repair the deliberate recovery obstacle and establish a newer live state.
                // A failed manual restore must recover this state, not leave the older backup active.
                await ControlManualRestoreFixtureAsync("prepare", currentHost, address);
                await VerifyDnsAsync(currentHost, address);
                await RequireConfiguredCommandAsync(Settings.ApplyFailureCommand,
                    "DNSMASQ_WEBUI_BROWSER_APPLY_FAILURE_COMMAND");
                await dialog.GetByRole(AriaRole.Button, new() { Name = "Restore backups", Exact = true }).ClickAsync();
                await Expect(dialog.Locator(".ec-save-modal-alert-text"))
                    .ToContainTextAsync("state immediately before restore was recovered");
                await ControlManualRestoreFixtureAsync("verify", currentHost, address);
                await VerifyDnsAsync(currentHost, address);
                await VerifyDnsAbsentAsync(rejectedHost);
            }
            finally
            {
                await ControlManualRestoreFixtureAsync("cleanup", currentHost, address);
            }
        });

    [BrowserFact]
    public Task Shared_staged_changes_survive_internal_navigation_without_a_loss_prompt() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");

            var mxTarget = Page.GetByLabel("mx-target", new() { Exact = true });
            if (await mxTarget.IsDisabledAsync())
            {
                throw new InvalidOperationException(
                    "The isolated fixture does not expose an editable managed mx-target option.");
            }

            var target = $"staged-{Guid.NewGuid():N}.browser.test";
            await mxTarget.FillAsync(target);
            await Page.GetByRole(AriaRole.Button, new() { Name = "Apply MX defaults", Exact = true }).ClickAsync();
            await Page.GetByRole(AriaRole.Status).WaitForAsync();

            await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("Hosts Configuration");
            await Page.GetByRole(AriaRole.Link, new() { Name = "DNS records", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("DNS Records");

            Xunit.Assert.Equal(target, await Page.GetByLabel("mx-target", new() { Exact = true }).InputValueAsync());
            Xunit.Assert.True(await Page.GetByRole(AriaRole.Status).IsVisibleAsync());
        });

    [BrowserFact]
    public Task Hosts_refresh_keeps_the_original_draft_baseline_and_blocks_an_external_conflict() =>
        RunScenarioAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(Settings.ExternalEditCommand))
            {
                throw new InvalidOperationException(
                    "This scenario requires DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND for its isolated harness control.");
            }

            var host = NewTestHost();
            await NavigateAsync("hosts");
            await WaitForHeadingAsync("Hosts Configuration");
            var addHost = Page.GetByTitle("Add a new host entry");
            await addHost.WaitForAsync();

            // The direct and authenticated proxy passes share one fixture, and the external edit
            // control appends the same fixed row each time. Capture the row count that is already
            // on disk before staging, then require exactly one additional adopted row after discard.
            var externalRowsBefore = await ManagedHostRows("browser-external-conflict.test").CountAsync();

            await addHost.ClickAsync();
            await FillCurrentHostEditorAsync("192.0.2.211", host);
            await CommitCurrentHostRowAsync();

            await RequireConfiguredCommandAsync(
                Settings.ExternalEditCommand,
                "DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND");

            await Page.GetByTitle("Refresh host sources and effective configuration from disk").ClickAsync();
            var conflict = Page.Locator(".hosts-draft-conflict");
            await Expect(conflict).ToBeVisibleAsync();
            await Expect(conflict).ToContainTextAsync("changed outside this draft");
            var discard = conflict.GetByRole(
                AriaRole.Button,
                new() { Name = "Discard Hosts draft and reload", Exact = true });
            await Expect(discard).ToBeVisibleAsync();

            // The preserved draft remains editable, and the warning survives a further
            // inline edit so the conflict cannot be mistaken for resolved.
            await SelectManagedHostAsync(host);
            await Page.GetByRole(AriaRole.Group, new() { Name = "Managed hosts row actions", Exact = true })
                .GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true })
                .ClickAsync();
            await FillCurrentHostEditorAsync("192.0.2.212", host);
            await CommitCurrentHostRowAsync();
            await Expect(conflict).ToBeVisibleAsync();

            await OpenSaveDialogAsync();
            var saveDialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true });
            await saveDialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            await saveDialog.GetByText("changed outside this draft").WaitForAsync();
            await saveDialog.GetByRole(AriaRole.Button, new() { Name = "Continue editing", Exact = true }).ClickAsync();
            await saveDialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });

            // The explicit discard reads the replacement snapshot before clearing only the
            // Hosts draft. The shared fixture may already hold earlier copies of the fixed
            // external row, so require exactly one new disk row rather than a unique locator.
            await Expect(conflict).ToBeVisibleAsync();
            await discard.ClickAsync();
            await Expect(conflict).ToBeHiddenAsync();
            await Expect(ManagedHostRows("browser-external-conflict.test"))
                .ToHaveCountAsync(externalRowsBefore + 1);
            Xunit.Assert.Equal(0, await ManagedHostRows(host).CountAsync());
        });

    [BrowserFact]
    public Task Loading_failure_exposes_retry_and_recovery() =>
        RunScenarioAsync(async () =>
        {
            // Settle the initial route before arming the one-shot fault. Otherwise an unrelated
            // status load from the landing page can consume it before Filters owns the request.
            await NavigateAsync("filters");
            await WaitForHeadingAsync("Resolver policy");
            await Page.GetByRole(AriaRole.Heading, new() { Name = "Policy overview", Exact = true }).WaitForAsync();

            await RequireConfiguredCommandAsync(
                Settings.FaultInjectionCommand,
                "DNSMASQ_WEBUI_BROWSER_FAULT_COMMAND");

            // A new document starts a new interactive Filters instance. Its first load consumes
            // the marker, exercising the initial-failure path; Retry then consumes no marker and
            // must restore the view.
            await NavigateAsync("filters");
            await WaitForHeadingAsync("Resolver policy");
            var retry = Page.GetByRole(AriaRole.Button, new() { Name = "Retry", Exact = true });
            await retry.WaitForAsync();
            await retry.ClickAsync();
            await retry.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });
            await Page.GetByRole(AriaRole.Heading, new() { Name = "Policy overview", Exact = true }).WaitForAsync();
        });

    [BrowserFact]
    public Task Local_editor_input_prompts_before_internal_navigation() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");

            var mxTarget = Page.GetByLabel("mx-target", new() { Exact = true });
            if (await mxTarget.IsDisabledAsync())
            {
                throw new InvalidOperationException(
                    "The isolated fixture does not expose an editable managed mx-target option.");
            }

            await mxTarget.FillAsync($"local-{Guid.NewGuid():N}.browser.test");
            await Page.GetByRole(AriaRole.Button, new() { Name = "Reset MX inputs", Exact = true }).WaitForAsync();

            var prompt = new TaskCompletionSource<IDialog>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IDialog> handler = (_, dialog) => prompt.TrySetResult(dialog);
            Page.Dialog += handler;
            try
            {
                var navigation = Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
                var dialog = await prompt.Task.WaitAsync(Settings.Timeout);
                Xunit.Assert.Contains("unfinished form input", dialog.Message, StringComparison.OrdinalIgnoreCase);
                await dialog.DismissAsync();
                await navigation;
            }
            finally
            {
                Page.Dialog -= handler;
            }

            Xunit.Assert.True(
                new Uri(Page.Url).AbsolutePath.EndsWith("/dns-records", StringComparison.Ordinal),
                "Dismissing the loss warning should preserve the current route.");
        });

    [BrowserFact]
    public Task Refresh_warns_for_local_and_staged_work_and_discard_clears_the_warning() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");
            var target = Page.GetByLabel("mx-target", new() { Exact = true });
            var draft = $"unsaved-{Guid.NewGuid():N}.browser.test";
            await target.FillAsync(draft);
            await Expect(Page.GetByRole(AriaRole.Button, new() { Name = "Reset MX inputs", Exact = true })).ToBeVisibleAsync();
            await DismissReloadWarningAsync();
            await Expect(target).ToHaveValueAsync(draft);

            await Page.GetByRole(AriaRole.Button, new() { Name = "Apply MX defaults", Exact = true }).ClickAsync();
            await Page.GetByRole(AriaRole.Status).WaitForAsync();
            await DismissReloadWarningAsync();
            await Expect(target).ToHaveValueAsync(draft);

            var confirmation = new TaskCompletionSource<IDialog>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IDialog> confirmHandler = (_, dialog) => confirmation.TrySetResult(dialog);
            Page.Dialog += confirmHandler;
            try
            {
                var exit = Page.GetByRole(AriaRole.Button, new() { Name = "Exit edit mode", Exact = true }).ClickAsync();
                var dialog = await confirmation.Task.WaitAsync(Settings.Timeout);
                Xunit.Assert.Contains("Discard unsaved changes", dialog.Message);
                await dialog.AcceptAsync();
                await exit;
            }
            finally
            {
                Page.Dialog -= confirmHandler;
            }
            await Expect(Page.GetByTitle("Edit effective config", new() { Exact = true })).ToBeVisibleAsync();

            var unexpected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<IDialog> unexpectedHandler = async (_, dialog) =>
            {
                unexpected.TrySetResult(dialog.Type);
                await dialog.AcceptAsync();
            };
            Page.Dialog += unexpectedHandler;
            try
            {
                await Page.ReloadAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });
                await WaitForHeadingAsync("DNS Records");
                Xunit.Assert.False(unexpected.Task.IsCompleted, "Discard must remove the external-navigation warning.");
                await Expect(target).Not.ToHaveValueAsync(draft);
            }
            finally
            {
                Page.Dialog -= unexpectedHandler;
            }
        });

    [BrowserFact]
    public Task Advanced_record_selector_opens_every_template_with_mouse_and_keyboard() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");
            var selector = Page.GetByLabel("Advanced record type", new() { Exact = true });
            var values = await selector.Locator("option[value]:not([value=''])")
                .EvaluateAllAsync<string[]>("options => options.map(option => option.value)");
            Xunit.Assert.NotEmpty(values);
            var add = Page.GetByRole(AriaRole.Button, new() { Name = "Add advanced record", Exact = true });
            var editor = Page.Locator(".dns-record-editor-panel");
            for (var index = 0; index < values.Length; index++)
            {
                var title = await selector.Locator($"option[value='{values[index]}']").InnerTextAsync();
                await selector.SelectOptionAsync(values[index]);
                await add.ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Heading, new() { Name = title, Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
                await Expect(editor).ToBeHiddenAsync();

                // Real keyboard input exercises the native select and the Add button's tab order.
                await selector.FocusAsync();
                // Keep the native menu open while moving, committing one change with Enter.
                // Sending several collapsed-select changes outruns a remote Blazor render and
                // tests event transport timing instead of the user's menu selection.
                await selector.PressAsync("Space");
                await selector.PressAsync("Home");
                for (var step = 0; step <= index; step++)
                    await selector.PressAsync("ArrowDown");
                await selector.PressAsync("Enter");
                await Expect(selector).ToHaveValueAsync(values[index]);
                // The interactive server must process the selection before the formerly
                // disabled button participates in keyboard tab order.
                await Expect(add).ToBeEnabledAsync();
                await selector.PressAsync("Tab");
                await Expect(add).ToBeFocusedAsync();
                await add.PressAsync("Enter");
                await Expect(editor.GetByRole(AriaRole.Heading, new() { Name = title, Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
                await Expect(editor).ToBeHiddenAsync();
            }
        });

    [BrowserFact]
    public Task Settings_and_both_live_log_panels_and_downloads_work_through_the_public_URL() =>
        RunScenarioAsync(async () =>
        {
            await NavigateAsync("");
            await WaitForHeadingAsync("Service configuration");
            var daemonLogs = Page.Locator("#dnsmasq-logs-pre");
            var appLogs = Page.Locator("#app-logs-pre");
            await Expect(daemonLogs).ToContainTextAsync("dnsmasq");
            await Expect(appLogs).ToContainTextAsync("Dnsmasq");

            var level = Page.GetByLabel("Log level", new() { Exact = true });
            await Expect(level).ToBeEnabledAsync();
            var originalLevel = await level.InputValueAsync();
            var updatedLevel = originalLevel == "Debug" ? "Information" : "Debug";
            try
            {
                await level.SelectOptionAsync(updatedLevel);
                await Expect(level).ToBeEnabledAsync();
                await NavigateAsync("");
                await WaitForHeadingAsync("Service configuration");
                await Expect(level).ToHaveValueAsync(updatedLevel);

                // A real DNS query must arrive in the open panel without clicking Refresh.
                var query = NewTestHost();
                await VerifyDnsAbsentAsync(query);
                await Expect(daemonLogs).ToContainTextAsync(query, new() { Timeout = 30000 });
                // This retired endpoint emits an application warning. Compare the count so an
                // old snapshot cannot make a broken subscription look successful.
                const string warning = "Rejected request to retired raw managed-config endpoint";
                var before = (await appLogs.InnerTextAsync()).Split(warning).Length;
                var response = await Page.APIRequest.GetAsync(Settings.Route("api/config/managed").ToString());
                Xunit.Assert.Equal(410, response.Status);
                await Page.WaitForFunctionAsync(
                    "args => (document.querySelector('#app-logs-pre')?.textContent || '').split(args.warning).length > args.before",
                    new { warning, before });

                var downloads = Page.GetByRole(AriaRole.Link, new() { Name = "Download logs", Exact = true });
                await Expect(downloads).ToHaveCountAsync(2);
                for (var index = 0; index < 2; index++)
                {
                    var link = downloads.Nth(index);
                    var href = await link.GetAttributeAsync("href");
                    var resolved = new Uri(new Uri(Page.Url), href!);
                    Xunit.Assert.StartsWith(Settings.Target.AbsolutePath, resolved.AbsolutePath);
                    var download = await Page.RunAndWaitForDownloadAsync(() => link.ClickAsync());
                    Xunit.Assert.Null(await download.FailureAsync());
                    var path = await download.PathAsync();
                    Xunit.Assert.NotNull(path);
                    var content = await File.ReadAllTextAsync(path!);
                    Xunit.Assert.Contains(index == 0 ? query : warning, content);
                }
            }
            finally
            {
                await level.SelectOptionAsync(originalLevel);
                await Expect(level).ToBeEnabledAsync();
            }
        });

    [BrowserFact]
    public Task Proxy_path_base_preserves_assets_and_navigation() =>
        RunScenarioAsync(async () =>
        {
            RequireExpectedPathBase();
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");
            AssertWithinExpectedPathBase();
            var scrollCueAvailable = await Page.EvaluateAsync<bool>(
                "async () => (await fetch('js/modules/table-scroll-cue.js')).ok");
            Xunit.Assert.True(scrollCueAvailable, "The table-scroll module must retain the configured path base.");
            await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("Hosts Configuration");
            AssertWithinExpectedPathBase();
        });

    private Task WaitForHeadingAsync(string name) =>
        Page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true }).WaitForAsync();

    private async Task DismissReloadWarningAsync()
    {
        var prompt = new TaskCompletionSource<IDialog>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<IDialog> handler = (_, dialog) => prompt.TrySetResult(dialog);
        Page.Dialog += handler;
        try
        {
            // Trigger the real browser unload event without asking Playwright to wait for a
            // new document that dismissing the warning deliberately prevents.
            var reload = Page.EvaluateAsync("() => window.location.reload()");
            var dialog = await prompt.Task.WaitAsync(Settings.Timeout);
            Xunit.Assert.Equal("beforeunload", dialog.Type);
            await dialog.DismissAsync();
            await reload;
        }
        finally
        {
            Page.Dialog -= handler;
        }
    }

    private async Task FillCurrentHostEditorAsync(string address, string host)
    {
        var editor = Page.Locator("tr.hosts-row--editing");
        await editor.WaitForAsync();
        var inputs = editor.Locator("input");
        await inputs.Nth(0).FillAsync(address);
        await inputs.Nth(1).FillAsync(host);
    }

    private async Task CommitCurrentHostRowAsync()
    {
        var actions = Page.GetByRole(AriaRole.Group, new()
        {
            Name = "Save or finish editing this row",
            Exact = true
        });
        await actions.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await Page.Locator("tr.hosts-row--editing")
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });
    }

    private async Task SelectManagedHostAsync(string host)
    {
        var row = ManagedHostRows(host);
        await row.WaitForAsync();
        await row.ClickAsync();
    }

    private ILocator ManagedHostRows(string host) =>
        Page.Locator("tr.hosts-row").Filter(new LocatorFilterOptions { HasTextString = host });

    private async Task StageHostRecordAsync(string host, string address)
    {
        await NavigateAsync("dns-records");
        await WaitForHeadingAsync("DNS Records");
        await Page.GetByRole(AriaRole.Button, new() { Name = "host-record", Exact = true }).ClickAsync();

        var editor = Page.Locator(".dns-record-editor-panel");
        await editor.WaitForAsync();
        var inputs = editor.Locator("input");
        await inputs.Nth(0).FillAsync(host);
        await inputs.Nth(1).FillAsync(address);
        await editor.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await editor.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });
    }

    private async Task SaveEffectiveConfigAsync()
    {
        await OpenSaveDialogAsync();
        var dialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true });
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
        await dialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });
    }

    private async Task OpenSaveDialogAsync()
    {
        var save = Page.GetByTitle("Save changes to managed config");
        await save.WaitForAsync();
        Xunit.Assert.True(await save.IsEnabledAsync(), "The save control should be enabled after staging a change.");
        await save.ClickAsync();
        await Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true }).WaitForAsync();
    }

    private static async Task<bool?> ToggleIfEditableAsync(ILocator checkbox)
    {
        if (await checkbox.IsDisabledAsync())
            return null;
        var desired = !await checkbox.IsCheckedAsync();
        await checkbox.SetCheckedAsync(desired);
        return desired;
    }

    private static string NewTestHost() => $"browser-{Guid.NewGuid():N}.test";
}
