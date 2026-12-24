using System.Reflection;
using Microsoft.Data.Sqlite;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Search;

namespace AscNet.Common.Database.Sqlite;

internal sealed class SqliteAsyncCursor<T> : IAsyncCursor<T>
{
    private readonly IReadOnlyList<T> items;
    private int state; // 0 = initial, 1 = current yielded, 2 = exhausted

    internal SqliteAsyncCursor(IReadOnlyList<T> items)
    {
        this.items = items;
    }

    public IEnumerable<T> Current => state == 1 ? items : Array.Empty<T>();

    public bool MoveNext(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state != 0)
        {
            state = 2;
            return false;
        }
        if (items.Count == 0)
        {
            state = 2;
            return false;
        }
        state = 1;
        return true;
    }

    public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MoveNext(cancellationToken));

    public void Dispose()
    {
        state = 2;
    }
}

public sealed class SqliteMongoCollection<TDocument> : MongoCollectionBase<TDocument>
{
    private static readonly ConstructorInfo WriteErrorCtor = typeof(WriteError).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic,
        null,
        [typeof(ServerErrorCategory), typeof(int), typeof(string), typeof(BsonDocument)],
        null)!;

    private static readonly ConstructorInfo BulkWriteUpsertCtor = typeof(BulkWriteUpsert).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
        null,
        [typeof(int), typeof(BsonValue)],
        null)!;

    private static BulkWriteUpsert CreateBulkWriteUpsert(int index, BsonValue id) =>
        (BulkWriteUpsert)BulkWriteUpsertCtor.Invoke([index, id]);

    private readonly SqliteMongoDatabase database;
    private readonly CollectionNamespace collectionNamespace;
    private readonly MongoCollectionSettings settings;
    private readonly IBsonSerializer<TDocument> documentSerializer;
    private readonly SqliteMongoIndexManager indexManager;

    internal SqliteMongoCollection(SqliteMongoDatabase database, string collectionName, MongoCollectionSettings? settings)
    {
        this.database = database;
        collectionNamespace = new CollectionNamespace(database.DatabaseNamespace, collectionName);
        this.settings = settings ?? new MongoCollectionSettings();
        documentSerializer = BsonSerializer.SerializerRegistry.GetSerializer<TDocument>();
        indexManager = new SqliteMongoIndexManager(this);
    }

    public override CollectionNamespace CollectionNamespace => collectionNamespace;
    public override IMongoDatabase Database => database;
    public override IBsonSerializer<TDocument> DocumentSerializer => documentSerializer;
    public override IMongoIndexManager<TDocument> Indexes => indexManager;
    public override IMongoSearchIndexManager SearchIndexes => throw new NotSupportedException("Search indexes are not supported on the SQLite backend.");
    public override MongoCollectionSettings Settings => settings;

    private string CollectionName => collectionNamespace.CollectionName;
    private string TableIdent => SqliteMongoDatabase.QuoteIdent(SqliteMongoDatabase.TableNameForCollection(CollectionName));

    private static MongoWriteException DuplicateKeyWriteException(string message)
    {
        WriteError writeError = (WriteError)WriteErrorCtor.Invoke([ServerErrorCategory.DuplicateKey, 11000, message, new BsonDocument()]);
        return new MongoWriteException(SqliteMongoClient.SharedConnectionId, writeError, null, null);
    }

    private static MongoCommandException CommandException(int code, string message, BsonDocument? command = null)
    {
        BsonDocument result = new()
        {
            { "ok", 0.0 },
            { "code", code },
            { "errmsg", message }
        };
        return new MongoCommandException(SqliteMongoClient.SharedConnectionId, message, command ?? new BsonDocument(), result);
    }

    private BsonDocument SerializeToBsonDocument(TDocument document, bool assignIdIfMissing)
    {
        if (document is BsonDocument bsonDoc)
        {
            BsonDocument cloned = (BsonDocument)bsonDoc.DeepClone();
            if (assignIdIfMissing && (!cloned.Contains("_id") || cloned["_id"] == ObjectId.Empty))
                cloned["_id"] = ObjectId.GenerateNewId();
            return cloned;
        }

        if (assignIdIfMissing && documentSerializer is IBsonIdProvider idProvider)
        {
            if (!idProvider.GetDocumentId(document, out object? id, out _, out IIdGenerator? idGen) || id is null || (id is ObjectId oid && oid == ObjectId.Empty))
            {
                object? generated = idGen?.GenerateId(this, document) ?? ObjectId.GenerateNewId();
                if (generated is not null)
                    idProvider.SetDocumentId(document, generated);
            }
        }

        using MemoryStream ms = new();
        using (BsonBinaryWriter writer = new(ms))
        {
            documentSerializer.Serialize(BsonSerializationContext.CreateRoot(writer), document);
        }
        ms.Position = 0;
        using BsonBinaryReader reader = new(ms);
        BsonDocument doc = BsonSerializer.Deserialize<BsonDocument>(reader);
        if (assignIdIfMissing && (!doc.Contains("_id") || doc["_id"] == ObjectId.Empty))
            doc["_id"] = ObjectId.GenerateNewId();
        return doc;
    }

    private static byte[] SerializeBsonBytes(BsonDocument doc)
    {
        using MemoryStream ms = new();
        using (BsonBinaryWriter writer = new(ms))
        {
            BsonSerializer.Serialize(writer, doc);
        }
        return ms.ToArray();
    }

    private static byte[] SerializeIdKey(BsonValue id) => SerializeBsonBytes(new BsonDocument("_id", id));

    private static TOut Deserialize<TOut>(BsonDocument doc, IBsonSerializer<TOut> serializer)
    {
        if (typeof(TOut) == typeof(BsonDocument))
            return (TOut)(object)doc;

        byte[] bytes = SerializeBsonBytes(doc);
        using MemoryStream ms = new(bytes);
        using BsonBinaryReader reader = new(ms);
        return serializer.Deserialize(BsonDeserializationContext.CreateRoot(reader));
    }

    private List<(byte[] IdBytes, BsonDocument Doc)> LoadMatchingDocsLocked(BsonDocument? filterDoc)
    {
        if (!database.CollectionExistsLocked(CollectionName))
            return [];

        if (filterDoc is not null && filterDoc.ElementCount == 1 && filterDoc.TryGetValue("_id", out BsonValue? idFilter)
            && (idFilter is not BsonDocument d || !d.Elements.Any(e => e.Name.StartsWith('$'))))
        {
            byte[] keyBytes = SerializeIdKey(idFilter);
            using SqliteCommand cmd = database.Connection.CreateCommand();
            cmd.CommandText = $"SELECT doc_id, doc FROM {TableIdent} WHERE doc_id = @id LIMIT 1;";
            cmd.Parameters.AddWithValue("@id", keyBytes);
            using SqliteDataReader reader = cmd.ExecuteReader();
            if (reader.Read())
                return [((byte[])reader[0], BsonSerializer.Deserialize<BsonDocument>((byte[])reader[1]))];
            return [];
        }

        List<(byte[] IdBytes, BsonDocument Doc)> results = new();
        using SqliteCommand scan = database.Connection.CreateCommand();
        scan.CommandText = $"SELECT doc_id, doc FROM {TableIdent};";
        using SqliteDataReader scanReader = scan.ExecuteReader();
        while (scanReader.Read())
        {
            byte[] idBytes = (byte[])scanReader[0];
            BsonDocument doc = BsonSerializer.Deserialize<BsonDocument>((byte[])scanReader[1]);
            if (BsonQueryEngine.Matches(doc, filterDoc))
                results.Add((idBytes, doc));
        }
        return results;
    }

    private List<BsonDocument> LoadAllDocsLocked()
    {
        if (!database.CollectionExistsLocked(CollectionName))
            return [];

        List<BsonDocument> results = new();
        using SqliteCommand cmd = database.Connection.CreateCommand();
        cmd.CommandText = $"SELECT doc FROM {TableIdent};";
        using SqliteDataReader reader = cmd.ExecuteReader();
        while (reader.Read())
            results.Add(BsonSerializer.Deserialize<BsonDocument>((byte[])reader[0]));
        return results;
    }

    private void ValidateUniqueIndexesLocked(BsonDocument candidate, byte[]? replacingIdBytes, List<StoredIndexDef> indexes, List<BsonDocument>? cachedAllDocs)
    {
        foreach (StoredIndexDef index in indexes)
        {
            if (!index.Unique || index.Name == "_id_")
                continue;
            if (index.PartialFilterExpression is not null && !BsonQueryEngine.Matches(candidate, index.PartialFilterExpression))
                continue;

            List<BsonDocument> candidateKeys = BsonQueryEngine.ExtractIndexKeys(candidate, index.Keys);
            if (index.Sparse && candidateKeys.All(k => k.Elements.All(e => e.Value.IsBsonNull)))
                continue;

            cachedAllDocs ??= LoadAllDocsLocked();
            foreach (BsonDocument existing in cachedAllDocs)
            {
                if (replacingIdBytes is not null && existing.TryGetValue("_id", out BsonValue? eid) && SerializeIdKey(eid).SequenceEqual(replacingIdBytes))
                    continue;
                if (index.PartialFilterExpression is not null && !BsonQueryEngine.Matches(existing, index.PartialFilterExpression))
                    continue;

                List<BsonDocument> existingKeys = BsonQueryEngine.ExtractIndexKeys(existing, index.Keys);
                if (index.Sparse && existingKeys.All(k => k.Elements.All(e => e.Value.IsBsonNull)))
                    continue;

                foreach (BsonDocument ck in candidateKeys)
                {
                    if (index.Sparse && ck.Elements.All(e => e.Value.IsBsonNull))
                        continue;
                    foreach (BsonDocument ek in existingKeys)
                    {
                        if (BsonQueryEngine.ValuesEqual(ck, ek))
                            throw DuplicateKeyWriteException($"E11000 duplicate key error collection: {collectionNamespace.FullName} index: {index.Name}");
                    }
                }
            }
        }
    }

    private void InsertDocLocked(BsonDocument doc, List<StoredIndexDef> indexes, ref List<BsonDocument>? cachedAllDocs)
    {
        if (!doc.Contains("_id") || doc["_id"] == ObjectId.Empty)
            doc["_id"] = ObjectId.GenerateNewId();

        byte[] idBytes = SerializeIdKey(doc["_id"]);
        using (SqliteCommand check = database.Connection.CreateCommand())
        {
            check.CommandText = $"SELECT 1 FROM {TableIdent} WHERE doc_id = @id LIMIT 1;";
            check.Parameters.AddWithValue("@id", idBytes);
            if (check.ExecuteScalar() is not null)
                throw DuplicateKeyWriteException($"E11000 duplicate key error collection: {collectionNamespace.FullName} index: _id_");
        }

        ValidateUniqueIndexesLocked(doc, null, indexes, cachedAllDocs);

        using SqliteCommand ins = database.Connection.CreateCommand();
        ins.CommandText = $"INSERT INTO {TableIdent} (doc_id, doc) VALUES (@id, @doc);";
        ins.Parameters.AddWithValue("@id", idBytes);
        ins.Parameters.AddWithValue("@doc", SerializeBsonBytes(doc));
        ins.ExecuteNonQuery();
        cachedAllDocs?.Add(doc);
    }

    private void UpsertOrReplaceDocLocked(byte[] existingIdBytes, BsonDocument updatedDoc, List<StoredIndexDef> indexes, ref List<BsonDocument>? cachedAllDocs)
    {
        ValidateUniqueIndexesLocked(updatedDoc, existingIdBytes, indexes, cachedAllDocs);
        byte[] newIdBytes = SerializeIdKey(updatedDoc["_id"]);
        using SqliteCommand cmd = database.Connection.CreateCommand();
        if (existingIdBytes.SequenceEqual(newIdBytes))
        {
            cmd.CommandText = $"UPDATE {TableIdent} SET doc = @doc WHERE doc_id = @id;";
            cmd.Parameters.AddWithValue("@id", existingIdBytes);
            cmd.Parameters.AddWithValue("@doc", SerializeBsonBytes(updatedDoc));
            cmd.ExecuteNonQuery();
        }
        else
        {
            cmd.CommandText = $"DELETE FROM {TableIdent} WHERE doc_id = @oldId; INSERT INTO {TableIdent} (doc_id, doc) VALUES (@newId, @doc);";
            cmd.Parameters.AddWithValue("@oldId", existingIdBytes);
            cmd.Parameters.AddWithValue("@newId", newIdBytes);
            cmd.Parameters.AddWithValue("@doc", SerializeBsonBytes(updatedDoc));
            cmd.ExecuteNonQuery();
        }
        cachedAllDocs = null;
    }

    private static BsonDocument ExtractUpsertSeedFromFilter(BsonDocument? filterDoc)
    {
        BsonDocument seed = new();
        if (filterDoc is null)
            return seed;
        foreach (BsonElement el in filterDoc)
        {
            if (el.Name.StartsWith('$'))
            {
                if (el.Name == "$and" && el.Value is BsonArray arr)
                {
                    foreach (BsonValue item in arr)
                    {
                        if (item is BsonDocument sub)
                        {
                            BsonDocument subSeed = ExtractUpsertSeedFromFilter(sub);
                            foreach (BsonElement se in subSeed)
                                seed[se.Name] = se.Value.DeepClone();
                        }
                    }
                }
                continue;
            }

            if (el.Value is BsonDocument opDoc && opDoc.Elements.Any(e => e.Name.StartsWith('$')))
            {
                if (opDoc.TryGetValue("$eq", out BsonValue? eqVal))
                    ApplyDottedField(seed, el.Name, eqVal.DeepClone());
            }
            else
            {
                ApplyDottedField(seed, el.Name, el.Value.DeepClone());
            }
        }
        return seed;
    }

    private static void ApplyDottedField(BsonDocument target, string path, BsonValue value)
    {
        string[] parts = path.Split('.');
        BsonDocument cur = target;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!cur.TryGetValue(parts[i], out BsonValue? next) || next is not BsonDocument nextDoc)
            {
                nextDoc = new BsonDocument();
                cur[parts[i]] = nextDoc;
            }
            cur = nextDoc;
        }
        cur[parts[^1]] = value;
    }

    private BsonDocument? RenderFilter(FilterDefinition<TDocument>? filter) =>
        filter?.Render(documentSerializer, BsonSerializer.SerializerRegistry);

    private BsonDocument RenderUpdate(UpdateDefinition<TDocument> update)
    {
        BsonValue rendered = update.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        return rendered.AsBsonDocument;
    }

    public override IAsyncCursor<TProjection> FindSync<TProjection>(
        FilterDefinition<TDocument> filter,
        FindOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindAsync(filter, options, cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<TProjection> FindSync<TProjection>(
        IClientSessionHandle session,
        FilterDefinition<TDocument> filter,
        FindOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindAsync(filter, options, cancellationToken).GetAwaiter().GetResult();

    public override Task<IAsyncCursor<TProjection>> FindAsync<TProjection>(
        IClientSessionHandle session,
        FilterDefinition<TDocument> filter,
        FindOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindAsync(filter, options, cancellationToken);

    public override Task<IAsyncCursor<TProjection>> FindAsync<TProjection>(
        FilterDefinition<TDocument> filter,
        FindOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new FindOptions<TDocument, TProjection>();
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        BsonDocument? sortDoc = options.Sort?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        RenderedProjectionDefinition<TProjection>? renderedProj = options.Projection?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        BsonDocument? projDoc = renderedProj?.Document;
        IBsonSerializer<TProjection> outSerializer = renderedProj?.ProjectionSerializer
            ?? BsonSerializer.SerializerRegistry.GetSerializer<TProjection>();

        List<TProjection> results = new();
        lock (database.SyncRoot)
        {
            List<BsonDocument> matched = LoadMatchingDocsLocked(filterDoc).Select(pair => pair.Doc).ToList();
            if (sortDoc is not null && sortDoc.ElementCount > 0)
                matched.Sort((a, b) => BsonQueryEngine.CompareDocs(a, b, sortDoc));

            IEnumerable<BsonDocument> window = matched;
            if (options.Skip is int skip and > 0)
                window = window.Skip(skip);
            if (options.Limit is int limit and > 0)
                window = window.Take(limit);

            foreach (BsonDocument doc in window)
            {
                BsonDocument finalDoc = projDoc is not null ? BsonQueryEngine.ApplyProjection(doc, projDoc) : doc;
                results.Add(Deserialize(finalDoc, outSerializer));
            }
        }
        return Task.FromResult<IAsyncCursor<TProjection>>(new SqliteAsyncCursor<TProjection>(results));
    }

    [Obsolete("Use CountDocuments instead.")]
    public override long Count(FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocuments(filter, options, cancellationToken);

    [Obsolete("Use CountDocumentsAsync instead.")]
    public override Task<long> CountAsync(FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocumentsAsync(filter, options, cancellationToken);

    public override long CountDocuments(FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocumentsAsync(filter, options, cancellationToken).GetAwaiter().GetResult();

    public override long CountDocuments(IClientSessionHandle session, FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocuments(filter, options, cancellationToken);

    public override Task<long> CountDocumentsAsync(FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default)
    {
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        lock (database.SyncRoot)
        {
            long count = LoadMatchingDocsLocked(filterDoc).Count;
            if (options?.Skip is long skip and > 0)
                count = Math.Max(0, count - skip);
            if (options?.Limit is long limit and > 0)
                count = Math.Min(count, limit);
            return Task.FromResult(count);
        }
    }

    public override Task<long> CountDocumentsAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, CountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocumentsAsync(filter, options, cancellationToken);

    public override IAsyncCursor<TField> Distinct<TField>(
        FieldDefinition<TDocument, TField> field,
        FilterDefinition<TDocument> filter,
        DistinctOptions? options = null,
        CancellationToken cancellationToken = default) =>
        DistinctAsync(field, filter, options, cancellationToken).GetAwaiter().GetResult();

    public override Task<IAsyncCursor<TField>> DistinctAsync<TField>(
        FieldDefinition<TDocument, TField> field,
        FilterDefinition<TDocument> filter,
        DistinctOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        RenderedFieldDefinition<TField> renderedField = field.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        string fieldName = renderedField.FieldName;
        IBsonSerializer<TField> fieldSerializer = renderedField.FieldSerializer;

        List<BsonValue> distinctValues = new();
        lock (database.SyncRoot)
        {
            foreach ((_, BsonDocument doc) in LoadMatchingDocsLocked(filterDoc))
            {
                List<BsonValue> vals = BsonQueryEngine.ResolveFieldValues(doc, fieldName, out bool existed);
                if (!existed) continue;
                foreach (BsonValue v in vals)
                {
                    IEnumerable<BsonValue> items = v is BsonArray arr ? arr : [v];
                    foreach (BsonValue item in items)
                    {
                        if (!distinctValues.Any(d => BsonQueryEngine.ValuesEqual(d, item)))
                            distinctValues.Add(item);
                    }
                }
            }
        }

        List<TField> output = new(distinctValues.Count);
        foreach (BsonValue bv in distinctValues)
        {
            byte[] wrapped = SerializeBsonBytes(new BsonDocument("v", bv));
            using MemoryStream ms = new(wrapped);
            using BsonBinaryReader reader = new(ms);
            reader.ReadStartDocument();
            reader.ReadName();
            output.Add(fieldSerializer.Deserialize(BsonDeserializationContext.CreateRoot(reader)));
        }
        return Task.FromResult<IAsyncCursor<TField>>(new SqliteAsyncCursor<TField>(output));
    }

    public override TProjection FindOneAndUpdate<TProjection>(
        FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> update,
        FindOneAndUpdateOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindOneAndUpdateAsync(filter, update, options, cancellationToken).GetAwaiter().GetResult();

    public override TProjection FindOneAndUpdate<TProjection>(
        IClientSessionHandle session,
        FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> update,
        FindOneAndUpdateOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindOneAndUpdate(filter, update, options, cancellationToken);

    public override Task<TProjection> FindOneAndUpdateAsync<TProjection>(
        IClientSessionHandle session,
        FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> update,
        FindOneAndUpdateOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindOneAndUpdateAsync(filter, update, options, cancellationToken);

    public override Task<TProjection> FindOneAndUpdateAsync<TProjection>(
        FilterDefinition<TDocument> filter,
        UpdateDefinition<TDocument> update,
        FindOneAndUpdateOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new FindOneAndUpdateOptions<TDocument, TProjection>();
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        BsonDocument updateDoc = RenderUpdate(update);
        BsonDocument? sortDoc = options.Sort?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        RenderedProjectionDefinition<TProjection>? renderedProj = options.Projection?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        IBsonSerializer<TProjection> outSerializer = renderedProj?.ProjectionSerializer
            ?? BsonSerializer.SerializerRegistry.GetSerializer<TProjection>();

        lock (database.SyncRoot)
        {
            database.EnsureCollectionTableLocked(CollectionName);
            List<StoredIndexDef> indexes = database.LoadIndexesLocked(CollectionName);
            List<BsonDocument>? cachedAll = null;

            using SqliteTransaction tx = database.Connection.BeginTransaction();
            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
            if (sortDoc is not null && sortDoc.ElementCount > 0 && matches.Count > 1)
                matches.Sort((a, b) => BsonQueryEngine.CompareDocs(a.Doc, b.Doc, sortDoc));

            BsonDocument? returnDoc = null;
            if (matches.Count > 0)
            {
                (byte[] idBytes, BsonDocument target) = matches[0];
                BsonDocument before = (BsonDocument)target.DeepClone();
                BsonQueryEngine.ApplyUpdate(target, updateDoc, isInsert: false);
                UpsertOrReplaceDocLocked(idBytes, target, indexes, ref cachedAll);
                returnDoc = options.ReturnDocument == ReturnDocument.After ? target : before;
            }
            else if (options.IsUpsert)
            {
                BsonDocument inserted = ExtractUpsertSeedFromFilter(filterDoc);
                BsonQueryEngine.ApplyUpdate(inserted, updateDoc, isInsert: true);
                InsertDocLocked(inserted, indexes, ref cachedAll);
                if (options.ReturnDocument == ReturnDocument.After)
                    returnDoc = inserted;
            }
            tx.Commit();

            if (returnDoc is null)
                return Task.FromResult(default(TProjection)!);

            if (renderedProj?.Document is not null)
                returnDoc = BsonQueryEngine.ApplyProjection(returnDoc, renderedProj.Document);
            return Task.FromResult(Deserialize(returnDoc, outSerializer));
        }
    }

    public override TProjection FindOneAndReplace<TProjection>(
        FilterDefinition<TDocument> filter,
        TDocument replacement,
        FindOneAndReplaceOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindOneAndReplaceAsync(filter, replacement, options, cancellationToken).GetAwaiter().GetResult();

    public override Task<TProjection> FindOneAndReplaceAsync<TProjection>(
        FilterDefinition<TDocument> filter,
        TDocument replacement,
        FindOneAndReplaceOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new FindOneAndReplaceOptions<TDocument, TProjection>();
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        BsonDocument? sortDoc = options.Sort?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        RenderedProjectionDefinition<TProjection>? renderedProj = options.Projection?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        IBsonSerializer<TProjection> outSerializer = renderedProj?.ProjectionSerializer
            ?? BsonSerializer.SerializerRegistry.GetSerializer<TProjection>();

        lock (database.SyncRoot)
        {
            database.EnsureCollectionTableLocked(CollectionName);
            List<StoredIndexDef> indexes = database.LoadIndexesLocked(CollectionName);
            List<BsonDocument>? cachedAll = null;

            using SqliteTransaction tx = database.Connection.BeginTransaction();
            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
            if (sortDoc is not null && sortDoc.ElementCount > 0 && matches.Count > 1)
                matches.Sort((a, b) => BsonQueryEngine.CompareDocs(a.Doc, b.Doc, sortDoc));

            BsonDocument? returnDoc = null;
            if (matches.Count > 0)
            {
                (byte[] idBytes, BsonDocument before) = matches[0];
                BsonDocument repDoc = SerializeToBsonDocument(replacement, assignIdIfMissing: false);
                if (!repDoc.Contains("_id") || repDoc["_id"] == ObjectId.Empty)
                    repDoc["_id"] = before["_id"].DeepClone();
                UpsertOrReplaceDocLocked(idBytes, repDoc, indexes, ref cachedAll);
                returnDoc = options.ReturnDocument == ReturnDocument.After ? repDoc : before;
            }
            else if (options.IsUpsert)
            {
                BsonDocument repDoc = SerializeToBsonDocument(replacement, assignIdIfMissing: true);
                InsertDocLocked(repDoc, indexes, ref cachedAll);
                if (options.ReturnDocument == ReturnDocument.After)
                    returnDoc = repDoc;
            }
            tx.Commit();

            if (returnDoc is null)
                return Task.FromResult(default(TProjection)!);

            if (renderedProj?.Document is not null)
                returnDoc = BsonQueryEngine.ApplyProjection(returnDoc, renderedProj.Document);
            return Task.FromResult(Deserialize(returnDoc, outSerializer));
        }
    }

    public override TProjection FindOneAndDelete<TProjection>(
        FilterDefinition<TDocument> filter,
        FindOneAndDeleteOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default) =>
        FindOneAndDeleteAsync(filter, options, cancellationToken).GetAwaiter().GetResult();

    public override Task<TProjection> FindOneAndDeleteAsync<TProjection>(
        FilterDefinition<TDocument> filter,
        FindOneAndDeleteOptions<TDocument, TProjection>? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new FindOneAndDeleteOptions<TDocument, TProjection>();
        BsonDocument filterDoc = RenderFilter(filter) ?? new BsonDocument();
        BsonDocument? sortDoc = options.Sort?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        RenderedProjectionDefinition<TProjection>? renderedProj = options.Projection?.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        IBsonSerializer<TProjection> outSerializer = renderedProj?.ProjectionSerializer
            ?? BsonSerializer.SerializerRegistry.GetSerializer<TProjection>();

        lock (database.SyncRoot)
        {
            if (!database.CollectionExistsLocked(CollectionName))
                return Task.FromResult(default(TProjection)!);

            using SqliteTransaction tx = database.Connection.BeginTransaction();
            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
            if (matches.Count == 0)
            {
                tx.Commit();
                return Task.FromResult(default(TProjection)!);
            }
            if (sortDoc is not null && sortDoc.ElementCount > 0 && matches.Count > 1)
                matches.Sort((a, b) => BsonQueryEngine.CompareDocs(a.Doc, b.Doc, sortDoc));

            (byte[] idBytes, BsonDocument target) = matches[0];
            using SqliteCommand del = database.Connection.CreateCommand();
            del.CommandText = $"DELETE FROM {TableIdent} WHERE doc_id = @id;";
            del.Parameters.AddWithValue("@id", idBytes);
            del.ExecuteNonQuery();
            tx.Commit();

            if (renderedProj?.Document is not null)
                target = BsonQueryEngine.ApplyProjection(target, renderedProj.Document);
            return Task.FromResult(Deserialize(target, outSerializer));
        }
    }

    public override BulkWriteResult<TDocument> BulkWrite(
        IEnumerable<WriteModel<TDocument>> requests,
        BulkWriteOptions? options = null,
        CancellationToken cancellationToken = default) =>
        BulkWriteAsync(requests, options, cancellationToken).GetAwaiter().GetResult();

    public override BulkWriteResult<TDocument> BulkWrite(
        IClientSessionHandle session,
        IEnumerable<WriteModel<TDocument>> requests,
        BulkWriteOptions? options = null,
        CancellationToken cancellationToken = default) =>
        BulkWrite(requests, options, cancellationToken);

    public override Task<BulkWriteResult<TDocument>> BulkWriteAsync(
        IClientSessionHandle session,
        IEnumerable<WriteModel<TDocument>> requests,
        BulkWriteOptions? options = null,
        CancellationToken cancellationToken = default) =>
        BulkWriteAsync(requests, options, cancellationToken);

    public override Task<BulkWriteResult<TDocument>> BulkWriteAsync(
        IEnumerable<WriteModel<TDocument>> requests,
        BulkWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        List<WriteModel<TDocument>> requestList = requests.ToList();
        long inserted = 0, matched = 0, modified = 0, deleted = 0;
        List<BulkWriteUpsert> upserts = new();

        lock (database.SyncRoot)
        {
            database.EnsureCollectionTableLocked(CollectionName);
            List<StoredIndexDef> indexes = database.LoadIndexesLocked(CollectionName);
            List<BsonDocument>? cachedAll = null;

            using SqliteTransaction tx = database.Connection.BeginTransaction();
            for (int index = 0; index < requestList.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteModel<TDocument> model = requestList[index];
                switch (model)
                {
                    case InsertOneModel<TDocument> ins:
                        {
                            BsonDocument doc = SerializeToBsonDocument(ins.Document, assignIdIfMissing: true);
                            InsertDocLocked(doc, indexes, ref cachedAll);
                            inserted++;
                            break;
                        }
                    case ReplaceOneModel<TDocument> rep:
                        {
                            BsonDocument filterDoc = RenderFilter(rep.Filter) ?? new BsonDocument();
                            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
                            if (matches.Count > 0)
                            {
                                (byte[] existingIdBytes, BsonDocument existingDoc) = matches[0];
                                BsonDocument repDoc = SerializeToBsonDocument(rep.Replacement, assignIdIfMissing: false);
                                if (!repDoc.Contains("_id") || repDoc["_id"] == ObjectId.Empty)
                                    repDoc["_id"] = existingDoc["_id"].DeepClone();
                                UpsertOrReplaceDocLocked(existingIdBytes, repDoc, indexes, ref cachedAll);
                                matched++;
                                modified++;
                            }
                            else if (rep.IsUpsert)
                            {
                                BsonDocument repDoc = SerializeToBsonDocument(rep.Replacement, assignIdIfMissing: true);
                                InsertDocLocked(repDoc, indexes, ref cachedAll);
                                upserts.Add(CreateBulkWriteUpsert(index, repDoc["_id"]));
                            }
                            break;
                        }
                    case UpdateOneModel<TDocument> u1:
                        {
                            BsonDocument filterDoc = RenderFilter(u1.Filter) ?? new BsonDocument();
                            BsonDocument updateDoc = RenderUpdate(u1.Update);
                            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
                            if (matches.Count > 0)
                            {
                                (byte[] idBytes, BsonDocument doc) = matches[0];
                                BsonQueryEngine.ApplyUpdate(doc, updateDoc, isInsert: false);
                                UpsertOrReplaceDocLocked(idBytes, doc, indexes, ref cachedAll);
                                matched++;
                                modified++;
                            }
                            else if (u1.IsUpsert)
                            {
                                BsonDocument doc = ExtractUpsertSeedFromFilter(filterDoc);
                                BsonQueryEngine.ApplyUpdate(doc, updateDoc, isInsert: true);
                                InsertDocLocked(doc, indexes, ref cachedAll);
                                upserts.Add(CreateBulkWriteUpsert(index, doc["_id"]));
                            }
                            break;
                        }
                    case UpdateManyModel<TDocument> um:
                        {
                            BsonDocument filterDoc = RenderFilter(um.Filter) ?? new BsonDocument();
                            BsonDocument updateDoc = RenderUpdate(um.Update);
                            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
                            if (matches.Count > 0)
                            {
                                foreach ((byte[] idBytes, BsonDocument doc) in matches)
                                {
                                    BsonQueryEngine.ApplyUpdate(doc, updateDoc, isInsert: false);
                                    UpsertOrReplaceDocLocked(idBytes, doc, indexes, ref cachedAll);
                                    matched++;
                                    modified++;
                                }
                            }
                            else if (um.IsUpsert)
                            {
                                BsonDocument doc = ExtractUpsertSeedFromFilter(filterDoc);
                                BsonQueryEngine.ApplyUpdate(doc, updateDoc, isInsert: true);
                                InsertDocLocked(doc, indexes, ref cachedAll);
                                upserts.Add(CreateBulkWriteUpsert(index, doc["_id"]));
                            }
                            break;
                        }
                    case DeleteOneModel<TDocument> d1:
                        {
                            BsonDocument filterDoc = RenderFilter(d1.Filter) ?? new BsonDocument();
                            List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
                            if (matches.Count > 0)
                            {
                                using SqliteCommand del = database.Connection.CreateCommand();
                                del.CommandText = $"DELETE FROM {TableIdent} WHERE doc_id = @id;";
                                del.Parameters.AddWithValue("@id", matches[0].IdBytes);
                                del.ExecuteNonQuery();
                                deleted++;
                                cachedAll = null;
                            }
                            break;
                        }
                    case DeleteManyModel<TDocument> dm:
                        {
                            BsonDocument filterDoc = RenderFilter(dm.Filter) ?? new BsonDocument();
                            if (filterDoc.ElementCount == 0)
                            {
                                using SqliteCommand delAll = database.Connection.CreateCommand();
                                delAll.CommandText = $"DELETE FROM {TableIdent};";
                                deleted += delAll.ExecuteNonQuery();
                                cachedAll = null;
                            }
                            else
                            {
                                List<(byte[] IdBytes, BsonDocument Doc)> matches = LoadMatchingDocsLocked(filterDoc);
                                foreach ((byte[] idBytes, _) in matches)
                                {
                                    using SqliteCommand del = database.Connection.CreateCommand();
                                    del.CommandText = $"DELETE FROM {TableIdent} WHERE doc_id = @id;";
                                    del.Parameters.AddWithValue("@id", idBytes);
                                    del.ExecuteNonQuery();
                                    deleted++;
                                }
                                if (matches.Count > 0)
                                    cachedAll = null;
                            }
                            break;
                        }
                }
            }
            tx.Commit();
        }

        return Task.FromResult<BulkWriteResult<TDocument>>(
            new BulkWriteResult<TDocument>.Acknowledged(
                requestList.Count,
                matched,
                deleted,
                inserted,
                modified,
                requestList,
                upserts));
    }

    public override IAsyncCursor<TResult> Aggregate<TResult>(
        PipelineDefinition<TDocument, TResult> pipeline,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        AggregateAsync(pipeline, options, cancellationToken).GetAwaiter().GetResult();

    public override IAsyncCursor<TResult> Aggregate<TResult>(
        IClientSessionHandle session,
        PipelineDefinition<TDocument, TResult> pipeline,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Aggregate(pipeline, options, cancellationToken);

    public override Task<IAsyncCursor<TResult>> AggregateAsync<TResult>(
        IClientSessionHandle session,
        PipelineDefinition<TDocument, TResult> pipeline,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default) =>
        AggregateAsync(pipeline, options, cancellationToken);

    public override Task<IAsyncCursor<TResult>> AggregateAsync<TResult>(
        PipelineDefinition<TDocument, TResult> pipeline,
        AggregateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        RenderedPipelineDefinition<TResult> rendered = pipeline.Render(documentSerializer, BsonSerializer.SerializerRegistry);
        List<BsonDocument> docs;
        lock (database.SyncRoot)
        {
            docs = LoadAllDocsLocked();
        }

        foreach (BsonDocument stage in rendered.Documents)
        {
            if (stage.TryGetValue("$match", out BsonValue? matchVal) && matchVal is BsonDocument matchDoc)
            {
                docs = docs.Where(d => BsonQueryEngine.Matches(d, matchDoc)).ToList();
            }
            else if (stage.TryGetValue("$sort", out BsonValue? sortVal) && sortVal is BsonDocument sortDoc)
            {
                docs.Sort((a, b) => BsonQueryEngine.CompareDocs(a, b, sortDoc));
            }
            else if (stage.TryGetValue("$skip", out BsonValue? skipVal))
            {
                docs = docs.Skip(skipVal.ToInt32()).ToList();
            }
            else if (stage.TryGetValue("$limit", out BsonValue? limitVal))
            {
                docs = docs.Take(limitVal.ToInt32()).ToList();
            }
            else if (stage.TryGetValue("$project", out BsonValue? projVal) && projVal is BsonDocument projDoc)
            {
                docs = docs.Select(d => BsonQueryEngine.ApplyProjection(d, projDoc)).ToList();
            }
            else if (stage.TryGetValue("$group", out BsonValue? grpVal) && grpVal is BsonDocument grpDoc)
            {
                if (grpDoc.Contains("n") && grpDoc["n"] is BsonDocument sumDoc && sumDoc.Contains("$sum"))
                {
                    docs = docs.Count == 0 ? [] : [new BsonDocument { { "_id", 1 }, { "n", (long)docs.Count } }];
                }
            }
        }

        List<TResult> output = new(docs.Count);
        foreach (BsonDocument d in docs)
            output.Add(Deserialize(d, rendered.OutputSerializer));
        return Task.FromResult<IAsyncCursor<TResult>>(new SqliteAsyncCursor<TResult>(output));
    }

    [Obsolete("Use AggregateAsync instead.")]
    public override Task<IAsyncCursor<TResult>> MapReduceAsync<TResult>(
        BsonJavaScript map,
        BsonJavaScript reduce,
        MapReduceOptions<TDocument, TResult>? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("MapReduce is not supported on the SQLite backend.");

    public override IFilteredMongoCollection<TDerivedDocument> OfType<TDerivedDocument>() =>
        throw new NotSupportedException("OfType is not supported on the SQLite backend.");

    public override IMongoCollection<TDocument> WithReadConcern(ReadConcern readConcern) => this;
    public override IMongoCollection<TDocument> WithReadPreference(ReadPreference readPreference) => this;
    public override IMongoCollection<TDocument> WithWriteConcern(WriteConcern writeConcern) => this;

    public override long EstimatedDocumentCount(EstimatedDocumentCountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocuments(FilterDefinition<TDocument>.Empty, null, cancellationToken);

    public override Task<long> EstimatedDocumentCountAsync(EstimatedDocumentCountOptions? options = null, CancellationToken cancellationToken = default) =>
        CountDocumentsAsync(FilterDefinition<TDocument>.Empty, null, cancellationToken);

    public override void InsertOne(TDocument document, InsertOneOptions? options = null, CancellationToken cancellationToken = default) =>
        BulkWrite([new InsertOneModel<TDocument>(document)], null, cancellationToken);

    public override void InsertOne(IClientSessionHandle session, TDocument document, InsertOneOptions? options = null, CancellationToken cancellationToken = default) =>
        InsertOne(document, options, cancellationToken);

    [Obsolete("Use the InsertOneAsync overload with InsertOneOptions instead.")]
    public override Task InsertOneAsync(TDocument document, CancellationToken cancellationToken = default) =>
        BulkWriteAsync([new InsertOneModel<TDocument>(document)], null, cancellationToken);

    public override Task InsertOneAsync(TDocument document, InsertOneOptions? options = null, CancellationToken cancellationToken = default) =>
        BulkWriteAsync([new InsertOneModel<TDocument>(document)], null, cancellationToken);

    public override Task InsertOneAsync(IClientSessionHandle session, TDocument document, InsertOneOptions? options = null, CancellationToken cancellationToken = default) =>
        InsertOneAsync(document, options, cancellationToken);

    public override void InsertMany(IEnumerable<TDocument> documents, InsertManyOptions? options = null, CancellationToken cancellationToken = default) =>
        BulkWrite(documents.Select(d => new InsertOneModel<TDocument>(d)), null, cancellationToken);

    public override void InsertMany(IClientSessionHandle session, IEnumerable<TDocument> documents, InsertManyOptions? options = null, CancellationToken cancellationToken = default) =>
        InsertMany(documents, options, cancellationToken);

    public override Task InsertManyAsync(IEnumerable<TDocument> documents, InsertManyOptions? options = null, CancellationToken cancellationToken = default) =>
        BulkWriteAsync(documents.Select(d => new InsertOneModel<TDocument>(d)), null, cancellationToken);

    public override Task InsertManyAsync(IClientSessionHandle session, IEnumerable<TDocument> documents, InsertManyOptions? options = null, CancellationToken cancellationToken = default) =>
        InsertManyAsync(documents, options, cancellationToken);

    private static ReplaceOneResult ToReplaceResult(BulkWriteResult<TDocument> r) =>
        new ReplaceOneResult.Acknowledged(r.MatchedCount, r.ModifiedCount, r.Upserts.FirstOrDefault()?.Id);

    private static UpdateResult ToUpdateResult(BulkWriteResult<TDocument> r) =>
        new UpdateResult.Acknowledged(r.MatchedCount, r.ModifiedCount, r.Upserts.FirstOrDefault()?.Id);

    private static DeleteResult ToDeleteResult(BulkWriteResult<TDocument> r) =>
        new DeleteResult.Acknowledged(r.DeletedCount);

    public override ReplaceOneResult ReplaceOne(FilterDefinition<TDocument> filter, TDocument replacement, ReplaceOptions? options = null, CancellationToken cancellationToken = default) =>
        ToReplaceResult(BulkWrite([new ReplaceOneModel<TDocument>(filter, replacement) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken));

    [Obsolete("Use ReplaceOne with ReplaceOptions instead.")]
    public override ReplaceOneResult ReplaceOne(FilterDefinition<TDocument> filter, TDocument replacement, UpdateOptions? options, CancellationToken cancellationToken = default) =>
        ToReplaceResult(BulkWrite([new ReplaceOneModel<TDocument>(filter, replacement) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken));

    public override ReplaceOneResult ReplaceOne(IClientSessionHandle session, FilterDefinition<TDocument> filter, TDocument replacement, ReplaceOptions? options = null, CancellationToken cancellationToken = default) =>
        ReplaceOne(filter, replacement, options, cancellationToken);

    [Obsolete("Use ReplaceOne with ReplaceOptions instead.")]
    public override ReplaceOneResult ReplaceOne(IClientSessionHandle session, FilterDefinition<TDocument> filter, TDocument replacement, UpdateOptions? options, CancellationToken cancellationToken = default) =>
        ReplaceOne(filter, replacement, options, cancellationToken);

    public override async Task<ReplaceOneResult> ReplaceOneAsync(FilterDefinition<TDocument> filter, TDocument replacement, ReplaceOptions? options = null, CancellationToken cancellationToken = default) =>
        ToReplaceResult(await BulkWriteAsync([new ReplaceOneModel<TDocument>(filter, replacement) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken).ConfigureAwait(false));

    [Obsolete("Use ReplaceOneAsync with ReplaceOptions instead.")]
    public override async Task<ReplaceOneResult> ReplaceOneAsync(FilterDefinition<TDocument> filter, TDocument replacement, UpdateOptions? options, CancellationToken cancellationToken = default) =>
        ToReplaceResult(await BulkWriteAsync([new ReplaceOneModel<TDocument>(filter, replacement) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken).ConfigureAwait(false));

    public override Task<ReplaceOneResult> ReplaceOneAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, TDocument replacement, ReplaceOptions? options = null, CancellationToken cancellationToken = default) =>
        ReplaceOneAsync(filter, replacement, options, cancellationToken);

    [Obsolete("Use ReplaceOneAsync with ReplaceOptions instead.")]
    public override Task<ReplaceOneResult> ReplaceOneAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, TDocument replacement, UpdateOptions? options, CancellationToken cancellationToken = default) =>
        ReplaceOneAsync(filter, replacement, options, cancellationToken);

    public override UpdateResult UpdateOne(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        ToUpdateResult(BulkWrite([new UpdateOneModel<TDocument>(filter, update) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken));

    public override UpdateResult UpdateOne(IClientSessionHandle session, FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        UpdateOne(filter, update, options, cancellationToken);

    public override async Task<UpdateResult> UpdateOneAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        ToUpdateResult(await BulkWriteAsync([new UpdateOneModel<TDocument>(filter, update) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken).ConfigureAwait(false));

    public override Task<UpdateResult> UpdateOneAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        UpdateOneAsync(filter, update, options, cancellationToken);

    public override UpdateResult UpdateMany(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        ToUpdateResult(BulkWrite([new UpdateManyModel<TDocument>(filter, update) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken));

    public override UpdateResult UpdateMany(IClientSessionHandle session, FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        UpdateMany(filter, update, options, cancellationToken);

    public override async Task<UpdateResult> UpdateManyAsync(FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        ToUpdateResult(await BulkWriteAsync([new UpdateManyModel<TDocument>(filter, update) { IsUpsert = options?.IsUpsert ?? false }], null, cancellationToken).ConfigureAwait(false));

    public override Task<UpdateResult> UpdateManyAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, UpdateDefinition<TDocument> update, UpdateOptions? options = null, CancellationToken cancellationToken = default) =>
        UpdateManyAsync(filter, update, options, cancellationToken);

    public override DeleteResult DeleteOne(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default) =>
        ToDeleteResult(BulkWrite([new DeleteOneModel<TDocument>(filter)], null, cancellationToken));

    public override DeleteResult DeleteOne(FilterDefinition<TDocument> filter, DeleteOptions? options, CancellationToken cancellationToken = default) =>
        DeleteOne(filter, cancellationToken);

    public override DeleteResult DeleteOne(IClientSessionHandle session, FilterDefinition<TDocument> filter, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
        DeleteOne(filter, cancellationToken);

    public override async Task<DeleteResult> DeleteOneAsync(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default) =>
        ToDeleteResult(await BulkWriteAsync([new DeleteOneModel<TDocument>(filter)], null, cancellationToken).ConfigureAwait(false));

    public override Task<DeleteResult> DeleteOneAsync(FilterDefinition<TDocument> filter, DeleteOptions? options, CancellationToken cancellationToken = default) =>
        DeleteOneAsync(filter, cancellationToken);

    public override Task<DeleteResult> DeleteOneAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
        DeleteOneAsync(filter, cancellationToken);

    public override DeleteResult DeleteMany(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default) =>
        ToDeleteResult(BulkWrite([new DeleteManyModel<TDocument>(filter)], null, cancellationToken));

    public override DeleteResult DeleteMany(FilterDefinition<TDocument> filter, DeleteOptions? options, CancellationToken cancellationToken = default) =>
        DeleteMany(filter, cancellationToken);

    public override DeleteResult DeleteMany(IClientSessionHandle session, FilterDefinition<TDocument> filter, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
        DeleteMany(filter, cancellationToken);

    public override async Task<DeleteResult> DeleteManyAsync(FilterDefinition<TDocument> filter, CancellationToken cancellationToken = default) =>
        ToDeleteResult(await BulkWriteAsync([new DeleteManyModel<TDocument>(filter)], null, cancellationToken).ConfigureAwait(false));

    public override Task<DeleteResult> DeleteManyAsync(FilterDefinition<TDocument> filter, DeleteOptions? options, CancellationToken cancellationToken = default) =>
        DeleteManyAsync(filter, cancellationToken);

    public override Task<DeleteResult> DeleteManyAsync(IClientSessionHandle session, FilterDefinition<TDocument> filter, DeleteOptions? options = null, CancellationToken cancellationToken = default) =>
        DeleteManyAsync(filter, cancellationToken);

    private sealed class SqliteMongoIndexManager : MongoIndexManagerBase<TDocument>
    {
        private readonly SqliteMongoCollection<TDocument> owner;

        public SqliteMongoIndexManager(SqliteMongoCollection<TDocument> owner)
        {
            this.owner = owner;
        }

        public override CollectionNamespace CollectionNamespace => owner.CollectionNamespace;
        public override IBsonSerializer<TDocument> DocumentSerializer => owner.DocumentSerializer;
        public override MongoCollectionSettings Settings => owner.Settings;

        private static string DeriveIndexName(BsonDocument keys) =>
            string.Join("_", keys.Elements.Select(e => $"{e.Name}_{e.Value}"));

        public override string CreateOne(CreateIndexModel<TDocument> model, CreateOneIndexOptions? options = null, CancellationToken cancellationToken = default) =>
            CreateMany([model], null, cancellationToken).First();

        public override string CreateOne(IClientSessionHandle session, CreateIndexModel<TDocument> model, CreateOneIndexOptions? options = null, CancellationToken cancellationToken = default) =>
            CreateMany([model], null, cancellationToken).First();

        public override Task<string> CreateOneAsync(CreateIndexModel<TDocument> model, CreateOneIndexOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateMany([model], null, cancellationToken).First());

        public override Task<string> CreateOneAsync(IClientSessionHandle session, CreateIndexModel<TDocument> model, CreateOneIndexOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateMany([model], null, cancellationToken).First());

        public override IEnumerable<string> CreateMany(
            IEnumerable<CreateIndexModel<TDocument>> models,
            CancellationToken cancellationToken = default) =>
            CreateManyAsync(models, null, cancellationToken).GetAwaiter().GetResult();

        public override IEnumerable<string> CreateMany(
            IEnumerable<CreateIndexModel<TDocument>> models,
            CreateManyIndexesOptions? options = null,
            CancellationToken cancellationToken = default) =>
            CreateManyAsync(models, options, cancellationToken).GetAwaiter().GetResult();

        public override Task<IEnumerable<string>> CreateManyAsync(
            IEnumerable<CreateIndexModel<TDocument>> models,
            CancellationToken cancellationToken = default) =>
            CreateManyAsync(models, null, cancellationToken);

        public override IEnumerable<string> CreateMany(
            IClientSessionHandle session,
            IEnumerable<CreateIndexModel<TDocument>> models,
            CreateManyIndexesOptions? options = null,
            CancellationToken cancellationToken = default) =>
            CreateMany(models, options, cancellationToken);

        public override Task<IEnumerable<string>> CreateManyAsync(
            IEnumerable<CreateIndexModel<TDocument>> models,
            CreateManyIndexesOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            List<string> created = new();
            lock (owner.database.SyncRoot)
            {
                owner.database.EnsureCollectionTableLocked(owner.CollectionName);
                List<StoredIndexDef> existingIndexes = owner.database.LoadIndexesLocked(owner.CollectionName);

                using SqliteTransaction tx = owner.database.Connection.BeginTransaction();
                foreach (CreateIndexModel<TDocument> model in models)
                {
                    BsonDocument keysDoc = model.Keys.Render(owner.documentSerializer, BsonSerializer.SerializerRegistry);
                    string name = !string.IsNullOrWhiteSpace(model.Options?.Name) ? model.Options.Name : DeriveIndexName(keysDoc);
                    bool unique = model.Options?.Unique ?? false;
                    bool sparse = model.Options?.Sparse ?? false;
                    BsonDocument? partial = null;
                    if (model.Options is CreateIndexOptions<TDocument> typedOpts && typedOpts.PartialFilterExpression is not null)
                        partial = typedOpts.PartialFilterExpression.Render(owner.documentSerializer, BsonSerializer.SerializerRegistry);

                    StoredIndexDef? existing = existingIndexes.FirstOrDefault(i => i.Name == name);
                    if (existing is not null)
                    {
                        bool sameSpec = BsonQueryEngine.ValuesEqual(existing.Keys, keysDoc)
                            && existing.Unique == unique
                            && existing.Sparse == sparse
                            && ((existing.PartialFilterExpression is null && partial is null)
                                || (existing.PartialFilterExpression is not null && partial is not null && BsonQueryEngine.ValuesEqual(existing.PartialFilterExpression, partial)));
                        if (!sameSpec)
                            throw CommandException(85, $"Index already exists with different options: {name}");
                        created.Add(name);
                        continue;
                    }

                    if (unique)
                    {
                        List<BsonDocument> allDocs = owner.LoadAllDocsLocked();
                        List<(BsonDocument Key, BsonDocument? Partial)> seen = new();
                        foreach (BsonDocument doc in allDocs)
                        {
                            if (partial is not null && !BsonQueryEngine.Matches(doc, partial))
                                continue;
                            List<BsonDocument> docKeys = BsonQueryEngine.ExtractIndexKeys(doc, keysDoc);
                            foreach (BsonDocument k in docKeys)
                            {
                                if (sparse && k.Elements.All(e => e.Value.IsBsonNull))
                                    continue;
                                if (seen.Any(s => BsonQueryEngine.ValuesEqual(s.Key, k)))
                                    throw CommandException(11000, $"E11000 duplicate key error building unique index {name}");
                                seen.Add((k, partial));
                            }
                        }
                    }

                    using SqliteCommand ins = owner.database.Connection.CreateCommand();
                    ins.CommandText = @"
                        INSERT INTO __ascnet_indexes (collection, name, keys_bson, unique_flag, sparse_flag, partial_bson)
                        VALUES (@col, @name, @keys, @uniq, @sparse, @partial);";
                    ins.Parameters.AddWithValue("@col", owner.CollectionName);
                    ins.Parameters.AddWithValue("@name", name);
                    ins.Parameters.AddWithValue("@keys", SerializeBsonBytes(keysDoc));
                    ins.Parameters.AddWithValue("@uniq", unique ? 1 : 0);
                    ins.Parameters.AddWithValue("@sparse", sparse ? 1 : 0);
                    ins.Parameters.AddWithValue("@partial", partial is null ? DBNull.Value : SerializeBsonBytes(partial));
                    ins.ExecuteNonQuery();
                    existingIndexes.Add(new StoredIndexDef(name, keysDoc, unique, sparse, partial));
                    created.Add(name);
                }
                tx.Commit();
            }
            return Task.FromResult<IEnumerable<string>>(created);
        }

        public override Task<IEnumerable<string>> CreateManyAsync(
            IClientSessionHandle session,
            IEnumerable<CreateIndexModel<TDocument>> models,
            CreateManyIndexesOptions? options = null,
            CancellationToken cancellationToken = default) =>
            CreateManyAsync(models, options, cancellationToken);

        public override IAsyncCursor<BsonDocument> List(CancellationToken cancellationToken = default) =>
            ListAsync(cancellationToken).GetAwaiter().GetResult();

        public override Task<IAsyncCursor<BsonDocument>> ListAsync(CancellationToken cancellationToken = default)
        {
            List<BsonDocument> docs = new();
            lock (owner.database.SyncRoot)
            {
                if (owner.database.CollectionExistsLocked(owner.CollectionName))
                {
                    foreach (StoredIndexDef idx in owner.database.LoadIndexesLocked(owner.CollectionName))
                    {
                        BsonDocument entry = new()
                        {
                            { "v", 2 },
                            { "key", idx.Keys },
                            { "name", idx.Name }
                        };
                        if (idx.Unique) entry["unique"] = true;
                        if (idx.Sparse) entry["sparse"] = true;
                        if (idx.PartialFilterExpression is not null) entry["partialFilterExpression"] = idx.PartialFilterExpression;
                        docs.Add(entry);
                    }
                }
            }
            return Task.FromResult<IAsyncCursor<BsonDocument>>(new SqliteAsyncCursor<BsonDocument>(docs));
        }

        public override void DropOne(string name, CancellationToken cancellationToken = default) =>
            DropOneAsync(name, cancellationToken).GetAwaiter().GetResult();

        public override Task DropOneAsync(string name, CancellationToken cancellationToken = default)
        {
            lock (owner.database.SyncRoot)
            {
                if (!owner.database.CollectionExistsLocked(owner.CollectionName))
                    throw CommandException(26, $"ns not found {owner.CollectionNamespace.FullName}");
                using SqliteCommand cmd = owner.database.Connection.CreateCommand();
                cmd.CommandText = "DELETE FROM __ascnet_indexes WHERE collection = @col AND name = @name;";
                cmd.Parameters.AddWithValue("@col", owner.CollectionName);
                cmd.Parameters.AddWithValue("@name", name);
                if (cmd.ExecuteNonQuery() == 0)
                    throw CommandException(27, $"index not found with name [{name}]");
            }
            return Task.CompletedTask;
        }

        public override void DropAll(CancellationToken cancellationToken = default) =>
            DropAllAsync(cancellationToken).GetAwaiter().GetResult();

        public override Task DropAllAsync(CancellationToken cancellationToken = default)
        {
            lock (owner.database.SyncRoot)
            {
                using SqliteCommand cmd = owner.database.Connection.CreateCommand();
                cmd.CommandText = "DELETE FROM __ascnet_indexes WHERE collection = @col;";
                cmd.Parameters.AddWithValue("@col", owner.CollectionName);
                cmd.ExecuteNonQuery();
            }
            return Task.CompletedTask;
        }
    }
}
