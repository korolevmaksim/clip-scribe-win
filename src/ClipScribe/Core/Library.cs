using Microsoft.Data.Sqlite;

namespace ClipScribe.Core;

internal sealed record Dictation(
    Guid Id, DateTimeOffset Created, string App, string Text, string? Language,
    ModelRoute Transcription, string? AudioPath = null, string? Result = null, string? Action = null,
    ModelRoute? ActionRoute = null)
{
    public string Preview => Text.Length <= 78 ? Text : Text[..78] + "…";
    public string ListLabel => $"{Created.ToLocalTime():g}  ·  {Preview}";
}

internal sealed record JournalEntry(Guid Id, DateTimeOffset Created, string Text, Guid? DictationId = null)
{
    public string ListLabel => $"{Created.ToLocalTime():g}  ·  {Text[..Math.Min(Text.Length, 70)]}";
}

internal sealed class Library
{
    private readonly string connectionString;

    public Library(LocalFiles files)
    {
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(files.Root, "library.db"), DefaultTimeout = 5
        }.ToString();
        using var connection = Open();
        using var schema = connection.CreateCommand();
        schema.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS dictations (
                id TEXT PRIMARY KEY, created INTEGER NOT NULL, payload TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS journal (
                id TEXT PRIMARY KEY, created INTEGER NOT NULL, payload TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS dictations_created ON dictations(created);
            CREATE INDEX IF NOT EXISTS journal_created ON journal(created);
            """;
        schema.ExecuteNonQuery();
    }

    public IReadOnlyList<Dictation> Dictations() => Read<Dictation>("dictations");
    public IReadOnlyList<JournalEntry> Journal() => Read<JournalEntry>("journal");
    public void Save(Dictation record) => Save("dictations", record.Id, record.Created, record);

    public bool Update(Dictation record)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE dictations SET payload=$payload WHERE id=$id";
        command.Parameters.AddWithValue("$id", record.Id.ToString());
        command.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.Serialize(record, LocalFiles.Json));
        return command.ExecuteNonQuery() == 1;
    }
    public void Save(JournalEntry record) => Save("journal", record.Id, record.Created, record);
    public void Delete(Dictation record) => Delete("dictations", record.Id);
    public void Delete(JournalEntry record) => Delete("journal", record.Id);

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private List<T> Read<T>(string table)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT payload FROM {table} ORDER BY created DESC, rowid DESC";
        using var reader = command.ExecuteReader();
        var records = new List<T>();
        while (reader.Read())
            if (System.Text.Json.JsonSerializer.Deserialize<T>(reader.GetString(0), LocalFiles.Json) is { } record)
                records.Add(record);
        return records;
    }

    private void Save<T>(string table, Guid id, DateTimeOffset created, T record)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {table} (id, created, payload) VALUES ($id, $created, $payload)
            ON CONFLICT(id) DO UPDATE SET payload=excluded.payload
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$created", created.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$payload", System.Text.Json.JsonSerializer.Serialize(record, LocalFiles.Json));
        command.ExecuteNonQuery();
    }

    private void Delete(string table, Guid id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {table} WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }
}
