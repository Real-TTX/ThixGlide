using System.Text.Json.Serialization;

namespace ThixGlide.Core.Models;

/// <summary>Whether a row still has to go to the cloud.</summary>
public enum SyncState
{
    Synced = 0,
    Pending = 1,

    /// <summary>The cloud refused it (or the kind never goes there): it stays on this computer only.</summary>
    LocalOnly = 2,
}

/// <summary>The system a computer runs.</summary>
public enum ComputerPlatform
{
    Unknown = 0,
    Windows = 1,
    MacOS = 2,
}

/// <summary>A side of a screen: where the pointer leaves one computer and enters the next.</summary>
public enum ScreenEdge
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3,
}

/// <summary>Where a computer stands in the arrangement – what connected computers tell each other.</summary>
public readonly record struct ArrangementPlace(Guid ComputerId, int Column, int Row);

/// <summary>
/// Everything ThixGlide keeps of its own (computers, pairings): one row in the store (GlideStore) and one item in the general sync of MatCloud.
/// The JSON of a record is what the store keeps and what the cloud gets; <see cref="SyncState"/> is local only. A private key never lives in a
/// record: it stays on its computer (<see cref="Business.DeviceIdentity"/>).
/// </summary>
public abstract record GlideEntity
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateTimeOffset CreateDate { get; init; }

    /// <summary>The last change (the cloud: the last writer wins by this).</summary>
    public DateTimeOffset UpdateDate { get; init; }

    [JsonIgnore]
    public SyncState SyncState { get; init; }
}

/// <summary>
/// A computer of the arrangement: this one or another one the mouse and keyboard can glide to. Its <see cref="GlideEntity.Id"/> is the id of its
/// installation (a computer that announces itself in the network or the cloud brings it), <see cref="PublicKey"/> and <see cref="Fingerprint"/>
/// prove that it is the same computer the next time (the private key never leaves it). <see cref="Column"/> / <see cref="Row"/> place it in the
/// arrangement – the computer to the right of this one is the one in the next column of the same row. Synced: the same arrangement on every
/// computer of the account.
/// </summary>
public sealed record Computer : GlideEntity
{
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    public ComputerPlatform Platform { get; init; }

    /// <summary>Where it is reached: host names or IP addresses (the first that answers wins); the addresses it announces are added.</summary>
    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>The TCP port ThixGlide listens on there.</summary>
    public int Port { get; init; } = Network.GlideProtocol.DefaultPort;

    /// <summary>The public key of its installation (SubjectPublicKeyInfo, Base64; empty until the first connection).</summary>
    public string PublicKey { get; init; } = "";

    /// <summary>SHA-256 of <see cref="PublicKey"/> as hex (empty until the first connection).</summary>
    public string Fingerprint { get; init; } = "";

    /// <summary>The place in the arrangement (this computer starts at 0 / 0).</summary>
    public int Column { get; init; }

    public int Row { get; init; }

    /// <summary>Off: the pointer never glides to it and ThixGlide does not connect.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>Swap Ctrl and Cmd for this computer (a Windows keyboard on a Mac, or the other way round).</summary>
    public bool SwapControlAndCommand { get; init; }

    /// <summary>The clipboard goes along when the pointer glides to it (and comes back): text, an image, copied files.</summary>
    public bool ShareClipboard { get; init; } = true;

    /// <summary>Files dragged over the edge go to it (and come from it): dropped where the button is let go.</summary>
    public bool ShareFiles { get; init; } = true;

    [JsonIgnore]
    public bool HasKey => Fingerprint.Length > 0;
}

/// <summary>What the form of a computer edits.</summary>
public sealed record ComputerInput
{
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>One address per line (or separated by commas).</summary>
    public string Addresses { get; init; } = "";

    public int Port { get; init; } = Network.GlideProtocol.DefaultPort;

    public int Column { get; init; }

    public int Row { get; init; }

    public bool IsEnabled { get; init; } = true;

    public bool SwapControlAndCommand { get; init; }

    public bool ShareClipboard { get; init; } = true;

    public bool ShareFiles { get; init; } = true;
}

/// <summary>How a pairing came about.</summary>
public enum PairingMethod
{
    /// <summary>Asked once and allowed on the other computer (both showed the same comparison code).</summary>
    Request = 0,

    /// <summary>The pairing code the other computer showed was typed in.</summary>
    Code = 1,
}

/// <summary>
/// Two computers that trust each other: the fingerprints of their keys (sorted, so A–B and B–A are the same pairing). Made once – by a request
/// allowed on the other computer or by its pairing code – and synced, so no computer of the account asks again. Removing it ends the trust
/// everywhere; the next connection asks again.
/// </summary>
public sealed record Pairing : GlideEntity
{
    public string FirstFingerprint { get; init; } = "";

    public string SecondFingerprint { get; init; } = "";

    public string FirstName { get; init; } = "";

    public string SecondName { get; init; } = "";

    public PairingMethod Method { get; init; }

    /// <summary>The computer on which it was allowed (or the code typed).</summary>
    public string ApprovedOn { get; init; } = "";

    public bool Includes(string fingerprint) =>
        string.Equals(FirstFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(SecondFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase);

    public bool Joins(string one, string other) => Includes(one) && Includes(other) && !string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>The name of the other side.</summary>
    public string OtherName(string fingerprint) =>
        string.Equals(FirstFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) ? SecondName : FirstName;

    public string OtherFingerprint(string fingerprint) =>
        string.Equals(FirstFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) ? SecondFingerprint : FirstFingerprint;
}
