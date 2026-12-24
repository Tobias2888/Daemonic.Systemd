using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Daemonic.Systemd;

/// <summary>Input for creating a new service unit.</summary>
public sealed record NewServiceSpec
{
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public required string ExecStart { get; init; }
    public string? WorkingDirectory { get; init; }

    /// <summary>Only honoured for system services.</summary>
    public string? User { get; init; }

    /// <summary>simple, exec, forking, oneshot, notify, idle.</summary>
    public string Type { get; init; } = "simple";

    /// <summary>no, on-success, on-failure, on-abnormal, on-watchdog, on-abort, always.</summary>
    public string Restart { get; init; } = "no";

    public IReadOnlyList<KeyValuePair<string, string>> Environment { get; init; } = [];

    /// <summary>Target for [Install]; defaults to multi-user.target (system) or default.target (user).</summary>
    public string? WantedBy { get; init; }
}

/// <summary>Input for creating a new timer unit.</summary>
public sealed record NewTimerSpec
{
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;

    /// <summary>The unit to start; the service of the same name if empty.</summary>
    public string? Unit { get; init; }

    /// <summary>Calendar expressions such as <c>daily</c> or <c>Mon *-*-* 03:00</c>.</summary>
    public IReadOnlyList<string> OnCalendar { get; init; } = [];

    /// <summary>Time after boot, for example <c>5min</c>.</summary>
    public string? OnBootSec { get; init; }

    /// <summary>Time after the unit was last started.</summary>
    public string? OnUnitActiveSec { get; init; }
    public string? RandomizedDelaySec { get; init; }

    /// <summary>Catches up on a run that was missed while the computer was off.</summary>
    public bool Persistent { get; init; }
}

/// <summary>Builds, reads and writes unit files.</summary>
public static partial class UnitFileWriter
{
    [GeneratedRegex(@"^[A-Za-z0-9:_.\\-]+(@[A-Za-z0-9:_.\\-]*)?\z")]
    private static partial Regex UnitNameRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex EnvKeyRegex();

    private static readonly string[] EditableSuffixes = [".service", ".timer", ".socket", ".path", ".mount", ".automount", ".target"];
    private static readonly string[] ServiceTypes =
        ["simple", "exec", "forking", "oneshot", "dbus", "notify", "notify-reload", "idle"];
    private static readonly string[] RestartModes =
        ["no", "on-success", "on-failure", "on-abnormal", "on-watchdog", "on-abort", "always"];

    /// <summary>Appends <c>.service</c> if missing.</summary>
    public static string NormalizeName(string name)
    {
        string trimmed = name.Trim();
        return trimmed.EndsWith(".service", StringComparison.Ordinal) ? trimmed : trimmed + ".service";
    }

