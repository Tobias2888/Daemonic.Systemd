using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Daemonic.Systemd;

/// <summary>
/// Talks to a systemd manager (system or user instance) over D-Bus.
/// By default privileged calls are sent with the "allow interactive authorization" flag,
/// so polkit can prompt the user for credentials. Services running as root should turn that off.
/// A lost bus connection is replaced on the next call.
/// </summary>
public sealed class SystemdManager : IAsyncDisposable
{
    private const string Destination = "org.freedesktop.systemd1";
    private const string ManagerPath = "/org/freedesktop/systemd1";
    private const string ManagerInterface = "org.freedesktop.systemd1.Manager";
    private const string UnitInterface = "org.freedesktop.systemd1.Unit";
    private const string ServiceInterface = "org.freedesktop.systemd1.Service";
    private const string TimerInterface = "org.freedesktop.systemd1.Timer";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";

    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly List<IDisposable> _subscriptions = [];
    private readonly bool _interactive;
    private readonly string[] _watchedSuffixes;
    private DBusConnection? _connection;
    private bool _disposed;

    /// <param name="bus">Which systemd instance to talk to.</param>
    /// <param name="interactive">Lets polkit ask the user for a password.</param>
    /// <param name="watchedSuffixes">Unit types that raise <see cref="UnitChanged"/>; services only if null.</param>
    public SystemdManager(SystemdBus bus, bool interactive = true, IEnumerable<string>? watchedSuffixes = null)
    {
        Bus = bus;
        _interactive = interactive;
        _watchedSuffixes = watchedSuffixes?.ToArray() ?? [".service"];
    }

    public SystemdBus Bus { get; }

    /// <summary>A unit's state or properties changed. Raised on a thread-pool thread.</summary>
    public event EventHandler<UnitChangedEventArgs>? UnitChanged;

    /// <summary>Unit files were added, removed, enabled or disabled. Raised on a thread-pool thread.</summary>
    public event EventHandler? UnitFilesChanged;

    // ----------------------------------------------------------------- listing

    public Task<IReadOnlyList<ServiceInfo>> ListServicesAsync(CancellationToken ct = default)
        => ListUnitsAsync(".service", ct);

