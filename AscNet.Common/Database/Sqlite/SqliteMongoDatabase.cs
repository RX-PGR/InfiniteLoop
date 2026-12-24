using Microsoft.Data.Sqlite;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace AscNet.Common.Database.Sqlite;

internal sealed record StoredIndexDef(
    string Name,
    BsonDocument Keys,
    bool Unique,
    bool Sparse,
    BsonDocument? PartialFilterExpression);

public sealed class SqliteMongoDatabase : MongoDatabaseBase, IDisposable
{
    private readonly SqliteMongoClient client;
    private readonly DatabaseNamespace databaseNamespace;
    private readonly MongoDatabaseSettings settings;
    private readonly object syncRoot = new();
    private readonly SqliteConnection connection;
    private bool disposed;

    internal SqliteMongoDatabase(SqliteMongoClient client, string name, string filePath, MongoDatabaseSettings? settings)
    {
        this.client = client;
        databaseNamespace = new DatabaseNamespace(name);
        FilePath = filePath;
        this.settings = settings ?? new MongoDatabaseSettings();

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        SqliteConnectionStringBuilder csb = new()
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        connection = new SqliteConnection(csb.ToString());
        connection.Open();
        InitializeMetadataTables();
    }

    internal string FilePath { get; }
    internal object SyncRoot => syncRoot;
    internal SqliteConnection Connection => connection;

    public override IMongoClient Client => client;
    public override DatabaseNamespace DatabaseNamespace => databaseNamespace;
    public override MongoDatabaseSettings Settings => settings;

