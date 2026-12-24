namespace Daemonic.Systemd.Tests;

/// <summary>Writes unit files into a temporary folder, never into a real systemd folder.</summary>
[Collection("environment")]
public sealed class UnitFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("daemonic-test-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");

    public UnitFileTests() => Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _folder);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _previous);
        Directory.Delete(_folder, recursive: true);
    }

    private string UnitFolder => Path.Combine(_folder, "systemd", "user");

    [Fact]
    public async Task Write_CreatesReplacesAndDeletes()
    {
        string path = await UnitFileWriter.WriteAsync("demo.service", "one", SystemdBus.User, overwrite: false);
        Assert.Equal(Path.Combine(UnitFolder, "demo.service"), path);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => UnitFileWriter.WriteAsync("demo.service", "two", SystemdBus.User, overwrite: false));
        Assert.Equal("one", File.ReadAllText(path));

        await UnitFileWriter.WriteAsync("demo.service", "two", SystemdBus.User, overwrite: true);
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(UnitFolder)); // no temporary files left

        Assert.True(UnitFileWriter.Delete("demo.service", SystemdBus.User));
        Assert.False(UnitFileWriter.Delete("demo.service", SystemdBus.User));
    }

    [Fact]
    public async Task Write_LeavesLinksAlone()
    {
        Directory.CreateDirectory(UnitFolder);
        File.CreateSymbolicLink(Path.Combine(UnitFolder, "masked.service"), "/dev/null");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => UnitFileWriter.WriteAsync("masked.service", "x", SystemdBus.User, overwrite: true));
    }

    [Theory]
    [InlineData("a.service", true)]
    [InlineData("a@b.timer", true)]
    [InlineData("../a.service", false)]
    [InlineData("a/b.service", false)]
    [InlineData("a.conf", false)]
    [InlineData(".service", false)]
    [InlineData("a\n.service", false)]
    public void IsValidUnitName_AcceptsOnlyPlainUnits(string name, bool valid)
        => Assert.Equal(valid, UnitFileWriter.IsValidUnitName(name));

    [Fact]
    public void Validate_RejectsLinesHiddenInOtherFields()
    {
        NewServiceSpec spec = new() { Name = "ok", ExecStart = "/bin/true" };
        Assert.NotEmpty(UnitFileWriter.Validate(spec with { Environment = [new("A", "x\nExecStartPre=/bin/evil")] }));
        Assert.NotEmpty(UnitFileWriter.Validate(spec with { Type = "simple\nUser=root" }));
        Assert.NotEmpty(UnitFileWriter.Validate(spec with { Restart = "sometimes" }));
        Assert.NotEmpty(UnitFileWriter.Validate(spec with { ExecStart = "/bin/true\rUser=root" }));
    }

    [Fact]
    public void JournalArguments_AttachValuesToTheirOption()
    {
        IReadOnlyList<string> args = JournalReader.BuildArguments(new JournalQuery
        {
            Unit = "--vacuum-size=1", Search = "--rotate", MaxPriority = 99, Lines = -4, KernelOnly = true,
        });

        Assert.Contains("--unit=--vacuum-size=1", args);
        Assert.Contains("--grep=--rotate", args);
        Assert.Contains("--priority=7", args);
        Assert.Contains("--lines=0", args);
        Assert.Contains("--dmesg", args);
    }
}
