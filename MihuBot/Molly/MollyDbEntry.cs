using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

#nullable enable

namespace MihuBot.Molly;

/// <summary>
/// A single Molly device registration. Everything sensitive is stored with authenticated encryption under a
/// cascade derived from the database key, bound to the entry <see cref="Id"/> and field as associated data, so the
/// database on its own is useless and fields can't be tampered with or swapped between entries or fields.
/// </summary>
[Table("mollyEntries")]
[Index(nameof(DerivedHash), IsUnique = true)]
[Index(nameof(PreviousDerivedHash))]
public sealed class MollyDbEntry
{
    public Guid Id { get; set; }

    /// <summary>
    /// HMAC-SHA512 of the client-provided key hash, keyed with a key derived from the database key. Hashes keyed with the
    /// database key itself (the legacy format) are moved to the current one as they log in.
    /// </summary>
    public byte[] DerivedHash { get; set; } = [];

    /// <summary>
    /// The other key hash of a passphrase change that isn't confirmed yet (Attestation/README.md, "Passphrase changes"),
    /// derived like <see cref="DerivedHash"/>. Both log in until the device uses a session issued by a login with
    /// <see cref="DerivedHash"/>, the hash of the entry's latest login. Null otherwise.
    /// </summary>
    public byte[]? PreviousDerivedHash { get; set; }

    /// <summary>Secret handed back to the client on login, stored as <c>salt || ciphertext || mac</c>.</summary>
    public byte[]? EncryptedServerHmac { get; set; }

    /// <summary>
    /// The pinned Android attestation state (<see cref="Attestation.MollyAttestationState"/>), stored as
    /// <c>salt || ciphertext || mac</c>. Null only once the entry was wiped.
    /// </summary>
    public byte[]? EncryptedAttestationState { get; set; }

    /// <summary>The associated nickname, stored as <c>salt || ciphertext || mac</c>.</summary>
    public byte[]? EncryptedNickname { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime LastSeenAt { get; set; }

    /// <summary>
    /// When the last successful login issued a token, so every later login issues a strictly newer one.
    /// </summary>
    public DateTime LastLoginAt { get; set; }

    /// <summary>
    /// When the newest token the device has actually used was issued. Tokens issued before it are
    /// rejected. A login alone doesn't supersede the device's current token: its response may never
    /// arrive, and the device would then lose its session. Only ever moves forward.
    /// </summary>
    public DateTime ActiveSessionIssuedAt { get; set; }

    /// <summary>Last reported battery and location availability, encrypted together.</summary>
    public byte[]? EncryptedDeviceStatus { get; set; }

    public bool LockRequested { get; set; }

    public bool WipeRequested { get; set; }

    /// <summary>Suppresses the Discord notification for this device's alerts. They're still stored.</summary>
    public bool AlertsMuted { get; set; }

    /// <summary>Admin opt-in to requesting short-lived, non-admin dashboard login links.</summary>
    public bool DashboardLoginAllowed { get; set; }

    /// <summary>
    /// The keyed party hash (<see cref="Sharing.MollyShareCrypto.ComputePartyHash"/>) of the Signal identity the entry
    /// is bound to for file sharing (Sharing/README.md, "Identity binding"). Null while unbound; cleared by a wipe.
    /// </summary>
    public byte[]? SharePartyHash { get; set; }

    /// <summary>
    /// When <see cref="SharePartyHash"/> was bound, for the rebind cooldown. Replaced with
    /// <see cref="DateTime.UnixEpoch"/> once the cooldown expires; null while unbound.
    /// </summary>
    public DateTime? ShareIdentityBoundAt { get; set; }

    /// <summary>
    /// The device's last authorized file sharing request. Its grants expire once this is too old
    /// (<see cref="Sharing.MollyShareService.OwnerInactivityRetention"/>).
    /// </summary>
    public DateTime? ShareActiveAt { get; set; }
}
