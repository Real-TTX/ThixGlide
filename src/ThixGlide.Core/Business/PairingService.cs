using System.Security.Cryptography;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;
using ThixGlide.Core.Network;

namespace ThixGlide.Core.Business;

/// <summary>A computer that asks to connect, waiting for the person here.</summary>
public sealed record PairingRequest(Guid Id, PeerInfo Peer, string ComparisonCode, DateTimeOffset At);

/// <summary>
/// Who may connect – the permission check of every connection, in the business layer:
///  - <b>paired</b> computers (a synced <see cref="Pairing"/> of the two fingerprints, or one this computer keeps without the cloud) connect at once;
///  - a computer that typed the <b>pairing code</b> this computer shows (six digits, five minutes, used once, five wrong tries end it) is paired at once;
///  - every other computer <b>asks once</b>: the request shows here with the six-digit comparison code (the other screen shows the same) and the
///    person allows or refuses it. Allowed, the pairing is kept and synced – no computer of the account asks again.
/// Removing a pairing ends the trust on every computer of the account; the next connection asks again.
/// </summary>
public static class PairingService
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    public const int MaxCodeAttempts = 5;

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, (PairingRequest Request, TaskCompletionSource<Verdict> Answer)> Waiting = [];
    private static (string Code, DateTimeOffset Until, int Attempts)? _code;

    /// <summary>A computer asks (any thread): the app shows it.</summary>
    public static event EventHandler<PairingRequest>? RequestReceived;

    /// <summary>A request was answered or expired (any thread).</summary>
    public static event EventHandler<Guid>? RequestEnded;

    /// <summary>The pairing code changed (shown, used, expired).</summary>
    public static event EventHandler? CodeChanged;

    public static IReadOnlyList<Pairing> List() => GlideStore.Load<Pairing>();

    /// <summary>The requests that wait for an answer here.</summary>
    public static IReadOnlyList<PairingRequest> PendingRequests
    {
        get
        {
            lock (Gate)
            {
                return Waiting.Values.Select(entry => entry.Request).OrderBy(request => request.At).ToList();
            }
        }
    }

    /// <summary>This computer trusts the computer with this key.</summary>
    public static bool IsTrusted(string fingerprint)
    {
        if (fingerprint.Length == 0)
        {
            return false;
        }

        if (SettingsService.Get().TrustedComputers.ContainsKey(fingerprint))
        {
            return true;
        }

        var own = DeviceIdentity.Fingerprint;
        return List().Any(pairing => pairing.Joins(own, fingerprint));
    }

    /// <summary>The pairing of this computer with another one (null: not paired, or only without the cloud).</summary>
    public static Pairing? PairingWith(string fingerprint)
    {
        var own = DeviceIdentity.Fingerprint;
        return fingerprint.Length == 0 ? null : List().FirstOrDefault(pairing => pairing.Joins(own, fingerprint));
    }

    // ---- The pairing code ---------------------------------------------------------------------------------------------

    /// <summary>The code shown now (null: none) and until when.</summary>
    public static (string Code, DateTimeOffset Until)? ActiveCode
    {
        get
        {
            lock (Gate)
            {
                if (_code is { } code && code.Until > AppClock.UtcNow)
                {
                    return (code.Code, code.Until);
                }

                _code = null;
                return null;
            }
        }
    }

    /// <summary>Shows a new pairing code: six random digits, valid for five minutes, used once.</summary>
    public static (string Code, DateTimeOffset Until) StartCode()
    {
        AccessPolicy.EnsureConfigurationEditable();
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("000000", System.Globalization.CultureInfo.InvariantCulture);
        var until = AppClock.UtcNow + CodeLifetime;
        lock (Gate)
        {
            _code = (code, until, 0);
        }

        CodeChanged?.Invoke(null, EventArgs.Empty);
        return (code, until);
    }

    public static void EndCode()
    {
        lock (Gate)
        {
            _code = null;
        }

        CodeChanged?.Invoke(null, EventArgs.Empty);
    }

    // ---- Deciding ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// What this computer answers a caller that proved its key: Accepted (paired, or the right code – it is paired now), Waiting (a request the
    /// person decides), Refused (sharing off, requests off, a wrong code).
    /// </summary>
    public static CallerDecision Decide(IncomingCaller caller)
    {
        var settings = SettingsService.Get();
        if (!settings.IsSharingEnabled)
        {
            return new CallerDecision(new Verdict(VerdictOutcome.Refused, $"„{SettingsService.ComputerName}“ teilt gerade nicht."));
        }

        if (caller.CodeProof is { } proof)
        {
            return DecideCode(caller, proof);
        }

        if (IsTrusted(caller.Peer.Fingerprint))
        {
            return new CallerDecision(new Verdict(VerdictOutcome.Accepted));
        }

        if (!settings.AcceptRequests || AccessPolicy.IsConfigurationLocked)
        {
            return new CallerDecision(new Verdict(VerdictOutcome.Refused,
                $"„{SettingsService.ComputerName}“ nimmt keine Anfragen an – bitte dort einen Kopplungscode anzeigen und hier eingeben."));
        }

        var request = new PairingRequest(Guid.NewGuid(), caller.Peer, caller.ComparisonCode, AppClock.UtcNow);
        var answer = new TaskCompletionSource<Verdict>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate)
        {
            // one open request per computer: a new one replaces the old
            foreach (var old in Waiting.Values.Where(entry => entry.Request.Peer.Fingerprint == caller.Peer.Fingerprint).ToList())
            {
                Waiting.Remove(old.Request.Id);
                old.Answer.TrySetResult(new Verdict(VerdictOutcome.Refused, "Eine neuere Anfrage ersetzt diese."));
            }

            Waiting[request.Id] = (request, answer);
        }

        _ = answer.Task.WaitAsync(GlideHandshake.RequestTimeout).ContinueWith(_ => End(request.Id), TaskScheduler.Default);
        Log.Info($"Pairing request of {caller.Peer.Name} ({DeviceIdentity.ShortFingerprint(caller.Peer.Fingerprint)})");
        RequestReceived?.Invoke(null, request);
        return new CallerDecision(new Verdict(VerdictOutcome.Waiting), answer.Task);
    }

    /// <summary>"Erlauben": the computer is paired (here and, with the cloud, on every computer of the account) and connects.</summary>
    public static void Approve(Guid requestId)
    {
        AccessPolicy.EnsureConfigurationEditable();
        if (Take(requestId) is not { } entry)
        {
            throw new BusinessException(T("Diese Anfrage ist schon abgelaufen.", "This request has already expired."));
        }

        Trust(entry.Request.Peer, PairingMethod.Request);
        entry.Answer.TrySetResult(new Verdict(VerdictOutcome.Accepted));
    }

    /// <summary>"Ablehnen".</summary>
    public static void Refuse(Guid requestId)
    {
        if (Take(requestId) is { } entry)
        {
            entry.Answer.TrySetResult(new Verdict(VerdictOutcome.Refused, $"„{SettingsService.ComputerName}“ hat die Anfrage abgelehnt."));
        }
    }

    /// <summary>
    /// Keeps the trust in a computer that proved its key (allowed here, its code typed here, or this computer's code typed there): a synced
    /// pairing and – for the time without the cloud – the fingerprint in the settings. Its record joins the arrangement.
    /// </summary>
    public static Pairing Trust(PeerInfo peer, PairingMethod method)
    {
        ComputerService.RecordPeer(peer);
        SettingsService.UpdateTrustedComputers(trusted => new Dictionary<string, string>(trusted) { [peer.Fingerprint] = peer.Name });
        var own = DeviceIdentity.Fingerprint;
        if (PairingWith(peer.Fingerprint) is { } existing)
        {
            return existing;
        }

        var now = AppClock.Stamp();
        var first = string.CompareOrdinal(own, peer.Fingerprint) < 0;
        var pairing = new Pairing
        {
            FirstFingerprint = first ? own : peer.Fingerprint,
            SecondFingerprint = first ? peer.Fingerprint : own,
            FirstName = first ? SettingsService.ComputerName : peer.Name,
            SecondName = first ? peer.Name : SettingsService.ComputerName,
            Method = method,
            ApprovedOn = SettingsService.ComputerName,
            CreateDate = now,
            UpdateDate = now,
        };
        GlideStore.Save(pairing);
        DataEvents.Raise(EntityKind.Pairing, pairing.Id);
        SyncService.Kick();
        Log.Info($"Paired with {peer.Name} ({method})");
        return pairing;
    }

    /// <summary>Removes a pairing (everywhere in the cloud): the computers ask again the next time.</summary>
    public static void Delete(Guid pairingId)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var pairing = GlideStore.Find<Pairing>(pairingId) ?? throw new BusinessException(T("Diese Kopplung gibt es nicht mehr.", "This pairing no longer exists."));
        var own = DeviceIdentity.Fingerprint;
        if (pairing.Includes(own))
        {
            ForgetLocal(pairing.OtherFingerprint(own));
        }

        GlideStore.Delete(EntityKind.Pairing, pairingId, AppClock.Stamp(), keepTombstone: true);
        DataEvents.Raise(EntityKind.Pairing, pairingId);
        SyncService.Kick();
        GlideEngine.RefreshComputers();
    }

    /// <summary>"Kopplung entfernen" of a computer: every pairing of this computer with it ends (here and in the cloud).</summary>
    public static void Unpair(string fingerprint)
    {
        AccessPolicy.EnsureConfigurationEditable();
        Forget(fingerprint);
        GlideEngine.RefreshComputers();
    }

    /// <summary>Ends every trust of this computer in the computer with this key (its record removed, a new key seen).</summary>
    internal static void Forget(string fingerprint)
    {
        ForgetLocal(fingerprint);
        var own = DeviceIdentity.Fingerprint;
        foreach (var pairing in List().Where(pairing => pairing.Joins(own, fingerprint)))
        {
            GlideStore.Delete(EntityKind.Pairing, pairing.Id, AppClock.Stamp(), keepTombstone: true);
            DataEvents.Raise(EntityKind.Pairing, pairing.Id);
        }

        SyncService.Kick();
    }

    /// <summary>A pairing the cloud removed: the trust of this computer without the cloud ends with it.</summary>
    internal static void Removed(Pairing pairing)
    {
        var own = DeviceIdentity.Fingerprint;
        if (pairing.Includes(own))
        {
            ForgetLocal(pairing.OtherFingerprint(own));
        }
    }

    /// <summary>Tests start without code and requests.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _code = null;
            foreach (var entry in Waiting.Values)
            {
                entry.Answer.TrySetCanceled();
            }

            Waiting.Clear();
        }
    }

    private static CallerDecision DecideCode(IncomingCaller caller, byte[] proof)
    {
        string? code;
        lock (Gate)
        {
            if (_code is not { } active || active.Until <= AppClock.UtcNow)
            {
                _code = null;
                code = null;
            }
            else
            {
                var right = CryptographicOperations.FixedTimeEquals(proof, GlideProtocol.CodeProof(active.Code, caller.Transcript, isCaller: true));
                if (right)
                {
                    _code = null;
                    code = active.Code;
                }
                else
                {
                    var attempts = active.Attempts + 1;
                    _code = attempts >= MaxCodeAttempts ? null : active with { Attempts = attempts };
                    code = null;
                }
            }
        }

        CodeChanged?.Invoke(null, EventArgs.Empty);
        if (code is null)
        {
            Log.Warning($"{caller.Peer.Name} typed a wrong or expired pairing code");
            return new CallerDecision(new Verdict(VerdictOutcome.Refused, $"Der Kopplungscode stimmt nicht oder ist abgelaufen – bitte auf „{SettingsService.ComputerName}“ einen neuen anzeigen."));
        }

        Trust(caller.Peer, PairingMethod.Code);
        return new CallerDecision(new Verdict(VerdictOutcome.Accepted), AnswerCode: code);
    }

    private static void ForgetLocal(string fingerprint)
    {
        if (SettingsService.Get().TrustedComputers.ContainsKey(fingerprint))
        {
            SettingsService.UpdateTrustedComputers(trusted =>
            {
                var copy = new Dictionary<string, string>(trusted);
                copy.Remove(fingerprint);
                return copy;
            });
        }
    }

    private static (PairingRequest Request, TaskCompletionSource<Verdict> Answer)? Take(Guid requestId)
    {
        lock (Gate)
        {
            if (!Waiting.Remove(requestId, out var entry))
            {
                return null;
            }

            RequestEnded?.Invoke(null, requestId);
            return entry;
        }
    }

    private static void End(Guid requestId)
    {
        if (Take(requestId) is { } entry)
        {
            entry.Answer.TrySetResult(new Verdict(VerdictOutcome.Refused, "Die Anfrage ist abgelaufen."));
        }
    }
}
