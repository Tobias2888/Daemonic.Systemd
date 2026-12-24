# Daemonic.Systemd

A .NET library to manage systemd on Linux: units and timers over D-Bus, the journal, and unit files. It has no user interface and was made for the desktop app [Daemonic](https://github.com/Tobias2888/Daemonic) and the web app Sysora.

- **`SystemdManager`** lists services and timers, starts, stops, enables and disables them, and reports changes as events. It works with the system's and with the user's own systemd.
- **`JournalReader`** reads log entries with filters and can follow new ones.
- **`UnitFileWriter`** checks names, writes and deletes unit files.

```csharp
await using SystemdManager systemd = new(SystemdBus.System);
foreach (ServiceInfo service in await systemd.ListServicesAsync())
{
    Console.WriteLine($"{service.Name}: {service.ActiveState}");
}

await foreach (LogEntry entry in JournalReader.ReadAsync(new JournalQuery { Unit = "ssh.service", Follow = true }))
{
    Console.WriteLine(entry.Message);
}
```

Changing system services needs root or an approval through polkit. `new SystemdManager(bus, interactive: false)` never opens a password dialog, which is right for programs without a desktop.

## Requirements

.NET 10, systemd and `journalctl`.

## Tests

```sh
dotnet test
```

Some tests read from the systemd of the computer they run on. None of them changes anything.

## Licence

[MIT](LICENSE)
