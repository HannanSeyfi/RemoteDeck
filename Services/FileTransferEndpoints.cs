using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace RemoteDeck;

public static class FileTransferEndpoints
{
    public static void MapFileTransfers(this WebApplication app)
    {
        var group = app.MapGroup("/api/files");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            context.Response.Headers.CacheControl = "no-store";
            var pairing = context.RequestServices.GetRequiredService<PairingService>();
            var device = pairing.GetDevice(context.Request.Cookies["rd_token"]);
            if (device is null) return Results.Json(new { error = "Pair this device again to transfer files." }, statusCode: 401);
            var state = context.RequestServices.GetRequiredService<RemoteDeckState>();
            if (!state.FileTransfersEnabled) return Results.Json(new { error = "File transfers are disabled on the laptop." }, statusCode: 503);
            var origin = context.Request.Headers.Origin.ToString();
            var expectedOrigin = $"{context.Request.Scheme}://{context.Request.Host}";
            if ((!string.IsNullOrEmpty(origin) && !origin.Equals(expectedOrigin, StringComparison.OrdinalIgnoreCase)) ||
                context.Request.Headers["Sec-Fetch-Site"].ToString() == "cross-site")
                return Results.StatusCode(403);
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
                context.Request.Headers["X-RemoteDeck-Request"].ToString() != "1")
                return Results.StatusCode(403);
            context.Items["TransferDevice"] = device;
            try { return await next(invocation); }
            catch (TransferException error) { return Results.Json(new { error = error.Message }, statusCode: error.StatusCode); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (BadHttpRequestException error) { return Results.Json(new { error = "The upload was interrupted or is too large. Please retry." }, statusCode: error.StatusCode); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogWarning(error, "File transfer failed.");
                return Results.Json(new { error = "The laptop could not read or save this file. Check available disk space and try again." }, statusCode: 507);
            }
        });

        group.MapGet("", (HttpContext context, FileTransferService transfers) =>
        {
            var device = (PairedDevice)context.Items["TransferDevice"]!;
            return Results.Ok(new
            {
                maxFileBytes = FileTransferOptions.MaxFileBytes,
                files = transfers.GetSharedFiles(device.Id).Select(file => new
                {
                    file.Id, file.Name, file.Size, file.CreatedUtc, file.ExpiresUtc,
                    downloadUrl = $"/api/files/{file.Id}/download"
                })
            });
        });

        // A raw body avoids multipart buffering and keeps the small limit on other routes.
        group.MapPost("/upload", async (HttpContext context, FileTransferService transfers) =>
        {
            if (!string.Equals(context.Request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "Send the file as application/octet-stream." }, statusCode: 415);
            if (context.Request.ContentLength is not long size)
                return Results.Json(new { error = "The file size is required." }, statusCode: 411);
            if (size > FileTransferOptions.MaxFileBytes)
                return Results.Json(new { error = "Files can be up to 10 GB each." }, statusCode: 413);
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = FileTransferOptions.MaxFileBytes;
            var device = (PairedDevice)context.Items["TransferDevice"]!;
            var received = await transfers.ReceiveAsync(context.Request.Body, context.Request.Query["name"].ToString(), size, device.Id, context.RequestAborted);
            return Results.Ok(received);
        });

        group.MapMethods("/{id}/download", ["GET", "HEAD"], (string id, HttpContext context, FileTransferService transfers) =>
        {
            var device = (PairedDevice)context.Items["TransferDevice"]!;
            var download = transfers.OpenDownload(device.Id, id);
            if (download is null) return (IResult)Results.NotFound();
            var (file, stream) = download.Value;
            return Results.File(stream, "application/octet-stream", file.Name, file.CreatedUtc,
                new EntityTagHeaderValue($"\"{file.Id}\""), enableRangeProcessing: true);
        });

        group.MapDelete("/{id}", (string id, HttpContext context, FileTransferService transfers) =>
        {
            var device = (PairedDevice)context.Items["TransferDevice"]!;
            return transfers.Dismiss(device.Id, id) ? Results.NoContent() : (IResult)Results.NotFound();
        });
    }
}
