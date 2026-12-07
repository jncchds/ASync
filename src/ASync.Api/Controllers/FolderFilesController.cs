using System.Security.Cryptography;
using System.Text;
using ASync.Api.Services;
using ASync.Contracts;
using ASync.Core.Interfaces;
using ASync.Core.Models;
using ASync.Engine.Repository;
using ASync.Engine.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace ASync.Api.Controllers;

/// <summary>
/// What the snapshot and plain-file browsers share: the owner check, the folder's refusal, engine and storage errors as
/// HTTP answers, download links, and streaming a download.
/// </summary>
public abstract class FolderFilesController(IFolderRepository folders, ILogger logger) : ControllerBase
{
    /// <summary>Why this folder cannot be browsed here, or null.</summary>
    protected abstract BrowseRefusal? CannotBrowse(Folder folder);

    /// <summary>The answer when the storage has no such object.</summary>
    protected abstract string Missing { get; }

    /// <summary>What is read, for error messages ("the storage").</summary>
    protected abstract string Source { get; }

    /// <summary>Loads the folder (its owner only), checks it can be browsed, and maps engine and storage errors to responses.</summary>
    protected async Task<IActionResult> WithFolderAsync(int id, int userId, Func<Folder, Task<IActionResult>> action, CancellationToken ct)
    {
        var folder = await folders.GetAsync(id);
        if (folder is null || folder.UserId != userId) return NotFound(new { message = "No such folder." });
        if (CannotBrowse(folder) is { } refusal) return StatusCode(refusal.Status, new { message = refusal.Message });
        try
        {
            return await action(folder);
        }
        catch (FileNotFoundException e) { return NotFound(new { message = e.Message }); }
        catch (StorageNotFoundException) { return NotFound(new { message = Missing }); }
        catch (ArgumentException e) { return BadRequest(new { message = e.Message }); }
        catch (RepositoryLockedException e) { return Conflict(new { message = e.Message }); }
        catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException or HttpRequestException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "Could not read {Source} of folder {FolderId}.", Source, id);
            ct.ThrowIfCancellationRequested();
            if (Response.HasStarted) { HttpContext.Abort(); return new EmptyResult(); }
            return StatusCode(StatusCodes.Status502BadGateway, new { message = $"Could not read {Source}: {e.Message}" });
        }
    }

    /// <summary>The link a download-link request answers with.</summary>
    protected IActionResult Link(string route, (string Ticket, DateTimeOffset ExpiresAt) issued) =>
        Ok(new SnapshotDownloadLinkDto($"{route}?t={Uri.EscapeDataString(issued.Ticket)}", issued.ExpiresAt));

    protected IActionResult LinkExpired() =>
        StatusCode(StatusCodes.Status403Forbidden, new { message = "This download link has expired. Start the download again." });

    /// <summary>
    /// Streams a download as an attachment named <paramref name="fileName"/> (<paramref name="plainName"/>, if given, for
    /// clients that only read the ASCII name). An error after the first byte aborts the response, so the browser shows a
    /// failed download, not a truncated file.
    /// </summary>
    protected async Task<IActionResult> SendAsync(Folder folder, string fileName, string contentType, long? length, Func<Stream, Task> write,
        string? plainName = null)
    {
        Response.ContentType = contentType;
        Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = fileName,
            FileName = Ascii(plainName ?? fileName),
        }.ToString();
        Response.Headers.CacheControl = "no-store";
        if (length is not null) Response.ContentLength = length;
        try
        {
            await write(Response.Body);
        }
        catch (Exception e) when (e is not OperationCanceledException && Response.HasStarted)
        {
            logger.LogWarning(e, "Download from folder {FolderId} failed part-way.", folder.Id);
            HttpContext.Abort();
        }
        return new EmptyResult();
    }

    /// <summary>A folder's name as a file name: characters no file system takes become <c>_</c>.</summary>
    protected static string SafeFileName(string name, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string([.. name.Select(c => invalid.Contains(c) || c is '/' or '\\' or ':' ? '_' : c)]).Trim();
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static string Ascii(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(c is >= ' ' and < (char)127 and not '"' and not '\\' ? c : '_');
        return sb.ToString();
    }
}
