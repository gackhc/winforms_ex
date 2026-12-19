using Microsoft.Data.Sqlite;
using WinFormsApp1.Communication.Protocol;

namespace WinFormsApp1.Repositories;

internal static class ProtocolSettings
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS device_protocol(
            link_group INTEGER PRIMARY KEY CHECK(link_group >= -1),
            sof_hex TEXT NOT NULL DEFAULT 'AA55',
            header_order TEXT NOT NULL DEFAULT 'ASLK',
            length_bytes INTEGER NOT NULL DEFAULT 1,
            max_payload INTEGER NOT NULL DEFAULT 64,
            big_endian INTEGER NOT NULL DEFAULT 0,
            crc_mode TEXT NOT NULL DEFAULT 'MODBUS',
            crc_init INTEGER NOT NULL DEFAULT 65535,
            crc_xor INTEGER NOT NULL DEFAULT 0,
            crc_big_endian INTEGER NOT NULL DEFAULT 0,
            crc_include_sof INTEGER NOT NULL DEFAULT 1,
            test_id INTEGER NOT NULL DEFAULT 1,
            error_code INTEGER NOT NULL DEFAULT 255,
            status_tx INTEGER NOT NULL DEFAULT 1,
            status_rx INTEGER NOT NULL DEFAULT 129,
            start_tx INTEGER NOT NULL DEFAULT 2,
            start_rx INTEGER NOT NULL DEFAULT 130,
            read_tx INTEGER NOT NULL DEFAULT 3,
            read_rx INTEGER NOT NULL DEFAULT 131,
            stop_tx INTEGER NOT NULL DEFAULT 4,
            stop_rx INTEGER NOT NULL DEFAULT 132,
            clear_tx INTEGER NOT NULL DEFAULT 18,
            clear_rx INTEGER NOT NULL DEFAULT 146,
            channels_hex TEXT NOT NULL DEFAULT '010203040506',
            value_bytes INTEGER NOT NULL DEFAULT 4,
            temperature_scale INTEGER NOT NULL DEFAULT 100,
            poll_ms INTEGER NOT NULL DEFAULT 500,
            timeout_ms INTEGER NOT NULL DEFAULT 1000,
            heartbeat_timeout_ms INTEGER NOT NULL DEFAULT 15000
        ) STRICT;
        INSERT OR IGNORE INTO device_protocol(link_group) VALUES(-1);
        """;

    public static Dictionary<int, WireFormat> Read(SqliteConnection db, SqliteTransaction transaction)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM device_protocol";
        using var row = cmd.ExecuteReader();
        var result = new Dictionary<int, WireFormat>();
        while (row.Read())
        {
            int Number(string key) => checked((int)(long)row[key]);
            byte Code(string key) => checked((byte)Number(key));
            string Text(string key) => ((string)row[key]).Trim().ToUpperInvariant();
            bool Flag(string key) => Number(key) switch
            {
                0 => false, 1 => true, _ => throw new FormatException(key + " 값은 0 또는 1이어야 합니다.")
            };
            int group = Number("link_group");
            var format = new WireFormat(
                Text("sof_hex"),
                Text("header_order"),
                Number("length_bytes"),
                Number("max_payload"),
                Flag("big_endian"),
                Text("crc_mode"),
                Number("crc_init"),
                Number("crc_xor"),
                Flag("crc_big_endian"),
                Flag("crc_include_sof"),
                Code("test_id"),
                Code("error_code"),
                Code("status_tx"),
                Code("status_rx"),
                Code("start_tx"),
                Code("start_rx"),
                Code("read_tx"),
                Code("read_rx"),
                Code("stop_tx"),
                Code("stop_rx"),
                Code("clear_tx"),
                Code("clear_rx"),
                Text("channels_hex"),
                Number("value_bytes"),
                Number("temperature_scale"),
                Number("poll_ms"),
                Number("timeout_ms"),
                Number("heartbeat_timeout_ms"));
            result.Add(group, format.Validate());
        }
        if (!result.ContainsKey(-1)) throw new FormatException("기본 프로토콜(-1)이 없습니다.");
        return result;
    }
}
