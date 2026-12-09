using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Shoreline.Api.Features;
using Shoreline.Api.Infrastructure;
using Shoreline.Api.Security;
using Xunit;

namespace Shoreline.Tests;

[CollectionDefinition("local-services-file-replace")]
public sealed class FileReplaceServicesCollection : ICollectionFixture<LocalFileReplaceServices>;

public sealed class LocalFileReplaceServices : IAsyncLifetime
{
    public string DatabaseName { get; } = "shoreline_replace_test_" + Guid.NewGuid().ToString("N");
    public string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "shoreline-replace-test-" + Guid.NewGuid().ToString("N"));
    public MongoStore Store { get; private set; } = null!;
    public WebApplicationFactory<Program> App { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(StorageRoot);
        var settings = new Dictionary<string, string?>
        {
            ["Mongo:Uri"] = "mongodb://127.0.0.1:" + TestEnvironment.MongoPort + "/" + DatabaseName,
            ["Auth:Secret"] = SecurityTests.Secret,
            ["Auth:AdminEmail"] = "owner@example.test",
            ["Storage:Type"] = "Local",
            ["Storage:Root"] = StorageRoot,
            ["Storage:Domain"] = "http://127.0.0.1:8080/storage/",
            ["Mail:Enabled"] = "false",
            ["Migrations:Enabled"] = "false",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Store = new MongoStore(configuration);
        await Store.InitializeAsync(CancellationToken.None);
        App = new TestApp().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(settings));
        });
        using var _ = App.CreateClient();
    }

    public async Task DisposeAsync()
    {
        if (App is not null)
        {
            await App.DisposeAsync();
        }

        try
        {
            await new MongoClient("mongodb://127.0.0.1:" + TestEnvironment.MongoPort).DropDatabaseAsync(DatabaseName);
        }
        catch
        {
            // Best-effort cleanup of test database.
        }

        try
        {
            if (Directory.Exists(StorageRoot))
            {
                Directory.Delete(StorageRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp storage.
        }
    }
}

[Collection("local-services-file-replace")]
public sealed class FileReplaceHttpTests(LocalFileReplaceServices services)
{
    [Fact]
    public async Task ReplaceCommitSnapshotsPreservesLabelsReplacesAddsDeletesAndReorders()
    {
        var owner = await CreateUserAsync();
        var (projectId, targetId) = await CreateProjectWithTargetAsync(owner);
        using var client = Client(owner);

        // Upload 3 initial pages: 001.jpg, 002.jpg, 003.jpg
        var f1 = await UploadImageAsync(client, projectId, "001.jpg", "old-1"u8.ToArray());
        var f2 = await UploadImageAsync(client, projectId, "002.jpg", "old-2"u8.ToArray());
        var f3 = await UploadImageAsync(client, projectId, "003.jpg", "old-3"u8.ToArray());

        // Attach labels & translations to f2 (will be replaced) and f3 (will be deleted).
        var f2SourceId = await InsertSourceWithTranslationAsync(f2.Id, targetId, owner["_id"].AsObjectId, "kept-on-replace");
        var f3SourceId = await InsertSourceWithTranslationAsync(f3.Id, targetId, owner["_id"].AsObjectId, "removed-with-page");

        // Fetch order snapshot version
        var orderSnapshot = await GetOrderAsync(client, projectId);
        var version = orderSnapshot.GetProperty("version").GetString()!;

        // Stage two new images: one replaces f2 with a DIFFERENT name & extension,
        // one is inserted as a brand new page between f1 and f2.
        var batchId = Guid.NewGuid().ToString("N");
        var stageReplace = await StageAsync(client, projectId, "raw_02.png", "new-2-bytes"u8.ToArray(), batchId);
        var stageAdd = await StageAsync(client, projectId, "insert_01b.webp", "new-add-bytes"u8.ToArray(), batchId);

        using var commitResp = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/files/replace-commit",
            new
            {
                version,
                slots = new object[]
                {
                    new { op = "replace", file_id = f2.Id.ToString(), staged_id = stageReplace },
                    new { op = "add", staged_id = stageAdd },
                    new { op = "keep", file_id = f1.Id.ToString() },
                    new { op = "delete", file_id = f3.Id.ToString() },
                },
            });
        commitResp.EnsureSuccessStatusCode();
        var commitBody = await BodyAsync(commitResp);
        Assert.Equal(1, commitBody.GetProperty("kept").GetInt32());
        Assert.Equal(1, commitBody.GetProperty("replaced").GetInt32());
        Assert.Equal(1, commitBody.GetProperty("added").GetInt32());
        Assert.Equal(1, commitBody.GetProperty("deleted").GetInt32());

        var snapshotId = commitBody.GetProperty("snapshot_id").GetString();
        Assert.False(string.IsNullOrEmpty(snapshotId));

        // Snapshot exists and captured BOTH f2 and f3 sources before mutation.
        var snapshotDoc = await services.Store.Collection("project_label_snapshot")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", ObjectId.Parse(snapshotId!)))
            .SingleAsync();
        Assert.Equal("file_replace", snapshotDoc["reason"].AsString);
        Assert.True(snapshotDoc["ready"].AsBoolean);
        Assert.Equal(2, snapshotDoc["counts"].AsBsonDocument["sources"].ToInt32());

        // f2 kept its _id and labels, adopted the new filename & extension & save_name.
        var f2Doc = await services.Store.Collection("file")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", f2.Id))
            .SingleAsync();
        Assert.Equal("raw_02.png", f2Doc["n"].AsString);
        Assert.EndsWith(".png", f2Doc["sa"].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(f2.SaveName, f2Doc["sa"].AsString);
        Assert.Equal(1, f2Doc["mo"].ToInt32());
        Assert.Equal(1L, await services.Store.Collection("source")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", f2SourceId)));

        // Old replaced/deleted objects were cleaned up from storage, while new object exists.
        Assert.False(File.Exists(Path.Combine(services.StorageRoot, "files", f2.SaveName)));
        Assert.False(File.Exists(Path.Combine(services.StorageRoot, "files", f3.SaveName)));
        Assert.True(File.Exists(Path.Combine(services.StorageRoot, "files", f2Doc["sa"].AsString)));

        // f3 and its labels/translations are deleted.
        Assert.Equal(0L, await services.Store.Collection("file")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", f3.Id)));
        Assert.Equal(0L, await services.Store.Collection("source")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("_id", f3SourceId)));
        Assert.Equal(0L, await services.Store.Collection("translation")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("o", f3SourceId)));

        // Resulting order matches committed slots: raw_02.png, insert_01b.webp, 001.jpg
        var afterOrder = await GetOrderAsync(client, projectId);
        var names = afterOrder.GetProperty("files").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()!)
            .ToArray();
        Assert.Equal(new[] { "raw_02.png", "insert_01b.webp", "001.jpg" }, names);

        // Project statistics were rebuilt accurately (3 files, 1 remaining source/translation).
        var projectDoc = await services.Store.Collection("project")
            .Find(Builders<BsonDocument>.Filter.Eq("_id", projectId))
            .SingleAsync();
        Assert.Equal(3L, projectDoc["fc"].ToInt64());
        Assert.Equal(1L, projectDoc["sc"].ToInt64());
        Assert.Equal(1L, projectDoc["tsc"].ToInt64());

        // Staging documents were consumed.
        Assert.Equal(0L, await services.Store.Collection("file_replace_staging")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("p", projectId)));
    }

    [Fact]
    public async Task ReplaceCommitCreatesSnapshotEvenWhenNoPagesDeletedAndAllowsFilenameSwap()
    {
        var owner = await CreateUserAsync();
        var (projectId, _) = await CreateProjectWithTargetAsync(owner);
        using var client = Client(owner);

        var f1 = await UploadImageAsync(client, projectId, "a.png", "bytes-a"u8.ToArray());
        var f2 = await UploadImageAsync(client, projectId, "b.png", "bytes-b"u8.ToArray());
        var version = (await GetOrderAsync(client, projectId)).GetProperty("version").GetString()!;

        // Swap filenames across the two replaced pages: f1 -> b.png, f2 -> a.png
        var s1 = await StageAsync(client, projectId, "b.png", "new-b"u8.ToArray(), "swap-batch");
        var s2 = await StageAsync(client, projectId, "a.png", "new-a"u8.ToArray(), "swap-batch");

        using var commitResp = await client.PostAsJsonAsync(
            $"/v1/projects/{projectId}/files/replace-commit",
            new
            {
                version,
                slots = new object[]
                {
                    new { op = "replace", file_id = f1.Id.ToString(), staged_id = s1 },
                    new { op = "replace", file_id = f2.Id.ToString(), staged_id = s2 },
                },
            });
        commitResp.EnsureSuccessStatusCode();
        var body = await BodyAsync(commitResp);
        Assert.False(string.IsNullOrEmpty(body.GetProperty("snapshot_id").GetString()));
        Assert.Equal(2, body.GetProperty("replaced").GetInt32());
        Assert.Equal(0, body.GetProperty("deleted").GetInt32());
    }

    [Fact]
    public async Task NonAdminWorkerIsDeniedAndDuplicateNamesAndStaleVersionsAreRejected()
    {
        var owner = await CreateUserAsync();
        var worker = await CreateUserAsync();
        var (projectId, _) = await CreateProjectWithTargetAsync(owner);
        await AddProjectMemberAsync(projectId, worker, ["translator"]);

        using var ownerClient = Client(owner);
        using var workerClient = Client(worker);

        var f1 = await UploadImageAsync(ownerClient, projectId, "01.png", "a"u8.ToArray());
        var f2 = await UploadImageAsync(ownerClient, projectId, "02.png", "b"u8.ToArray());

        // Translator (even with ADD_FILE/DELETE_FILE) cannot stage or commit replace.
        using var deniedStage = await StageRawAsync(workerClient, projectId, "01.png", "x"u8.ToArray(), "b1");
        Assert.Equal(103, await ErrorCodeAsync(deniedStage));

        using var deniedCommit = await workerClient.PostAsJsonAsync(
            $"/v1/projects/{projectId}/files/replace-commit",
            new { version = "any", slots = Array.Empty<object>() });
        Assert.Equal(103, await ErrorCodeAsync(deniedCommit));

        // Duplicate target names in a commit are rejected before mutating anything.
        var version = (await GetOrderAsync(ownerClient, projectId)).GetProperty("version").GetString()!;
        var staged = await StageAsync(ownerClient, projectId, "02.PNG", "x"u8.ToArray(), "dup-batch");
        using var dupCommit = await ownerClient.PostAsJsonAsync(
            $"/v1/projects/{projectId}/files/replace-commit",
            new
            {
                version,
                slots = new object[]
                {
                    new { op = "replace", file_id = f1.Id.ToString(), staged_id = staged },
                    new { op = "keep", file_id = f2.Id.ToString() },
                },
            });
        Assert.Equal(4007, await ErrorCodeAsync(dupCommit));

        // Stale version is rejected.
        using var staleCommit = await ownerClient.PostAsJsonAsync(
            $"/v1/projects/{projectId}/files/replace-commit",
            new
            {
                version = "stale-version",
                slots = new object[]
                {
                    new { op = "keep", file_id = f1.Id.ToString() },
                    new { op = "keep", file_id = f2.Id.ToString() },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, staleCommit.StatusCode);

        // Explicit batch cleanup deletes staging rows.
        using var cleanup = await ownerClient.DeleteAsync(
            $"/v1/projects/{projectId}/files/replace-staging/dup-batch");
        cleanup.EnsureSuccessStatusCode();
        Assert.Equal(0L, await services.Store.Collection("file_replace_staging")
            .CountDocumentsAsync(Builders<BsonDocument>.Filter.Eq("p", projectId)));
    }

    // ---------------------------------------------------------------- helpers

    private HttpClient Client(BsonDocument user)
    {
        var client = services.App.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            services.App.Services.GetRequiredService<LegacyToken>()
                .Issue(user["_id"].AsObjectId.ToString(), user["p"].AsString));
        return client;
    }

    private async Task<BsonDocument> CreateUserAsync()
    {
        var id = ObjectId.GenerateNewId();
        var user = new BsonDocument
        {
            ["_id"] = id,
            ["e"] = id + "@example.test",
            ["n"] = "u" + id.ToString()[18..],
            ["ns"] = "u" + id.ToString()[18..],
            ["p"] = PasswordHash.Create("test-password"),
            ["c"] = DateTime.UtcNow,
        };
        await services.Store.Collection("user").InsertOneAsync(user);
        return user;
    }

    private async Task<(ObjectId ProjectId, ObjectId TargetId)> CreateProjectWithTargetAsync(BsonDocument owner)
    {
        var projectId = ObjectId.GenerateNewId();
        await services.Store.Collection("project").InsertOneAsync(new BsonDocument
        {
            ["_id"] = projectId,
            ["n"] = "p" + projectId.ToString()[18..],
            ["ns"] = "p" + projectId.ToString()[18..],
            ["t"] = BsonNull.Value,
            ["st"] = 0,
            ["label_revision"] = 0L,
            ["fo"] = 0,
            ["fc"] = 0,
            ["fs"] = 0L,
            ["sc"] = 0,
            ["tsc"] = 0,
            ["csc"] = 0,
            ["tc"] = 1,
        });
        await AddProjectMemberAsync(projectId, owner, ["creator"]);

        var targetId = ObjectId.GenerateNewId();
        await services.Store.Collection("target").InsertOneAsync(new BsonDocument
        {
            ["_id"] = targetId,
            ["t"] = projectId,
            ["l"] = ObjectId.GenerateNewId(),
            ["tsc"] = 0,
            ["csc"] = 0,
        });
        return (projectId, targetId);
    }

    private async Task AddProjectMemberAsync(ObjectId projectId, BsonDocument user, string[] tags)
    {
        await services.Store.Collection("project_member").InsertOneAsync(new BsonDocument
        {
            ["_id"] = ObjectId.GenerateNewId(),
            ["project"] = projectId,
            ["user"] = user["_id"].AsObjectId,
            ["ik"] = "user:" + user["_id"].AsObjectId,
            ["display_name"] = user["n"].AsString,
            ["dns"] = user["n"].AsString,
            ["tags"] = new BsonArray(tags),
            ["status"] = "active",
            ["create_time"] = DateTime.UtcNow,
            ["edit_time"] = DateTime.UtcNow,
            ["version"] = 1,
        });
    }

    private async Task<ObjectId> InsertSourceWithTranslationAsync(
        ObjectId fileId, ObjectId targetId, ObjectId userId, string text)
    {
        var sourceId = ObjectId.GenerateNewId();
        var now = DateTime.UtcNow;
        await services.Store.Collection("source").InsertOneAsync(new BsonDocument
        {
            ["_id"] = sourceId,
            ["f"] = fileId,
            ["c"] = "orig",
            ["x"] = 0.5,
            ["y"] = 0.5,
            ["pt"] = 1,
            ["r"] = 0,
            ["b"] = false,
            ["e"] = now,
            ["label_epoch"] = 0L,
        });
        await services.Store.Collection("translation").InsertOneAsync(new BsonDocument
        {
            ["_id"] = ObjectId.GenerateNewId(),
            ["o"] = sourceId,
            ["t"] = targetId,
            ["u"] = userId,
            ["c"] = text,
            ["p"] = "",
            ["s"] = true,
            ["e"] = now,
            ["label_epoch"] = 0L,
        });
        return sourceId;
    }

    private static async Task<(ObjectId Id, string SaveName)> UploadImageAsync(
        HttpClient client, ObjectId projectId, string name, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(content, "file", name);
        using var resp = await client.PostAsync($"/v1/projects/{projectId}/files", form);
        resp.EnsureSuccessStatusCode();
        var body = await BodyAsync(resp);
        return (ObjectId.Parse(body.GetProperty("id").GetString()!), body.GetProperty("save_name").GetString()!);
    }

    private static async Task<HttpResponseMessage> StageRawAsync(
        HttpClient client, ObjectId projectId, string name, byte[] bytes, string batchId)
    {
        var form = new MultipartFormDataContent();
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(content, "file", name);
        form.Add(new StringContent(batchId, Encoding.UTF8), "batch_id");
        return await client.PostAsync($"/v1/projects/{projectId}/files/replace-staging", form);
    }

    private static async Task<string> StageAsync(
        HttpClient client, ObjectId projectId, string name, byte[] bytes, string batchId)
    {
        using var resp = await StageRawAsync(client, projectId, name, bytes, batchId);
        resp.EnsureSuccessStatusCode();
        var body = await BodyAsync(resp);
        return body.GetProperty("staged_id").GetString()!;
    }

    private static async Task<JsonElement> GetOrderAsync(HttpClient client, ObjectId projectId)
    {
        using var resp = await client.GetAsync($"/v1/projects/{projectId}/files/order");
        resp.EnsureSuccessStatusCode();
        return await BodyAsync(resp);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
        => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<int> ErrorCodeAsync(HttpResponseMessage response)
        => (await BodyAsync(response)).GetProperty("code").GetInt32();
}
