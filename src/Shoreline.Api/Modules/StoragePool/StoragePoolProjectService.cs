using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Shoreline.Api.Infrastructure;

namespace Shoreline.Api.Modules.StoragePool;

public sealed class StoragePoolProjectService
{
    private readonly MongoStore store;
    private readonly StoragePoolSourceService sources;
    private readonly StoragePoolTransferEngine engine;
    private readonly StoragePoolTransferService transfers;

    public StoragePoolProjectService(
        MongoStore store,
        StoragePoolSourceService sources,
        StoragePoolTransferEngine engine,
        StoragePoolTransferService transfers)
    {
        this.store = store;
        this.sources = sources;
        this.engine = engine;
        this.transfers = transfers;
    }

    private IMongoCollection<BsonDocument> Projects => store.Collection("project");
    private IMongoCollection<BsonDocument> Sources => store.Collection(StoragePoolConstants.SourceCollection);
    private IMongoCollection<BsonDocument> TransferRows => store.Collection(StoragePoolConstants.TransferCollection);

    public async Task<BsonDocument> MigrateAsync(string projectId, JsonElement data, CancellationToken ct)
    {
        var project = await ProjectAsync(projectId, ct).ConfigureAwait(false);
        RequireUnlocked(project);
        if (StoragePoolBson.ObjectId(project, "csid") is not null)
            throw new ApiError("StoragePoolNotAllowed", 5, "项目已位于存储来源中", 409);
        var sourceId = RequiredObjectId(data, "source_id");
        await RequireEnabledSourceAsync(sourceId, ct).ConfigureAwait(false);
        await EnsureNoConflictingTransferAsync(project["_id"].AsObjectId, sourceId,
            StoragePoolConstants.DirectionIn, null, ct).ConfigureAwait(false);
        var transfer = await engine.PrepareAsync(project["_id"].AsObjectId, sourceId,
            StoragePoolConstants.DirectionIn, null, ct).ConfigureAwait(false);
        MaybeDispatch(transfer);
        return StoragePoolTransferView.ToApi(transfer, project, await SourceAsync(sourceId, ct).ConfigureAwait(false), null);
    }

    public async Task<BsonDocument> RestoreAsync(string projectId, JsonElement data, CancellationToken ct)
    {
        _ = data;
        var project = await ProjectAsync(projectId, ct).ConfigureAwait(false);
        RequireUnlocked(project);
        var sourceId = StoragePoolBson.ObjectId(project, "csid")
            ?? throw new ApiError("StoragePoolNotAllowed", 5, "项目不在存储来源中", 409);
        await RequireEnabledSourceAsync(sourceId, ct).ConfigureAwait(false);
        await EnsureNoConflictingTransferAsync(project["_id"].AsObjectId, sourceId,
            StoragePoolConstants.DirectionOut, null, ct).ConfigureAwait(false);
        var transfer = await engine.PrepareAsync(project["_id"].AsObjectId, sourceId,
            StoragePoolConstants.DirectionOut, null, ct).ConfigureAwait(false);
        MaybeDispatch(transfer);
        return StoragePoolTransferView.ToApi(transfer, project, await SourceAsync(sourceId, ct).ConfigureAwait(false), null);
    }

    public async Task<BsonDocument> MoveAsync(string projectId, JsonElement data, CancellationToken ct)
    {
        var project = await ProjectAsync(projectId, ct).ConfigureAwait(false);
        RequireUnlocked(project);
        var current = StoragePoolBson.ObjectId(project, "csid");
        var targetText = StoragePoolJson.Has(data, "target_source_id")
            ? StoragePoolJson.OptionalString(data, "target_source_id")?.Trim() ?? ""
            : "";
        if (targetText.Length == 0 || string.Equals(targetText, "default", StringComparison.OrdinalIgnoreCase))
        {
            if (current is null) throw new ApiError("StoragePoolNotAllowed", 5, "项目已位于默认存储", 409);
            await RequireEnabledSourceAsync(current.Value, ct).ConfigureAwait(false);
            await EnsureNoConflictingTransferAsync(project["_id"].AsObjectId, current.Value,
                StoragePoolConstants.DirectionOut, null, ct).ConfigureAwait(false);
            var outbound = await engine.PrepareAsync(project["_id"].AsObjectId, current.Value,
                StoragePoolConstants.DirectionOut, null, ct).ConfigureAwait(false);
            MaybeDispatch(outbound);
            return StoragePoolTransferView.ToApi(outbound, project,
                await SourceAsync(current.Value, ct).ConfigureAwait(false), null);
        }
        if (!ObjectId.TryParse(targetText, out var targetId))
            throw ApiError.Field("target_source_id", "目标存储来源不存在");
        if (current == targetId)
            throw new ApiError("StoragePoolNotAllowed", 5, "目标存储来源与当前位置相同", 409);
        var target = await SourceAsync(targetId, ct).ConfigureAwait(false);
        if (!StoragePoolBson.Bool(target, "e", true))
            throw new ApiError("StoragePoolNotAllowed", 5, "目标存储来源已停用", 409);
        if (current is not null) await RequireEnabledSourceAsync(current.Value, ct).ConfigureAwait(false);
        var direction = current is null ? StoragePoolConstants.DirectionIn : StoragePoolConstants.DirectionMove;
        var origin = current ?? targetId;
        await EnsureNoConflictingTransferAsync(project["_id"].AsObjectId, origin, direction,
            current is null ? null : targetId, ct).ConfigureAwait(false);
        var transfer = await engine.PrepareAsync(project["_id"].AsObjectId, origin, direction,
            current is null ? null : targetId, ct).ConfigureAwait(false);
        MaybeDispatch(transfer);
        return StoragePoolTransferView.ToApi(transfer, project,
            await SourceAsync(origin, ct).ConfigureAwait(false), current is null ? null : target);
    }

