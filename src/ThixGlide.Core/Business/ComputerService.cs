using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Core.Business;

/// <summary>
/// The computers of the arrangement (CRUD, checks, the arrangement itself): this computer keeps its own record up to date (name, system,
/// addresses, port, key) and every other computer is added by hand (an address), found in the network, synced from the cloud or met in a
/// handshake. The arrangement is a grid: <see cref="NeighborOf"/> is the computer in the next column / row – the pointer leaves through that edge.
/// </summary>
public static class ComputerService
{
    public const int MaxNameLength = 64;
    public const int MaxAddresses = 8;
    public const int MaxGrid = 6;

    private static readonly object Gate = new();
    private static Func<IReadOnlyList<string>> _localAddresses = ReadLocalAddresses;

    /// <summary>The arrangement was changed by hand on this computer (any thread): the connected computers take it over.</summary>
    public static event EventHandler? ArrangementChanged;

    /// <summary>Every computer, this one included, by name.</summary>
    public static IReadOnlyList<Computer> List() => GlideStore.Load<Computer>();

    /// <summary>The other computers.</summary>
    public static IReadOnlyList<Computer> Others()
    {
        var self = SettingsService.ComputerId;
        return List().Where(computer => computer.Id != self).ToList();
    }

    public static Computer? Get(Guid id) => GlideStore.Find<Computer>(id);

    /// <summary>This computer's record (made or brought up to date first).</summary>
    public static Computer Self() => EnsureOwnRecord();

    public static bool IsSelf(Computer computer) => computer.Id == SettingsService.ComputerId;

    /// <summary>The computer at the other side of an edge of <paramref name="computer"/> (enabled, not itself), or null.</summary>
    public static Computer? NeighborOf(Computer computer, ScreenEdge edge, IReadOnlyList<Computer>? all = null) =>
        Arrangement.NeighborOf(all ?? List(), computer, edge);

    /// <summary>A computer added by hand: its address (the rest comes with the first connection).</summary>
    public static Computer Create(ComputerInput input)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var addresses = ParseAddresses(input.Addresses);
        if (addresses.Count == 0)
        {
            throw new BusinessException(T("Bitte die Adresse des Computers angeben (IP-Adresse oder Name im Netzwerk).",
                "Please enter the address of the computer (IP address or name in the network)."), nameof(ComputerInput.Addresses));
        }

        var all = List();
        var placedByHand = input.Column != 0 || input.Row != 0;
        var place = placedByHand ? (input.Column, input.Row) : Arrangement.FreePlace(all, Self());
        var now = AppClock.Stamp();
        var computer = Validate(new Computer
        {
            Name = input.Name.Trim().Length > 0 ? input.Name.Trim() : addresses[0],
            Description = input.Description.Trim(),
            Addresses = addresses,
            Port = input.Port,
            Column = place.Item1,
            Row = place.Item2,
            IsEnabled = input.IsEnabled,
            SwapControlAndCommand = input.SwapControlAndCommand,
            ShareClipboard = input.ShareClipboard,
            ShareFiles = input.ShareFiles,
            CreateDate = now,
            UpdateDate = now,
        }, all);
        Save(computer);
        if (placedByHand)
        {
            MarkArrangementChanged(now);
        }

