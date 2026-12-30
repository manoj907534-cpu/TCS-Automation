using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Web;

namespace Tcs.Adapters.Web.Tests;

public sealed class WebAdapterTests
{
    [Theory]
    [InlineData("css=#login-btn", null, WebLocatorStrategy.Css, "#login-btn", null)]
    [InlineData("xpath=//button[@type='submit']", null, WebLocatorStrategy.XPath, "//button[@type='submit']", null)]
    [InlineData("testid=save-button", null, WebLocatorStrategy.TestId, "save-button", null)]
    [InlineData("text=Sign in", null, WebLocatorStrategy.Text, "Sign in", null)]
    [InlineData("label=Email", null, WebLocatorStrategy.Label, "Email", null)]
    [InlineData("placeholder=Username", null, WebLocatorStrategy.Placeholder, "Username", null)]
    [InlineData("role=button[name=\"Save\"]", null, WebLocatorStrategy.Role, "button", "Save")]
    [InlineData("//div[@id='root']", null, WebLocatorStrategy.XPath, "//div[@id='root']", null)]
    [InlineData("#status", "CSS", WebLocatorStrategy.Css, "#status", null)]
    [InlineData("submit-btn", "data-testid", WebLocatorStrategy.TestId, "submit-btn", null)]
    public void WebLocator_Parse_SupportsPrefixesHintsAndFallbacks(
        string raw,
        string? method,
        WebLocatorStrategy expectedStrategy,
        string expectedValue,
        string? expectedRoleName)
    {
        var parsed = WebLocator.Parse(raw, method);
        Assert.Equal(expectedStrategy, parsed.Strategy);
        Assert.Equal(expectedValue, parsed.Value);
        Assert.Equal(expectedRoleName, parsed.RoleName);
    }

    [Fact]
    public void WebLocator_Parse_SupportsJsonPayloads()
    {
        var css = WebLocator.Parse("{\"strategy\":\"css\",\"value\":\"#email\"}", null);
        Assert.Equal(WebLocatorStrategy.Css, css.Strategy);
        Assert.Equal("#email", css.Value);

        var role = WebLocator.Parse("{\"role\":\"button\",\"name\":\"Continue\"}", null);
        Assert.Equal(WebLocatorStrategy.Role, role.Strategy);
        Assert.Equal("button", role.Value);
        Assert.Equal("Continue", role.RoleName);
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost:5000/login", true)]
    [InlineData("file:///tmp/test.html", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/relative/path", false)]
    [InlineData("", false)]
    public void WebAdapterOptions_TryValidateUrl_AcceptsOnlySupportedSchemes(string url, bool expectedValid)
    {
        Assert.Equal(expectedValid, WebAdapterOptions.TryValidateUrl(url, out _));
    }

    [Fact]
    public void WebAdapterOptions_FromConnectionInfo_ParsesOptionsAndRejectsUnknownBrowser()
    {
        var options = WebAdapterOptions.FromConnectionInfo(new ConnectionInfo(
            HostIdentifier: "https://example.org",
            Properties: new Dictionary<string, string>
            {
                ["browser"] = "firefox",
                ["headless"] = "false",
                ["timeoutMs"] = "4500",
                ["cdpUrl"] = "http://127.0.0.1:9222"
            }));

        Assert.Equal(WebBrowserEngine.Firefox, options.Browser);
        Assert.False(options.Headless);
        Assert.Equal(4500, options.DefaultTimeoutMs);
        Assert.Equal("https://example.org", options.BaseUrl);
        Assert.Equal("http://127.0.0.1:9222", options.CdpEndpointUrl);

        Assert.Throws<ArgumentException>(() =>
            WebAdapterOptions.FromConnectionInfo(new ConnectionInfo(
                Properties: new Dictionary<string, string> { ["browser"] = "netscape" })));
    }

    [Fact]
    public async Task PlaywrightWebAdapter_CapabilitiesConnectAndLifecycleValidation_FollowContract()
    {
        await using var adapter = new PlaywrightWebAdapter();

        var caps = await adapter.GetCapabilitiesAsync();
        Assert.Equal(AdapterKind.Web, caps.AdapterType);
        Assert.Contains(ActionType.Navigate, caps.SupportedActionTypes);
        Assert.True(caps.SupportsScreenshotEvidence);
        Assert.True(caps.SupportsHealthCheck);

        // Prepare before connect reports communication failure
        var notConnected = await adapter.PrepareApplicationAsync(PreparationMode.Automatic, new ApplicationInfo("WebApp", "https://example.com"));
        Assert.False(notConnected.Ready);
        Assert.Equal(FailureCategoryHint.CommunicationFailure, notConnected.Failure?.CategoryHint);

        // Connect is idempotent
        var first = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "not-a-url"));
        Assert.True(first.Connected);
        var second = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "https://example.com"));
        Assert.True(second.Connected);
        Assert.Equal(PlaywrightWebAdapter.AdapterVersion, second.AdapterVersion);

