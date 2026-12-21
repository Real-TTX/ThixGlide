using MatCloud.Contract;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Business;

/// <summary>
/// ThixGlide's items in the general sync of MatCloud (app "glide"): the computers (collection "computers") and the pairings ("pairings"),
/// key = the GUID of the row, data = the record as JSON – the same JSON the store keeps. The last writer wins by UpdatedAt (MatCloud's rule).
/// No secret is in an item: the private key of a computer never leaves it; a public key and its fingerprint are no secret.
/// </summary>
internal static class GlideSyncItems
{
    /// <summary>The item for a pending row (null when the row is gone meanwhile or too large for the cloud).</summary>
    public static SyncItemDto? ToItem(PendingRow row)
    {
        var collection = EntityKinds.Collection(row.Kind);
        var key = row.Id.ToString("D");
        if (row.IsDeleted)
        {
            return new SyncItemDto { Collection = collection, Key = key, UpdatedAt = row.ClientUpdateDate, IsDeleted = true };
        }

        var data = GlideStore.ReadData(row.Kind, row.Id);
        if (data is null || data.Length > SyncContract.MaxDataLength)
        {
            return null;
        }

        return new SyncItemDto { Collection = collection, Key = key, Data = data, UpdatedAt = row.ClientUpdateDate };
    }

    public static int OrderOf(SyncItemDto item) => EntityKinds.FromCollection(item.Collection) is { } kind ? (int)kind : int.MaxValue;

    /// <summary>
    /// Applies an item of the cloud here (when it is newer than what this computer has). After the last one of a round comes
    /// <see cref="ComputerService.ResolveOwnPlace"/>.
    /// </summary>
    public static void Apply(SyncItemDto item)
    {
        if (EntityKinds.FromCollection(item.Collection) is not { } kind || !Guid.TryParse(item.Key, out var id))
        {
            return;
        }

        var local = GlideStore.StateOf(kind, id);
        if (local is { } known && known.Updated >= item.UpdatedAt)
        {
            return;
        }

        if (item.IsDeleted || item.Data is null)
        {
            if (local is { IsDeleted: false })
            {
                var removedPairing = kind == EntityKind.Pairing ? GlideStore.Find<Pairing>(id) : null;
                GlideStore.Delete(kind, id, AppClock.Stamp(), keepTombstone: false);
                if (removedPairing is not null)
                {
                    // removed elsewhere: this computer ends its own trust in that computer too
                    PairingService.Removed(removedPairing);
                }

                DataEvents.Raise(kind, id, isRemote: true);
            }

            return;
        }

        if (GlideStore.Deserialize(kind, item.Data) is not { } entity || entity.Id != id)
        {
            Log.Warning($"Sync: item {item.Collection}/{item.Key} could not be read");
            return;
        }

        // the record of this computer is written here only: what another device says about it (an older name, an old address) does not win
        if (entity is Computer computer && computer.Id == SettingsService.ComputerId)
        {
            ComputerService.MergeOwnRecord(computer, item.UpdatedAt);
            return;
        }

        GlideStore.Save(entity with { UpdateDate = item.UpdatedAt }, SyncState.Synced);
        DataEvents.Raise(kind, id, isRemote: true);
    }
}