        return computer;
    }

    public static Computer Update(Guid id, ComputerInput input)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var computer = Get(id) ?? throw new BusinessException(T("Diesen Computer gibt es nicht mehr.", "This computer no longer exists."));
        var addresses = ParseAddresses(input.Addresses);
        if (addresses.Count == 0 && !IsSelf(computer))
        {
            throw new BusinessException(T("Bitte mindestens eine Adresse angeben.", "Please enter at least one address."), nameof(ComputerInput.Addresses));
        }

        var changed = Validate(computer with
        {
            Name = input.Name.Trim(),
            Description = input.Description.Trim(),
            Addresses = IsSelf(computer) ? computer.Addresses : addresses,
            Port = IsSelf(computer) ? computer.Port : input.Port,
            Column = input.Column,
            Row = input.Row,
            IsEnabled = IsSelf(computer) || input.IsEnabled,
            SwapControlAndCommand = input.SwapControlAndCommand,
            ShareClipboard = input.ShareClipboard,
            ShareFiles = input.ShareFiles,
            UpdateDate = AppClock.Stamp(),
        }, List());
        Save(changed);
        if (changed.Column != computer.Column || changed.Row != computer.Row)
        {
            MarkArrangementChanged(changed.UpdateDate);
        }

        return changed;
    }

    /// <summary>Removes a computer (everywhere in the cloud) and its pairing with this one. This computer itself cannot be removed.</summary>
    public static void Delete(Guid id)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var computer = Get(id) ?? throw new BusinessException(T("Diesen Computer gibt es nicht mehr.", "This computer no longer exists."));
        if (IsSelf(computer))
        {
            throw new BusinessException(T("Dieser Computer gehört immer zur Anordnung.", "This computer is always part of the arrangement."));
        }

        if (computer.HasKey)
        {
            PairingService.Forget(computer.Fingerprint);
        }

        GlideStore.Delete(EntityKind.Computer, id, AppClock.Stamp(), keepTombstone: true);
        DataEvents.Raise(EntityKind.Computer, id);
        SyncService.Kick();
    }

    /// <summary>
    /// Puts a computer at a place of the arrangement (drag and drop). A computer already there swaps places with it. Places are kept within
    /// ±<see cref="MaxGrid"/> of this computer.
    /// </summary>
    public static void Move(Guid id, int column, int row)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (Math.Abs(column) > MaxGrid || Math.Abs(row) > MaxGrid)
        {
            throw new BusinessException(T("So weit reicht die Anordnung nicht.", "The arrangement does not reach that far."));
        }

        lock (Gate)
        {
            var all = List();
            var moved = all.FirstOrDefault(computer => computer.Id == id) ?? throw new BusinessException(T("Diesen Computer gibt es nicht mehr.", "This computer no longer exists."));
            if (moved.Column == column && moved.Row == row)
            {
                return;
            }

            var now = AppClock.Stamp();
            if (all.FirstOrDefault(computer => computer.Id != id && computer.Column == column && computer.Row == row) is { } occupant)
            {
                Save(occupant with { Column = moved.Column, Row = moved.Row, UpdateDate = now });
            }

            Save(moved with { Column = column, Row = row, UpdateDate = now });
        }

        MarkArrangementChanged(AppClock.Stamp());
    }

    /// <summary>The arrangement as the connected computers get it: when it was changed by hand, and the place of every computer.</summary>
    public static (DateTimeOffset? ChangedOn, IReadOnlyList<ArrangementPlace> Places) CurrentArrangement() =>
        (SettingsService.Get().ArrangementChangedOn, List().Select(computer => new ArrangementPlace(computer.Id, computer.Column, computer.Row)).ToList());

    /// <summary>
    /// The arrangement of a connected computer: when it is newer than the one here, it counts here too – every computer both know goes to the
    /// place it has there; a computer only this one knows keeps its place unless that is taken now (then the next free one). Returns whether
    /// it was newer (and counts here now). Without the cloud this keeps the arrangement the same on both sides: arranged once, right everywhere.
    /// </summary>
    public static bool ApplyArrangement(DateTimeOffset changedOn, IReadOnlyList<ArrangementPlace> places)
    {
        if (AccessPolicy.IsConfigurationLocked || places.Count == 0 || places.Count > GlideProtocol.MaxArrangementPlaces ||
            changedOn <= DateTimeOffset.UnixEpoch)
        {
            return false;
        }

        lock (Gate)
        {
            if (SettingsService.Get().ArrangementChangedOn is { } own && own >= changedOn)
            {
                return false;
            }

            var all = List();
            var wanted = new Dictionary<Guid, (int Column, int Row)>();
            var taken = new HashSet<(int Column, int Row)>();
            foreach (var place in places)
            {
                var known = all.Any(computer => computer.Id == place.ComputerId);
                if (known && Math.Abs(place.Column) <= MaxGrid && Math.Abs(place.Row) <= MaxGrid && !wanted.ContainsKey(place.ComputerId) &&
                    taken.Add((place.Column, place.Row)))
                {
                    wanted[place.ComputerId] = (place.Column, place.Row);
                }
            }

            if (wanted.Count == 0)
            {
                return false;
            }

            var now = AppClock.Stamp();
            var result = new List<Computer>();
            var changed = new List<Computer>();
            foreach (var computer in all.Where(computer => wanted.ContainsKey(computer.Id)))
            {
                var (column, row) = wanted[computer.Id];
                var placed = computer with { Column = column, Row = row };
                result.Add(placed);
                if (column != computer.Column || row != computer.Row)
                {
                    changed.Add(placed with { UpdateDate = now });
                }
            }

            foreach (var computer in all.Where(computer => !wanted.ContainsKey(computer.Id)))
            {
                var placed = computer;
                if (!taken.Add((computer.Column, computer.Row)))
                {
                    var anchor = result.FirstOrDefault(IsSelf) ?? result.FirstOrDefault();
                    var (column, row) = Arrangement.FreePlace(result, anchor);
                    placed = computer with { Column = column, Row = row };
                    taken.Add((column, row));
                    changed.Add(placed with { UpdateDate = now });
                }

                result.Add(placed);
            }

            foreach (var computer in changed)
            {
                Save(computer);
            }

            SettingsService.UpdateArrangementChangedOn(changedOn);
            return true;
        }
    }

    private static void MarkArrangementChanged(DateTimeOffset changedOn)
    {
        SettingsService.UpdateArrangementChangedOn(changedOn);
        ArrangementChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>
    /// This computer's record as it is now: name, system, the addresses of its network cards, port, public key. Written when something changed
    /// (and at the first start, at 0 / 0 or the first free place).
    /// </summary>
    public static Computer EnsureOwnRecord()
    {
        lock (Gate)
        {
            var settings = SettingsService.Get();
            var id = SettingsService.ComputerId;
            var existing = Get(id);
            var addresses = _localAddresses();
            var name = SettingsService.ComputerName;
            var platform = CurrentPlatform;
            var key = DeviceIdentity.PublicKey;
            var fingerprint = DeviceIdentity.FingerprintOf(key);
            if (existing is { } known && known.Name == name && known.Platform == platform && known.Port == settings.Port &&
                known.PublicKey == key && known.Addresses.SequenceEqual(addresses))
            {
                return known;
            }

            var now = AppClock.Stamp();
            var place = existing is null ? Arrangement.FreePlace(List(), null) : (existing.Column, existing.Row);
            var record = (existing ?? new Computer { Id = id, CreateDate = now }) with
            {
                Name = name,
                Platform = platform,
                Addresses = addresses,
                Port = settings.Port,
                PublicKey = key,
                Fingerprint = fingerprint,
                Column = place.Item1,
                Row = place.Item2,
                IsEnabled = true,
                UpdateDate = now,
            };
            Save(record);
            return record;
        }
    }

    /// <summary>
    /// A computer met in a handshake (it proved its key): its record learns name, system, key and the address that answered; a computer nobody
    /// added yet joins the arrangement at the first free place. A different key for a known id means a new installation: the old pairing ends.
    /// </summary>
    public static Computer RecordPeer(PeerInfo peer)
    {
        lock (Gate)
        {
            var all = List();
            var existing = all.FirstOrDefault(computer => computer.Id == peer.ComputerId)
                           ?? all.FirstOrDefault(computer => computer.Fingerprint.Length > 0 && computer.Fingerprint == peer.Fingerprint)
                           ?? all.FirstOrDefault(computer => !computer.HasKey && computer.Addresses.Contains(peer.Address, StringComparer.OrdinalIgnoreCase));
            var now = AppClock.Stamp();
            var addresses = existing?.Addresses.ToList() ?? [];
            if (peer.Address.Length > 0 && !addresses.Contains(peer.Address, StringComparer.OrdinalIgnoreCase))
            {
                addresses.Insert(0, peer.Address);
            }

            if (existing is { HasKey: true } && existing.Fingerprint != peer.Fingerprint)
            {
                Log.Warning($"{peer.Name} has a new key: its old pairing ends");
                PairingService.Forget(existing.Fingerprint);
            }

            var place = existing is null ? Arrangement.FreePlace(all, Self()) : (existing.Column, existing.Row);
            var record = (existing ?? new Computer { CreateDate = now }) with
            {
                Id = peer.ComputerId,
                Name = existing is { Name.Length: > 0 } && existing.Name != existing.Addresses.FirstOrDefault() ? existing.Name : peer.Name,
                Platform = peer.Platform,
                PublicKey = peer.PublicKey,
                Fingerprint = peer.Fingerprint,
                Port = peer.Port > 0 ? peer.Port : existing?.Port ?? GlideProtocol.DefaultPort,
                Addresses = addresses.Take(MaxAddresses).ToList(),
                Column = place.Item1,
                Row = place.Item2,
                UpdateDate = now,
            };

            if (existing is not null && existing.Id != record.Id)
            {
                // a computer added by its address gets the id of its installation: the old row goes
                GlideStore.Delete(EntityKind.Computer, existing.Id, now, keepTombstone: true);
            }

            if (existing is null || existing with { UpdateDate = now } != record)
            {
                Save(record);
            }

            return record;
        }
    }

    /// <summary>Another device synced this computer's record: its place and options are taken, the facts (name, key, addresses) stay this computer's.</summary>
    internal static void MergeOwnRecord(Computer fromCloud, DateTimeOffset updatedAt)
    {
        lock (Gate)
        {
            var own = EnsureOwnRecord();
            GlideStore.Save(own with
            {
                Column = fromCloud.Column,
                Row = fromCloud.Row,
                Description = fromCloud.Description,
                SwapControlAndCommand = fromCloud.SwapControlAndCommand,
                ShareClipboard = fromCloud.ShareClipboard,
                ShareFiles = fromCloud.ShareFiles,
                UpdateDate = updatedAt,
            }, SyncState.Synced);
            DataEvents.Raise(EntityKind.Computer, own.Id, isRemote: true);
        }
    }

    /// <summary>
    /// Two computers on one place (both started at 0 / 0 before they knew each other): the younger record moves to the first free place next to
    /// the other one – the same rule on both computers, so only one moves. Called when the cloud brought everything it had, never in between: two
    /// computers swapped elsewhere stand on one place until the second one arrived, and moving away then made this computer's record newer than the
    /// arrangement on its way – which was lost.
    /// </summary>
    internal static void ResolveOwnPlace()
    {
        lock (Gate)
        {
            var all = List();
            var self = all.FirstOrDefault(IsSelf);
            if (self is null || all.FirstOrDefault(other => !IsSelf(other) && other.Column == self.Column && other.Row == self.Row) is not { } other)
            {
                return;
            }

            var selfIsYounger = self.CreateDate > other.CreateDate || (self.CreateDate == other.CreateDate && self.Id.CompareTo(other.Id) > 0);
            if (!selfIsYounger)
            {
                return;
            }

            var (column, row) = Arrangement.FreePlace(all.Where(computer => !IsSelf(computer)).ToList(), other);
            Save(self with { Column = column, Row = row, UpdateDate = AppClock.Stamp() });
        }
    }

    /// <summary>The input of the form for a computer.</summary>
    public static ComputerInput ToInput(Computer computer) => new()
    {
        Name = computer.Name,
        Description = computer.Description,
        Addresses = string.Join(Environment.NewLine, computer.Addresses),
        Port = computer.Port,
        Column = computer.Column,
        Row = computer.Row,
        IsEnabled = computer.IsEnabled,
        SwapControlAndCommand = computer.SwapControlAndCommand,
        ShareClipboard = computer.ShareClipboard,
        ShareFiles = computer.ShareFiles,
    };

    /// <summary>Addresses as typed: lines, commas or spaces; "host:port" keeps the host; duplicates and blanks go.</summary>
    public static IReadOnlyList<string> ParseAddresses(string text)
    {
        var addresses = new List<string>();
        foreach (var part in text.Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var address = part;
            if (Uri.TryCreate(part.Contains("://") ? part : "tcp://" + part, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            {
                // the host as typed (Uri writes it in small letters)
                var host = uri.Host.Trim('[', ']');
                var at = part.IndexOf(host, StringComparison.OrdinalIgnoreCase);
                address = at >= 0 ? part.Substring(at, host.Length) : host;
            }

            if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
            {
                throw new BusinessException(F("„{0}“ ist keine gültige Adresse.", "“{0}” is not a valid address.", part), nameof(ComputerInput.Addresses));
            }

            if (!addresses.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                addresses.Add(address);
            }
        }

        if (addresses.Count > MaxAddresses)
        {
            throw new BusinessException(F("Höchstens {0} Adressen.", "At most {0} addresses.", MaxAddresses), nameof(ComputerInput.Addresses));
        }

        return addresses;
    }

    public static ComputerPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? ComputerPlatform.Windows : OperatingSystem.IsMacOS() ? ComputerPlatform.MacOS : ComputerPlatform.Unknown;

    /// <summary>Tests decide the addresses of "this computer".</summary>
    internal static void UseLocalAddressesForTests(Func<IReadOnlyList<string>>? reader) => _localAddresses = reader ?? ReadLocalAddresses;

    private static Computer Validate(Computer computer, IReadOnlyList<Computer> all)
    {
        if (computer.Name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen angeben.", "Please enter a name."), nameof(ComputerInput.Name));
        }

        if (computer.Name.Length > MaxNameLength)
        {
            throw new BusinessException(F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxNameLength), nameof(ComputerInput.Name));
        }

        if (computer.Port is < SettingsService.MinPort or > SettingsService.MaxPort)
        {
            throw new BusinessException(F("Der Port liegt zwischen {0} und {1}.", "The port is between {0} and {1}.", SettingsService.MinPort, SettingsService.MaxPort), nameof(ComputerInput.Port));
        }

        if (Math.Abs(computer.Column) > MaxGrid || Math.Abs(computer.Row) > MaxGrid)
        {
            throw new BusinessException(F("Die Position liegt zwischen −{0} und {0}.", "The position is between −{0} and {0}.", MaxGrid), nameof(ComputerInput.Column));
        }

        if (all.FirstOrDefault(other => other.Id != computer.Id && other.Column == computer.Column && other.Row == computer.Row) is { } occupant)
        {
            throw new BusinessException(F("An dieser Stelle steht schon „{0}“ – zieh die Computer in der Anordnung zurecht.",
                "“{0}” is already in this place – drag the computers in the arrangement where you want them.", occupant.Name), nameof(ComputerInput.Column));
        }

        return computer;
    }

    private static void Save(Computer computer)
    {
        GlideStore.Save(computer);
        DataEvents.Raise(EntityKind.Computer, computer.Id);
        SyncService.Kick();
    }

    /// <summary>The IPv4 addresses of the network cards that are up (no loopback, no link-local), then the name of the computer.</summary>
    private static IReadOnlyList<string> ReadLocalAddresses()
    {
        var addresses = new List<string>();
        try
        {
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up || card.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in card.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        addresses.Add(address.ToString());
                    }
                }
            }
        }
        catch (NetworkInformationException exception)
        {
            Log.Warning($"Network cards could not be read: {exception.Message}");
        }

        addresses.Sort(StringComparer.Ordinal);
        addresses.Add(AppInfo.MachineName);
        return addresses.Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxAddresses).ToList();
    }
}

