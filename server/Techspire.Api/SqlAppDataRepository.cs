using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Techspire.Api;

public sealed class SqlAppDataRepository(string connectionString)
{
    private static readonly string[] CollectionNames =
    [
        "clients",
        "catalogue",
        "quotations",
        "packages",
        "templates",
        "quoteTemplates",
    ];

    public async Task<AppDataStatus> GetStatusAsync(
        string objectId,
        bool canViewAllQuotes,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EntityType, OwnerId, COUNT_BIG(*)
            FROM dbo.TechspireAppData
            GROUP BY EntityType, OwnerId;
            """;

        var counts = CollectionNames.ToDictionary(name => name, _ => 0, StringComparer.Ordinal);
        var initialized = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            initialized = true;
            var entityType = reader.GetString(0);
            var ownerId = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (counts.ContainsKey(entityType) &&
                (canViewAllQuotes ||
                    entityType is not ("quotations" or "quoteTemplates") ||
                    string.Equals(ownerId, objectId, StringComparison.Ordinal)))
            {
                counts[entityType] += checked((int)reader.GetInt64(2));
            }
        }

        return new AppDataStatus(initialized, counts);
    }

    public async Task<AppDataSnapshot> GetSnapshotAsync(
        string objectId,
        bool canViewAllQuotes,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EntityType, EntityId, OwnerId, DataJson
            FROM dbo.TechspireAppData
            ORDER BY EntityType, EntityId;
            """;

        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["clients"] = new List<JsonElement>(),
            ["catalogue"] = new List<JsonElement>(),
            ["quotations"] = new List<JsonElement>(),
            ["packages"] = new List<JsonElement>(),
            ["templates"] = new List<JsonElement>(),
            ["quoteTemplates"] = new List<JsonElement>(),
            ["settings"] = JsonSerializer.SerializeToElement(new Dictionary<string, string>()),
        };
        var counts = CollectionNames.ToDictionary(name => name, _ => 0, StringComparer.Ordinal);
        var total = 0;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total++;
            var entityType = reader.GetString(0);
            var ownerId = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (!canViewAllQuotes &&
                entityType is "quotations" or "quoteTemplates" &&
                !string.Equals(ownerId, objectId, StringComparison.Ordinal))
            {
                continue;
            }