    public async Task<BsonDocument> LockAsync(string projectId, JsonElement data, CancellationToken ct)
    {
        var project = await ProjectAsync(projectId, ct).ConfigureAwait(false);
        var locked = StoragePoolJson.Has(data, "locked") ? StoragePoolJson.RequiredBoolean(data, "locked") : true;
        if (locked && await transfers.HasActiveAsync(project["_id"].AsObjectId, ct).ConfigureAwait(false))
            throw new ApiError("StoragePoolNotAllowed", 5, "项目有进行中的迁移，不能锁定", 409);
        await Projects.UpdateOneAsync(new BsonDocument("_id", project["_id"]),
            new BsonDocument("$set", new BsonDocument("splk", locked)), cancellationToken: ct).ConfigureAwait(false);
        project["splk"] = locked;
        var source = StoragePoolBson.ObjectId(project, "csid") is { } sourceId
            ? await SourceAsync(sourceId, ct).ConfigureAwait(false)
            : null;
        return ProjectView(project, source);
    }

    public async Task<BsonDocument> StatsAsync(CancellationToken ct)
    {
        var sourceCount = await Sources.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct)
            .ConfigureAwait(false);
        var enabled = await Sources.CountDocumentsAsync(new BsonDocument("e", true), cancellationToken: ct)
            .ConfigureAwait(false);
        // The list pins the environment-configured default source on top, so the
        // headline counters must agree with what the console renders. The default
        // row is always enabled.
        if (sources.HasDefaultSource)
        {
            sourceCount++;
            enabled++;
        }
        var migrated = await Projects.CountDocumentsAsync(new BsonDocument("csid", new BsonDocument("$ne", BsonNull.Value)),
            cancellationToken: ct).ConfigureAwait(false);
        var active = await TransferRows.CountDocumentsAsync(new BsonDocument
        {
            ["st"] = new BsonDocument("$in", new BsonArray
                { StoragePoolConstants.Pending, StoragePoolConstants.Copying, StoragePoolConstants.Verified, StoragePoolConstants.Switched }),
        }, cancellationToken: ct).ConfigureAwait(false);
        return new BsonDocument
        {
            ["sources"] = sourceCount,
            ["enabled_sources"] = enabled,
            ["migrated_projects"] = migrated,
            ["active_transfers"] = active,
        };
    }

    public async Task<BsonDocument> ReconcileUsageAsync(CancellationToken ct)
    {
        var (updatedProjects, updatedFiles, updatedOutputs) =
            await engine.ReconcileUsageFromTransfersAsync(ct).ConfigureAwait(false);
        var usage = await UsageAsync(ct).ConfigureAwait(false);
        return new BsonDocument
        {
            ["updated_projects"] = updatedProjects,
            ["updated_files"] = updatedFiles,
            ["updated_outputs"] = updatedOutputs,
            ["usage"] = usage,
        };
    }

    public async Task<BsonDocument> UsageAsync(CancellationToken ct)
    {
        var sourceRows = await Sources.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(ct).ConfigureAwait(false);
        var sourceNames = sourceRows.Where(row => row.TryGetValue("_id", out _))
            .ToDictionary(row => row["_id"].AsObjectId, row => StoragePoolBson.String(row, "n"));

        // Aggregate live file & output accounting per project so mixed legacy/new project.fs
        // caches never undercount outputs or resamples.
        var filesCollection = store.Collection("file");
        var outputsCollection = store.Collection("output");

        var fileStatsByProject = new Dictionary<ObjectId, (long OriginBytes, long CoverBytes, long ResampleBytes, int ZeroDerivedFiles)>();
        var filePipeline = new[]
        {
            new BsonDocument("$match", new BsonDocument
            {
                ["ac"] = true,
                ["t"] = new BsonDocument("$ne", 1),
            }),
            new BsonDocument("$group", new BsonDocument
            {
                ["_id"] = "$p",
                ["fs_kb"] = new BsonDocument("$sum", new BsonDocument("$ifNull", new BsonArray { "$fs", 0 })),
                ["cover"] = new BsonDocument("$sum", new BsonDocument("$ifNull", new BsonArray { "$cover_bytes", 0 })),
                ["resample"] = new BsonDocument("$sum", new BsonDocument("$ifNull", new BsonArray { "$resample_bytes", 0 })),
                ["zero_derived"] = new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$and", new BsonArray
                    {
                        new BsonDocument("$lte", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$cover_bytes", 0 }), 0 }),
                        new BsonDocument("$lte", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$resample_bytes", 0 }), 0 }),
                    }),
                    1,
                    0,
                })),
            }),
        };
        using (var cursor = await filesCollection.AggregateAsync<BsonDocument>(filePipeline, cancellationToken: ct).ConfigureAwait(false))
        {
            while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
            {
                foreach (var row in cursor.Current)
                {
                    if (StoragePoolBson.ObjectId(row, "_id") is not { } pid) continue;
                    fileStatsByProject[pid] = (
                        StoragePoolBson.Long(row, "fs_kb") * 1024,
                        StoragePoolBson.Long(row, "cover"),
                        StoragePoolBson.Long(row, "resample"),
                        StoragePoolBson.Int(row, "zero_derived"));
                }
            }
        }

        var outputStatsByProject = new Dictionary<ObjectId, (long OutputBytes, int ZeroSizeOutputs)>();
        var outputPipeline = new[]
        {
            new BsonDocument("$match", new BsonDocument("file_name", new BsonDocument("$gt", ""))),
            new BsonDocument("$group", new BsonDocument
            {
                ["_id"] = "$p",
                ["sb"] = new BsonDocument("$sum", new BsonDocument("$ifNull", new BsonArray { "$sb", 0 })),
                ["zero_sb"] = new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray
                {
                    new BsonDocument("$lte", new BsonArray { new BsonDocument("$ifNull", new BsonArray { "$sb", 0 }), 0 }),
                    1,
                    0,
                })),
            }),
        };
        using (var cursor = await outputsCollection.AggregateAsync<BsonDocument>(outputPipeline, cancellationToken: ct).ConfigureAwait(false))
        {
            while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
            {
                foreach (var row in cursor.Current)
                {
                    if (StoragePoolBson.ObjectId(row, "_id") is not { } pid) continue;
                    outputStatsByProject[pid] = (
                        StoragePoolBson.Long(row, "sb"),
                        StoragePoolBson.Int(row, "zero_sb"));
                }
            }
        }

        // Latest completed transfer copied_bytes per project, for cross-checking against real bucket size.
        var latestTransferredByProject = new Dictionary<ObjectId, (long CopiedBytes, DateTime Time)>();
        using (var tCursor = await TransferRows.Find(new BsonDocument("st", StoragePoolConstants.Done))
                   .Project(new BsonDocument { ["p"] = 1, ["cb"] = 1, ["ft"] = 1, ["ct"] = 1 })
                   .ToCursorAsync(ct).ConfigureAwait(false))
        {
            while (await tCursor.MoveNextAsync(ct).ConfigureAwait(false))
            {
                foreach (var row in tCursor.Current)
                {
                    if (StoragePoolBson.ObjectId(row, "p") is not { } pid) continue;
                    var ts = StoragePoolBson.Date(row, "ft")
                             ?? StoragePoolBson.Date(row, "ct")
                             ?? DateTime.MinValue;
                    var cb = StoragePoolBson.Long(row, "cb");
                    if (!latestTransferredByProject.TryGetValue(pid, out var existing) || ts >= existing.Time)
                        latestTransferredByProject[pid] = (cb, ts);
                }
            }
        }

        var bySource = new Dictionary<string, (long Bytes, long OriginBytes, long CoverBytes, long ResampleBytes, long OutputBytes, long TransferredBytes, int Projects)>(StringComparer.Ordinal);
        var top = new List<(ObjectId Id, string Name, long Bytes)>();
        long projects = 0, totalBytes = 0, originBytes = 0, coverBytes = 0, resampleBytes = 0, outputBytes = 0;
        long pendingProjects = 0, pendingBytes = 0, migratedProjects = 0, unaccountedProjects = 0;
        using (var cursor = await Projects.Find(FilterDefinition<BsonDocument>.Empty).ToCursorAsync(ct)
                   .ConfigureAwait(false))
        {
            while (await cursor.MoveNextAsync(ct).ConfigureAwait(false))
            {
                foreach (var project in cursor.Current)
                {
                    projects++;
                    var pid = project["_id"].AsObjectId;
                    long projOrigin, projCover, projResample, projOutput;
                    bool unaccounted = false;

                    if (fileStatsByProject.TryGetValue(pid, out var fStats))
                    {
                        projOrigin = fStats.OriginBytes;
                        projCover = fStats.CoverBytes;
                        projResample = fStats.ResampleBytes;
                        if (fStats.ZeroDerivedFiles > 0) unaccounted = true;
                    }
                    else
                    {
                        // Fallback for synthetic/test projects without file rows.
                        var fsBytes = StoragePoolBson.Long(project, "fs") * 1024;
                        projCover = StoragePoolBson.Long(project, "cover_bytes");
                        projResample = StoragePoolBson.Long(project, "resample_bytes");
                        var projOb = StoragePoolBson.Long(project, "ob");
                        projOrigin = Math.Max(0, fsBytes - projCover - projResample - projOb);
                        if (projOrigin == 0 && fsBytes > 0 && projCover == 0 && projResample == 0 && projOb == 0)
                            projOrigin = fsBytes;
                    }

                    if (outputStatsByProject.TryGetValue(pid, out var oStats))
                    {
                        projOutput = oStats.OutputBytes;
                        if (oStats.ZeroSizeOutputs > 0) unaccounted = true;
                    }
                    else
                    {
                        projOutput = StoragePoolBson.Long(project, "ob");
                    }

                    var projTotal = projOrigin + projCover + projResample + projOutput;
                    if (projTotal == 0)
                    {
                        var fallbackFs = StoragePoolBson.Long(project, "fs") * 1024;
                        if (fallbackFs > 0)
                        {
                            projOrigin = fallbackFs;
                            projTotal = fallbackFs;
                        }
                    }

                    if (unaccounted) unaccountedProjects++;
                    originBytes += projOrigin;
                    coverBytes += projCover;
                    resampleBytes += projResample;
                    outputBytes += projOutput;
                    totalBytes += projTotal;

                    var sourceId = StoragePoolBson.ObjectId(project, "csid");
                    var key = sourceId?.ToString() ?? "";
                    var projTransferred = sourceId is not null && latestTransferredByProject.TryGetValue(pid, out var tr)
                        ? tr.CopiedBytes
                        : 0;
                    bySource.TryGetValue(key, out var current);
                    bySource[key] = (
                        current.Bytes + projTotal,
                        current.OriginBytes + projOrigin,
                        current.CoverBytes + projCover,
                        current.ResampleBytes + projResample,
                        current.OutputBytes + projOutput,
                        current.TransferredBytes + projTransferred,
                        current.Projects + 1);

                    if (sourceId is null)
                    {
                        if (projTotal > 0)
                        {
                            pendingProjects++;
                            pendingBytes += projTotal;
                        }
                    }
                    else
                    {
                        migratedProjects++;
                    }
                    if (projTotal > 0)
                        top.Add((pid, StoragePoolBson.String(project, "n"), projTotal));
                }
            }
        }
        var sourceArray = new BsonArray(bySource.Select(pair => new BsonDocument
        {
            ["source_id"] = pair.Key.Length == 0 ? BsonNull.Value : (BsonValue)pair.Key,
            ["name"] = pair.Key.Length == 0 ? "" : sourceNames.GetValueOrDefault(ObjectId.Parse(pair.Key), ""),
            ["bytes"] = pair.Value.Bytes,
            ["origin_bytes"] = pair.Value.OriginBytes,
            ["cover_bytes"] = pair.Value.CoverBytes,
            ["resample_bytes"] = pair.Value.ResampleBytes,
            ["output_bytes"] = pair.Value.OutputBytes,
            ["transferred_bytes"] = pair.Value.TransferredBytes,
            ["projects"] = pair.Value.Projects,
        }).OrderByDescending(row => row["bytes"].ToInt64()).Select(row => (BsonValue)row));
        var topArray = new BsonArray(top.OrderByDescending(item => item.Bytes).Take(10).Select(item => (BsonValue)new BsonDocument
        {
            ["id"] = item.Id,
            ["name"] = item.Name,
            ["bytes"] = item.Bytes,
        }));
        return new BsonDocument
        {
            ["total"] = new BsonDocument
            {
                ["projects"] = projects,
                ["bytes"] = totalBytes,
                ["origin_bytes"] = originBytes,
                ["cover_bytes"] = coverBytes,
                ["resample_bytes"] = resampleBytes,
                ["output_bytes"] = outputBytes,
                ["unaccounted_projects"] = unaccountedProjects,
            },
            ["pending"] = new BsonDocument
            {
                ["projects"] = pendingProjects,
                ["bytes"] = pendingBytes,
            },
            ["migrated_projects"] = migratedProjects,
            ["by_source"] = sourceArray,
            ["top_projects"] = topArray,
        };
    }

    private async Task EnsureNoConflictingTransferAsync(ObjectId projectId, ObjectId sourceId, int direction,
        ObjectId? targetId, CancellationToken ct)
    {
        var activeFilter = new BsonDocument
        {
            ["p"] = projectId,
            ["st"] = new BsonDocument { ["$gte"] = 0, ["$lt"] = 4 },
        };
        var active = await TransferRows.Find(activeFilter).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (active is null) return;
        if (StoragePoolBson.ObjectId(active, "s") == sourceId &&
            StoragePoolBson.Int(active, "dir") == direction &&
            StoragePoolBson.ObjectId(active, "ts") == targetId)
            return;
        throw new ApiError("StoragePoolTransferInProgress", 7, "项目已有进行中的迁移任务", 409);
    }

    private async Task<BsonDocument> ProjectAsync(string id, CancellationToken ct)
    {
        if (!ObjectId.TryParse(id, out var key))
            throw new ApiError("ProjectNotExistError", 1001, "项目不存在", 404);
        return await Projects.Find(new BsonDocument("_id", key)).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw new ApiError("ProjectNotExistError", 1001, "项目不存在", 404);
    }

    private static void RequireUnlocked(BsonDocument project)
    {
        if (StoragePoolBson.Bool(project, "splk"))
            throw new ApiError("StoragePoolNotAllowed", 5, "项目存储位置已锁定", 409);
    }

    private async Task RequireEnabledSourceAsync(ObjectId sourceId, CancellationToken ct)
    {
        var source = await SourceAsync(sourceId, ct).ConfigureAwait(false);
        if (!StoragePoolBson.Bool(source, "e", true))
            throw new ApiError("StoragePoolNotAllowed", 5, "存储来源已停用", 409);
    }

    private async Task<BsonDocument> SourceAsync(ObjectId id, CancellationToken ct) =>
        await Sources.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(ct).ConfigureAwait(false)
        ?? throw StoragePoolSourceService.Missing();

    private static ObjectId RequiredObjectId(JsonElement data, string field)
    {
        var value = StoragePoolJson.RequiredString(data, field, 64);
        if (!ObjectId.TryParse(value, out var parsed)) throw ApiError.Field(field, "格式不正确");
        return parsed;
    }

    private void MaybeDispatch(BsonDocument transfer)
    {
        var active = StoragePoolBson.Int(transfer, "st") is
            StoragePoolConstants.Pending or StoragePoolConstants.Copying or
            StoragePoolConstants.Verified or StoragePoolConstants.Switched;
        if (active && transfer.TryGetValue("_id", out var id) && id.IsObjectId)
            transfers.Dispatch(id.AsObjectId);
    }

    private static BsonDocument ProjectView(BsonDocument project, BsonDocument? source) => new()
    {
        ["id"] = project["_id"].ToString(),
        ["name"] = StoragePoolBson.String(project, "n"),
        ["storage_source_id"] = StoragePoolBson.ObjectId(project, "csid") is { } csid
            ? (BsonValue)csid.ToString()
            : BsonNull.Value,
        ["storage_source_switched_time"] = StoragePoolBson.Iso(project, "csw"),
        ["storage_pool_locked"] = StoragePoolBson.Bool(project, "splk"),
        ["file_size"] = StoragePoolBson.Long(project, "fs"),
        ["cover_bytes"] = StoragePoolBson.Long(project, "cover_bytes"),
        ["resample_bytes"] = StoragePoolBson.Long(project, "resample_bytes"),
        ["output_bytes"] = StoragePoolBson.Long(project, "ob"),
        ["source"] = source is null
            ? BsonNull.Value
            : new BsonDocument
            {
                ["id"] = source["_id"].ToString(),
                ["name"] = StoragePoolBson.String(source, "n"),
            },
    };
}
