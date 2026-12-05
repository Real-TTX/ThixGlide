using ThixGlide.Core.Infrastructure;

namespace ThixGlide.Core.Business;

/// <summary>What changed of ThixGlide's own data: the kind, the row (null: many), and whether it came from the cloud.</summary>
public sealed record DataChange(EntityKind Kind, Guid? Id, bool IsRemote = false);

/// <summary>
/// One event for every change of ThixGlide's own data (by the business layer here or by the sync from the cloud): the pages refresh what they show.
/// Raised on any thread; the UI posts to its thread.
/// </summary>
public static class DataEvents
{
    public static event EventHandler<DataChange>? Changed;

    internal static void Raise(EntityKind kind, Guid? id = null, bool isRemote = false) => Changed?.Invoke(null, new DataChange(kind, id, isRemote));
}
