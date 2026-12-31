using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;
using MongoDB.Bson;
using MongoDB.Driver;
using Shoreline.Api.Infrastructure;
using Shoreline.Api.Security;

namespace Shoreline.Api.Features;

public static class ProjectEndpoints
{
    public static void MapProjects(this WebApplication app)
    {
        var project = app.MapGroup("/v1/projects/{projectId}");
        project.MapGet("", async (string projectId, HttpContext context, CurrentUser current, ProjectService projects,
            IdentityPermissions permissions, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var document = await projects.GetProjectAsync(projectId, ct);
            var snapshot = await permissions.ProjectSnapshotAsync(actor, document, ct);
            if (!snapshot.Has("project:ACCESS"))
            {
                var team = await projects.GetTeamAsync(document["t"].ToString()!, ct);
                var teamSnapshot = await permissions.TeamSnapshotAsync(actor, team, ct);
                if (!teamSnapshot.Has("team:ACCESS")) throw ApiError.Forbidden();
            }
            var view = (Dictionary<string, object?>)await projects.ViewAsync(document, actor, Chinese(context), ct);
            // app/apis/project.py:66-70 returns the project object itself and
            // attaches member_summary; it is NOT wrapped in {"project": ...}.
            view["member_summary"] = await projects.MemberSummariesAsync(document, compact: false, ct);
            return view;
        });
        project.MapPut("", async (string projectId, JsonElement data, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var document = await projects.GetProjectAsync(projectId, ct);
            var updated = await projects.UpdateProjectAsync(actor, document, data, ct);
            var view = await projects.ViewAsync(updated, actor, Chinese(context), ct);
            var summary = await projects.MemberSummariesAsync(updated, compact: false, ct);
            // app/apis/project.py:122-127 nests member_summary inside project.
            view["member_summary"] = summary;
            return new { message = LegacySuccessMessages.Get(context, "修改成功"), project = view };
        });
        project.MapPost("/refresh-edit-time", async (string projectId, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var document = await projects.GetProjectAsync(projectId, ct);
            var updated = await projects.RefreshProjectEditTimeAsync(actor, document, ct);
            var view = await projects.ViewAsync(updated, actor, Chinese(context), ct);
            var summary = await projects.MemberSummariesAsync(updated, compact: false, ct);
            view["member_summary"] = summary;
            return new { message = LegacySuccessMessages.Get(context, "已刷新编辑时间"), project = view };
        });
        project.MapGet("/targets", async (string projectId, HttpContext context, CurrentUser current, ProjectService projects,
            MongoStore store, IdentityPermissions permissions, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var document = await projects.GetProjectAsync(projectId, ct);
            var snapshot = await permissions.ProjectSnapshotAsync(actor, document, ct);
            if (!snapshot.Has("project:ACCESS")) throw ApiError.Forbidden();
            var page = Pagination.From(context.Request);
            var rows = await store.Collection("target").Find(new BsonDocument("t", document["_id"]))
                .Sort(new BsonDocument("_id", 1)).Skip(page.Skip).Limit(page.Limit).ToListAsync(ct);
            var count = await store.Collection("target").CountDocumentsAsync(new BsonDocument("t", document["_id"]), cancellationToken: ct);
            var views = await Task.WhenAll(rows.Select(row => projects.TargetViewAsync(row, Chinese(context), ct)));
            // app/apis/project.py:150-156 uses MoePagination.set_objects: a bare
            // list body, count in the X-Pagination-* headers.
            page.Apply(context.Response, (int)count);
            return views;
        });
        project.MapPost("/targets", async (string projectId, JsonElement data, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var document = await projects.GetProjectAsync(projectId, ct);
            var code = data.OptionalText("language", 32);
            var target = await projects.CreateTargetAsync(actor, document, code, ct);
            return new { message = LegacySuccessMessages.Get(context, "添加目标语言成功"), target = await projects.TargetViewAsync(target, Chinese(context), ct) };
        });

        var teamProjects = app.MapGroup("/v1/teams/{teamId}/projects");
        teamProjects.MapGet("", async (string teamId, HttpContext context, CurrentUser current, ProjectService projects,
            MongoStore store, IdentityPermissions permissions, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var team = await projects.GetTeamAsync(teamId, ct);
            var teamSnapshot = await permissions.TeamSnapshotAsync(actor, team, ct);
            if (!teamSnapshot.Has("team:ACCESS")) throw ApiError.Forbidden();
            var page = Pagination.From(context.Request);
            var (rows, count) = await ListProjectsAsync(projects, store, permissions, actor, team, context.Request.Query, page, Chinese(context), ct);
            page.Apply(context.Response, count);
            // Flask returns the bare list here (app/apis/team.py:566-589). The
            // frontend does `data.map(...)`, so an object wrapper breaks the
            // project-set page even though the status code is 200.
            return rows;
        });
        teamProjects.MapPost("", async (string teamId, JsonElement data, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var team = await projects.GetTeamAsync(teamId, ct);
            var document = await projects.CreateProjectAsync(actor, team, data, ct);
            var view = await projects.ViewAsync(document, actor, Chinese(context), ct);
            var summary = await projects.MemberSummariesAsync(document, compact: false, ct);
            // app/apis/team.py:47-58 / :494 nests member_summary inside project.
            view["member_summary"] = summary;
            return new { message = LegacySuccessMessages.Get(context, "创建成功"), project = view };
        });

        var teamSets = app.MapGroup("/v1/teams/{teamId}/project-sets");
        teamSets.MapGet("", async (string teamId, HttpContext context, CurrentUser current, ProjectService projects,
            MongoStore store, IdentityPermissions permissions, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var team = await projects.GetTeamAsync(teamId, ct);
            var teamSnapshot = await permissions.TeamSnapshotAsync(actor, team, ct);
            if (!teamSnapshot.Has("team:ACCESS")) throw ApiError.Forbidden();
            var page = Pagination.From(context.Request);
            var filter = new BsonDocument("t", team["_id"]);
            var word = context.Request.Query["word"].ToString();
            if (word.Length > 0) filter["n"] = new BsonRegularExpression(Regex.Escape(word), "i");
            var count = await store.Collection("project_set").CountDocumentsAsync(filter, cancellationToken: ct);
            var rows = await store.Collection("project_set").Find(filter)
                // app/models/team.py:406 orders by ["-default", "-edit_time"].
                .Sort(new BsonDocument("d", -1).Add("et", -1)).Skip(page.Skip).Limit(page.Limit).ToListAsync(ct);
            page.Apply(context.Response, count);
            return rows.Select(ProjectService.ProjectSetListView).ToArray();
        });
        teamSets.MapPost("", async (string teamId, JsonElement data, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var team = await projects.GetTeamAsync(teamId, ct);
            var set = await projects.CreateProjectSetAsync(actor, team, data.RequiredText("name", 40), ct);
            return new { message = LegacySuccessMessages.Get(context, "创建成功"), project_set = ProjectService.ProjectSetView(set) };
        });

        var projectSet = app.MapGroup("/v1/project-sets/{projectSetId}");
        projectSet.MapGet("", async (string projectSetId, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var set = await projects.GetProjectSetAsync(projectSetId, ct);
            var team = await projects.GetTeamAsync(set["t"].ToString()!, ct);
            var teamSnapshot = await TeamSnapshotAsync(context, actor, team, ct);
            if (!teamSnapshot.Has("team:ACCESS")) throw ApiError.Forbidden();
            return ProjectService.ProjectSetView(set);
        });
        projectSet.MapPut("", async (string projectSetId, JsonElement data, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var set = await projects.GetProjectSetAsync(projectSetId, ct);
            var updated = await projects.UpdateProjectSetAsync(actor, set, data.RequiredText("name", 40), ct);
            return new { message = LegacySuccessMessages.Get(context, "修改成功"), project_set = ProjectService.ProjectSetView(updated) };
        });
        projectSet.MapDelete("", async (string projectSetId, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var set = await projects.GetProjectSetAsync(projectSetId, ct);
            await projects.DeleteProjectSetAsync(actor, set, ct);
            return new { message = LegacySuccessMessages.Get(context, "删除成功") };
        });

        var target = app.MapGroup("/v1/targets/{targetId}");
        target.MapDelete("", async (string targetId, HttpContext context, CurrentUser current, ProjectService projects, CancellationToken ct) =>
        {
            var actor = await current.RequireAsync(context, ct);
            var row = await projects.GetTargetAsync(targetId, ct);
            await projects.DeleteTargetAsync(actor, row, ct);
            return new { message = LegacySuccessMessages.Get(context, "删除成功") };
        });
    }

