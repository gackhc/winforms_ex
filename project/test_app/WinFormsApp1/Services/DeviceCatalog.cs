using WinFormsApp1.Communication;

namespace WinFormsApp1.Services;

internal record DeviceEntry(DeviceLink Link, byte Id)
{
    public string Label => Link.Name == "COM?" ? $"{Link.Type}#{Link.Group}@{Id}" : $"{Link.Name}@{Id}";
}

internal static class DeviceCatalog
{
    public static byte AllocateId(DeviceLink[] links, DeviceEntry? selected, string endpoint)
    {
        var bus = links.FirstOrDefault(l => string.Equals(l.Name, endpoint, StringComparison.OrdinalIgnoreCase));
        if (selected != null && (bus == selected.Link || bus == null || !bus.Addresses.Contains(selected.Id)))
            return selected.Id;
        var used = bus?.Addresses.ToHashSet() ?? [];
        for (byte id = 1; id <= 247; id++)
            if (!used.Contains(id)) return id;
        throw new FormatException("이 연결에 할당 가능한 장비 식별 번호가 없습니다.");
    }

    public static DeviceLink[] Change(DeviceLink[] links, DeviceEntry? selected, DeviceLink? replacement)
    {
        var result = links.ToList();
        var old = selected?.Link;
        if (selected != null)
        {
            int index = result.IndexOf(selected.Link);
            var remaining = selected.Link.Addresses.Where(id => id != selected.Id).ToArray();
            if (remaining.Length == 0) result.RemoveAt(index);
            else
            {
                var shared = selected.Link with { Addresses = remaining };
                // Restoring a local port after restart assigns the entire saved bus.
                if (shared.Name == "COM?" && replacement?.Type == LinkType.RS485 &&
                    shared.Type == LinkType.RS485 && replacement.Name != "COM?")
                {
                    if (result.Any(l => l.Name == replacement.Name))
                        throw new FormatException("다른 그룹이 사용 중인 COM 포트입니다.");
                    shared = shared with { Name = replacement.Name };
                }
                result[index] = shared;
            }
        }
        if (replacement == null) return result.ToArray();

        byte id = replacement.Addresses.Single();
        int same = result.FindIndex(l => l.Name == replacement.Name &&
            (l.Name != "COM?" || (l.Group == old?.Group && l.Type == replacement.Type)));
        if (same >= 0)
        {
            var bus = result[same];
            if (bus.Type != replacement.Type || bus.Type == LinkType.RS232)
                throw new FormatException("이미 사용 중인 포트입니다.");
            if (bus.BaudRate != replacement.BaudRate)
                throw new FormatException("같은 버스의 통신 속도는 모두 같아야 합니다.");
            if (bus.Addresses.Contains(id)) throw new FormatException("같은 연결에 장비 식별 번호가 중복됩니다.");
            var ids = bus.Group == old?.Group
                ? old.Addresses.Select(value => value == selected!.Id ? id : value).ToArray()
                : [.. bus.Addresses, id];
            var models = new Dictionary<byte, (string Code, string Name)>(bus.Templates);
            if (bus.Group == old?.Group) models.Remove(selected!.Id);
            models[id] = replacement.Templates.GetValueOrDefault(id, (replacement.Type.ToString(), "기본장비 Type 2"));
            result[same] = bus with { Addresses = ids, Templates = models };
        }
        else if (old != null && old.Addresses.Length == 1)
        {
            result.Insert(Array.IndexOf(links, old), replacement with
                { Group = old.Group, Serial = old.Serial, Format = old.Format });
        }
        else result.Add(replacement with { Group = -1 });
        return result.ToArray();
    }
}
