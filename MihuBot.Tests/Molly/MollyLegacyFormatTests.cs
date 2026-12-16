using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MihuBot.DB;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Api;

namespace MihuBot.Tests.Molly;

/// <summary>
/// Data from before the cascade (XAES-256-GCM fields, key hashes keyed with the database key itself), which moves to the
/// current formats as it's used.
/// </summary>
public sealed class MollyLegacyFormatTests : IAsyncLifetime
{
    // Each test gets its own database, as the migration goes over every entry.
    private readonly MollyServiceFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static byte[] EntryAssociatedData(Guid id, byte field) => [.. id.ToByteArray(), field];

    /// <summary>
    /// Rewrites the entry like before the cascade: its key hash as <c>HMAC-SHA512(databaseKey, keyHash)</c>, and every
    /// encrypted field (alerts included) as XAES-256-GCM.
    /// </summary>
    private async Task MakeLegacyAsync(Guid id, string keyHash)
    {
        byte[] legacyKey = HMACSHA512.HashData(MollyTestKeys.DatabaseKeyBytes, id.ToByteArray())[..32];
        using var cascade = CascadeAead.DeriveFrom(MollyTestKeys.DatabaseKeyBytes, salt: default, "MihuBot.Molly.Entry"u8);
        using var xaes = new XAesGcm(legacyKey);

        byte[]? ToLegacy(byte[]? encrypted, byte field)
        {
            if (encrypted is null)
            {
                return null;
            }

            Assert.True(cascade.TryDecrypt(encrypted, out byte[]? plaintext, EntryAssociatedData(id, field)));
            return xaes.Encrypt(plaintext, EntryAssociatedData(id, field));
        }

        await using MollyDbContext db = _fixture.DbFactory.CreateDbContext();

        MollyDbEntry entry = await db.Entries.SingleAsync(e => e.Id == id);
        entry.DerivedHash = HMACSHA512.HashData(MollyTestKeys.DatabaseKeyBytes, Convert.FromBase64String(keyHash));
        entry.EncryptedServerHmac = ToLegacy(entry.EncryptedServerHmac, 0);
        entry.EncryptedNickname = ToLegacy(entry.EncryptedNickname, 1);
        entry.EncryptedDeviceStatus = ToLegacy(entry.EncryptedDeviceStatus, 3);
        entry.EncryptedAttestationState = ToLegacy(entry.EncryptedAttestationState, 4);

        foreach (MollyAlertDbEntry alert in await db.Alerts.Where(a => a.EntryId == id).ToListAsync())
        {
            alert.EncryptedPayload = ToLegacy(alert.EncryptedPayload, 2)!;
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Login_MovesLegacyKeyHashes()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult registered = await _fixture.LoginAsync(keyHash);
        Guid id = _fixture.Unprotect(registered.ProtectedId);
        byte[] legacyHash = HMACSHA512.HashData(MollyTestKeys.DatabaseKeyBytes, Convert.FromBase64String(keyHash));

        await using (MollyDbContext db = _fixture.DbFactory.CreateDbContext())
        {
            await db.Entries.Where(e => e.Id == id).ExecuteUpdateAsync(e => e.SetProperty(x => x.DerivedHash, legacyHash));
        }

        MollyLoginResult login = await _fixture.LoginAsync(keyHash, withRegistrationToken: false);
        Assert.Equal(MollyResultStatus.Ok, login.Status);
        Assert.Equal(id, _fixture.Unprotect(login.ProtectedId));
        Assert.NotEqual(legacyHash, (await _fixture.GetEntryAsync(id)).DerivedHash);
    }

    [Fact]
    public async Task Migration_ReencryptsLegacyFields_AndLoginsMoveKeyHashes()
    {
        string activeKeyHash = MollyTestKeys.NewKeyHash();
        string lockedKeyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult active = await _fixture.LoginAsync(activeKeyHash);
        MollyLoginResult locked = await _fixture.LoginAsync(lockedKeyHash);
        Guid activeId = _fixture.Unprotect(active.ProtectedId);
        Guid lockedId = _fixture.Unprotect(locked.ProtectedId);

        Assert.Equal(MollyResultStatus.Ok, (await _fixture.Service.AssociateAsync(active.ProtectedId, "phone")).Status);
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.Service.PingAsync(active.ProtectedId, 50, null, null, default)).Status);

