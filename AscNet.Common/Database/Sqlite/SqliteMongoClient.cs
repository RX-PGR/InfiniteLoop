using System.Net;
using Microsoft.Data.Sqlite;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Bindings;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;

namespace AscNet.Common.Database.Sqlite;

public sealed class SqliteMongoClient : MongoClientBase
{
    private static readonly ClusterId SharedClusterId = new(1);
    internal static readonly ServerId SharedServerId = new(SharedClusterId, new DnsEndPoint("127.0.0.1", 27017));
    internal static readonly ConnectionId SharedConnectionId = new(SharedServerId, 1);

    private readonly string defaultDbName;
    private readonly string defaultDbPath;
    private readonly string baseDirectory;
    private readonly object gate = new();
    private readonly Dictionary<string, SqliteMongoDatabase> databases = new(StringComparer.Ordinal);
    private readonly MongoClientSettings settings = new();

    public SqliteMongoClient(string sqliteFilePath, string defaultDatabaseName)
    {
        defaultDbPath = Path.GetFullPath(sqliteFilePath);
        defaultDbName = string.IsNullOrWhiteSpace(defaultDatabaseName) ? "AscNet" : defaultDatabaseName;
        baseDirectory = Path.GetDirectoryName(defaultDbPath) ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(baseDirectory);
    }

    public override ICluster Cluster => throw new NotSupportedException("Direct Mongo cluster access is not available on the SQLite backend.");

    public override MongoClientSettings Settings => settings;

    internal string ResolveDatabasePath(string name)
    {
        if (string.Equals(name, defaultDbName, StringComparison.Ordinal))
            return defaultDbPath;
        string safeName = string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return Path.Combine(baseDirectory, safeName + ".db");
    }

    public override IMongoDatabase GetDatabase(string name, MongoDatabaseSettings? settings = null)
    {
        lock (gate)
        {
            if (!databases.TryGetValue(name, out SqliteMongoDatabase? db))
            {
                db = new SqliteMongoDatabase(this, name, ResolveDatabasePath(name), settings);
                databases[name] = db;
            }
            return db;
        }
    }

    public override void DropDatabase(string name, CancellationToken cancellationToken = default) =>
        DropDatabaseAsync(name, cancellationToken).GetAwaiter().GetResult();

    public override void DropDatabase(IClientSessionHandle session, string name, CancellationToken cancellationToken = default) =>
        DropDatabase(name, cancellationToken);

    public override Task DropDatabaseAsync(IClientSessionHandle session, string name, CancellationToken cancellationToken = default) =>
        DropDatabaseAsync(name, cancellationToken);

