using Microsoft.Playwright;
using Xunit;

namespace DnsmasqWebUI.BrowserTests;

/// <summary>
/// Browser-to-dnsmasq workflows. These are deliberately black-box tests: the caller starts an
/// isolated harness and supplies optional DNS/fault controls through environment variables.
/// </summary>
[Collection(BrowserAcceptanceCollection.Name)]
public sealed class DnsmasqBrowserAcceptanceTests : BrowserScenarioTest
{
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
            await Page.GetByTitle("Add a new host entry").ClickAsync();
            await FillCurrentHostEditorAsync("192.0.2.211", host);
            await CommitCurrentHostRowAsync();

            await RequireConfiguredCommandAsync(
                Settings.ExternalEditCommand,
                "DNSMASQ_WEBUI_BROWSER_EXTERNAL_EDIT_COMMAND");

            await Page.GetByTitle("Refresh host sources and effective configuration from disk").ClickAsync();
            await SelectManagedHostAsync(host);
            await Page.GetByRole(AriaRole.Group, new() { Name = "Managed hosts row actions", Exact = true })
                .GetByRole(AriaRole.Button, new() { Name = "Edit", Exact = true })
                .ClickAsync();
            await FillCurrentHostEditorAsync("192.0.2.212", host);
            await CommitCurrentHostRowAsync();

            await OpenSaveDialogAsync();
            var saveDialog = Page.GetByRole(AriaRole.Dialog, new() { Name = "Save effective config changes", Exact = true });
            await saveDialog.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
            await saveDialog.GetByText("changed outside this draft").WaitForAsync();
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
                await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
                var dialog = await prompt.Task.WaitAsync(Settings.Timeout);
                Xunit.Assert.Contains("unfinished form input", dialog.Message, StringComparison.OrdinalIgnoreCase);
                await dialog.DismissAsync();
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
    public Task Advanced_record_selector_and_proxy_path_base_use_accessible_routes() =>
        RunScenarioAsync(async () =>
        {
            RequireExpectedPathBase();
            await NavigateAsync("dns-records");
            await WaitForHeadingAsync("DNS Records");
            AssertWithinExpectedPathBase();
            var scrollCueAvailable = await Page.EvaluateAsync<bool>(
                "async () => (await fetch('js/modules/table-scroll-cue.js')).ok");
            Xunit.Assert.True(scrollCueAvailable, "The table-scroll module must retain the configured path base.");

            await Page.GetByLabel("Advanced record type", new() { Exact = true }).SelectOptionAsync("caa-record");
            var add = Page.GetByRole(AriaRole.Button, new() { Name = "Add advanced record", Exact = true });
            Xunit.Assert.True(await add.IsEnabledAsync());
            await add.ClickAsync();
            var editor = Page.Locator(".dns-record-editor-panel");
            await editor.WaitForAsync();
            await editor.GetByRole(AriaRole.Heading, new() { Name = "CAA", Exact = true }).WaitForAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel", Exact = true }).ClickAsync();
            await editor.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });

            await Page.GetByRole(AriaRole.Link, new() { Name = "Hosts", Exact = true }).ClickAsync();
            await WaitForHeadingAsync("Hosts Configuration");
            AssertWithinExpectedPathBase();

            await NavigateAsync("");
            AssertWithinExpectedPathBase();
            var downloads = Page.GetByRole(AriaRole.Link, new() { Name = "Download logs", Exact = true });
            if (await downloads.CountAsync() > 0)
            {
                var href = await downloads.First.GetAttributeAsync("href");
                Xunit.Assert.False(string.IsNullOrWhiteSpace(href));
                var resolved = new Uri(new Uri(Page.Url), href!);
                var expected = Settings.ExpectedPathBase!;
                Xunit.Assert.True(
                    string.Equals(resolved.AbsolutePath, expected, StringComparison.Ordinal) ||
                    resolved.AbsolutePath.StartsWith(expected + "/", StringComparison.Ordinal),
                    $"Expected download URL '{resolved}' to retain path base '{expected}'.");
            }
        });

    private Task WaitForHeadingAsync(string name) =>
        Page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true }).WaitForAsync();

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
