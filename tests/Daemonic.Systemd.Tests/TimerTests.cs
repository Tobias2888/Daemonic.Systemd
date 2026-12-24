namespace Daemonic.Systemd.Tests;

public class TimerTests
{
    private static NewTimerSpec Spec(params string[] calendar) => new() { Name = "backup", OnCalendar = calendar };

    [Fact]
    public void Build_WritesOnlyWhatIsSet()
    {
        string text = UnitFileWriter.Build(Spec("daily", "Mon *-*-* 03:00") with { Persistent = true, Unit = "job.service" });

        Assert.Contains("OnCalendar=daily\n", text);
        Assert.Contains("OnCalendar=Mon *-*-* 03:00\n", text);
        Assert.Contains("Persistent=true\n", text);
        Assert.Contains("Unit=job.service\n", text);
        Assert.Contains("WantedBy=timers.target", text);
        Assert.DoesNotContain("OnBootSec", text);
        Assert.DoesNotContain("Description", text);
    }

    [Fact]
    public void Validate_NeedsASchedule()
    {
        Assert.Empty(UnitFileWriter.Validate(Spec("daily")));
        Assert.Empty(UnitFileWriter.Validate(Spec() with { OnBootSec = "5min" }));
        Assert.NotEmpty(UnitFileWriter.Validate(Spec()));
        Assert.NotEmpty(UnitFileWriter.Validate(Spec(" ")));
    }

    [Fact]
    public void Validate_RejectsInjectedLines()
    {
        Assert.NotEmpty(UnitFileWriter.Validate(Spec("daily\n[Service]")));
        Assert.NotEmpty(UnitFileWriter.Validate(Spec("daily") with { Unit = "../x.service" }));
    }

    [Theory]
    [InlineData(0ul, "0")]
    [InlineData(300_000_000ul, "5min")]
    [InlineData(5_400_000_000ul, "1h 30min")]
    [InlineData(1_500ul, "1ms 500us")]
    public void FormatDuration_LikeUnitFiles(ulong usec, string expected)
        => Assert.Equal(expected, SystemdManager.FormatDuration(usec));

    [Fact]
    public async Task ListTimers_ReadsSchedulesOfThisComputer()
    {
        await using SystemdManager manager = new(SystemdBus.System, interactive: false);

        IReadOnlyList<TimerInfo> timers = await manager.ListTimersAsync();

        // Every systemd distribution ships this one: "OnBootSec=15min, OnUnitActiveSec=1d".
        TimerInfo clean = Assert.Single(timers, t => t.Info.Name == "systemd-tmpfiles-clean.timer");
        Assert.Equal("systemd-tmpfiles-clean.service", clean.TriggersUnit);
        Assert.Contains("OnBootSec=15min", clean.Schedules);
        Assert.NotNull(clean.NextRun);
        Assert.InRange(clean.NextRun.Value, DateTimeOffset.Now.AddMinutes(-5), DateTimeOffset.Now.AddDays(2));
    }
}