    private static async Task<(List<object>, long)> ListProjectsAsync(ProjectService projects, MongoStore store,
        IdentityPermissions permissions, BsonDocument actor, BsonDocument team, IQueryCollection query,
        Pagination page, bool chinese, CancellationToken ct)
    {
        var filter = new BsonDocument("t", team["_id"]);
        var word = query["word"].ToString();
        if (word.Length > 0) filter["ns"] = new BsonRegularExpression(Regex.Escape(word), "i");
        var statuses = ParseStatus(query["status"].ToString());
        if (statuses is not null) filter["st"] = new BsonDocument("$in", new BsonArray(statuses.Select(s => BsonInt32.Create(s))));
        var setIds = ParseTokens(query["project_sets"].ToString());
        if (setIds is not null)
        {
            var ids = new List<ObjectId>();
            foreach (var id in setIds)
            {
                var set = await projects.GetProjectSetAsync(id, ct);
                if (set["t"] != team["_id"]) throw new ApiError("ProjectSetNotExistError", 4022, "项目集不存在");
                ids.Add(set["_id"].AsObjectId);
            }
            filter["ps"] = new BsonDocument("$in", new BsonArray(ids));
        }
        var mode = query["mode"].ToString();
        if (mode.Length > 0 && mode is not ("search-project-name" or "search-worker"))
            throw IdentityErrors.InvalidRequest("invalid project search mode");
        if (mode == "search-worker")
        {
            var tag = query["tag"].ToString().Trim();
            if (tag.Length > 0 && !await HasProjectTagAsync(store, team, tag, ct)) throw IdentityErrors.InvalidTag();
            await ApplyWorkerSearchAsync(store, team, filter, query["worker_name"].ToString(), tag, ct);
        }
        var count = await store.Collection("project").CountDocumentsAsync(filter, cancellationToken: ct);
        var rows = await store.Collection("project").Find(filter)
            // app/models/team.py:478 orders by ["-edit_time", "-id"]; GroupMixin maps
            // edit_time to "m_e", so this is the legacy order with a stable tiebreak.
            .Sort(new BsonDocument("m_e", -1).Add("_id", -1))
            .Skip(page.Skip).Limit(page.Limit).ToListAsync(ct);
        // app/apis/team.py:433-437 attaches a compact member summary to every
        // card, so the list page can paint member stats without N+1 queries.
        var projectIds = rows.Select(row => row["_id"].AsObjectId).ToArray();
        List<BsonDocument> memberRows = projectIds.Length == 0
            ? []
            : await store.Collection("project_member")
                .Find(new BsonDocument
                {
                    ["project"] = new BsonDocument("$in", new BsonArray(projectIds.Select(id => (BsonValue)id))),
                    ["status"] = new BsonDocument("$in", new BsonArray { "active", "invited" })
                })
                .Sort(new BsonDocument { ["display_name"] = 1, ["_id"] = 1 })
                .Project(new BsonDocument
                {
                    ["project"] = 1,
                    ["display_name"] = 1,
                    ["tags"] = 1,
                    ["status"] = 1
                })
                .ToListAsync(ct);
        var summaries = memberRows.GroupBy(row => row["project"].AsObjectId)
            .ToDictionary(group => group.Key, group => group.Select(UserProjectListService.MemberSummary).ToArray());
        var coverUrls = await projects.ProjectCoverUrlsAsync(projectIds, ct);
        var list = new List<object>();
        foreach (var row in rows)
        {
            var snapshot = await permissions.ProjectSnapshotAsync(actor, row, ct);
            var set = await projects.GetProjectSetAsync(row["ps"].ToString()!, ct);
            var card = UserProjectListService.Properties(projects.ListCardAsync(row, actor, chinese, snapshot, team, set));
            card["member_summary"] = summaries.GetValueOrDefault(row["_id"].AsObjectId) ?? Array.Empty<object>();
            card["cover_url"] = coverUrls.GetValueOrDefault(row["_id"].AsObjectId);
            list.Add(card);
        }
        return (list, count);
    }

