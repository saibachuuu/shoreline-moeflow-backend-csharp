using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using Shoreline.Api.Infrastructure;
using Shoreline.Api.Storage;

namespace Shoreline.Api.Features;

public sealed record FileReplaceSlotInput(
    string Op,
    string? FileId,
    string? StagedId,
    string? TargetName);

public sealed record FileReplaceCommitRequest(
    string Version,
    IReadOnlyList<FileReplaceSlotInput> Slots);

public sealed record FileReplaceCommitResult(
    string? SnapshotId,
    int Kept,
    int Replaced,
    int Added,
    int Deleted);

public sealed partial class FileService
{
    private static readonly TimeSpan ReplaceStagingTtl = TimeSpan.FromHours(6);

    public async Task<Dictionary<string, object?>> StageReplaceAsync(
        BsonDocument actor,
        BsonDocument project,
        string filename,
        IFormFile upload,
        string? batchId,
        CancellationToken ct)
    {
        if (!await CanOrderAsync(actor, project, ct))
        {
            throw new ApiError("NoPermissionError", 103, "没有权限");
        }

        EnsureWorking(project);
        var projectId = project["_id"].AsObjectId;
        var actorId = actor["_id"].AsObjectId;

        var parsed = ParseFilename(filename, folder: false);
        if (parsed.Type != TypeImage)
        {
            throw FilenameError("仅支持上传图片文件");
        }

        var saveName = ObjectId.GenerateNewId().ToString() + "." + parsed.Suffix;
        var tempPath = Path.Combine(
            OpenCodeTempDirectory(),
            "moeflow-stage-" + Guid.NewGuid().ToString("N") + "-" + saveName);

        string md5;
        long byteLength;
        (md5, byteLength) = await WriteTempAsync(upload, tempPath, ct);

        await using var storageLease = await LeaseForProjectAsync(project, ct);
        var storage = storageLease?.Backend ?? _storage;
        var objectUploaded = false;
        try
        {
            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             81920,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await storage.PutAsync(
                    FilePrefix + saveName,
                    stream,
                    string.IsNullOrWhiteSpace(upload.ContentType)
                        ? "application/octet-stream"
                        : upload.ContentType,
                    ct);
            }

            objectUploaded = true;

            var now = Now.UtcDateTime;
            var fileSizeKb = (byteLength + 1023) / 1024;
            var stagedId = ObjectId.GenerateNewId();
            var normalizedBatch = string.IsNullOrWhiteSpace(batchId)
                ? ""
                : batchId.Trim()[..Math.Min(batchId.Trim().Length, 64)];

            var document = new BsonDocument
            {
                ["_id"] = stagedId,
                ["p"] = projectId,
                ["u"] = actorId,
                ["b"] = normalizedBatch,
                ["n"] = parsed.Name,
                ["sa"] = saveName,
                ["md"] = md5,
                ["fs"] = new BsonInt64(fileSizeKb),
                ["bytes"] = new BsonInt64(byteLength),
                ["ct"] = new BsonDateTime(now),
                ["exp"] = new BsonDateTime(now.Add(ReplaceStagingTtl)),
            };

            await _replaceStaging.InsertOneAsync(document, cancellationToken: ct);
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["staged_id"] = stagedId.ToString(),
                ["name"] = parsed.Name,
                ["md5"] = md5,
                ["file_size"] = fileSizeKb,
                ["suffix"] = parsed.Suffix,
            };
        }
        catch
        {
            if (objectUploaded)
            {
                await BestEffortDeleteAsync(FilePrefix + saveName, storage);
            }

            throw;
        }
        finally
        {
            TryDeleteTemp(tempPath);
        }
    }

    public async Task DeleteStagedBatchAsync(
        BsonDocument actor,
        BsonDocument project,
        string batchId,
        CancellationToken ct)
    {
        if (!await CanOrderAsync(actor, project, ct))
        {
            throw new ApiError("NoPermissionError", 103, "没有权限");
        }

        var normalizedBatch = batchId.Trim();
        if (normalizedBatch.Length == 0)
        {
            return;
        }

        var projectId = project["_id"].AsObjectId;
        var actorId = actor["_id"].AsObjectId;
        var filter = Builders<BsonDocument>.Filter.Eq("p", projectId)
                     & Builders<BsonDocument>.Filter.Eq("u", actorId)
                     & Builders<BsonDocument>.Filter.Eq("b", normalizedBatch);
        var stagedRows = await _replaceStaging.Find(filter).ToListAsync(ct);
        if (stagedRows.Count == 0)
        {
            return;
        }

        await using var storageLease = await LeaseForProjectAsync(project, ct);
        var storage = storageLease?.Backend ?? _storage;
        foreach (var row in stagedRows)
        {
            var saveName = row.Text("sa");
            if (!string.IsNullOrEmpty(saveName))
            {
                await BestEffortDeleteAsync(FilePrefix + saveName, storage, ct);
            }
        }

        var ids = stagedRows.Select(row => row["_id"].AsObjectId).ToList();
        await _replaceStaging.DeleteManyAsync(
            Builders<BsonDocument>.Filter.In("_id", ids),
            cancellationToken: ct);
    }

    public async Task<FileReplaceCommitResult> CommitReplaceAsync(
        BsonDocument actor,
        BsonDocument project,
        FileReplaceCommitRequest request,
        CancellationToken ct)
    {
        if (!await CanOrderAsync(actor, project, ct))
        {
            throw new ApiError("NoPermissionError", 103, "没有权限");
        }

        if (string.IsNullOrWhiteSpace(request.Version))
        {
            throw ApiError.Invalid("version 参数缺失");
        }

        if (request.Slots is null)
        {
            throw ApiError.Invalid("slots 参数缺失");
        }

        var projectId = project["_id"].AsObjectId;
        var actorId = actor["_id"].AsObjectId;

        var oldSaveNamesToDelete = new List<string>();
        var thumbnailFileIds = new List<ObjectId>();
        long revisionAtWrite = 0;
        FileReplaceCommitResult result;

        // Global lock order: mutation gate first, then the label lease, then the
        // project-level file order lease.
        using (await _gate.EnterAsync(projectId, ct))
        await using (var labelSession = await EnterLabelAsync(projectId, ct))
        {
            project = await _projects.GetProjectAsync(projectId.ToString(), ct);
            EnsureWorking(project);

            var now = Now.UtcDateTime;
            var lease = new BsonDateTime(now.Add(OrderLease));
            var leaseFilter = Builders<BsonDocument>.Filter.Eq("_id", projectId)
                              & (Builders<BsonDocument>.Filter.Eq("fol", BsonNull.Value)
                                 | Builders<BsonDocument>.Filter.Lt("fol", new BsonDateTime(now)));
            var leased = await _projectDocuments.FindOneAndUpdateAsync(
                leaseFilter,
                Builders<BsonDocument>.Update.Set("fol", lease),
                new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After },
                ct);

            if (leased is null)
            {
                throw ApiError.Validate("文件列表正在保存，请稍后重试");
            }

            try
            {
                var existingFiles = await LoadRootImagesAsync(projectId, ct);
                var currentVersion = SnapshotVersion(existingFiles);
                if (!string.Equals(currentVersion, request.Version, StringComparison.Ordinal))
                {
                    throw ApiError.Validate("文件列表或顺序已变化，请关闭后重新加载");
                }

                var existingById = existingFiles.ToDictionary(
                    file => file["_id"].AsObjectId,
                    file => file);
                foreach (var existing in existingFiles)
                {
                    labelSession.AssertReferenceEpoch(existing);
                }

                // ------------------------------------------------ pre-validate slots
                var seenExistingIds = new HashSet<ObjectId>();
                var seenStagedIds = new HashSet<ObjectId>();
                var parsedSlots = new List<ValidatedReplaceSlot>(request.Slots.Count);

                foreach (var slot in request.Slots)
                {
                    var op = (slot.Op ?? "").Trim().ToLowerInvariant();
                    switch (op)
                    {
                        case "keep":
                        case "delete":
                        {
                            var fileId = ParseRequiredObjectId(slot.FileId, "file_id");
                            if (!existingById.TryGetValue(fileId, out var existing))
                            {
                                throw ApiError.Validate("存在无效或不属于当前目录的文件引用");
                            }

                            if (!seenExistingIds.Add(fileId))
                            {
                                throw ApiError.Validate("slots 中包含重复的现有文件");
                            }

                            parsedSlots.Add(new ValidatedReplaceSlot(op, existing, null, null));
                            break;
                        }
                        case "replace":
                        {
                            var fileId = ParseRequiredObjectId(slot.FileId, "file_id");
                            var stagedId = ParseRequiredObjectId(slot.StagedId, "staged_id");
                            if (!existingById.TryGetValue(fileId, out var existing))
                            {
                                throw ApiError.Validate("存在无效或不属于当前目录的文件引用");
                            }

                            if (!seenExistingIds.Add(fileId))
                            {
                                throw ApiError.Validate("slots 中包含重复的现有文件");
                            }

                            if (!seenStagedIds.Add(stagedId))
                            {
                                throw ApiError.Validate("slots 中包含重复的暂存文件");
                            }

                            parsedSlots.Add(new ValidatedReplaceSlot(op, existing, stagedId, slot.TargetName));
                            break;
                        }
                        case "add":
                        {
                            var stagedId = ParseRequiredObjectId(slot.StagedId, "staged_id");
                            if (!seenStagedIds.Add(stagedId))
                            {
                                throw ApiError.Validate("slots 中包含重复的暂存文件");
                            }

                            parsedSlots.Add(new ValidatedReplaceSlot(op, null, stagedId, slot.TargetName));
                            break;
                        }
                        default:
                            throw ApiError.Validate($"不支持的操作类型: {slot.Op}");
                    }
                }

                if (seenExistingIds.Count != existingById.Count)
                {
                    throw ApiError.Validate("必须覆盖当前目录的全部现有图片");
                }

                var stagedById = new Dictionary<ObjectId, BsonDocument>();
                if (seenStagedIds.Count > 0)
                {
                    var stagedFilter = Builders<BsonDocument>.Filter.In("_id", seenStagedIds)
                                       & Builders<BsonDocument>.Filter.Eq("p", projectId)
                                       & Builders<BsonDocument>.Filter.Eq("u", actorId);
                    var stagedDocs = await _replaceStaging.Find(stagedFilter).ToListAsync(ct);
                    foreach (var doc in stagedDocs)
                    {
                        stagedById[doc["_id"].AsObjectId] = doc;
                    }

                    if (stagedById.Count != seenStagedIds.Count)
                    {
                        throw ApiError.Validate("部分暂存文件已失效或不存在，请重新上传后再应用");
                    }
                }

                // Resolve and validate final filenames (case-insensitive uniqueness
                // across surviving images and non-image activated root entries).
                var nonImageRootNames = await _files.Find(
                        Builders<BsonDocument>.Filter.Eq("p", projectId)
                        & Builders<BsonDocument>.Filter.Eq("f", BsonNull.Value)
                        & Builders<BsonDocument>.Filter.Eq("ac", true)
                        & Builders<BsonDocument>.Filter.Ne("t", TypeImage))
                    .Project(Builders<BsonDocument>.Projection.Include("n"))
                    .ToListAsync(ct);
                var occupiedNames = new HashSet<string>(
                    nonImageRootNames.Select(doc => doc.Text("n").ToLowerInvariant()),
                    StringComparer.Ordinal);

                var resolvedSlots = new List<ResolvedReplaceSlot>(parsedSlots.Count);
                foreach (var item in parsedSlots)
                {
                    if (item.Op == "delete")
                    {
                        resolvedSlots.Add(new ResolvedReplaceSlot(item.Op, item.Existing, null, null));
                        continue;
                    }

                    BsonDocument? staged = null;
                    string finalName;
                    if (item.Op == "keep")
                    {
                        finalName = item.Existing!.Text("n");
                    }
                    else
                    {
                        staged = stagedById[item.StagedId!.Value];
                        finalName = string.IsNullOrWhiteSpace(item.TargetName)
                            ? staged.Text("n")
                            : item.TargetName.Trim();
                    }

                    var parsedName = ParseFilename(finalName, folder: false);
                    if (parsedName.Type != TypeImage)
                    {
                        throw FilenameError("目标文件名必须是受支持的图片格式");
                    }

                    var nameKey = parsedName.Name.ToLowerInvariant();
                    if (!occupiedNames.Add(nameKey))
                    {
                        throw new ApiError("FilenameDuplicateError", 4007, $"文件名重复: {parsedName.Name}");
                    }

                    resolvedSlots.Add(new ResolvedReplaceSlot(item.Op, item.Existing, staged, parsedName));
                }

                var keptCount = resolvedSlots.Count(s => s.Op == "keep");
                var replacedCount = resolvedSlots.Count(s => s.Op == "replace");
                var addedCount = resolvedSlots.Count(s => s.Op == "add");
                var deletedCount = resolvedSlots.Count(s => s.Op == "delete");

                var existingOrderedIds = existingFiles
                    .Select(file => file["_id"].AsObjectId)
                    .ToList();
                var survivingAfter = resolvedSlots
                    .Where(s => s.Op != "delete")
                    .ToList();
                var orderChanged = replacedCount > 0
                                   || addedCount > 0
                                   || deletedCount > 0
                                   || !survivingAfter
                                       .Select(s => s.Existing!["_id"].AsObjectId)
                                       .SequenceEqual(existingOrderedIds);

                if (!orderChanged)
                {
                    return new FileReplaceCommitResult(null, keptCount, 0, 0, 0);
                }

                // Always create a label snapshot before mutating any file or deleting
                // labels of removed pages.
                var snapshotService = _labelSnapshots
                                      ?? new LabelSnapshotService(
                                          _store, _clock, _permissions, _labels, _labelContext);
                var snapshotName = ChinesePreferred()
                    ? $"文件替换前备份 {now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC"
                    : $"Before file replace {now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC";
                var snapshotId = await snapshotService.CreateSnapshotCoreAsync(
                    labelSession, actor, snapshotName, "file_replace", ct);

                revisionAtWrite = labelSession.Revision;
                var hadManualOrder = existingFiles.Any(
                    file => file.Contains("mo") && !file["mo"].IsBsonNull);

                // ------------------------------------------------ apply deletes
                var deleteSlots = resolvedSlots.Where(s => s.Op == "delete").ToList();
                if (deleteSlots.Count > 0)
                {
                    var idsToDelete = new HashSet<ObjectId>();
                    foreach (var del in deleteSlots)
                    {
                        var file = del.Existing!;
                        var fileId = file["_id"].AsObjectId;
                        idsToDelete.Add(fileId);
                        var saveName = file.Text("sa");
                        if (!string.IsNullOrEmpty(saveName))
                        {
                            oldSaveNamesToDelete.Add(saveName);
                        }

                        var revisionFilter = Builders<BsonDocument>.Filter.Eq("p", projectId)
                                             & Builders<BsonDocument>.Filter.Eq("f", BsonNull.Value)
                                             & Builders<BsonDocument>.Filter.Eq("ac", false)
                                             & Builders<BsonDocument>.Filter.Regex(
                                                 "n",
                                                 new BsonRegularExpression("^" + Regex.Escape(file.Text("n")) + "$", "i"))
                                             & Builders<BsonDocument>.Filter.Ne("_id", fileId);
                        var inactiveRevisions = await _files.Find(revisionFilter)
                            .Project(Builders<BsonDocument>.Projection.Include("_id").Include("sa"))
                            .ToListAsync(ct);
                        foreach (var rev in inactiveRevisions)
                        {
                            idsToDelete.Add(rev["_id"].AsObjectId);
                            var revSave = rev.Text("sa");
                            if (!string.IsNullOrEmpty(revSave))
                            {
                                oldSaveNamesToDelete.Add(revSave);
                            }
                        }
                    }

                    var deleteList = idsToDelete.ToList();
                    await DeleteRelatedAsync(deleteList, ct);
                    await _files.DeleteManyAsync(
                        Builders<BsonDocument>.Filter.In("_id", deleteList),
                        cancellationToken: ct);
                }

                // ------------------------------------------------ apply replaces & adds
                var nowBson = new BsonDateTime(now);
                var survivingRecords = new List<(ObjectId Id, string SortName)>(survivingAfter.Count);
                var newDocuments = new List<BsonDocument>(addedCount);
                var replaceWrites = new List<WriteModel<BsonDocument>>(replacedCount);

                foreach (var slot in survivingAfter)
                {
                    if (slot.Op == "keep")
                    {
                        survivingRecords.Add((slot.Existing!["_id"].AsObjectId, slot.Existing.Text("sn")));
                    }
                    else if (slot.Op == "replace")
                    {
                        var existing = slot.Existing!;
                        var fileId = existing["_id"].AsObjectId;
                        var staged = slot.Staged!;
                        var parsedName = slot.ParsedName!;
                        var oldSaveName = existing.Text("sa");
                        var newSaveName = staged.Text("sa");

                        if (!string.IsNullOrEmpty(oldSaveName)
                            && !string.Equals(oldSaveName, newSaveName, StringComparison.Ordinal))
                        {
                            oldSaveNamesToDelete.Add(oldSaveName);
                        }

                        replaceWrites.Add(new UpdateOneModel<BsonDocument>(
                            Builders<BsonDocument>.Filter.Eq("_id", fileId)
                            & Builders<BsonDocument>.Filter.Eq("p", projectId)
                            & Builders<BsonDocument>.Filter.Eq("ac", true),
                            Builders<BsonDocument>.Update
                                .Set("n", parsedName.Name)
                                .Set("sn", parsedName.SortName)
                                .Set("sa", newSaveName)
                                .Set("md", staged.Text("md"))
                                .Set("fs", new BsonInt64(ToLong(staged.GetValue("fs", 0L))))
                                .Set("fn", FileNotExistUnknown)
                                .Set("th", ThumbnailUnknown)
                                .Set("the", "")
                                .Set("cover_bytes", new BsonInt64(0))
                                .Set("resample_bytes", new BsonInt64(0))
                                .Set("et", nowBson)));

                        thumbnailFileIds.Add(fileId);
                        survivingRecords.Add((fileId, parsedName.SortName));
                    }
                    else if (slot.Op == "add")
                    {
                        var staged = slot.Staged!;
                        var parsedName = slot.ParsedName!;
                        var newId = ObjectId.GenerateNewId();
                        var document = new BsonDocument
                        {
                            ["_id"] = newId,
                            ["n"] = parsedName.Name,
                            ["t"] = TypeImage,
                            ["p"] = projectId,
                            ["f"] = BsonNull.Value,
                            ["a"] = new BsonArray(),
                            ["mo"] = BsonNull.Value,
                            ["sn"] = parsedName.SortName,
                            ["dn"] = "",
                            ["sa"] = staged.Text("sa"),
                            ["md"] = staged.Text("md"),
                            ["fs"] = new BsonInt64(ToLong(staged.GetValue("fs", 0L))),
                            ["cover_bytes"] = new BsonInt64(0),
                            ["resample_bytes"] = new BsonInt64(0),
                            ["fn"] = FileNotExistUnknown,
                            ["th"] = ThumbnailUnknown,
                            ["the"] = "",
                            ["fo"] = 0,
                            ["fc"] = 0,
                            ["sc"] = 0,
                            ["tsc"] = 0,
                            ["csc"] = 0,
                            ["et"] = nowBson,
                            ["ov"] = BsonNull.Value,
                            ["v"] = 1,
                            ["ac"] = true,
                            ["ss"] = 0,
                            ["sti"] = 0,
                            ["sri"] = 0,
                            ["sst"] = 0,
                            ["ps"] = 0,
                            ["pt"] = new BsonArray(),
                            ["pti"] = "",
                            ["pst"] = BsonNull.Value,
                            ["op"] = 0,
                            ["ft"] = 0,
                            ["ftt"] = 0,
                            ["fts"] = "",
                            ["sm"] = 0,
                            ["label_epoch"] = new BsonInt64(labelSession.Revision),
                        };

                        newDocuments.Add(document);
                        thumbnailFileIds.Add(newId);
                        survivingRecords.Add((newId, parsedName.SortName));
                    }
                }

                if (replaceWrites.Count > 0)
                {
                    await _files.BulkWriteAsync(replaceWrites, new BulkWriteOptions { IsOrdered = true }, ct);
                }

                if (newDocuments.Count > 0)
                {
                    await _files.InsertManyAsync(newDocuments, cancellationToken: ct);
                    foreach (var doc in newDocuments)
                    {
                        await CreateTargetCachesAsync(doc["_id"].AsObjectId, projectId, ct);
                    }
                }

                // ------------------------------------------------ persist final order
                if (survivingRecords.Count > 0)
                {
                    var naturalIds = survivingRecords
                        .OrderBy(r => r.SortName, Utf8Comparer)
                        .Select(r => r.Id)
                        .ToList();
                    var finalIds = survivingRecords.Select(r => r.Id).ToList();
                    var needManualOrder = hadManualOrder || !finalIds.SequenceEqual(naturalIds);

                    if (needManualOrder)
                    {
                        var orderWrites = new List<WriteModel<BsonDocument>>(finalIds.Count);
                        for (var index = 0; index < finalIds.Count; index++)
                        {
                            orderWrites.Add(new UpdateOneModel<BsonDocument>(
                                Builders<BsonDocument>.Filter.Eq("_id", finalIds[index])
                                & Builders<BsonDocument>.Filter.Eq("p", projectId)
                                & Builders<BsonDocument>.Filter.Eq("ac", true),
                                Builders<BsonDocument>.Update.Set("mo", index + 1)));
                        }

                        await _files.BulkWriteAsync(orderWrites, new BulkWriteOptions { IsOrdered = true }, ct);
                    }
                }

                // Consume staging records so cleanup never deletes newly committed objects.
                if (seenStagedIds.Count > 0)
                {
                    await _replaceStaging.DeleteManyAsync(
                        Builders<BsonDocument>.Filter.In("_id", seenStagedIds),
                        cancellationToken: ct);
                }

                // Rebuild exact project/target/file counters from primary collections.
                await snapshotService.RebuildProjectStatisticsAsync(projectId, ct);
                await TouchProjectContainersAsync(project, nowBson, ct);

                result = new FileReplaceCommitResult(
                    snapshotId.ToString(),
                    keptCount,
                    replacedCount,
                    addedCount,
                    deletedCount);
            }
            finally
            {
                await _projectDocuments.UpdateOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", projectId)
                    & Builders<BsonDocument>.Filter.Eq("fol", lease),
                    Builders<BsonDocument>.Update.Unset("fol"),
                    cancellationToken: CancellationToken.None);
            }
        }

        // Locks are released: best-effort old-object cleanup and thumbnail scheduling.
        if (oldSaveNamesToDelete.Count > 0)
        {
            try
            {
                await using var storageLease = await LeaseForProjectAsync(project, CancellationToken.None);
                var storage = storageLease?.Backend ?? _storage;
                foreach (var oldSaveName in oldSaveNamesToDelete.Distinct(StringComparer.Ordinal))
                {
                    await DeleteStoredObjectsBestEffortAsync(oldSaveName, storage);
                    if (!ReferenceEquals(storage, _storage))
                    {
                        var stem = oldSaveName.LastIndexOf('.') is var dot && dot >= 0
                            ? oldSaveName[..dot]
                            : oldSaveName;
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await BestEffortDeleteAsync(
                            FilePrefix + "cover-" + stem + ".webp",
                            _storage,
                            cleanup.Token);
                    }
                }
            }
            catch (Exception error)
            {
                _logger?.LogWarning(error, "Best-effort cleanup after file replace failed");
            }
        }

        if (_thumbnails is not null && thumbnailFileIds.Count > 0)
        {
            foreach (var fileId in thumbnailFileIds)
            {
                try
                {
                    await _thumbnails.ScheduleAsync(fileId, projectId, revisionAtWrite, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger?.LogWarning(
                        "Thumbnail schedule after file replace failed for {FileId} ({ErrorType})",
                        fileId,
                        exception.GetType().Name);
                }
            }
        }

        return result;
    }

    public async Task<int> CleanupExpiredReplaceStagingAsync(CancellationToken ct)
    {
        var now = new BsonDateTime(Now.UtcDateTime);
        var expired = await _replaceStaging.Find(
                Builders<BsonDocument>.Filter.Lt("exp", now))
            .Limit(200)
            .ToListAsync(ct);

        if (expired.Count == 0)
        {
            return 0;
        }

        var cleaned = 0;
        foreach (var group in expired.GroupBy(doc => doc["p"].AsObjectId))
        {
            var project = await _projectDocuments.Find(
                    Builders<BsonDocument>.Filter.Eq("_id", group.Key))
                .FirstOrDefaultAsync(ct);
            await using var storageLease = project is null ? null : await LeaseForProjectAsync(project, ct);
            var storage = storageLease?.Backend ?? _storage;

            foreach (var row in group)
            {
                var saveName = row.Text("sa");
                if (!string.IsNullOrEmpty(saveName))
                {
                    await BestEffortDeleteAsync(FilePrefix + saveName, storage, ct);
                }

                await _replaceStaging.DeleteOneAsync(
                    Builders<BsonDocument>.Filter.Eq("_id", row["_id"].AsObjectId),
                    ct);
                cleaned++;
            }
        }

        return cleaned;
    }

    private async Task TouchProjectContainersAsync(
        BsonDocument project,
        BsonDateTime now,
        CancellationToken ct)
    {
        var projectId = project["_id"].AsObjectId;
        await _projectDocuments.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", projectId),
            Builders<BsonDocument>.Update.Set("m_e", now),
            cancellationToken: ct);

        if (project.Contains("ps") && !project["ps"].IsBsonNull)
        {
            await _projectSetDocuments.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", project["ps"].AsObjectId),
                Builders<BsonDocument>.Update.Set("et", now),
                cancellationToken: ct);
        }

        if (project.Contains("t") && !project["t"].IsBsonNull)
        {
            await _teamDocuments.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", project["t"].AsObjectId),
                Builders<BsonDocument>.Update.Set("m_e", now),
                cancellationToken: ct);
        }
    }

    private static ObjectId ParseRequiredObjectId(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApiError.Invalid($"{field} 参数缺失");
        }

        if (!ObjectId.TryParse(value, out var id))
        {
            throw new ApiError("InvalidObjectIdError", 101, "错误的ObjectId");
        }

        return id;
    }

    private sealed record ValidatedReplaceSlot(
        string Op,
        BsonDocument? Existing,
        ObjectId? StagedId,
        string? TargetName);

    private sealed record ResolvedReplaceSlot(
        string Op,
        BsonDocument? Existing,
        BsonDocument? Staged,
        ParsedFilename? ParsedName);
}