        // Invalid URL in Automatic mode reports configuration failure
        var badUrl = await adapter.PrepareApplicationAsync(PreparationMode.Automatic, new ApplicationInfo("WebApp", "invalid-url"));
        Assert.False(badUrl.Ready);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, badUrl.Failure?.CategoryHint);

        // Missing CDP endpoint in AlreadyRunning mode reports configuration failure
        var missingCdp = await adapter.PrepareApplicationAsync(PreparationMode.AlreadyRunning, new ApplicationInfo("WebApp"));
        Assert.False(missingCdp.Ready);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, missingCdp.Failure?.CategoryHint);

        // Health / Identify / Step / Evidence safely report factual errors when page is absent
        var health = await adapter.CheckHealthAsync();
        Assert.False(health.Healthy);

        var identify = await adapter.IdentifyObjectAsync("css=#btn", "CSS");
        Assert.Equal(IdentificationOutcome.NotFound, identify.Outcome);

        var step = await adapter.ExecuteStepAsync(ActionType.Click, null, null, null, TimeSpan.FromSeconds(1));
        Assert.Equal(StepOutcome.CommunicationLost, step.Outcome);
        Assert.False(step.VerificationPerformed);

        var unsupportedEvidence = await adapter.CaptureEvidenceAsync(EvidenceType.Attachment);
        Assert.False(unsupportedEvidence.Captured);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, unsupportedEvidence.Failure?.CategoryHint);

        // Cancellation hint respected at step/identify boundaries (Contract v0.2 Sec 9.2)
        adapter.RequestCancel();
        var canceledIdentify = await adapter.IdentifyObjectAsync("css=#btn", "CSS");
        Assert.Equal(IdentificationOutcome.NotFound, canceledIdentify.Outcome);
        Assert.Equal("WEB_CANCELED", canceledIdentify.Failure?.Code);

        var canceled = await adapter.ExecuteStepAsync(ActionType.Click, null, null, null, TimeSpan.FromSeconds(1));
        Assert.Equal(StepOutcome.AdapterError, canceled.Outcome);
        Assert.Equal("WEB_CANCELED", canceled.Failure?.Code);
        Assert.False(canceled.VerificationPerformed);

        adapter.ResetCancel();
        var afterReset = await adapter.IdentifyObjectAsync("css=#btn", "CSS");
        Assert.Equal("WEB_PAGE_CLOSED", afterReset.Failure?.Code);

        // Disconnect is safe and idempotent
        await adapter.DisconnectAsync();
        await adapter.DisconnectAsync();
        Assert.False(adapter.IsConnected);
    }

    [Fact]
    public async Task PlaywrightWebAdapter_ConnectAsync_RejectsUnsupportedBrowserConfig()
    {
        await using var adapter = new PlaywrightWebAdapter();
        var result = await adapter.ConnectAsync(new ConnectionInfo(
            Properties: new Dictionary<string, string> { ["browser"] = "invalid-browser" }));

        Assert.False(result.Connected);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, result.Failure?.CategoryHint);
    }
}