    private void InitializeMetadataTables()
    {
        lock (syncRoot)
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                CREATE TABLE IF NOT EXISTS __ascnet_collections (
                    name TEXT PRIMARY KEY
                );
                CREATE TABLE IF NOT EXISTS __ascnet_indexes (
                    collection TEXT NOT NULL,
                    name TEXT NOT NULL,
                    keys_bson BLOB NOT NULL,
                    unique_flag INTEGER NOT NULL,
                    sparse_flag INTEGER NOT NULL,
                    partial_bson BLOB NULL,
                    PRIMARY KEY (collection, name)
                );";
            cmd.ExecuteNonQuery();
        }
    }

    internal static string TableNameForCollection(string collectionName) => "col_" + collectionName;

    internal static string QuoteIdent(string ident) => "\"" + ident.Replace("\"", "\"\"") + "\"";

    internal void EnsureCollectionTableLocked(string collectionName)
    {
        string table = QuoteIdent(TableNameForCollection(collectionName));
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = $@"
            INSERT OR IGNORE INTO __ascnet_collections (name) VALUES (@name);
            CREATE TABLE IF NOT EXISTS {table} (
                doc_id BLOB PRIMARY KEY,
                doc BLOB NOT NULL
            );";
        cmd.Parameters.AddWithValue("@name", collectionName);
        cmd.ExecuteNonQuery();
    }

    internal bool CollectionExistsLocked(string collectionName)
    {
        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM __ascnet_collections WHERE name = @name LIMIT 1;";
        cmd.Parameters.AddWithValue("@name", collectionName);
        return cmd.ExecuteScalar() is not null;
    }

    internal List<StoredIndexDef> LoadIndexesLocked(string collectionName)
    {
        List<StoredIndexDef> list =
        [
            new StoredIndexDef("_id_", new BsonDocument("_id", 1), Unique: true, Sparse: false, PartialFilterExpression: null)
        ];

        using SqliteCommand cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name, keys_bson, unique_flag, sparse_flag, partial_bson FROM __ascnet_indexes WHERE collection = @col;";
        cmd.Parameters.AddWithValue("@col", collectionName);
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string name = reader.GetString(0);
            byte[] keysBytes = (byte[])reader[1];
            bool unique = reader.GetInt32(2) != 0;
            bool sparse = reader.GetInt32(3) != 0;
            BsonDocument? partial = reader.IsDBNull(4) ? null : BsonSerializer.Deserialize<BsonDocument>((byte[])reader[4]);
            list.Add(new StoredIndexDef(name, BsonSerializer.Deserialize<BsonDocument>(keysBytes), unique, sparse, partial));
        }
        return list;
    }

    public override IMongoCollection<TDocument> GetCollection<TDocument>(string name, MongoCollectionSettings? settings = null) =>
        new SqliteMongoCollection<TDocument>(this, name, settings);

    public override void CreateCollection(string name, CreateCollectionOptions? options = null, CancellationToken cancellationToken = default) =>
        CreateCollectionAsync(name, options, cancellationToken).GetAwaiter().GetResult();

    public override Task CreateCollectionAsync(string name, CreateCollectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (syncRoot)
        {
            EnsureCollectionTableLocked(name);
        }
        return Task.CompletedTask;
    }

    public override void DropCollection(string name, CancellationToken cancellationToken = default) =>
        DropCollectionAsync(name, cancellationToken).GetAwaiter().GetResult();

    public override void DropCollection(IClientSessionHandle session, string name, CancellationToken cancellationToken = default) =>
        DropCollection(name, cancellationToken);

    public override Task DropCollectionAsync(IClientSessionHandle session, string name, CancellationToken cancellationToken = default) =>
        DropCollectionAsync(name, cancellationToken);

    public override Task DropCollectionAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (syncRoot)
        {
            string table = QuoteIdent(TableNameForCollection(name));
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = $@"
                DROP TABLE IF EXISTS {table};
                DELETE FROM __ascnet_collections WHERE name = @name;
                DELETE FROM __ascnet_indexes WHERE collection = @name;";
            cmd.Parameters.AddWithValue("@name", name);
            cmd.ExecuteNonQuery();
        }
        return Task.CompletedTask;
    }

    public override void RenameCollection(string oldName, string newName, RenameCollectionOptions? options = null, CancellationToken cancellationToken = default) =>
        RenameCollectionAsync(oldName, newName, options, cancellationToken).GetAwaiter().GetResult();

    public override Task RenameCollectionAsync(string oldName, string newName, RenameCollectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (syncRoot)
        {
            if (CollectionExistsLocked(oldName))
            {
                string oldTable = QuoteIdent(TableNameForCollection(oldName));
                string newTable = QuoteIdent(TableNameForCollection(newName));
                using SqliteCommand cmd = connection.CreateCommand();
                cmd.CommandText = $@"
                    ALTER TABLE {oldTable} RENAME TO {newTable};
                    UPDATE __ascnet_collections SET name = @newName WHERE name = @oldName;
                    UPDATE __ascnet_indexes SET collection = @newName WHERE collection = @oldName;";
                cmd.Parameters.AddWithValue("@oldName", oldName);
                cmd.Parameters.AddWithValue("@newName", newName);
                cmd.ExecuteNonQuery();
            }
        }
        return Task.CompletedTask;
    }

    public override IAsyncCursor<string> ListCollectionNames(ListCollectionNamesOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollectionNamesAsync(options, cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<string> ListCollectionNames(IClientSessionHandle session, ListCollectionNamesOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollectionNames(options, cancellationToken);

    public override Task<IAsyncCursor<string>> ListCollectionNamesAsync(ListCollectionNamesOptions? options = null, CancellationToken cancellationToken = default)
    {
        List<string> names = new();
        lock (syncRoot)
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM __ascnet_collections ORDER BY name;";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(0));
        }
        return Task.FromResult<IAsyncCursor<string>>(new SqliteAsyncCursor<string>(names));
    }

    public override Task<IAsyncCursor<string>> ListCollectionNamesAsync(IClientSessionHandle session, ListCollectionNamesOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollectionNamesAsync(options, cancellationToken);

    public override IAsyncCursor<BsonDocument> ListCollections(ListCollectionsOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollectionsAsync(options, cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<BsonDocument> ListCollections(IClientSessionHandle session, ListCollectionsOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollections(options, cancellationToken);

    public override Task<IAsyncCursor<BsonDocument>> ListCollectionsAsync(IClientSessionHandle session, ListCollectionsOptions? options = null, CancellationToken cancellationToken = default) =>
        ListCollectionsAsync(options, cancellationToken);

    public override IMongoDatabase WithReadConcern(ReadConcern readConcern) => this;
    public override IMongoDatabase WithReadPreference(ReadPreference readPreference) => this;
    public override IMongoDatabase WithWriteConcern(WriteConcern writeConcern) => this;

    public override Task<IAsyncCursor<BsonDocument>> ListCollectionsAsync(ListCollectionsOptions? options = null, CancellationToken cancellationToken = default)
    {
        List<BsonDocument> docs = new();
        BsonDocument? filterDoc = options?.Filter?.Render(BsonSerializer.SerializerRegistry.GetSerializer<BsonDocument>(), BsonSerializer.SerializerRegistry);
        lock (syncRoot)
        {
            using SqliteCommand cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT name FROM __ascnet_collections ORDER BY name;";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                BsonDocument info = new()
                {
                    { "name", reader.GetString(0) },
                    { "type", "collection" }
                };
                if (BsonQueryEngine.Matches(info, filterDoc))
                    docs.Add(info);
            }
        }
        return Task.FromResult<IAsyncCursor<BsonDocument>>(new SqliteAsyncCursor<BsonDocument>(docs));
    }

    public override TResult RunCommand<TResult>(Command<TResult> command, ReadPreference? readPreference = null, CancellationToken cancellationToken = default) =>
        RunCommandAsync(command, readPreference, cancellationToken).GetAwaiter().GetResult();

    public override TResult RunCommand<TResult>(IClientSessionHandle session, Command<TResult> command, ReadPreference? readPreference = null, CancellationToken cancellationToken = default) =>
        RunCommand(command, readPreference, cancellationToken);

    public override Task<TResult> RunCommandAsync<TResult>(IClientSessionHandle session, Command<TResult> command, ReadPreference? readPreference = null, CancellationToken cancellationToken = default) =>
        RunCommandAsync(command, readPreference, cancellationToken);

    public override Task<TResult> RunCommandAsync<TResult>(Command<TResult> command, ReadPreference? readPreference = null, CancellationToken cancellationToken = default)
    {
        RenderedCommand<TResult> rendered = command.Render(BsonSerializer.SerializerRegistry);
        BsonDocument cmdDoc = rendered.Document;
        BsonDocument result;

        if (cmdDoc.Contains("explain") && cmdDoc["explain"] is BsonDocument explainSpec)
        {
            result = HandleExplain(explainSpec);
        }
        else if (cmdDoc.Contains("ping") || cmdDoc.Contains("hello") || cmdDoc.Contains("isMaster") || cmdDoc.Contains("ismaster"))
        {
            result = new BsonDocument("ok", 1.0);
        }
        else
        {
            result = new BsonDocument("ok", 1.0);
        }

        using MemoryStream ms = new();
        using (BsonBinaryWriter writer = new(ms))
        {
            BsonSerializer.Serialize(writer, result);
        }
        ms.Position = 0;
        using BsonBinaryReader reader = new(ms);
        TResult deserialized = rendered.ResultSerializer.Deserialize(BsonDeserializationContext.CreateRoot(reader));
        return Task.FromResult(deserialized);
    }

    private BsonDocument HandleExplain(BsonDocument explainSpec)
    {
        string? collectionName = explainSpec.TryGetValue("find", out BsonValue? findVal) && findVal.IsString
            ? findVal.AsString
            : null;
        BsonDocument? filter = explainSpec.TryGetValue("filter", out BsonValue? filterVal) && filterVal is BsonDocument fd
            ? fd
            : null;

        bool indexed = false;
        lock (syncRoot)
        {
            if (!string.IsNullOrEmpty(collectionName))
            {
                List<StoredIndexDef> indexes = LoadIndexesLocked(collectionName);
                indexed = CanSatisfyWithIndexes(filter, indexes);
            }
        }

        BsonDocument winningPlan = indexed
            ? new BsonDocument
            {
                { "stage", "SUBPLAN" },
                { "inputStage", new BsonDocument { { "stage", "IXSCAN" }, { "keyPattern", new BsonDocument("_id", 1) } } }
            }
            : new BsonDocument
            {
                { "stage", "COLLSCAN" }
            };

        return new BsonDocument
        {
            { "queryPlanner", new BsonDocument { { "winningPlan", winningPlan } } },
            { "ok", 1.0 }
        };
    }

    private static bool CanSatisfyWithIndexes(BsonDocument? filter, List<StoredIndexDef> indexes)
    {
        if (filter is null || filter.ElementCount == 0)
            return false;
        if (filter.TryGetValue("$or", out BsonValue? orVal) && orVal is BsonArray orArr)
            return orArr.All(branch => branch is BsonDocument bd && CanSatisfyWithIndexes(bd, indexes));
        if (filter.TryGetValue("$and", out BsonValue? andVal) && andVal is BsonArray andArr)
            return andArr.Any(branch => branch is BsonDocument bd && CanSatisfyWithIndexes(bd, indexes));

        foreach (StoredIndexDef idx in indexes)
        {
            if (idx.Keys.ElementCount == 0)
                continue;
            string leadingKey = idx.Keys.GetElement(0).Name;
            if (ContainsFieldReference(filter, leadingKey))
                return true;
        }
        return false;
    }

    private static bool ContainsFieldReference(BsonDocument doc, string fieldPath)
    {
        if (doc.Contains(fieldPath))
            return true;
        foreach (BsonElement el in doc)
        {
            if (el.Name is "$and" && el.Value is BsonArray arr && arr.Any(sub => sub is BsonDocument sd && ContainsFieldReference(sd, fieldPath)))
                return true;
            if (el.Value is BsonDocument subDoc && subDoc.Contains("$elemMatch") && subDoc["$elemMatch"] is BsonDocument elemDoc)
            {
                foreach (BsonElement subEl in elemDoc)
                {
                    if (string.Equals($"{el.Name}.{subEl.Name}", fieldPath, StringComparison.Ordinal))
                        return true;
                }
            }
        }
        return false;
    }

    public void Dispose()
    {
        lock (syncRoot)
        {
            if (disposed)
                return;
            disposed = true;
            connection.Dispose();
        }
    }
}
