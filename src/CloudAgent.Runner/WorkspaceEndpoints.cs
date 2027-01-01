using CloudAgent.Contracts;
using Microsoft.AspNetCore.Http.Features;

namespace CloudAgent.Runner;

/// <summary>What the API asks for when somebody looks at files.</summary>
internal static class WorkspaceEndpoints
{
    public static void MapWorkspace(this WebApplication app)
    {
        app.MapGet(Routes.WorkspaceFolder, (Workspace workspace, string path) =>
            workspace.List(path) is { } folder ? Results.Json(folder, ContractJson.Options) : Results.NotFound());

        app.MapGet(Routes.WorkspaceFile, async (HttpContext context, Workspace workspace, string path, long? most) =>
        {
            await using var file = workspace.Read(path);
            if (file is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            // Exactly as long as it is now, also when the agent goes on writing.
            var left = Math.Min(file.Length, most ?? long.MaxValue);
            context.Response.ContentLength = left;
            var buffer = new byte[81920];
            while (left > 0 && await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), context.RequestAborted) is > 0 and var count)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, count), context.RequestAborted);
                left -= count;
            }
        });

        app.MapGet(Routes.WorkspaceArchive, (HttpContext context, Workspace workspace, string path, CancellationToken ct) =>
        {
            // The archive writes a few bytes for each empty folder without waiting.
            context.Features.GetRequiredFeature<IHttpBodyControlFeature>().AllowSynchronousIO = true;
            return workspace.IsFolder(path) ? Results.Stream(output => workspace.ZipAsync(path, output, ct)) : Results.NotFound();
        });

        app.MapPut(Routes.WorkspaceFile, async (HttpContext context, Workspace workspace, string path, bool? replace) =>
        {
            // Otherwise the server refuses everything over 30 MB, before it is read.
            context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = null;
            if (context.Request.ContentLength is not { } size)
                return Results.StatusCode(StatusCodes.Status411LengthRequired);
            // A broken connection throws here; finally in WriteAsync removes the half file.
            return await workspace.WriteAsync(path, replace == true, size, context.Request.Body, context.RequestAborted) switch
            {
                Stored.Done => Results.NoContent(),
                Stored.Exists => Results.StatusCode(StatusCodes.Status412PreconditionFailed),
                Stored.DriveFull => Results.StatusCode(StatusCodes.Status507InsufficientStorage),
                _ => Results.NotFound()
            };
        });
    }
}
