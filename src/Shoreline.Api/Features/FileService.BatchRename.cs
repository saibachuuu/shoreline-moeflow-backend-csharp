using MongoDB.Bson;
using MongoDB.Driver;
using Shoreline.Api.Infrastructure;
using Shoreline.Api.Security;

namespace Shoreline.Api.Features;

public sealed record BatchRenameItemInput(
    string FileId,
    string Name);

public sealed record BatchRenameView(
    IReadOnlyList<Dictionary<string, object?>> Files,
    string Version);

public sealed record BatchRenameResult(
    int Renamed);

public sealed partial class FileService
{
    public async Task<bool> CanRenameAsync(
        BsonDocument actor,
        BsonDocument project,
        CancellationToken ct)
    {
        if (project.Integer("st") != 0)
        {
            return false;
        }

        var snapshot = await _permissions.ProjectSnapshotAsync(actor, project, ct);
        return IdentityPermissions.CanProject(snapshot, project, "project:RENAME_FILE");
    }

    public async Task<BatchRenameView> GetBatchRenameAsync(
        BsonDocument actor,
        BsonDocument project,
        CancellationToken ct)
    {
        if (!await CanRenameAsync(actor, project, ct))
        {
            throw new ApiError("NoPermissionError", 103, "您没有此项目的重命名文件权限");
        }

        var files = await LoadAllActivatedFilesAsync(project["_id"].AsObjectId, ct);
        var version = SnapshotVersion(files);

        var items = new List<Dictionary<string, object?>>(files.Count);
        items.AddRange(await Task.WhenAll(files.Select(file => ToApiAsync(file, project, ct))));

        return new BatchRenameView(items, version);
    }

    public async Task<BatchRenameResult> BatchRenameAsync(
        BsonDocument actor,
        BsonDocument project,
        string version,
        IReadOnlyList<BatchRenameItemInput> items,
        CancellationToken ct)
    {
        if (!await CanRenameAsync(actor, project, ct))
        {
            throw new ApiError("NoPermissionError", 103, "您没有此项目的重命名文件权限");
        }

        var projectId = project["_id"].AsObjectId;
        // Global lock order: mutation gate first, then the label lease.
        using var _ = await _gate.EnterAsync(projectId, ct);
        await using var labelSession = await EnterLabelAsync(projectId, ct);
        project = await _projects.GetProjectAsync(projectId.ToString(), ct);
        EnsureWorking(project);

        var files = await LoadAllActivatedFilesAsync(projectId, ct);
        var currentVersion = SnapshotVersion(files);
        if (!string.Equals(currentVersion, version, StringComparison.Ordinal))
        {
            throw ApiError.Validate("文件列表已发生变化，请刷新后重试");
        }

        var fileById = new Dictionary<string, BsonDocument>(files.Count, StringComparer.Ordinal);
        foreach (var file in files)
        {
            fileById[file["_id"].AsObjectId.ToString()] = file;
        }

        var planned = new Dictionary<string, (BsonDocument File, ParsedFilename Parsed, bool Changed)>(
            items.Count, StringComparer.Ordinal);

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.FileId))
            {
                throw ApiError.Invalid("file_id 不能为空");
            }

            if (!fileById.TryGetValue(item.FileId, out var file))
            {
                throw new ApiError("FileNotExistError", 4001, "文件不存在");
            }

            if (planned.ContainsKey(item.FileId))
            {
                throw ApiError.Invalid($"重复的 file_id: {item.FileId}");
            }

            labelSession.AssertReferenceEpoch(file);

            var folder = file.Integer("t") == TypeFolder;
            var parsed = ParseFilename(item.Name, folder);
            if (parsed.Type != file.Integer("t"))
            {
                throw new ApiError("SuffixNotInFileTypeError", 8003, "后缀名必须属于原文件的文件类型");
            }

            var changed = !string.Equals(file.Text("n"), parsed.Name, StringComparison.Ordinal);
            planned[item.FileId] = (file, parsed, changed);
        }

        // Verify final-state uniqueness per parent folder (case-insensitive),
        // allowing swaps (A -> B, B -> A) and shifts (01 -> 02, 02 -> 03).
        var seenByParent = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var id = file["_id"].AsObjectId.ToString();
            var parentValue = file.GetValue("f", BsonNull.Value);
            var parentKey = parentValue.IsBsonNull ? "" : parentValue.AsObjectId.ToString();

            var finalName = planned.TryGetValue(id, out var plan)
                ? plan.Parsed.Name
                : file.Text("n");

            if (!seenByParent.TryGetValue(parentKey, out var names))
            {
                names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                seenByParent[parentKey] = names;
            }

            if (!names.Add(finalName))
            {
                throw new ApiError("FilenameDuplicateError", 4007, $"文件名重复: {finalName}");
            }
        }

        var changes = planned.Values
            .Where(entry => entry.Changed)
            .OrderBy(entry => AncestorIds(entry.File).Count)
            .ThenBy(entry => entry.File.Text("dn"), Utf8Comparer)
            .ToList();

        if (changes.Count == 0)
        {
            return new BatchRenameResult(0);
        }

        // Track folder prefix updates so nested folder renames compose cleanly.
        var dirById = new Dictionary<ObjectId, string>();
        foreach (var file in files)
        {
            dirById[file["_id"].AsObjectId] = file.Text("dn");
        }

        foreach (var (file, parsed, _) in changes)
        {
            var fileId = file["_id"].AsObjectId;
            var currentDir = dirById[fileId];
            var oldPrefix = currentDir + file.Text("sn");
            var newPrefix = currentDir + parsed.SortName;

            await _files.UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", fileId),
                Builders<BsonDocument>.Update
                    .Set("n", parsed.Name)
                    .Set("sn", parsed.SortName),
                cancellationToken: ct);

            if (file.Integer("t") == TypeFolder)
            {
                await RewriteDescendantDirectoriesAsync(fileId, oldPrefix, newPrefix, ct);
                foreach (var candidate in files)
                {
                    if (AncestorIds(candidate).Values.Any(v => v.IsObjectId && v.AsObjectId == fileId))
                    {
                        var cid = candidate["_id"].AsObjectId;
                        var dn = dirById[cid];
                        if (dn.StartsWith(oldPrefix, StringComparison.Ordinal))
                        {
                            dirById[cid] = newPrefix + dn[oldPrefix.Length..];
                        }
                    }
                }
            }
        }

        return new BatchRenameResult(changes.Count);
    }

    private async Task<List<BsonDocument>> LoadAllActivatedFilesAsync(ObjectId projectId, CancellationToken ct)
    {
        var filter = Builders<BsonDocument>.Filter.Eq("p", projectId)
                     & Builders<BsonDocument>.Filter.Eq("ac", true);
        var sort = Builders<BsonDocument>.Sort
            .Ascending("dn")
            .Ascending("t")
            .Ascending("mo")
            .Ascending("sn")
            .Ascending("_id");
        return await _files.Find(filter).Sort(sort).ToListAsync(ct);
    }
}
