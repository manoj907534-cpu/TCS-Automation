using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Tcs.Adapters.Abstractions;
using Tcs.Adapters.Windows;
using Tcs.Core.Domain;
using Tcs.Infrastructure.Composition;

namespace Tcs.Adapters.Windows.Tests;

public sealed class WindowsAdapterContractTests
{
    [Theory]
    [InlineData("automationId=btn_ok", null, WindowsLocatorStrategy.AutomationId, "btn_ok", null, null)]
    [InlineData("aid=input_name", null, WindowsLocatorStrategy.AutomationId, "input_name", null, null)]
    [InlineData("name=Greet", null, WindowsLocatorStrategy.Name, "Greet", null, null)]
    [InlineData("className=Button", null, WindowsLocatorStrategy.ClassName, "Button", null, null)]
    [InlineData("controlType=ComboBox", null, WindowsLocatorStrategy.ControlType, "ComboBox", null, null)]
    [InlineData("xpath=//Button[@Name='Greet']", null, WindowsLocatorStrategy.XPath, "//Button[@Name='Greet']", null, null)]
    [InlineData("//Text[@AutomationId='lbl_status']", null, WindowsLocatorStrategy.XPath, "//Text[@AutomationId='lbl_status']", null, null)]
    [InlineData("btn_save", "UIA3", WindowsLocatorStrategy.AutomationId, "btn_save", null, null)]
    [InlineData("Submit", "NAME", WindowsLocatorStrategy.Name, "Submit", null, null)]
    public void WindowsLocator_Parse_SupportsPrefixesHintsAndFallbacks(
        string raw,
        string? method,
        WindowsLocatorStrategy expectedStrategy,
        string expectedValue,
        string? expectedName,
        string? expectedControlType)
    {
        var parsed = WindowsLocator.Parse(raw, method);
        Assert.Equal(expectedStrategy, parsed.Strategy);
        Assert.Equal(expectedValue, parsed.Value);
        if (expectedName is not null)
        {
            Assert.Equal(expectedName, parsed.Name);
        }

        if (expectedControlType is not null)
        {
            Assert.Equal(expectedControlType, parsed.ControlType);
        }
    }

    [Fact]
    public void WindowsLocator_Parse_SupportsJsonAndCompositePayloads()
    {
        var simple = WindowsLocator.Parse("{\"strategy\":\"automationId\",\"value\":\"btn_greet\"}", null);
        Assert.Equal(WindowsLocatorStrategy.AutomationId, simple.Strategy);
        Assert.Equal("btn_greet", simple.Value);

        var composite = WindowsLocator.Parse("{\"automationId\":\"btn_greet\",\"controlType\":\"Button\",\"name\":\"Greet\"}", null);
        Assert.Equal(WindowsLocatorStrategy.Composite, composite.Strategy);
        Assert.Equal("btn_greet", composite.AutomationId);
        Assert.Equal("Button", composite.ControlType);
        Assert.Equal("Greet", composite.Name);

        var xpath = WindowsLocator.Parse("{\"xpath\":\"//Button[@Name='Greet']\"}", null);
        Assert.Equal(WindowsLocatorStrategy.XPath, xpath.Strategy);
        Assert.Equal("//Button[@Name='Greet']", xpath.Value);

        Assert.Throws<FormatException>(() => WindowsLocator.Parse("{}", null));
        Assert.Throws<FormatException>(() => WindowsLocator.Parse("automationId=", null));
        Assert.Throws<ArgumentException>(() => WindowsLocator.Parse("   ", null));
    }

    [Fact]
    public void WindowsAdapterOptions_FromConnectionInfo_ParsesOptionsAndValidates()
    {
        var options = WindowsAdapterOptions.FromConnectionInfo(new ConnectionInfo(
            HostIdentifier: @"C:\Apps\Sample.exe",
            Properties: new Dictionary<string, string>
            {
                ["processName"] = "Sample",
                ["processId"] = "4321",
                ["windowTitle"] = "Sample Window",
                ["arguments"] = "--smoke",
                ["timeoutMs"] = "6500",
                ["closeOnDisconnect"] = "false"
            }));

        Assert.Equal(@"C:\Apps\Sample.exe", options.ExecutablePath);
        Assert.Equal("Sample", options.ProcessName);
        Assert.Equal(4321, options.ProcessId);
        Assert.Equal("Sample Window", options.WindowTitle);
        Assert.Equal("--smoke", options.Arguments);
        Assert.Equal(6500, options.DefaultTimeoutMs);
        Assert.False(options.CloseLaunchedAppOnDisconnect);

        Assert.Throws<ArgumentException>(() =>
            WindowsAdapterOptions.FromConnectionInfo(new ConnectionInfo(
                Properties: new Dictionary<string, string> { ["processId"] = "abc" })));

        Assert.Throws<ArgumentException>(() =>
            WindowsAdapterOptions.FromConnectionInfo(new ConnectionInfo(
                Properties: new Dictionary<string, string> { ["timeoutMs"] = "0" })));
    }