    /// <summary>Returns a list of problems with the spec; empty if it is valid.</summary>
    public static IReadOnlyList<string> Validate(NewServiceSpec spec)
    {
        List<string> errors = [];
        string baseName = NormalizeName(spec.Name)[..^".service".Length];
        if (string.IsNullOrWhiteSpace(spec.Name))
        {
            errors.Add("Name is required.");
        }
        else if (!UnitNameRegex().IsMatch(baseName) || baseName.Contains('/'))
        {
            errors.Add("Name may only contain letters, digits and : _ . \\ -");
        }

        if (string.IsNullOrWhiteSpace(spec.ExecStart))
        {
            errors.Add("ExecStart is required.");
        }
        else if (HasLineBreak(spec.ExecStart))
        {
            errors.Add("ExecStart must be a single line.");
        }

        foreach (KeyValuePair<string, string> pair in spec.Environment)
        {
            if (!EnvKeyRegex().IsMatch(pair.Key))
            {
                errors.Add($"Invalid environment variable name '{pair.Key}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.Type) && !ServiceTypes.Contains(spec.Type.Trim()))
        {
            errors.Add($"Unknown service type '{spec.Type}'.");
        }
        if (!string.IsNullOrWhiteSpace(spec.Restart) && !RestartModes.Contains(spec.Restart.Trim()))
        {
            errors.Add($"Unknown restart mode '{spec.Restart}'.");
        }

        if (new[] { spec.Description, spec.WorkingDirectory, spec.User, spec.WantedBy }
            .Concat(spec.Environment.Select(pair => (string?)pair.Value)).Any(HasLineBreak))
        {
            errors.Add("Fields must not contain line breaks.");
        }

        return errors;
    }

    /// <summary>Returns a list of problems with a timer; empty if it is valid.</summary>
    public static IReadOnlyList<string> Validate(NewTimerSpec spec)
    {
        List<string> errors = [];
        if (!IsValidUnitName(TimerName(spec.Name)))
        {
            errors.Add("Name may only contain letters, digits and : _ . \\ -");
        }
        if (!string.IsNullOrWhiteSpace(spec.Unit) && !IsValidUnitName(spec.Unit))
        {
            errors.Add($"'{spec.Unit}' is not a valid unit name.");
        }
        if (!spec.OnCalendar.Any(entry => !string.IsNullOrWhiteSpace(entry))
            && string.IsNullOrWhiteSpace(spec.OnBootSec) && string.IsNullOrWhiteSpace(spec.OnUnitActiveSec))
        {
            errors.Add("At least one schedule is required.");
        }
        if (spec.OnCalendar.Concat([spec.Description, spec.OnBootSec, spec.OnUnitActiveSec, spec.RandomizedDelaySec])
            .Any(HasLineBreak))
        {
            errors.Add("Fields must not contain line breaks.");
        }
        return errors;
    }

    /// <summary>True for a full unit name such as <c>backup.timer</c> that is safe to use as a file name.</summary>
    public static bool IsValidUnitName(string name)
    {
        string? suffix = EditableSuffixes.FirstOrDefault(s => name.EndsWith(s, StringComparison.Ordinal));
        return suffix is not null && name.Length <= 255 && !name.StartsWith('.')
            && UnitNameRegex().IsMatch(name[..^suffix.Length]);
    }

    private static string TimerName(string name)
    {
        string trimmed = name.Trim();
        return trimmed.EndsWith(".timer", StringComparison.Ordinal) ? trimmed : trimmed + ".timer";
    }

    private static bool HasLineBreak(string? value) => value is not null && value.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0;

    /// <summary>Renders the text of a timer unit.</summary>
    public static string Build(NewTimerSpec spec)
    {
        StringBuilder sb = new();
        sb.AppendLine("[Unit]");
        Append("Description", spec.Description);
        sb.AppendLine();
        sb.AppendLine("[Timer]");
        foreach (string entry in spec.OnCalendar)
        {
            Append("OnCalendar", entry);
        }
        Append("OnBootSec", spec.OnBootSec);
        Append("OnUnitActiveSec", spec.OnUnitActiveSec);
        Append("RandomizedDelaySec", spec.RandomizedDelaySec);
        Append("Persistent", spec.Persistent ? "true" : null);
        Append("Unit", spec.Unit);
        sb.AppendLine();
        sb.AppendLine("[Install]");
        sb.AppendLine("WantedBy=timers.target");
        return sb.ToString();

        void Append(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                sb.Append(key).Append('=').AppendLine(value.Trim());
            }
        }
    }

    /// <summary>Renders the unit file text.</summary>
    public static string Build(NewServiceSpec spec, SystemdBus bus)
    {
        StringBuilder sb = new();
        sb.AppendLine("[Unit]");
        if (!string.IsNullOrWhiteSpace(spec.Description))
        {
            sb.Append("Description=").AppendLine(spec.Description.Trim());
        }
        if (bus == SystemdBus.System)
        {
            sb.AppendLine("After=network.target");
        }

        sb.AppendLine();
        sb.AppendLine("[Service]");
        sb.Append("Type=").AppendLine(string.IsNullOrWhiteSpace(spec.Type) ? "simple" : spec.Type.Trim());
        sb.Append("ExecStart=").AppendLine(spec.ExecStart.Trim());
        if (!string.IsNullOrWhiteSpace(spec.WorkingDirectory))
        {
            sb.Append("WorkingDirectory=").AppendLine(spec.WorkingDirectory.Trim());
        }
        if (bus == SystemdBus.System && !string.IsNullOrWhiteSpace(spec.User))
        {
            sb.Append("User=").AppendLine(spec.User.Trim());
        }
        foreach (KeyValuePair<string, string> pair in spec.Environment)
        {
            string escaped = pair.Value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            sb.Append("Environment=\"").Append(pair.Key).Append('=').Append(escaped).AppendLine("\"");
        }
        if (!string.IsNullOrWhiteSpace(spec.Restart) && spec.Restart != "no")
        {
            sb.Append("Restart=").AppendLine(spec.Restart.Trim());
        }

        sb.AppendLine();
        sb.AppendLine("[Install]");
        string wantedBy = string.IsNullOrWhiteSpace(spec.WantedBy)
            ? (bus == SystemdBus.System ? "multi-user.target" : "default.target")
            : spec.WantedBy.Trim();
        sb.Append("WantedBy=").AppendLine(wantedBy);
        return sb.ToString();
    }

    /// <summary>The directory new unit files are written to.</summary>
    public static string GetUnitDirectory(SystemdBus bus)
    {
        if (bus == SystemdBus.System)
        {
            return "/etc/systemd/system";
        }

        string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(GetHomeDirectory(), ".config") : xdg, "systemd", "user");
    }

    /// <summary>The home folder; under sudo that of the user who ran it.</summary>
    private static string GetHomeDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Environment.IsPrivilegedProcess || Environment.GetEnvironmentVariable("SUDO_UID") is not { Length: > 0 } uid)
        {
            return home;
        }
        // name:password:uid:gid:comment:home:shell
        return File.ReadLines("/etc/passwd").Select(line => line.Split(':'))
            .FirstOrDefault(fields => fields.Length == 7 && fields[2] == uid)?[5] ?? home;
    }

    /// <summary>Creates the unit file of a new service. Call <see cref="SystemdManager.ReloadAsync"/> afterwards.</summary>
    /// <returns>The full path of the written unit file.</returns>
    public static Task<string> InstallAsync(NewServiceSpec spec, SystemdBus bus, CancellationToken ct = default)
    {
        ThrowIfInvalid(Validate(spec), nameof(spec));
        return WriteAsync(NormalizeName(spec.Name), Build(spec, bus), bus, overwrite: false, ct);
    }

    /// <summary>Creates the unit file of a new timer. Call <see cref="SystemdManager.ReloadAsync"/> afterwards.</summary>
    /// <returns>The full path of the written unit file.</returns>
    public static Task<string> InstallAsync(NewTimerSpec spec, SystemdBus bus, CancellationToken ct = default)
    {
        ThrowIfInvalid(Validate(spec), nameof(spec));
        return WriteAsync(TimerName(spec.Name), Build(spec), bus, overwrite: false, ct);
    }

    private static void ThrowIfInvalid(IReadOnlyList<string> errors, string parameter)
    {
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(Environment.NewLine, errors), parameter);
        }
    }

    /// <summary>
    /// Writes a unit file. User units, and system units as root, are replaced in one step; for other users
    /// <c>pkexec install</c> asks polkit for authorization. Units of the distribution live elsewhere and stay as
    /// they are: a file written here takes precedence over them.
    /// </summary>
    /// <returns>The full path of the written unit file.</returns>
    public static async Task<string> WriteAsync(string name, string content, SystemdBus bus, bool overwrite,
        CancellationToken ct = default)
    {
        if (!IsValidUnitName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid unit name.", nameof(name));
        }

        string directory = GetUnitDirectory(bus);
        string target = Path.Combine(directory, name);
        FileInfo existing = new(target);
        if (existing.LinkTarget is not null)
        {
            // Masked units point to /dev/null, "systemctl link" points to a file somewhere else.
            throw new InvalidOperationException($"{target} is a link to {existing.LinkTarget} and cannot be edited here.");
        }
        if (existing.Exists && !overwrite)
        {
            throw new InvalidOperationException($"{target} already exists.");
        }

        if (bus == SystemdBus.System && !Environment.IsPrivilegedProcess)
        {
            await WriteWithPolkitAsync(content, target, ct).ConfigureAwait(false);
            return target;
        }

        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, content, ct).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, existing.Exists ? existing.UnixFileMode
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            File.Move(temp, target, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
        return target;
    }

    /// <summary>Deletes a unit file from the folder for own units. Needs root for system units.</summary>
    /// <returns>False if there is no such file there.</returns>
    public static bool Delete(string name, SystemdBus bus)
    {
        if (!IsValidUnitName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid unit name.", nameof(name));
        }
        string target = Path.Combine(GetUnitDirectory(bus), name);
        if (!File.Exists(target))
        {
            return false;
        }
        File.Delete(target);
        return true;
    }

    private static async Task WriteWithPolkitAsync(string content, string target, CancellationToken ct)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"daemonic-{Guid.NewGuid():N}.unit");
        try
        {
            await File.WriteAllTextAsync(temp, content, ct).ConfigureAwait(false);

            ProcessStartInfo psi = new("pkexec")
            {
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string argument in new[] { "install", "-m", "0644", "-o", "root", "-g", "root", temp, target })
            {
                psi.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start pkexec.");
            string stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);

            switch (process.ExitCode)
            {
                case 0:
                    return;
                case 126:
                    throw new SystemdException("Authorization was cancelled.", "org.freedesktop.DBus.Error.AccessDenied");
                case 127:
                    throw new SystemdException("Not authorized to write " + target + ".", "org.freedesktop.DBus.Error.AccessDenied");
                default:
                    throw new InvalidOperationException($"Writing {target} failed: {stderr.Trim()}");
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
