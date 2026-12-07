namespace ThixGlide.Core.Models;

/// <summary>Which way files go.</summary>
public enum TransferDirection
{
    /// <summary>From this computer to another one (it fetched what this one offered).</summary>
    Upload,

    /// <summary>From another computer to this one.</summary>
    Download,
}

/// <summary>Why files go.</summary>
public enum TransferKind
{
    /// <summary>Dragged over the edge and let go there.</summary>
    Drop,

    /// <summary>Copied files on the clipboard (they go along with the pointer).</summary>
    ClipboardFiles,

    /// <summary>An image on the clipboard (one PNG file).</summary>
    ClipboardImage,
}

public enum TransferState
{
    Waiting,
    Running,
    Done,
    Failed,
    Canceled,
}

/// <summary>One entry of the queue of transfers (the page "Übertragungen"): what, with which computer, how far, where it landed.</summary>
/// <param name="Title">The first name ("Bericht.pdf"); with more files the count says the rest.</param>
/// <param name="Folder">Download: the folder the files went to (the desktop, the folder under the pointer, Downloads).</param>
/// <param name="Paths">Download: what arrived at the top of <paramref name="Folder"/> (files and folders, for "show in folder").</param>
public sealed record TransferInfo(
    Guid Id,
    TransferDirection Direction,
    TransferKind Kind,
    Guid ComputerId,
    string ComputerName,
    string Title,
    int FileCount,
    long TotalBytes,
    long DoneBytes,
    TransferState State,
    string? Folder,
    string? Message,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    IReadOnlyList<string> Paths)
{
    public bool IsFinished => State is TransferState.Done or TransferState.Failed or TransferState.Canceled;

    /// <summary>0 … 1 (an empty transfer that ended: 1).</summary>
    public double Progress => TotalBytes > 0 ? Math.Clamp((double)DoneBytes / TotalBytes, 0, 1) : IsFinished ? 1 : 0;
}

/// <summary>Files another computer offered (carried with its pointer, or on its clipboard): fetched when they are let go here.</summary>
public sealed record IncomingOffer(Guid OfferId, Guid ComputerId, TransferKind Kind, int FileCount, long TotalBytes, string Title);