/// <summary>The rules of the arrangement – pure, tested.</summary>
public static class Arrangement
{
    /// <summary>The enabled computer next to <paramref name="computer"/> at an edge, or null.</summary>
    public static Computer? NeighborOf(IReadOnlyList<Computer> all, Computer computer, ScreenEdge edge)
    {
        var (column, row) = Step(computer.Column, computer.Row, edge);
        return all.FirstOrDefault(other => other.Id != computer.Id && other.IsEnabled && other.Column == column && other.Row == row);
    }

    /// <summary>The edge of <paramref name="from"/> that leads to <paramref name="to"/> when they are neighbours, else null.</summary>
    public static ScreenEdge? EdgeBetween(Computer from, Computer to) => (to.Column - from.Column, to.Row - from.Row) switch
    {
        (1, 0) => ScreenEdge.Right,
        (-1, 0) => ScreenEdge.Left,
        (0, -1) => ScreenEdge.Top,
        (0, 1) => ScreenEdge.Bottom,
        _ => null,
    };

    public static (int Column, int Row) Step(int column, int row, ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => (column - 1, row),
        ScreenEdge.Right => (column + 1, row),
        ScreenEdge.Top => (column, row - 1),
        _ => (column, row + 1),
    };

    /// <summary>The first free place: right of <paramref name="anchor"/>, then left, below, above – further out ring by ring.</summary>
    public static (int Column, int Row) FreePlace(IReadOnlyList<Computer> all, Computer? anchor)
    {
        var originColumn = anchor?.Column ?? 0;
        var originRow = anchor?.Row ?? 0;
        bool Free(int column, int row) => all.All(computer => computer.Column != column || computer.Row != row);
        if (anchor is null && Free(0, 0))
        {
            return (0, 0);
        }

        for (var distance = 1; distance <= ComputerService.MaxGrid; distance++)
        {
            foreach (var (dc, dr) in new[] { (distance, 0), (-distance, 0), (0, distance), (0, -distance) })
            {
                if (Free(originColumn + dc, originRow + dr))
                {
                    return (originColumn + dc, originRow + dr);
                }
            }

            for (var dr = -distance; dr <= distance; dr++)
            {
                for (var dc = -distance; dc <= distance; dc++)
                {
                    if (Free(originColumn + dc, originRow + dr) && Math.Abs(originColumn + dc) <= ComputerService.MaxGrid && Math.Abs(originRow + dr) <= ComputerService.MaxGrid)
                    {
                        return (originColumn + dc, originRow + dr);
                    }
                }
            }
        }

        return (originColumn + 1, originRow);
    }
}
