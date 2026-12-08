namespace ASync.Contracts;

/// <summary>How a folder moves data between devices and the server.</summary>
public enum SyncMode
{
    /// <summary>Devices push to the server, which keeps versioned snapshots with retention.</summary>
    Backup,
    /// <summary>One-way copy; the direction is set per device.</summary>
    Mirror,
    /// <summary>Changes flow both ways; concurrent edits produce conflict copies.</summary>
    TwoWay,
}

/// <summary>Who can read a folder's data.</summary>
public enum FolderEncryption
{
    /// <summary>TLS in transit; the server can read the files (and show them in the web UI).</summary>
    Transport,
    /// <summary>Encrypted on the device; the server and storage back-ends only see ciphertext.</summary>
    EndToEnd,
    /// <summary>Not encrypted: the storage shows the files as they are (open layout only).</summary>
    None,
}

/// <summary>How a folder is kept on its storage (<c>docs/design/open-layout.md</c>).</summary>
public enum FolderLayout
{
    /// <summary>The repository layout (Backup folders made before the open layout): kept readable, and convertible.</summary>
    Repository,
    /// <summary>The folder's tree as it is, plain or encrypted, with its history in <c>.async/</c>.</summary>
    Open,
}

/// <summary>What a folder contains.</summary>
public enum FolderKind
{
    Files,
    Photos,
    Contacts,
    Calendars,
}

public enum DevicePlatform
{
    Unknown,
    Windows,
    Linux,
    MacOS,
    IOS,
    Android,
    /// <summary>The headless agent (usually the async-cli Docker image).</summary>
    Cli,
}

/// <summary>Housekeeping of a Backup folder's repository.</summary>
public enum MaintenanceKind
{
    /// <summary>Remove the data of forgotten snapshots, so they free space.</summary>
    Prune,
    /// <summary>Verify that the repository is complete and (for a sample) readable.</summary>
    Check,
}
