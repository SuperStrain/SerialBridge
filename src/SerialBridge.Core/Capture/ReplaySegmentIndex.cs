using System.IO;
using Microsoft.Data.Sqlite;

namespace SerialBridge.Core.Capture;

/// <summary>Index for immutable replay segments. Payload files are managed separately.</summary>
public sealed class ReplaySegmentIndex
{
    private readonly string _connectionString;
    private readonly bool _readOnly;
    public ReplaySegmentIndex(string directory, bool readOnly = false)
    {
        _readOnly = readOnly;
        if (!readOnly) Directory.CreateDirectory(directory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "index.db"),
            Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5
        }.ToString();
        if (readOnly) return;
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ReplaySegments (
                Id TEXT PRIMARY KEY,
                FirstUtcMs INTEGER NOT NULL,
                LastUtcMs INTEGER NOT NULL,
                SizeBytes INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ReplayMetadata (
                Key TEXT PRIMARY KEY,
                Value INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ReplayLoss (
                BucketUtcMs INTEGER PRIMARY KEY,
                FirstUtcMs INTEGER NOT NULL,
                LastUtcMs INTEGER NOT NULL,
                Blocks INTEGER NOT NULL,
                Bytes INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS ReplayLinePositions (
                Id INTEGER PRIMARY KEY CHECK(Id = 1),
                Data BLOB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_ReplaySegments_Time
                ON ReplaySegments(FirstUtcMs, LastUtcMs);
            """;
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    // 可重建的稀疏行号索引。使用独立的短事务，不持有采集锁，不写日志正文。
    internal static byte[]? LinePositions(string directory, byte[]? data = null)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "index.db"),
            Mode = data is null ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        db.Open();
        if (!HasTable(db, "ReplayLinePositions")) return null;
        using var cmd = db.CreateCommand();
        if (data is null)
        {
            cmd.CommandText = "SELECT Data FROM ReplayLinePositions WHERE Id=1";
            return cmd.ExecuteScalar() as byte[];
        }
        cmd.CommandText = "INSERT OR REPLACE INTO ReplayLinePositions(Id,Data) VALUES(1,$data)";
        cmd.Parameters.AddWithValue("$data", data);
        cmd.ExecuteNonQuery();
        return null;
    }

    public sealed record Segment(Guid Id, long FirstUtcMs, long LastUtcMs, long SizeBytes);

    public void Upsert(Segment segment)
    {
        if (segment.Id == Guid.Empty || segment.FirstUtcMs > segment.LastUtcMs || segment.SizeBytes < 0)
            throw new ArgumentException("Invalid replay segment", nameof(segment));
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ReplaySegments(Id, FirstUtcMs, LastUtcMs, SizeBytes)
            VALUES($id, $first, $last, $size)
            ON CONFLICT(Id) DO UPDATE SET FirstUtcMs=excluded.FirstUtcMs,
                LastUtcMs=excluded.LastUtcMs, SizeBytes=excluded.SizeBytes;
            """;
        cmd.Parameters.AddWithValue("$id", segment.Id.ToString("N"));
        cmd.Parameters.AddWithValue("$first", segment.FirstUtcMs);
        cmd.Parameters.AddWithValue("$last", segment.LastUtcMs);
        cmd.Parameters.AddWithValue("$size", segment.SizeBytes);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<Segment> Find(long startUtcMs, long endUtcMs)
    {
        if (startUtcMs > endUtcMs) throw new ArgumentException("Invalid time range");
        using var db = Open();
        return Find(db, null, startUtcMs, endUtcMs);
    }

    private static IReadOnlyList<Segment> Find(SqliteConnection db, SqliteTransaction? tx, long startUtcMs, long endUtcMs)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT Id, FirstUtcMs, LastUtcMs, SizeBytes FROM ReplaySegments
            WHERE FirstUtcMs <= $end AND LastUtcMs >= $start
            ORDER BY FirstUtcMs, Id;
            """;
        cmd.Parameters.AddWithValue("$start", startUtcMs);
        cmd.Parameters.AddWithValue("$end", endUtcMs);
        using var reader = cmd.ExecuteReader();
        var result = new List<Segment>();
        while (reader.Read())
            result.Add(new Segment(Guid.ParseExact(reader.GetString(0), "N"),
                reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
        return result;
    }

    public bool HasEvicted => ReadFlag("evicted");

    public bool HasMissingData => ReadFlag("missing");

    public long Revision => ReadMetadata("revision");

    private bool ReadFlag(string key) => ReadMetadata(key) != 0;

    private static bool HasTable(SqliteConnection db, string name, SqliteTransaction? tx = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name;";
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() is not null;
    }

    private long ReadMetadata(string key)
    {
        using var db = Open();
        return ReadMetadata(db, key);
    }

    internal SqliteConnection OpenRevisionConnection() => Open();
    internal long ReadRevision(SqliteConnection db) => ReadMetadata(db, "revision");

    private long ReadMetadata(SqliteConnection db, string key)
    {
        using var cmd = db.CreateCommand();
        if (_readOnly && !HasTable(db, "ReplayMetadata")) return 0;
        cmd.CommandText = "SELECT Value FROM ReplayMetadata WHERE Key=$key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() is long value ? value : 0;
    }

    public sealed record Loss(long FirstUtcMs, long LastUtcMs, long Blocks, long Bytes);

    public void RecordLoss(long first, long last, long blocks, long bytes)
    {
        if (blocks <= 0) return;
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ReplayLoss(BucketUtcMs, FirstUtcMs, LastUtcMs, Blocks, Bytes)
            VALUES($bucket, $first, $last, $blocks, $bytes)
            ON CONFLICT(BucketUtcMs) DO UPDATE SET
                FirstUtcMs=MIN(FirstUtcMs, excluded.FirstUtcMs),
                LastUtcMs=MAX(LastUtcMs, excluded.LastUtcMs),
                Blocks=Blocks+excluded.Blocks, Bytes=Bytes+excluded.Bytes;
            INSERT INTO ReplayMetadata(Key, Value) VALUES('dropped_blocks', $blocks)
                ON CONFLICT(Key) DO UPDATE SET Value=Value+excluded.Value;
            INSERT INTO ReplayMetadata(Key, Value) VALUES('dropped_bytes', $bytes)
                ON CONFLICT(Key) DO UPDATE SET Value=Value+excluded.Value;
            INSERT OR REPLACE INTO ReplayMetadata(Key, Value) VALUES('missing', 1);
            INSERT INTO ReplayMetadata(Key, Value) VALUES('revision', 1)
                ON CONFLICT(Key) DO UPDATE SET Value=Value+1;
            DELETE FROM ReplayLoss WHERE BucketUtcMs NOT IN
                (SELECT BucketUtcMs FROM ReplayLoss ORDER BY BucketUtcMs DESC LIMIT 1024);
            """;
        cmd.Parameters.AddWithValue("$bucket", first / 60000 * 60000);
        cmd.Parameters.AddWithValue("$first", first);
        cmd.Parameters.AddWithValue("$last", last);
        cmd.Parameters.AddWithValue("$blocks", blocks);
        cmd.Parameters.AddWithValue("$bytes", bytes);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public long DroppedBlocks => ReadMetadata("dropped_blocks");
    public long DroppedBytes => ReadMetadata("dropped_bytes");

    public IReadOnlyList<Loss> GetLoss()
    {
        using var db = Open();
        return GetLoss(db, null);
    }

    // 每个快照只打开一次数据库。短只读事务确保清单、修订号与缺失摘要来自同一时刻，
    // 不跨越正文扫描或游标等待时间。
    internal ReplaySegmentStore.Snapshot ReadSnapshot()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var segments = Find(db, tx, long.MinValue, long.MaxValue);
        var metadata = new Dictionary<string, long>();
        if (!_readOnly || HasTable(db, "ReplayMetadata", tx))
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Key, Value FROM ReplayMetadata";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) metadata[reader.GetString(0)] = reader.GetInt64(1);
        }
        var loss = GetLoss(db, tx);
        tx.Commit();
        return new ReplaySegmentStore.Snapshot(segments, metadata.GetValueOrDefault("revision"),
            metadata.GetValueOrDefault("evicted") != 0, metadata.GetValueOrDefault("missing") != 0,
            metadata.GetValueOrDefault("dropped_blocks"), metadata.GetValueOrDefault("dropped_bytes"), loss);
    }

    private IReadOnlyList<Loss> GetLoss(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (_readOnly && !HasTable(db, "ReplayLoss", tx)) return [];
        cmd.CommandText = "SELECT FirstUtcMs, LastUtcMs, Blocks, Bytes FROM ReplayLoss ORDER BY BucketUtcMs;";
        using var reader = cmd.ExecuteReader();
        var result = new List<Loss>();
        while (reader.Read())
            result.Add(new Loss(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
        return result;
    }

    public void MarkMissing()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO ReplayMetadata(Key, Value) VALUES('missing', 1); INSERT INTO ReplayMetadata(Key, Value) VALUES('revision', 1) ON CONFLICT(Key) DO UPDATE SET Value=Value+1;";
        cmd.ExecuteNonQuery();
    }

    public void Remove(Guid id, bool evicted = false)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = evicted
            ? "DELETE FROM ReplaySegments WHERE Id=$id; INSERT OR REPLACE INTO ReplayMetadata(Key, Value) VALUES('evicted', 1);"
            : "DELETE FROM ReplaySegments WHERE Id=$id;";
        cmd.CommandText += " INSERT INTO ReplayMetadata(Key, Value) VALUES('revision', 1) ON CONFLICT(Key) DO UPDATE SET Value=Value+1;";
        cmd.Parameters.AddWithValue("$id", id.ToString("N"));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    /// <summary>清空全部索引行（配合分片文件删除，用于一键清空回溯日志）。</summary>
    public void Clear()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "BEGIN; DELETE FROM ReplaySegments; DELETE FROM ReplayLinePositions; DELETE FROM ReplayLoss; DELETE FROM ReplayMetadata WHERE Key <> 'revision'; INSERT INTO ReplayMetadata(Key, Value) VALUES('revision', 1) ON CONFLICT(Key) DO UPDATE SET Value=Value+1; COMMIT;";
        cmd.ExecuteNonQuery();
    }
}