    [Fact]
    public async Task WindowsUia3Adapter_CapabilitiesLifecycleAndCancellation_FollowContract()
    {
        using var adapter = new WindowsUia3Adapter();

        var caps = await adapter.GetCapabilitiesAsync();
        Assert.Equal(AdapterKind.Windows, caps.AdapterType);
        Assert.True(caps.SupportsScreenshotEvidence);
        Assert.True(caps.SupportsHealthCheck);
        Assert.Contains(ActionType.ApplicationLaunch, caps.SupportedActionTypes);
        Assert.Contains(ActionType.ApplicationAttach, caps.SupportedActionTypes);
        Assert.Contains(ActionType.Click, caps.SupportedActionTypes);
        Assert.Contains(ActionType.VerifyText, caps.SupportedActionTypes);
        Assert.Contains(ActionType.VerifyState, caps.SupportedActionTypes);
        Assert.Contains(ActionType.TargetReconnect, caps.SupportedActionTypes);
        Assert.DoesNotContain(ActionType.Navigate, caps.SupportedActionTypes);

        // Prepare before connect reports communication failure
        var notConnected = await adapter.PrepareApplicationAsync(
            PreparationMode.Automatic,
            new ApplicationInfo("SampleApp", "missing.exe"));
        Assert.False(notConnected.Ready);
        Assert.Equal(FailureCategoryHint.CommunicationFailure, notConnected.Failure?.CategoryHint);

        // Invalid PID rejected during ConnectAsync
        var badConnect = await adapter.ConnectAsync(new ConnectionInfo(
            Properties: new Dictionary<string, string> { ["processId"] = "-1" }));
        Assert.False(badConnect.Connected);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, badConnect.Failure?.CategoryHint);

        // Valid ConnectAsync is idempotent
        var first = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "local-pc"));
        Assert.True(first.Connected);
        Assert.Equal(WindowsUia3Adapter.AdapterVersion, first.AdapterVersion);

        var second = await adapter.ConnectAsync(new ConnectionInfo(HostIdentifier: "other"));
        Assert.True(second.Connected);
        Assert.Equal(WindowsUia3Adapter.AdapterVersion, second.AdapterVersion);

        // Invalid executable in Automatic mode reports configuration failure
        var badExe = await adapter.PrepareApplicationAsync(
            PreparationMode.Automatic,
            new ApplicationInfo("SampleApp", @"C:\does-not-exist\missing-sample.exe"));
        Assert.False(badExe.Ready);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, badExe.Failure?.CategoryHint);

        // Unsupported evidence type reports configuration failure
        var badEvidence = await adapter.CaptureEvidenceAsync(EvidenceType.Attachment);
        Assert.False(badEvidence.Captured);
        Assert.Equal(FailureCategoryHint.ConfigurationFailure, badEvidence.Failure?.CategoryHint);

        // Health / Identify / Step safely report factual errors when no app is attached
        var health = await adapter.CheckHealthAsync();
        Assert.False(health.Healthy);

        var identify = await adapter.IdentifyObjectAsync("automationId=btn_greet", "UIA3");
        Assert.Equal(IdentificationOutcome.NotFound, identify.Outcome);
        Assert.Equal("WIN_WINDOW_CLOSED", identify.Failure?.Code);

        var step = await adapter.ExecuteStepAsync(ActionType.Click, null, null, null, TimeSpan.FromSeconds(1));
        Assert.Equal(StepOutcome.CommunicationLost, step.Outcome);
        Assert.False(step.VerificationPerformed);

        // Cancellation hint respected at step/identify boundaries (Contract v0.2 Sec 9.2)
        adapter.RequestCancel();
        var canceledIdentify = await adapter.IdentifyObjectAsync("automationId=btn_greet", "UIA3");
        Assert.Equal(IdentificationOutcome.NotFound, canceledIdentify.Outcome);
        Assert.Equal("WIN_CANCELED", canceledIdentify.Failure?.Code);

        var canceledStep = await adapter.ExecuteStepAsync(ActionType.Click, null, null, null, TimeSpan.FromSeconds(1));
        Assert.Equal(StepOutcome.AdapterError, canceledStep.Outcome);
        Assert.Equal("WIN_CANCELED", canceledStep.Failure?.Code);
        Assert.False(canceledStep.VerificationPerformed);

        adapter.ResetCancel();
        var afterReset = await adapter.IdentifyObjectAsync("automationId=btn_greet", "UIA3");
        Assert.Equal("WIN_WINDOW_CLOSED", afterReset.Failure?.Code);

        // Disconnect is safe and idempotent
        await adapter.DisconnectAsync();
        await adapter.DisconnectAsync();
        Assert.False(adapter.IsConnected);
    }

    [Fact]
    public void WorkspaceBootstrap_RegistersWindowsAndWebAdapters_OnNet8Windows()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tcs-win-bootstrap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var context = TcsWorkspaceContext.Initialize(tempDir);
            Assert.True(context.WorkflowService.HasRealAdapter(AdapterType.Windows));
            Assert.True(context.WorkflowService.HasRealAdapter(AdapterType.Web));
            Assert.False(context.WorkflowService.HasRealAdapter(AdapterType.EmbeddedLinuxQt));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races on Windows file handles.
            }
        }
    }
}
