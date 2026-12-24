namespace Daemonic.Systemd;

/// <summary>Which systemd instance to talk to.</summary>
public enum SystemdBus
{
    /// <summary>The system manager (PID 1) on the system bus.</summary>
    System,

    /// <summary>The per-user manager on the session bus (<c>systemctl --user</c>).</summary>
    User,
}

/// <summary>Summary of a service unit as shown in lists.</summary>
public sealed record ServiceInfo(
    string Name,
    string Description,
    string LoadState,
    string ActiveState,
    string SubState,
    string UnitFileState,
    SystemdBus Bus);

/// <summary>Extended runtime information about a single service.</summary>
public sealed record ServiceDetails(
    ServiceInfo Info,
    uint MainPid,
    string? FragmentPath,
    string? ExecStart,
    ulong? MemoryBytes,
    ulong? TasksCurrent,
    DateTimeOffset? ActiveEnterTimestamp,
    DateTimeOffset? InactiveEnterTimestamp,
    string? Result);

/// <summary>A timer unit and when it runs.</summary>
public sealed record TimerInfo(
    ServiceInfo Info,
    string? TriggersUnit,
    IReadOnlyList<string> Schedules,
    DateTimeOffset? NextRun,
    DateTimeOffset? LastRun);

/// <summary>A single journal entry.</summary>
public sealed record LogEntry(
    DateTimeOffset Timestamp,
    int Priority,
    string Message,
    string? Identifier,
    int? Pid,
    string? Unit = null,
    string? Cursor = null);

/// <summary>Which journal entries to read. Everything that is not set does not filter.</summary>
public sealed record JournalQuery
{
    public SystemdBus Bus { get; init; } = SystemdBus.System;
    public string? Unit { get; init; }
    public string? Identifier { get; init; }

    /// <summary>The least important level to include: 0 (emergency) to 7 (debug).</summary>
    public int? MaxPriority { get; init; }
    public DateTimeOffset? Since { get; init; }
    public DateTimeOffset? Until { get; init; }

    /// <summary>Regular expression the message has to match; upper and lower case are the same.</summary>
    public string? Search { get; init; }

    /// <summary>Only entries after this one, see <see cref="LogEntry.Cursor"/>.</summary>
    public string? AfterCursor { get; init; }
    public bool CurrentBootOnly { get; init; }
    public bool KernelOnly { get; init; }
    public int Lines { get; init; } = 500;
    public bool Follow { get; init; }
}

/// <summary>Raised when systemd reports that a unit changed state.</summary>
public sealed class UnitChangedEventArgs(string unitName) : EventArgs
{
    public string UnitName { get; } = unitName;
}

/// <summary>A systemd D-Bus method returned an error.</summary>
public sealed class SystemdException(string message, string? dbusErrorName, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>The D-Bus error name, e.g. <c>org.freedesktop.DBus.Error.AccessDenied</c>.</summary>
    public string? DBusErrorName { get; } = dbusErrorName;

    /// <summary>True when the failure was caused by missing authorization (polkit denied or cancelled).</summary>
    public bool IsAccessDenied =>
        DBusErrorName is "org.freedesktop.DBus.Error.AccessDenied"
            or "org.freedesktop.DBus.Error.InteractiveAuthorizationRequired";
}