        byte[] alert = Encoding.UTF8.GetBytes($$$"""{"id":"{{{active.ProtectedId}}}","type":"status","data":{"status":"locked"}}""");
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.Service.SubmitAlertAsync(active.ProtectedId, alert, default)).Status);

        await _fixture.Service.SetLockRequestedAsync(lockedId, true);
        await MakeLegacyAsync(activeId, activeKeyHash);
        await MakeLegacyAsync(lockedId, lockedKeyHash);

        MollyService molly = _fixture.CreateService(MollyTestKeys.DatabaseKey);
        Assert.Equal(0, await molly.MigrateLegacyFieldsAsync());

        // Every field is in the current format now.
        using var cascade = CascadeAead.DeriveFrom(MollyTestKeys.DatabaseKeyBytes, salt: default, "MihuBot.Molly.Entry"u8);

        foreach (Guid id in new[] { activeId, lockedId })
        {
            MollyDbEntry entry = await _fixture.GetEntryAsync(id);
            Assert.True(cascade.TryDecrypt(entry.EncryptedServerHmac, out _, EntryAssociatedData(id, 0)));
            Assert.True(cascade.TryDecrypt(entry.EncryptedAttestationState, out _, EntryAssociatedData(id, 4)));
        }

        MollyDbEntry activeEntry = await _fixture.GetEntryAsync(activeId);
        Assert.True(cascade.TryDecrypt(activeEntry.EncryptedNickname, out _, EntryAssociatedData(activeId, 1)));
        Assert.True(cascade.TryDecrypt(activeEntry.EncryptedDeviceStatus, out _, EntryAssociatedData(activeId, 3)));

        await using (MollyDbContext db = _fixture.DbFactory.CreateDbContext())
        {
            MollyAlertDbEntry storedAlert = await db.Alerts.SingleAsync(a => a.EntryId == activeId);
            Assert.True(cascade.TryDecrypt(storedAlert.EncryptedPayload, out _, EntryAssociatedData(activeId, 2)));
        }

        MollyUserInfo info = Assert.Single(await molly.GetRegisteredUsersAsync(), u => u.Id == activeId);
        Assert.Equal("phone", info.Nickname);
        Assert.Equal(50, info.BatteryLevel);
        Assert.NotNull(info.Attestation);
        Assert.Equal("locked", Assert.Single(await molly.GetRecentAlertsAsync(), a => a.EntryId == activeId).Summary);

        // Logging in moves the key hash, even for a locked entry.
        Assert.NotEqual(MollyResultStatus.Ok, (await _fixture.LoginAsync(lockedKeyHash, molly)).Status);
        Assert.NotEqual(HMACSHA512.HashData(MollyTestKeys.DatabaseKeyBytes, Convert.FromBase64String(lockedKeyHash)), (await _fixture.GetEntryAsync(lockedId)).DerivedHash);

        await molly.SetLockRequestedAsync(lockedId, false);

        foreach ((string keyHash, Guid id, byte[]? serverHmac) in new[] { (activeKeyHash, activeId, active.ServerHmac), (lockedKeyHash, lockedId, locked.ServerHmac) })
        {
            MollyLoginResult login = await _fixture.LoginAsync(keyHash, molly, withRegistrationToken: false);
            Assert.Equal(MollyResultStatus.Ok, login.Status);
            Assert.Equal(id, _fixture.Unprotect(login.ProtectedId));
            Assert.Equal(serverHmac, login.ServerHmac);
        }
    }
}
