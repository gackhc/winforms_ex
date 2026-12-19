using Microsoft.Data.Sqlite;
using System.IO.Ports;
using WinFormsApp1.Communication.Protocol;
using WinFormsApp1.Communication;

namespace WinFormsApp1.Repositories;

internal record TransportDefault(string Code, string Name, LinkType Type, int BaudRate);

internal sealed class CommunicationSettings(string directory)
{
    private bool _initialized;
    private SqliteConnection Open()
    {
        Directory.CreateDirectory(directory);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "history.db"), Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            using var attach = db.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $catalog AS catalog";
            attach.Parameters.AddWithValue("$catalog", Path.Combine(directory, "device_catalog.db"));
            attach.ExecuteNonQuery();
            if (_initialized) return db;
            using var schema = db.CreateCommand();
            schema.CommandText = "SELECT COUNT(*) FROM catalog.sqlite_master WHERE type='table' AND name='device_templates'";
            bool createCatalog = (long)schema.ExecuteScalar()! == 0;
            if (createCatalog)
            {
                schema.CommandText = """
                CREATE TABLE IF NOT EXISTS catalog.device_templates(
                    code TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL,
                    transport TEXT NOT NULL CHECK(transport IN ('TCP','RS232','RS485')),
                    baud_rate INTEGER NOT NULL DEFAULT 9600 CHECK(baud_rate > 0));
                INSERT OR IGNORE INTO catalog.device_templates(code,name,transport) VALUES
                    ('TCP','기본 장비','TCP'),('RS232','기본 장비','RS232'),('RS485','기본 장비','RS485');
                """;
                schema.ExecuteNonQuery();
            }
            schema.CommandText = "SELECT COUNT(*) FROM catalog.sqlite_master WHERE type='table' AND name='template_parts'";
            if ((long)schema.ExecuteScalar()! == 0)
            {
                schema.CommandText = """
                    CREATE TABLE catalog.template_parts(
                        template_code TEXT NOT NULL REFERENCES device_templates(code) ON DELETE CASCADE,
                        part_no INTEGER NOT NULL CHECK(part_no BETWEEN 1 AND 3),
                        name TEXT NOT NULL CHECK(length(trim(name)) > 0),
                        channels_hex TEXT CHECK(length(channels_hex) = 6),
                        PRIMARY KEY(template_code,part_no));
                    INSERT OR IGNORE INTO catalog.device_templates(code,name,transport,baud_rate)
                    SELECT transport || '-' || n, '기본장비 Type ' || n, transport, baud_rate
                    FROM catalog.device_templates CROSS JOIN (SELECT 1 n UNION ALL SELECT 3)
                    WHERE code IN ('TCP','RS232','RS485');
                    INSERT INTO catalog.template_parts(template_code,part_no,name)
                    SELECT code, n, '파트 ' || n FROM catalog.device_templates
                    CROSS JOIN (SELECT 1 n UNION ALL SELECT 2 UNION ALL SELECT 3)
                    WHERE n <= CASE WHEN code IN ('TCP-1','RS232-1','RS485-1') THEN 1
                                    WHEN code IN ('TCP-3','RS232-3','RS485-3') THEN 3 ELSE 2 END;
                    """;
                schema.ExecuteNonQuery();
            }
            schema.CommandText = """
                UPDATE catalog.device_templates SET name='기본장비 Type 2'
                WHERE code=transport AND name='기본 장비';
                UPDATE catalog.device_templates SET name='기본장비 Type 1'
                WHERE code=transport || '-1' AND name='1파트 장비';
                UPDATE catalog.device_templates SET name='기본장비 Type 3'
                WHERE code=transport || '-3' AND name='3파트 장비';
                CREATE TABLE IF NOT EXISTS communication_settings(
                    position INTEGER PRIMARY KEY,
                    transport TEXT NOT NULL CHECK(transport IN ('TCP','RS232','RS485')),
                    address INTEGER NOT NULL CHECK(address BETWEEN 1 AND 247),
                    link_group INTEGER NOT NULL, ip TEXT, port INTEGER, baud_rate INTEGER,
                    data_bits INTEGER, parity TEXT, stop_bits INTEGER, handshake TEXT,
                    updated_at TEXT NOT NULL);
                """;
            schema.CommandText += "\n" + ProtocolSettings.Schema;
            schema.ExecuteNonQuery();
            foreach (string column in new[] { "template_code", "com_port" })
            {
                schema.CommandText = $"SELECT count(*) FROM pragma_table_info('communication_settings') WHERE name='{column}'";
                if ((long)schema.ExecuteScalar()! == 0)
                {
                    schema.CommandText = $"ALTER TABLE communication_settings ADD COLUMN {column} TEXT";
                    schema.ExecuteNonQuery();
                }
            }
            _initialized = true;
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public TransportDefault[] ReadDefaults()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT code,name,transport,baud_rate FROM catalog.device_templates
            ORDER BY CASE transport WHEN 'TCP' THEN 0 WHEN 'RS232' THEN 1 ELSE 2 END, name, code
            """;
        using var reader = cmd.ExecuteReader();
        var result = new List<TransportDefault>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), reader.GetString(1),
                Enum.Parse<LinkType>(reader.GetString(2)), reader.GetInt32(3)));
        return result.ToArray();
    }

    private static Dictionary<string, PartDefinition[]> ReadParts(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT template_code,part_no,name,channels_hex FROM catalog.template_parts ORDER BY template_code,part_no";
        using var rows = cmd.ExecuteReader();
        var parts = new Dictionary<string, List<PartDefinition>>();
        while (rows.Read())
        {
            string code = rows.GetString(0);
            if (!parts.TryGetValue(code, out var list)) parts.Add(code, list = []);
            if (rows.GetInt32(1) != list.Count + 1) throw new FormatException($"{code} 파트 번호는 1부터 연속으로 지정하세요.");
            list.Add(new(rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
        }
        return parts.ToDictionary(p => p.Key, p => p.Value.ToArray());
    }

    public void Save(DeviceLink[] links)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM communication_settings";
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO communication_settings
            (transport,address,link_group,ip,port,baud_rate,data_bits,parity,stop_bits,handshake,updated_at,template_code,com_port)
            VALUES ($type,$address,$group,$ip,$port,$baud,$bits,$parity,$stop,$flow,$time,$template,$com)
            """;
        string time = DateTimeOffset.Now.ToString("O");
        foreach (var link in links)
        foreach (byte address in link.Addresses)
        {
            bool serial = link.Tcp == null;
            cmd.Parameters.Clear();
            void Add(string key, object? value) => cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
            Add("$template", link.Template(address));
            Add("$com", serial && link.Name != "COM?" ? link.Name : null);
            Add("$type", link.Type.ToString());
            Add("$address", address);
            Add("$ip", link.Tcp?.Host);
            Add("$port", link.Tcp?.Port);
            Add("$group", link.Group);
            Add("$baud", link.BaudRate);
            Add("$bits", serial ? link.Serial.DataBits : null);
            Add("$parity", serial ? link.Serial.Parity.ToString() : null);
            Add("$stop", serial ? (int)link.Serial.Stop : null);
            Add("$flow", serial ? link.Serial.Flow.ToString() : null);
            Add("$time", time);
            cmd.ExecuteNonQuery();
        }
        ReadSnapshot(db, tx); // Validate the complete registration before committing.
        tx.Commit();
    }

    public string? Load() => Read().Text;

    public SettingsSnapshot Read()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        return ReadSnapshot(db, tx);
    }

    private static SettingsSnapshot ReadSnapshot(SqliteConnection db, SqliteTransaction tx)
    {
        var formats = ProtocolSettings.Read(db, tx);
        var parts = ReadParts(db, tx);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT t.transport, s.address, s.ip, s.port, s.link_group, s.baud_rate, s.data_bits,
                   s.parity, s.stop_bits, s.handshake, s.com_port, t.code, t.name
            FROM communication_settings s LEFT JOIN catalog.device_templates t
              ON t.code=COALESCE(s.template_code,s.transport) ORDER BY s.position
            """;
        using var reader = cmd.ExecuteReader();
        var groups = new Dictionary<int, (string Endpoint, SerialOptions Serial, List<int> Addresses)>();
        var templates = new Dictionary<int, Dictionary<byte, (string Code, string Name)>>();
        while (reader.Read())
        {
            int Num(int i) => reader[i] is long value ? checked((int)value) :
                throw new FormatException($"통신 설정 {reader.GetName(i)} 정수 필요");
            int group = Num(4);
            if (reader.IsDBNull(0)) throw new FormatException("공용 장비 정의를 찾을 수 없습니다.");
            if (!templates.ContainsKey(group)) templates[group] = new();
            templates[group][checked((byte)Num(1))] = (reader.GetString(11), reader.GetString(12));
            string type = reader.GetString(0);
            var options = new SerialOptions();
            string endpoint;
            if (group < 0) throw new FormatException("link_group은 0 이상이어야 합니다.");
            if (type == "TCP")
            {
                string host = reader.GetString(2);
                if (Uri.CheckHostName(host) == UriHostNameType.Unknown || Num(3) is < 1 or > 65535)
                    throw new FormatException("TCP 주소 또는 포트 오류");
                if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
                endpoint = $"TCP:{host}:{Num(3)}";
            }
            else
            {
                string com = reader.IsDBNull(10) ? "COM?" : reader.GetString(10);
                if (com != "COM?" && !System.Text.RegularExpressions.Regex.IsMatch(com, "^COM[1-9][0-9]*$"))
                    throw new FormatException("COM 포트 형식 오류");
                endpoint = $"{type}:{com}:{Num(5)}";
                options = new(Num(6), Enum.Parse<Parity>(reader.GetString(7), true),
                    (StopBits)Num(8), Enum.Parse<Handshake>(reader.GetString(9), true));
                if (options.DataBits is < 5 or > 8 || !Enum.IsDefined(options.Parity) ||
                    !Enum.IsDefined(options.Flow) || !Enum.IsDefined(options.Stop) || options.Stop == StopBits.None)
                    throw new FormatException("시리얼 설정 오류");
            }
            if (!groups.TryGetValue(group, out var existing))
                groups[group] = existing = (endpoint, options, []);
            if (existing.Endpoint != endpoint || existing.Serial != options)
                throw new FormatException($"그룹 {group}의 연결 설정이 서로 다릅니다.");
            existing.Addresses.Add(Num(1));
        }
        if (groups.Count == 0) return new([], formats);
        var input = string.Join("; ", groups.Values.Select(g => $"{g.Endpoint}@{string.Join(",", g.Addresses)}"));
        var links = DeviceLink.Parse(input, allowUnassigned: true);
        int index = 0;
        foreach (var (id, group) in groups)
        {
            links[index] = links[index] with
            {
                Group = id, Templates = templates[id], Serial = group.Serial, Format = formats.GetValueOrDefault(id, formats[-1]),
                PartDefinitions = templates[id].Where(t => parts.ContainsKey(t.Value.Code))
                    .ToDictionary(t => t.Key, t => parts[t.Value.Code])
            };
            foreach (byte address in links[index].Addresses) links[index].ReadFormat(address);
            index++;
        }
        return new(links, formats);
    }
}

internal sealed record SettingsSnapshot(DeviceLink[] Links, Dictionary<int, WireFormat> Formats)
{
    public string? Text => Links.Length == 0 ? null : string.Join("; ", Links.Select(l => l.Display));
    public bool Matches(SettingsSnapshot other) =>
        Formats.Count == other.Formats.Count && Formats.All(pair => other.Formats.GetValueOrDefault(pair.Key) == pair.Value)
        && Links.Length == other.Links.Length && Links.Zip(other.Links).All(p => p.First.SameAs(p.Second));
}