    /// <summary>Lists timers with their schedule, sorted by the next run; timers without one come last.</summary>
    public async Task<IReadOnlyList<TimerInfo>> ListTimersAsync(CancellationToken ct = default)
    {
        List<TimerInfo> timers = [];
        foreach (ServiceInfo unit in await ListUnitsAsync(".timer", ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                timers.Add(await ReadTimerAsync(unit).ConfigureAwait(false));
            }
            catch (SystemdException)
            {
                // Removed since it was listed, or its file cannot be loaded.
                timers.Add(new TimerInfo(unit, null, [], null, null));
            }
        }
        return timers.OrderBy(t => t.NextRun ?? DateTimeOffset.MaxValue)
            .ThenBy(t => t.Info.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<TimerInfo> GetTimerAsync(string name, CancellationToken ct = default)
        => await ReadTimerAsync(await GetServiceAsync(name, ct).ConfigureAwait(false)).ConfigureAwait(false);

    private async Task<TimerInfo> ReadTimerAsync(ServiceInfo unit)
    {
        Dictionary<string, VariantValue> timer = await GetAllPropertiesAsync(unit.Name, TimerInterface).ConfigureAwait(false);
        List<string> schedules = [];
        AddSchedules(timer, "TimersCalendar", schedules, static entry => entry.GetItem(1).GetString());
        AddSchedules(timer, "TimersMonotonic", schedules, static entry =>
            entry.GetItem(0).GetString().Replace("USec", "Sec") + "=" + FormatDuration(entry.GetItem(1).GetUInt64()));

        // A calendar schedule has a wall-clock time; "5 minutes after boot" only one on the monotonic clock.
        DateTimeOffset? next = FromUsec(ValidCounter(GetUInt64(timer, "NextElapseUSecRealtime")));
        if (ValidCounter(GetUInt64(timer, "NextElapseUSecMonotonic")) is { } monotonic and > 0)
        {
            DateTimeOffset fromMonotonic = DateTimeOffset.Now
                + TimeSpan.FromMicroseconds((double)monotonic) - Stopwatch.GetElapsedTime(0); // Stopwatch: CLOCK_MONOTONIC
            next = next is null || fromMonotonic < next ? fromMonotonic : next;
        }
        return new TimerInfo(unit, NullIfEmpty(GetString(timer, "Unit")), schedules,
            unit.ActiveState == "active" ? next : null, FromUsec(GetUInt64(timer, "LastTriggerUSec")));
    }

    /// <summary>Lists all units of one type, for example <c>.service</c> or <c>.timer</c>, loaded or not.</summary>
    public async Task<IReadOnlyList<ServiceInfo>> ListUnitsAsync(string suffix, CancellationToken ct = default)
    {
        string pattern = "*" + suffix;
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);

        // Loaded units (running, failed, or otherwise referenced).
        List<UnitRow> loaded = await CallAsync(connection,
            CreateManagerCall(connection, "ListUnitsByPatterns", "asas", (ref MessageWriter w) =>
            {
                w.WriteArray(Array.Empty<string>());
                w.WriteArray(new[] { pattern });
            }),
            static (Message m, object? _) => ReadUnitList(m)).ConfigureAwait(false);

        // Installed unit files (includes disabled / not-loaded units).
        Dictionary<string, string> files = await CallAsync(connection,
            CreateManagerCall(connection, "ListUnitFilesByPatterns", "asas", (ref MessageWriter w) =>
            {
                w.WriteArray(Array.Empty<string>());
                w.WriteArray(new[] { pattern });
            }),
            static (Message m, object? _) => ReadUnitFileList(m)).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        Dictionary<string, ServiceInfo> result = new(StringComparer.Ordinal);
        foreach (UnitRow u in loaded)
        {
            files.TryGetValue(u.Name, out string? fileState);
            result[u.Name] = new ServiceInfo(u.Name, u.Description, u.LoadState, u.ActiveState, u.SubState,
                fileState ?? string.Empty, Bus);
        }

        foreach (KeyValuePair<string, string> file in files)
        {
            // Template units (foo@.service) cannot be started directly; skip them in the list.
            if (result.ContainsKey(file.Key) || file.Key.EndsWith("@" + suffix, StringComparison.Ordinal))
            {
                continue;
            }
            result[file.Key] = new ServiceInfo(file.Key, string.Empty, "not-loaded", "inactive", "dead", file.Value, Bus);
        }

        return result.Values.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Reads the current state of a single service.</summary>
    public async Task<ServiceInfo> GetServiceAsync(string name, CancellationToken ct = default)
    {
        Dictionary<string, VariantValue> unit = await GetAllPropertiesAsync(name, UnitInterface).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ToServiceInfo(name, unit);
    }

    public async Task<ServiceDetails> GetDetailsAsync(string name, CancellationToken ct = default)
    {
        Dictionary<string, VariantValue> unit = await GetAllPropertiesAsync(name, UnitInterface).ConfigureAwait(false);
        Dictionary<string, VariantValue> service;
        try
        {
            service = await GetAllPropertiesAsync(name, ServiceInterface).ConfigureAwait(false);
        }
        catch (SystemdException)
        {
            service = new Dictionary<string, VariantValue>();
        }
        ct.ThrowIfCancellationRequested();

        return new ServiceDetails(
            ToServiceInfo(name, unit),
            MainPid: GetUInt32(service, "MainPID") ?? 0,
            FragmentPath: NullIfEmpty(GetString(unit, "FragmentPath")),
            ExecStart: FormatExecStart(service),
            MemoryBytes: ValidCounter(GetUInt64(service, "MemoryCurrent")),
            TasksCurrent: ValidCounter(GetUInt64(service, "TasksCurrent")),
            ActiveEnterTimestamp: FromUsec(GetUInt64(unit, "ActiveEnterTimestamp")),
            InactiveEnterTimestamp: FromUsec(GetUInt64(unit, "InactiveEnterTimestamp")),
            Result: NullIfEmpty(GetString(service, "Result")));
    }

    // ----------------------------------------------------------------- actions

    public Task StartAsync(string name) => UnitJobAsync("StartUnit", name);

    public Task StopAsync(string name) => UnitJobAsync("StopUnit", name);

    public Task RestartAsync(string name) => UnitJobAsync("RestartUnit", name);

    /// <summary>Clears the "failed" state of a unit.</summary>
    public async Task ResetFailedAsync(string name)
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        await CallAsync(connection, CreateManagerCall(connection, "ResetFailedUnit", "s",
            (ref MessageWriter w) => w.WriteString(name), interactive: true)).ConfigureAwait(false);
    }

    public async Task EnableAsync(string name)
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        await CallAsync(connection, CreateManagerCall(connection, "EnableUnitFiles", "asbb", (ref MessageWriter w) =>
        {
            w.WriteArray(new[] { name });
            w.WriteBool(false); // runtime
            w.WriteBool(false); // force
        }, interactive: true)).ConfigureAwait(false);
        await ReloadAsync().ConfigureAwait(false);
    }

