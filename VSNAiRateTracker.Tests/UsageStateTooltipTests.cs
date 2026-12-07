using System;
using FluentAssertions;
using VSNAiRateTracker.Models;
using VSNAiRateTracker.Services;
using Xunit;

namespace VSNAiRateTracker.Tests;

/// <summary>
/// Tests for <see cref="UsageState.TooltipText"/> that cover the five-hour window line.
/// Each test sets the language explicitly and restores it afterwards to avoid leaking state
/// across the shared <see cref="LocalizationService"/> singleton.
/// The collection attribute serialises these tests so they never run in parallel with each other
/// or with <see cref="BurnDownCalculatorTests"/>, which also depends on the singleton language.
/// </summary>
[Collection("LocalizationSensitive")]
public class UsageStateTooltipTests : IDisposable
{
    private readonly string _originalLanguage = LocalizationService.Instance.CurrentLanguage;

    public UsageStateTooltipTests()
    {
        // Start every test in a known state.
        LocalizationService.Instance.CurrentLanguage = "en";
    }

    // Restore after each test so the singleton language is not leaked to other tests.
    public void Dispose() => LocalizationService.Instance.CurrentLanguage = _originalLanguage;

    [Fact]
    public void TooltipText_WhenFiveHourUtilizationIsNull_ReturnsSingleLine()
    {
        var state = new UsageState
        {
            PercentConsumed     = 42.0,
            DeltaHours          = 1.2,
            Status              = RateStatus.Optimal,
            StatusColorHex      = "#2ECC71",
            FiveHourUtilization = null,
            FiveHourResetsAt    = null
        };

        var tooltip = state.TooltipText;

        tooltip.Should().Contain("42.0%");
        tooltip.Should().NotContain("5h window");
        tooltip.Should().NotContain('\n'.ToString());
    }

    [Fact]
    public void TooltipText_WhenFiveHourUtilizationHasValueAndResetIsKnown_AppendsFiveHourLine()
    {
        // Pick a fixed UTC time so we can compute the expected local rendering.
        var resetUtc     = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.Zero);
        var resetLocal   = TimeZoneInfo.ConvertTime(resetUtc, TimeZoneInfo.Local);
        var expectedTime = resetLocal.ToString("HH:mm");

        var state = new UsageState
        {
            PercentConsumed     = 50.0,
            DeltaHours          = 0.3,
            Status              = RateStatus.Optimal,
            StatusColorHex      = "#2ECC71",
            FiveHourUtilization = 78.0,
            FiveHourResetsAt    = resetUtc
        };

        var tooltip = state.TooltipText;

        // Main line is still present.
        tooltip.Should().Contain("50.0%");

        // Second line must contain percentage and local time.
        tooltip.Should().Contain("5h window");
        tooltip.Should().Contain("78%");
        tooltip.Should().Contain(expectedTime);

        // Exactly two lines separated by a newline.
        tooltip.Split('\n').Should().HaveCount(2);
    }

    [Fact]
    public void TooltipText_WhenFiveHourUtilizationHasValueButResetIsNull_AppendsFiveHourLineWithoutTime()
    {
        var state = new UsageState
        {
            PercentConsumed     = 60.0,
            DeltaHours          = -0.5,
            Status              = RateStatus.Slow,
            StatusColorHex      = "#3498DB",
            FiveHourUtilization = 33.0,
            FiveHourResetsAt    = null
        };

        var tooltip = state.TooltipText;

        tooltip.Should().Contain("5h window");
        tooltip.Should().Contain("33%");
        // "resets HH:mm" only appears when the reset time is known.
        tooltip.Should().NotContain("resets");
    }

    [Fact]
    public void TooltipText_WhenFiveHourUtilizationHasValueAndResetIsKnown_SpanishLanguage()
    {
        LocalizationService.Instance.CurrentLanguage = "es";

        var resetUtc     = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var resetLocal   = TimeZoneInfo.ConvertTime(resetUtc, TimeZoneInfo.Local);
        var expectedTime = resetLocal.ToString("HH:mm");

        var state = new UsageState
        {
            PercentConsumed     = 55.0,
            DeltaHours          = 2.0,
            Status              = RateStatus.WarningFast,
            StatusColorHex      = "#F39C12",
            FiveHourUtilization = 90.0,
            FiveHourResetsAt    = resetUtc
        };

        var tooltip = state.TooltipText;

        tooltip.Should().Contain("Ventana 5h");
        tooltip.Should().Contain("90%");
        tooltip.Should().Contain(expectedTime);
        tooltip.Should().Contain("cierra");

        // Restore to "en" for subsequent tests in this instance.
        LocalizationService.Instance.CurrentLanguage = "en";
    }
}
