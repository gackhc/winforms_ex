using WinFormsApp1.Communication;
using WinFormsApp1.Repositories;

namespace WinFormsApp1.Services;

internal record ConfigurationUpdate(SettingsSnapshot Snapshot, DeviceLink[] Links, bool Conflict = false)
{
    public string Text => string.Join("; ", Links.Select(link => link.Display));
    public bool NeedsPort => Links.Any(link => link.Name == "COM?");
}

internal sealed class ConfigurationService(CommunicationSettings store)
{
    private ConfigurationUpdate? _current;

    public DeviceLink[] Links => _current?.Links ?? [];

    public async Task<ConfigurationUpdate> EditAsync(DeviceLink[] original, DeviceLink[] edited)
    {
        var db = await Task.Run(store.Read);
        if (_current == null || !ReferenceEquals(original, _current.Links) || !db.Matches(_current.Snapshot))
            return new(db, db.Links, Conflict: true);

        // Reserve group numbers that have a custom protocol, even after deleting the last device.
        int next = db.Links.Select(l => l.Group).Concat(db.Formats.Keys).Max() + 1;
        var links = edited.Select(l => l.Group < 0 ? l with { Group = next++ } : l).ToArray();
        var saved = await Task.Run(() =>
        {
            store.Save(links);
            return store.Read();
        });
        return new(saved, saved.Links);
    }

    public string? Load()
    {
        var snapshot = store.Read();
        _current = new(snapshot, snapshot.Links);
        return snapshot.Text;
    }

    public async Task<ConfigurationUpdate?> CheckAsync(bool force)
    {
        var latest = await Task.Run(store.Read);
        if (!force && _current != null && latest.Matches(_current.Snapshot)) return null;
        return new(latest, latest.Links);
    }

    public void Accept(ConfigurationUpdate update) => _current = update;
}
