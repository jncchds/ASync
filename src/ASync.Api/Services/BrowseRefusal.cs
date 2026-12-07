namespace ASync.Api.Services;

/// <summary>Why a folder's files or snapshots cannot be browsed on the server, with the HTTP status to answer.</summary>
public sealed record BrowseRefusal(int Status, string Message);