            using var document = JsonDocument.Parse(reader.GetString(3));
            var item = document.RootElement.Clone();
            if (entityType == "settings")
            {
                data["settings"] = item;
            }
            else if (data.TryGetValue(entityType, out var collection) &&
                collection is List<JsonElement> items)
            {
                items.Add(item);
                counts[entityType]++;
            }
        }

        SortByName(data, "clients");
        SortByName(data, "catalogue");
        SortByCreatedAtDescending(data, "quotations");
        SortByName(data, "packages");
        SortByName(data, "templates");
        SortByName(data, "quoteTemplates");
        return new AppDataSnapshot(total > 0, counts, data);
    }

    public async Task ImportAsync(
        JsonElement snapshot,
        string importerObjectId,
        CancellationToken cancellationToken)
    {
        if (snapshot.ValueKind != JsonValueKind.Object)
        {
            throw new AppDataValidationException("The import must contain an app data object.");
        }

        var records = new List<AppDataRecord>();
        foreach (var collectionName in CollectionNames)
        {
            if (!snapshot.TryGetProperty(collectionName, out var collection) ||
                collection.ValueKind != JsonValueKind.Array)
            {
                throw new AppDataValidationException($"The import is missing the {collectionName} collection.");
            }

            if (collection.GetArrayLength() > 10_000)
            {
                throw new AppDataValidationException($"The {collectionName} collection exceeds the import limit.");
            }

            foreach (var item in collection.EnumerateArray())
            {
                var id = GetRecordId(item);
                var normalized = item;
                var ownerId = collectionName is "quotations" or "quoteTemplates"
                    ? importerObjectId
                    : null;

                if (collectionName == "quotations")
                {
                    if (string.IsNullOrWhiteSpace(GetString(item, "number")) ||
                        GetString(item, "number")!.Length > 128)
                    {
                        throw new AppDataValidationException("Every quotation must have a number of at most 128 characters.");
                    }

                    var json = JsonNode.Parse(item.GetRawText())!.AsObject();
                    json["createdById"] = importerObjectId;
                    normalized = JsonSerializer.SerializeToElement(json);
                }

                records.Add(new AppDataRecord(
                    collectionName,
                    id,
                    ownerId,
                    collectionName == "quotations" ? GetString(item, "number") : null,
                    normalized.GetRawText()));
            }
        }

        if (!snapshot.TryGetProperty("settings", out var settings) ||
            settings.ValueKind != JsonValueKind.Object)
        {
            throw new AppDataValidationException("The import is missing valid company settings.");
        }

        records.Add(new AppDataRecord("settings", "default", null, null, settings.GetRawText()));
        EnsureUniqueRecordIds(records);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            await using (var check = new SqlCommand(
                "SELECT COUNT_BIG(*) FROM dbo.TechspireAppData WITH (TABLOCKX, HOLDLOCK);",
                connection,
                transaction))
            {
                if (Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken)) != 0)
                {
                    throw new AppDataConflictException("The shared workspace already contains data. Nothing was imported.");
                }
            }

            foreach (var record in records)
            {
                await InsertAsync(connection, transaction, record, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task SaveCatalogueItemsAsync(
        JsonElement items,
        CancellationToken cancellationToken)
    {
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 10_000)
        {
            throw new AppDataValidationException("Catalogue updates must be an array of at most 10,000 records.");
        }

        var records = items.EnumerateArray()
            .Select(item => new AppDataRecord(
                "catalogue",
                GetRecordId(item),
                null,
                null,
                item.GetRawText()))
            .ToArray();
        EnsureUniqueRecordIds(records);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            foreach (var record in records)
            {
                await using var update = new SqlCommand(
                    """
                    UPDATE dbo.TechspireAppData
                    SET OwnerId = NULL, BusinessKey = NULL, DataJson = @dataJson,
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE EntityType = @entityType AND EntityId = @entityId;
                    """,
                    connection,
                    transaction);
                AddRecordParameters(update, record.EntityType, record.EntityId, null, null, record.DataJson);
                if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    await InsertAsync(connection, transaction, record, cancellationToken);
                }
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task SaveAsync(
        string entityType,
        string id,
        JsonElement item,
        string objectId,
        string displayName,
        bool canManageSharedData,
        bool canManageAllQuotes,
        CancellationToken cancellationToken)
    {
        if (!IsKnownEntity(entityType) || string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            throw new AppDataValidationException("The data type or record ID is invalid.");
        }

        var payloadId = entityType == "settings" ? "default" : GetRecordId(item);
        if (!string.Equals(id, payloadId, StringComparison.Ordinal))
        {
            throw new AppDataValidationException("The route ID must match the record ID.");
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new AppDataValidationException("The record must be a JSON object.");
        }

        if (entityType is "catalogue" or "packages" or "templates" or "settings" && !canManageSharedData)
        {
            throw new AppDataForbiddenException("Only administrators and sales managers can change shared catalogue and settings data.");
        }

        var json = JsonNode.Parse(item.GetRawText())!.AsObject();
        var serialized = json.ToJsonString();
        var ownerId = entityType is "quotations" or "quoteTemplates" ? objectId : null;
        var businessKey = entityType == "quotations" ? GetString(item, "number") : null;
        if (entityType == "quotations" &&
            (string.IsNullOrWhiteSpace(businessKey) || businessKey.Length > 128))
        {
            throw new AppDataValidationException("A quotation must have a number of at most 128 characters.");
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        try
        {
            string? existingOwnerId = null;
            string? existingData = null;
            await using (var find = new SqlCommand(
                """
                SELECT OwnerId, DataJson
                FROM dbo.TechspireAppData WITH (UPDLOCK, HOLDLOCK)
                WHERE EntityType = @entityType AND EntityId = @entityId;
                """,
                connection,
                transaction))
            {
                find.Parameters.AddWithValue("@entityType", entityType);
                find.Parameters.AddWithValue("@entityId", id);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    existingOwnerId = reader.IsDBNull(0) ? null : reader.GetString(0);
                    existingData = reader.GetString(1);
                }
            }

            if (entityType is "quotations" or "quoteTemplates" && existingData is not null)
            {
                if (!canManageAllQuotes &&
                    !string.Equals(existingOwnerId, objectId, StringComparison.Ordinal))
                {
                    throw new AppDataForbiddenException("You can only change records you own.");
                }

                ownerId = existingOwnerId;
                if (entityType == "quotations")
                {
                    using var previous = JsonDocument.Parse(existingData);
                    var previousName = GetString(previous.RootElement, "createdBy");
                    var previousId = GetString(previous.RootElement, "createdById");
                    json["createdBy"] = previousName;
                    json["createdById"] = previousId ?? existingOwnerId;
                }
            }
            else if (entityType is "quotations" or "quoteTemplates")
            {
                if (entityType == "quotations")
                {
                    json["createdById"] = objectId;
                    json["createdBy"] = displayName;
                }
            }

            serialized = json.ToJsonString();
            await using var save = new SqlCommand(
                """
                UPDATE dbo.TechspireAppData
                SET OwnerId = @ownerId, BusinessKey = @businessKey, DataJson = @dataJson,
                    UpdatedAt = SYSUTCDATETIME()
                WHERE EntityType = @entityType AND EntityId = @entityId;
                """,
                connection,
                transaction);
            AddRecordParameters(save, entityType, id, ownerId, businessKey, serialized);
            if (await save.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await InsertAsync(
                    connection,
                    transaction,
                    new AppDataRecord(entityType, id, ownerId, businessKey, serialized),
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<bool> DeleteQuoteTemplateAsync(
        string id,
        string objectId,
        bool canManageAllQuotes,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM dbo.TechspireAppData
            WHERE EntityType = 'quoteTemplates' AND EntityId = @id
                AND (@canManageAll = 1 OR OwnerId = @objectId);
            """;
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@objectId", objectId);
        command.Parameters.AddWithValue("@canManageAll", canManageAllQuotes);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task InsertAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AppDataRecord record,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.TechspireAppData (EntityType, EntityId, OwnerId, BusinessKey, DataJson)
            VALUES (@entityType, @entityId, @ownerId, @businessKey, @dataJson);
            """,
            connection,
            transaction);
        AddRecordParameters(command, record.EntityType, record.EntityId, record.OwnerId, record.BusinessKey, record.DataJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddRecordParameters(
        SqlCommand command,
        string entityType,
        string entityId,
        string? ownerId,
        string? businessKey,
        string dataJson)
    {
        command.Parameters.AddWithValue("@entityType", entityType);
        command.Parameters.AddWithValue("@entityId", entityId);
        command.Parameters.AddWithValue("@ownerId", (object?)ownerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@businessKey", (object?)businessKey ?? DBNull.Value);
        command.Parameters.Add("@dataJson", SqlDbType.NVarChar, -1).Value = dataJson;
    }

    private static string GetRecordId(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()) ||
            id.GetString()!.Length > 128)
        {
            throw new AppDataValidationException("Every record must have a non-empty ID of at most 128 characters.");
        }

        return id.GetString()!;
    }

    private static string? GetString(JsonElement item, string propertyName) =>
        item.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static void SortByName(Dictionary<string, object> data, string collectionName)
    {
        if (data[collectionName] is List<JsonElement> items)
        {
            items.Sort((left, right) => StringComparer.CurrentCultureIgnoreCase.Compare(
                GetString(left, "name"),
                GetString(right, "name")));
        }
    }

    private static void SortByCreatedAtDescending(Dictionary<string, object> data, string collectionName)
    {
        if (data[collectionName] is List<JsonElement> items)
        {
            items.Sort((left, right) => StringComparer.Ordinal.Compare(
                GetString(right, "createdAt"),
                GetString(left, "createdAt")));
        }
    }

    private static void EnsureUniqueRecordIds(IEnumerable<AppDataRecord> records)
    {
        if (records.GroupBy(
                record => $"{record.EntityType}\0{record.EntityId}",
                StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1))
        {
            throw new AppDataValidationException("The import contains duplicate record IDs.");
        }

        if (records.Where(record => record.EntityType == "quotations")
            .Where(record => record.BusinessKey is not null)
            .GroupBy(record => record.BusinessKey, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1))
        {
            throw new AppDataValidationException("The import contains duplicate quotation numbers.");
        }
    }

    private static bool IsKnownEntity(string entityType) =>
        entityType is "clients" or "catalogue" or "quotations" or "packages" or
            "templates" or "quoteTemplates" or "settings";

    private sealed record AppDataRecord(
        string EntityType,
        string EntityId,
        string? OwnerId,
        string? BusinessKey,
        string DataJson);
}

public sealed record AppDataSnapshot(
    bool Initialized,
    IReadOnlyDictionary<string, int> Counts,
    IReadOnlyDictionary<string, object> Data);

public sealed record AppDataStatus(
    bool Initialized,
    IReadOnlyDictionary<string, int> Counts);

public sealed class AppDataValidationException(string message) : Exception(message);

public sealed class AppDataConflictException(string message) : Exception(message);

public sealed class AppDataForbiddenException(string message) : Exception(message);
