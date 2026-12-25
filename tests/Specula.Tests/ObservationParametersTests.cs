namespace Specula.Tests;

public sealed class ObservationParametersTests
{
    [Theory]
    [InlineData(MonitorMode.Normal, 180, 180)]
    [InlineData(MonitorMode.Incident, 180, 180)]
    [InlineData(MonitorMode.Research, 180, 180)]
    [InlineData(MonitorMode.Research, 20, 20)]
    [InlineData(MonitorMode.Normal, 86400, 86400)]
    public void EffectiveCadenceAndCoveragePreserveSchedulerSemantics(MonitorMode mode, int configured, int expected)
    {
        var settings = new Settings { Mode = mode, ControlIntervalSeconds = configured };
        var parameters = ObservationParameters.For(settings);
        Assert.Equal(TimeSpan.FromSeconds(expected), parameters.Control);
        Assert.Equal(TimeSpan.FromSeconds(2 * expected), parameters.Gap);
        Assert.Equal(TimeSpan.FromSeconds(1.5 * expected), parameters.PlotGap);
        Assert.Equal(TimeSpan.FromSeconds(Math.Max(240, 3 * configured + 30)), Freshness.Window(settings));
        Assert.False(parameters.Dns);
        Assert.False(parameters.Ssh);
    }

    [Fact]
    public void NoSourceMeansNoProfileAndNoImpliedPermission()
    {
        var rows = ParameterTable.Rows(null).ToArray();
        Assert.DoesNotContain(rows, r => r.Name is "SSH" or "Windows" or "Параллельных проб");
        Assert.Contains(rows, r => r.Name == "Передача и маячок" && r.Value == "Нет снимка");
        Assert.Contains(ParameterTable.Rows(ObservationParameters.For(new Settings())),
            r => r.Name == "Передача и маячок" && r.Value == "Отключены");
        Assert.Equal(new[] {5,10,20,40,80,90,90}, Enumerable.Range(0,7).Select(ObservationParameters.RestartSeconds));
    }
}