    public override Task DropDatabaseAsync(string name, CancellationToken cancellationToken = default)
    {
        SqliteMongoDatabase? existing = null;
        string path;
        lock (gate)
        {
            if (databases.Remove(name, out existing))
                path = existing.FilePath;
            else
                path = ResolveDatabasePath(name);
        }

        existing?.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string target = path + suffix;
            if (File.Exists(target))
                File.Delete(target);
        }
        return Task.CompletedTask;
    }

    public override IAsyncCursor<BsonDocument> ListDatabases(CancellationToken cancellationToken = default) =>
        ListDatabasesAsync(cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<BsonDocument> ListDatabases(ListDatabasesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabasesAsync(options, cancellationToken).GetAwaiter().GetResult();

    public override Task<IAsyncCursor<BsonDocument>> ListDatabasesAsync(ListDatabasesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabasesAsync(cancellationToken);

    public override Task<IAsyncCursor<BsonDocument>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        List<BsonDocument> list = new();
        lock (gate)
        {
            foreach ((string name, _) in databases)
                list.Add(new BsonDocument("name", name));
        }
        return Task.FromResult<IAsyncCursor<BsonDocument>>(new SqliteAsyncCursor<BsonDocument>(list));
    }

    public override IAsyncCursor<string> ListDatabaseNames(CancellationToken cancellationToken = default) =>
        ListDatabaseNamesAsync(cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<string> ListDatabaseNames(ListDatabaseNamesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabaseNames(cancellationToken);

    public override IAsyncCursor<string> ListDatabaseNames(IClientSessionHandle session, CancellationToken cancellationToken = default) =>
        ListDatabaseNames(cancellationToken);

    public override IAsyncCursor<string> ListDatabaseNames(IClientSessionHandle session, ListDatabaseNamesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabaseNames(cancellationToken);

    public override Task<IAsyncCursor<string>> ListDatabaseNamesAsync(CancellationToken cancellationToken = default)
    {
        List<string> names;
        lock (gate) { names = databases.Keys.ToList(); }
        return Task.FromResult<IAsyncCursor<string>>(new SqliteAsyncCursor<string>(names));
    }

    public override Task<IAsyncCursor<string>> ListDatabaseNamesAsync(ListDatabaseNamesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabaseNamesAsync(cancellationToken);

    public override Task<IAsyncCursor<string>> ListDatabaseNamesAsync(IClientSessionHandle session, CancellationToken cancellationToken = default) =>
        ListDatabaseNamesAsync(cancellationToken);

    public override Task<IAsyncCursor<string>> ListDatabaseNamesAsync(IClientSessionHandle session, ListDatabaseNamesOptions options, CancellationToken cancellationToken = default) =>
        ListDatabaseNamesAsync(cancellationToken);

    public override IMongoClient WithReadConcern(ReadConcern readConcern) => this;
    public override IMongoClient WithReadPreference(ReadPreference readPreference) => this;
    public override IMongoClient WithWriteConcern(WriteConcern writeConcern) => this;

    public override IClientSessionHandle StartSession(ClientSessionOptions? options = null, CancellationToken cancellationToken = default) =>
        new SqliteClientSessionHandle(this, options ?? new ClientSessionOptions());

    public override Task<IClientSessionHandle> StartSessionAsync(ClientSessionOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(StartSession(options, cancellationToken));

    private sealed class SqliteClientSessionHandle : IClientSessionHandle
    {
        private bool inTransaction;

        public SqliteClientSessionHandle(IMongoClient client, ClientSessionOptions options)
        {
            Client = client;
            Options = options;
        }

        public IMongoClient Client { get; }
        public BsonDocument ClusterTime => new();
        public bool IsImplicit => false;
        public bool IsInTransaction => inTransaction;
        public BsonTimestamp OperationTime => new(0);
        public ClientSessionOptions Options { get; }
        public IServerSession ServerSession => throw new NotSupportedException();
        public ICoreSessionHandle WrappedCoreSession => throw new NotSupportedException();

        public void AbortTransaction(CancellationToken cancellationToken = default) => inTransaction = false;
        public Task AbortTransactionAsync(CancellationToken cancellationToken = default) { inTransaction = false; return Task.CompletedTask; }
        public void AdvanceClusterTime(BsonDocument newClusterTime) { }
        public void AdvanceOperationTime(BsonTimestamp newOperationTime) { }
        public void CommitTransaction(CancellationToken cancellationToken = default) => inTransaction = false;
        public Task CommitTransactionAsync(CancellationToken cancellationToken = default) { inTransaction = false; return Task.CompletedTask; }
        public void StartTransaction(TransactionOptions? transactionOptions = null) => inTransaction = true;
        public IClientSessionHandle Fork() => new SqliteClientSessionHandle(Client, Options);

        public TResult WithTransaction<TResult>(Func<IClientSessionHandle, CancellationToken, TResult> callback, TransactionOptions? transactionOptions = null, CancellationToken cancellationToken = default)
        {
            StartTransaction(transactionOptions);
            try
            {
                TResult result = callback(this, cancellationToken);
                CommitTransaction(cancellationToken);
                return result;
            }
            catch
            {
                AbortTransaction(cancellationToken);
                throw;
            }
        }

        public async Task<TResult> WithTransactionAsync<TResult>(Func<IClientSessionHandle, CancellationToken, Task<TResult>> callbackAsync, TransactionOptions? transactionOptions = null, CancellationToken cancellationToken = default)
        {
            StartTransaction(transactionOptions);
            try
            {
                TResult result = await callbackAsync(this, cancellationToken).ConfigureAwait(false);
                await CommitTransactionAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }
            catch
            {
                await AbortTransactionAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }

        public void Dispose() => inTransaction = false;
    }
}