    private static async Task<PermissionSnapshot> TeamSnapshotAsync(HttpContext context, BsonDocument actor, BsonDocument team, CancellationToken ct) =>
        await context.RequestServices.GetRequiredService<IdentityPermissions>().TeamSnapshotAsync(actor, team, ct);

    private static bool Chinese(HttpContext context) =>
        LanguageCatalog.ChinesePreferred(context.Request.GetTypedHeaders().AcceptLanguage);

    private static int[]? ParseStatus(string raw)
    {
        var tokens = ParseTokens(raw);
        if (tokens is null) return null;
        var values = new List<int>();
        foreach (var token in tokens)
        {
            switch (token.ToUpperInvariant())
            {
                case "NORMAL": case "WORKING": values.Add(0); break;
                case "CLEARED": values.Add(1); break;
                case "COMPLETED": values.Add(5); values.Add(1); break;
                default: throw new ApiError("RequestDataWrongError", 111, "Invalid status");
            }
        }
        return values.ToArray();
    }

    private static string[]? ParseTokens(string raw)
    {
        var tokens = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length == 0 ? null : tokens;
    }

    // app/services/project_member.py:1205-1365 (search_team_projects): worker search
    // resolves the matching members first, then keeps only their projects, while the
    // project-side filters (name, status, project sets) stay applied. Without this
    // branch `mode=search-worker` was ignored and every team project came back.
    private static async Task ApplyWorkerSearchAsync(MongoStore store, BsonDocument team, BsonDocument filter,
        string workerName, string tag, CancellationToken ct)
    {
        var memberStatus = new BsonDocument("$in", new BsonArray { "active", "invited" });
        var baseIds = await DistinctIdsAsync(store.Collection("project"), "_id", filter, ct);
        var memberFilter = new BsonDocument
        {
            ["project"] = new BsonDocument("$in", new BsonArray(baseIds)),
            ["status"] = memberStatus
        };
        var needle = SearchText.Normalize(workerName);
        if (needle.Length > 0)
        {
            var pattern = new BsonRegularExpression(Regex.Escape(needle), "i");
            // Users match by normalized name or by one of their aliases; team members
            // add the aliases the team assigned to them.
            var subjects = await DistinctIdsAsync(store.Collection("user"), "_id", new BsonDocument("$or", new BsonArray
            {
                new BsonDocument("ns", pattern),
                new BsonDocument("asrch", needle)
            }), ct);
            subjects.AddRange(await DistinctIdsAsync(store.Collection("team_member"), "user", new BsonDocument
            {
                ["team"] = team["_id"],
                ["status"] = "active",
                ["asrch"] = needle
            }, ct));
            // Project-level display names (the name a member uses inside a project)
            // are searched on their own projection.
            var displayMatches = await DistinctIdsAsync(store.Collection("project_member"), "_id", new BsonDocument
            {
                ["project"] = memberFilter["project"],
                ["status"] = memberStatus,
                ["dns"] = pattern
            }, ct);
            var alternatives = new BsonArray
            {
                new BsonDocument("_id", new BsonDocument("$in", new BsonArray(displayMatches)))
            };
            if (subjects.Count > 0)
                alternatives.Add(new BsonDocument("user", new BsonDocument("$in", new BsonArray(subjects.Distinct()))));
            memberFilter["$or"] = alternatives;
        }
        if (tag.Length > 0) memberFilter["tags"] = tag;
        var matched = await DistinctIdsAsync(store.Collection("project_member"), "project", memberFilter, ct);
        filter["_id"] = new BsonDocument("$in", new BsonArray(matched.Distinct()));
    }

    private static async Task<List<BsonValue>> DistinctIdsAsync(IMongoCollection<BsonDocument> collection, string field,
        BsonDocument filter, CancellationToken ct) =>
        (await collection.Find(filter).Project(new BsonDocument(field, 1)).ToListAsync(ct))
            .Select(document => document.GetValue(field, BsonNull.Value))
            .Where(value => value.IsObjectId)
            .ToList();

    private static async Task<bool> HasProjectTagAsync(MongoStore store, BsonDocument team, string tag, CancellationToken ct)
    {
        if (IdentityPermissions.SystemTagDefinitions("project").Contains(tag)) return true;
        var policy = await store.Collection("identity_tag_policy")
            .Find(new BsonDocument("team", team["_id"])).FirstOrDefaultAsync(ct);
        return policy is not null && policy.GetValue("project_tags", new BsonDocument()).AsBsonDocument.Contains(tag);
    }
}