    public async Task DisableAsync(string name)
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        await CallAsync(connection, CreateManagerCall(connection, "DisableUnitFiles", "asb", (ref MessageWriter w) =>
        {
            w.WriteArray(new[] { name });
            w.WriteBool(false); // runtime
        }, interactive: true)).ConfigureAwait(false);
        await ReloadAsync().ConfigureAwait(false);
    }

    /// <summary>Equivalent of <c>systemctl daemon-reload</c>.</summary>
    public async Task ReloadAsync()
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        await CallAsync(connection, CreateManagerCall(connection, "Reload", null, null, interactive: true))
            .ConfigureAwait(false);
    }

    private async Task UnitJobAsync(string method, string name)
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        await CallAsync(connection, CreateManagerCall(connection, method, "ss", (ref MessageWriter w) =>
        {
            w.WriteString(name);
            w.WriteString("replace");
        }, interactive: true)).ConfigureAwait(false);
    }

    // ----------------------------------------------------------------- connection & signals

    private async Task<DBusConnection> GetConnectionAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is { } existing)
        {
            return existing;
        }

        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connection is { } current)
            {
                return current;
            }

            string? address = Bus == SystemdBus.System ? DBusAddress.System : DBusAddress.Session;
            if (string.IsNullOrEmpty(address))
            {
                throw new SystemdException(
                    Bus == SystemdBus.System
                        ? "System bus address is unknown."
                        : "Session bus address is unknown (DBUS_SESSION_BUS_ADDRESS not set).",
                    null);
            }

            DBusConnection connection = new(address);
            try
            {
                await connection.ConnectAsync().ConfigureAwait(false);
                await SubscribeAsync(connection).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                connection.Dispose();
                throw new SystemdException(
                    $"Could not connect to the {Bus.ToString().ToLowerInvariant()} bus: {ex.Message}", null, ex);
            }

            _connection = connection;
            _ = ForgetWhenClosedAsync(connection);
            return connection;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>Drops a connection the bus closed, so that the next call opens a new one.</summary>
    private async Task ForgetWhenClosedAsync(DBusConnection connection)
    {
        try
        {
            await connection.DisconnectedAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Only the end of the connection matters, not its reason.
        }

        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_connection, connection))
            {
                _connection = null;
                _subscriptions.Clear(); // they ended together with the connection
            }
        }
        finally
        {
            _connectLock.Release();
        }
        connection.Dispose();
    }

    private async Task SubscribeAsync(DBusConnection connection)
    {
        // Ask systemd to emit signals (JobRemoved, PropertiesChanged, ...).
        await CallAsync(connection, CreateManagerCall(connection, "Subscribe", null, null)).ConfigureAwait(false);

        MatchRule propertiesChanged = new()
        {
            Type = MessageType.Signal,
            Interface = PropertiesInterface,
            Member = "PropertiesChanged",
            PathNamespace = UnitPath.Prefix,
        };
        _subscriptions.Add(await connection.AddMatchAsync(
            propertiesChanged,
            static (Message m, object? _) =>
            {
                Reader reader = m.GetBodyReader();
                string iface = reader.ReadString();
                return iface == UnitInterface ? UnitPath.Decode(m.PathAsString ?? string.Empty) : null;
            },
            (Notification<string?> n) => RaiseUnitChanged(n),
            emitOnCapturedContext: false, ObserverFlags.None, null).ConfigureAwait(false));

        MatchRule jobRemoved = new()
        {
            Type = MessageType.Signal,
            Interface = ManagerInterface,
            Member = "JobRemoved",
            Path = ManagerPath,
        };
        _subscriptions.Add(await connection.AddMatchAsync(
            jobRemoved,
            static (Message m, object? _) =>
            {
                Reader reader = m.GetBodyReader();
                reader.ReadUInt32();     // job id
                reader.ReadObjectPath(); // job path
                return (string?)reader.ReadString();
            },
            (Notification<string?> n) => RaiseUnitChanged(n),
            emitOnCapturedContext: false, ObserverFlags.None, null).ConfigureAwait(false));

        MatchRule unitFilesChanged = new()
        {
            Type = MessageType.Signal,
            Interface = ManagerInterface,
            Member = "UnitFilesChanged",
            Path = ManagerPath,
        };
        _subscriptions.Add(await connection.AddMatchAsync(
            unitFilesChanged,
            static (Message _, object? _) => true,
            (Notification<bool> n) =>
            {
                if (n.HasValue)
                {
                    UnitFilesChanged?.Invoke(this, EventArgs.Empty);
                }
            },
            emitOnCapturedContext: false, ObserverFlags.None, null).ConfigureAwait(false));
    }

    private void RaiseUnitChanged(Notification<string?> notification)
    {
        if (notification.HasValue && notification.Value is { Length: > 0 } unit
            && _watchedSuffixes.Any(suffix => unit.EndsWith(suffix, StringComparison.Ordinal)))
        {
            UnitChanged?.Invoke(this, new UnitChangedEventArgs(unit));
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (IDisposable subscription in _subscriptions)
        {
            subscription.Dispose();
        }
        _subscriptions.Clear();
        _connection?.Dispose();
        _connection = null;
        return ValueTask.CompletedTask;
    }

    // ----------------------------------------------------------------- helpers

    private delegate void BodyWriter(ref MessageWriter writer);

    private MessageBuffer CreateManagerCall(DBusConnection connection, string method, string? signature,
        BodyWriter? body, bool interactive = false)
        => CreateCall(connection, ManagerPath, ManagerInterface, method, signature, body, interactive);

    private MessageBuffer CreateCall(DBusConnection connection, string path, string iface, string method,
        string? signature, BodyWriter? body, bool interactive = false)
    {
        MessageWriter writer = connection.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(
                destination: Destination,
                path: path,
                @interface: iface,
                member: method,
                signature: signature,
                flags: interactive && _interactive ? MessageFlags.AllowInteractiveAuthorization : MessageFlags.None);
            body?.Invoke(ref writer);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static async Task CallAsync(DBusConnection connection, MessageBuffer message)
    {
        try
        {
            await connection.CallMethodAsync(message).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex)
        {
            throw Translate(ex);
        }
        catch (DBusConnectionException ex)
        {
            throw new SystemdException("The connection to the bus was lost: " + ex.Message, null, ex);
        }
    }

    private static async Task<T> CallAsync<T>(DBusConnection connection, MessageBuffer message,
        MessageValueReader<T> reader)
    {
        try
        {
            return await connection.CallMethodAsync(message, reader, null).ConfigureAwait(false);
        }
        catch (DBusErrorReplyException ex)
        {
            throw Translate(ex);
        }
        catch (DBusConnectionException ex)
        {
            throw new SystemdException("The connection to the bus was lost: " + ex.Message, null, ex);
        }
    }

    private async Task<Dictionary<string, VariantValue>> GetAllPropertiesAsync(string unitName, string iface)
    {
        DBusConnection connection = await GetConnectionAsync().ConfigureAwait(false);
        return await CallAsync(connection,
            CreateCall(connection, UnitPath.Encode(unitName), PropertiesInterface, "GetAll", "s",
                (ref MessageWriter w) => w.WriteString(iface)),
            static (Message m, object? _) => m.GetBodyReader().ReadDictionaryOfStringToVariantValue())
            .ConfigureAwait(false);
    }

    private static SystemdException Translate(DBusErrorReplyException ex)
    {
        string message = ex.ErrorName switch
        {
            "org.freedesktop.DBus.Error.AccessDenied" or "org.freedesktop.DBus.Error.InteractiveAuthorizationRequired"
                => "Not authorized: " + ex.ErrorMessage,
            _ => ex.ErrorMessage,
        };
        return new SystemdException(message, ex.ErrorName, ex);
    }

    private sealed record UnitRow(string Name, string Description, string LoadState, string ActiveState, string SubState);

    private static List<UnitRow> ReadUnitList(Message message)
    {
        // a(ssssssouso)
        Reader reader = message.GetBodyReader();
        List<UnitRow> list = [];
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string name = reader.ReadString();
            string description = reader.ReadString();
            string loadState = reader.ReadString();
            string activeState = reader.ReadString();
            string subState = reader.ReadString();
            reader.ReadString();      // following
            reader.ReadObjectPath();  // unit path
            reader.ReadUInt32();      // job id
            reader.ReadString();      // job type
            reader.ReadObjectPath();  // job path
            list.Add(new UnitRow(name, description, loadState, activeState, subState));
        }
        return list;
    }

    private static Dictionary<string, string> ReadUnitFileList(Message message)
    {
        // a(ss): path, state
        Reader reader = message.GetBodyReader();
        Dictionary<string, string> dict = new(StringComparer.Ordinal);
        ArrayEnd end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            string path = reader.ReadString();
            string state = reader.ReadString();
            // First match wins, like systemd's own search-path precedence (/etc before /usr/lib).
            dict.TryAdd(Path.GetFileName(path), state);
        }
        return dict;
    }

    private ServiceInfo ToServiceInfo(string name, Dictionary<string, VariantValue> unit) => new(
        GetString(unit, "Id") ?? name,
        GetString(unit, "Description") ?? string.Empty,
        GetString(unit, "LoadState") ?? string.Empty,
        GetString(unit, "ActiveState") ?? string.Empty,
        GetString(unit, "SubState") ?? string.Empty,
        GetString(unit, "UnitFileState") ?? string.Empty,
        Bus);

    private static string? GetString(Dictionary<string, VariantValue> d, string key)
        => d.TryGetValue(key, out VariantValue v) && v.Type == VariantValueType.String ? v.GetString() : null;

    private static uint? GetUInt32(Dictionary<string, VariantValue> d, string key)
        => d.TryGetValue(key, out VariantValue v) && v.Type == VariantValueType.UInt32 ? v.GetUInt32() : null;

    private static ulong? GetUInt64(Dictionary<string, VariantValue> d, string key)
        => d.TryGetValue(key, out VariantValue v) && v.Type == VariantValueType.UInt64 ? v.GetUInt64() : null;

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>systemd reports "unknown" counters as UINT64_MAX.</summary>
    private static ulong? ValidCounter(ulong? value) => value is null or ulong.MaxValue ? null : value;

    private static DateTimeOffset? FromUsec(ulong? usec)
        => usec is null or 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(usec.Value / 1000)).ToLocalTime();

    private static void AddSchedules(Dictionary<string, VariantValue> timer, string key, List<string> schedules,
        Func<VariantValue, string> format)
    {
        // a(sst) and a(stt): kind, schedule, next run
        if (!timer.TryGetValue(key, out VariantValue v) || v.Type != VariantValueType.Array)
        {
            return;
        }
        for (int i = 0; i < v.Count; i++)
        {
            schedules.Add(format(v.GetItem(i)));
        }
    }

    /// <summary>Writes a time span the way unit files do, for example <c>1h 30min</c>.</summary>
    internal static string FormatDuration(ulong usec)
    {
        if (usec == 0)
        {
            return "0";
        }
        (string Unit, ulong Size)[] units =
            [("d", 86_400_000_000), ("h", 3_600_000_000), ("min", 60_000_000), ("s", 1_000_000), ("ms", 1_000), ("us", 1)];
        List<string> parts = [];
        foreach ((string unit, ulong size) in units)
        {
            if (usec / size is > 0 and ulong count)
            {
                parts.Add(count + unit);
                usec %= size;
            }
        }
        return string.Join(' ', parts);
    }

    private static string? FormatExecStart(Dictionary<string, VariantValue> service)
    {
        // ExecStart: a(sasbttttuii) -> path, argv, ignore_errors, ...
        if (!service.TryGetValue("ExecStart", out VariantValue v) || v.Type != VariantValueType.Array || v.Count == 0)
        {
            return null;
        }

        List<string> lines = [];
        for (int i = 0; i < v.Count; i++)
        {
            VariantValue entry = v.GetItem(i);
            if (entry.Type != VariantValueType.Struct || entry.Count < 2)
            {
                continue;
            }
            VariantValue argv = entry.GetItem(1);
            if (argv.Type == VariantValueType.Array && argv.Count > 0)
            {
                lines.Add(string.Join(' ', argv.GetArray<string>()));
            }
            else
            {
                lines.Add(entry.GetItem(0).GetString());
            }
        }
        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }
}
