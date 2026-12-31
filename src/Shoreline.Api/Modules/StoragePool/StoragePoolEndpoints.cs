using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MongoDB.Bson;
using Shoreline.Api.Infrastructure;
using Shoreline.Api.Security;

namespace Shoreline.Api.Modules.StoragePool;

public static class StoragePoolEndpoints
{
    public static void MapStoragePool(this WebApplication app)
    {
        var group = app.MapGroup("/v1/admin/storage-pool");

        group.MapGet("/sources", async (HttpContext context, CurrentUser current,
            StoragePoolSourceService sources, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var pagination = Pagination.From(context.Request);
            var rows = await sources.ListAsync(pagination.Skip, pagination.Limit, ct);
            var count = await sources.CountAsync(ct);
            pagination.Apply(context.Response, count);
            return rows.Select(StoragePoolApiJson.ToObject).ToList();
        });

        group.MapPost("/sources", async (HttpContext context, CurrentUser current,
            StoragePoolSourceService sources, CancellationToken ct) =>
        {
            var actor = await current.RequireAdminAsync(context, ct);
            var data = await BodyAsync(context.Request, ct);
            var row = await sources.CreateAsync(data, actor["_id"].AsObjectId, ct);
            return StoragePoolApiJson.ToObject(row);
        });

        group.MapPut("/sources/{sourceId}", async (string sourceId, HttpContext context, CurrentUser current,
            StoragePoolSourceService sources, CancellationToken ct) =>
        {
            var actor = await current.RequireAdminAsync(context, ct);
            var data = await BodyAsync(context.Request, ct);
            var row = await sources.UpdateAsync(sourceId, data, actor["_id"].AsObjectId, ct);
            return StoragePoolApiJson.ToObject(row);
        });

        group.MapDelete("/sources/{sourceId}", async (string sourceId, HttpContext context, CurrentUser current,
            StoragePoolSourceService sources, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            await sources.DeleteAsync(sourceId, ct);
            // Legacy contract returns {"message": "已删除"}; the deleted flag is
            // kept as an additive field for callers written against this port.
            return new { message = "已删除", deleted = true };
        });

        group.MapPost("/sources/{sourceId}/test", async (string sourceId, HttpContext context, CurrentUser current,
            StoragePoolSourceService sources, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var result = await sources.TestAsync(sourceId, ct);
            return StoragePoolApiJson.ToObject(result);
        });

        group.MapGet("/transfers", async (HttpContext context, CurrentUser current,
            StoragePoolTransferService transfers, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var pagination = Pagination.From(context.Request);
            var projectId = context.Request.Query["project_id"].ToString();
            // app/modules/storage_pool/api.py:308-312 never applies p.skip/p.limit
            // (it passes the whole queryset to set_objects), so the legacy body
            // always contains every transfer while the headers still report the
            // requested page/limit. Mirror that wire behaviour.
            var (rows, count) = await transfers.ListAsync(projectId, 0, int.MaxValue, ct);
            pagination.Apply(context.Response, count);
            return rows.Select(StoragePoolApiJson.ToObject).ToList();
        });

        group.MapPost("/transfers/{transferId}/retry", async (string transferId, HttpContext context,
            CurrentUser current, StoragePoolTransferService transfers, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            await transfers.RetryAsync(transferId, ct);
            return StoragePoolApiJson.ToObject(await transfers.GetAsync(transferId, ct));
        });

        group.MapPost("/transfers/{transferId}/cancel", async (string transferId, HttpContext context,
            CurrentUser current, StoragePoolTransferService transfers, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            await transfers.CancelAsync(transferId, ct);
            return StoragePoolApiJson.ToObject(await transfers.GetAsync(transferId, ct));
        });

        group.MapDelete("/transfers/{transferId}", async (string transferId, HttpContext context,
            CurrentUser current, StoragePoolTransferService transfers, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            await transfers.DeleteAsync(transferId, ct);
            return new { deleted = true };
        });

        group.MapPost("/projects/{projectId}/migrate", async (string projectId, HttpContext context,
            CurrentUser current, StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var data = await BodyAsync(context.Request, ct);
            return StoragePoolApiJson.ToObject(await projects.MigrateAsync(projectId, data, ct));
        });

        group.MapPost("/projects/{projectId}/restore", async (string projectId, HttpContext context,
            CurrentUser current, StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            return StoragePoolApiJson.ToObject(await projects.RestoreAsync(projectId, default, ct));
        });

        group.MapPost("/projects/{projectId}/move", async (string projectId, HttpContext context,
            CurrentUser current, StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var data = await BodyAsync(context.Request, ct);
            return StoragePoolApiJson.ToObject(await projects.MoveAsync(projectId, data, ct));
        });

        group.MapPost("/projects/{projectId}/lock", async (string projectId, HttpContext context,
            CurrentUser current, StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var data = await OptionalBodyAsync(context.Request, ct);
            return StoragePoolApiJson.ToObject(await projects.LockAsync(projectId, data, ct));
        });

        group.MapGet("/stats", async (HttpContext context, CurrentUser current,
            StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            return StoragePoolApiJson.ToObject(await projects.StatsAsync(ct));
        });

        group.MapGet("/usage", async (HttpContext context, CurrentUser current,
            StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            return StoragePoolApiJson.ToObject(await projects.UsageAsync(ct));
        });

        group.MapPost("/reconcile-usage", async (HttpContext context, CurrentUser current,
            StoragePoolProjectService projects, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            return StoragePoolApiJson.ToObject(await projects.ReconcileUsageAsync(ct));
        });

        group.MapGet("/settings", async (HttpContext context, CurrentUser current,
            StoragePoolSettingsService settings, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            return StoragePoolApiJson.ToObject(await settings.GetViewAsync(ct));
        });

        group.MapPut("/settings", async (HttpContext context, CurrentUser current,
            StoragePoolSettingsService settings, CancellationToken ct) =>
        {
            var actor = await current.RequireAdminAsync(context, ct);
            var data = await BodyAsync(context.Request, ct);
            return StoragePoolApiJson.ToObject(await settings.UpdateAsync(data, actor["_id"].AsObjectId, ct));
        });

        group.MapPost("/scan", async (HttpContext context, CurrentUser current,
            StoragePoolScanService scan, CancellationToken ct) =>
        {
            await current.RequireAdminAsync(context, ct);
            var data = await OptionalBodyAsync(context.Request, ct);
            // Manual scan triggers regardless of scan_enabled unless explicitly opted out via force=false.
            var force = !StoragePoolJson.Has(data, "force") || StoragePoolJson.RequiredBoolean(data, "force");
            return StoragePoolApiJson.ToObject(await scan.RunAsync(force, ct));
        });
    }

    private static async Task<JsonElement> BodyAsync(HttpRequest request, CancellationToken ct)
    {
        var value = await OptionalBodyAsync(request, ct);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw ApiError.Invalid("请求体不能为空");
        return value;
    }

    private static async Task<JsonElement> OptionalBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct);
        if (text.Length == 0) return default;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Legacy get_json(silent=False) rejects an unparsable body with HTTP
            // 400 instead of silently running the action with its defaults (the
            // lock/scan endpoints are the only ones that tolerate an absent body).
            throw ApiError.Invalid("请求体不能为空");
        }
    }
}
